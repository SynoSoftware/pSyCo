using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Syno.Files;

public sealed partial class RenameRule
{
    private abstract record Part;
    private sealed record Literal(string Value) : Part;
    private sealed record Slice(char Source, CharacterRange Range, FolderPart Folder = default) : Part;
    private sealed record Counter(CounterPattern Pattern) : Part;
    private sealed record Count(char Kind) : Part;
    private sealed record Size : Part;
    private sealed record Clipboard(bool Optional) : Part;
    private sealed record Compose : Part;
    private sealed record Ignore : Part;
    private sealed record CasePart(RenameCase Kind) : Part;
    private readonly record struct FolderPart(int Level, bool FromRoot = false);

    private abstract record Parsed
    {
        internal sealed record Ok(Mask Mask) : Parsed;
        internal sealed record Error(RenameRuleParse.Invalid Issue) : Parsed;
    }

    private abstract record Text
    {
        internal sealed record Made(string Value) : Text;
        internal sealed record Invalid(RenameNameError Error) : Text;
    }

    private readonly record struct MaskInput(RenameRow Row, CounterPosition Counter, RenameContext Context)
    {
        /// <summary>The name the name placeholders read: the one the earlier steps gave, or the entry's own.</summary>
        internal string Name => Row.Step is { } step ? step[(step.LastIndexOf('\\') + 1)..] : Row.Entry.Name;

        /// <summary>The folders that the earlier steps put the entry in, each with its <c>\</c>; empty before a step.</summary>
        internal ReadOnlySpan<char> StepFolders => Row.Step is { } step ? step.AsSpan(0, step.LastIndexOf('\\') + 1) : [];

        /// <summary>A folder that holds the entry on disk, which earlier steps do not change.</summary>
        internal ReadOnlySpan<char> Folder(FolderPart folder)
        {
            var path = Row.Parent.AsSpan().TrimEnd('\\');
            if (path.StartsWith(WindowsPath.ExtendedUnc, StringComparison.OrdinalIgnoreCase))
                path = path[WindowsPath.ExtendedUnc.Length..];
            else if (path.StartsWith(@"\\?\"))
                path = path[4..];
            else if (path.StartsWith(@"\\"))
                path = path[2..];
            if (folder.FromRoot)
            {
                var level = folder.Level;
                foreach (var part in path.Split('\\'))
                    if (level-- == 0)
                        return path[part].TrimEnd(':');
            }
            else
            {
                for (var level = folder.Level; !path.IsEmpty; level--)
                {
                    var split = path.LastIndexOf('\\');
                    if (level == 0)
                        return path[(split + 1)..].TrimEnd(':');
                    path = split < 0 ? [] : path[..split];
                }
            }
            return [];
        }
    }

    private static Parsed ParseMask(string mask, RenameField field)
    {
        if (mask.Length > MaxMaskLength)
            return new Parsed.Error(new(field, MaxMaskLength, mask.Length - MaxMaskLength, RenameMaskError.TooLong));
        var parts = ImmutableArray.CreateBuilder<Part>();
        for (var start = 0; start < mask.Length;)
        {
            var bracket = mask.IndexOf('[', start);
            if (bracket < 0)
            {
                parts.Add(new Literal(mask[start..]));
                break;
            }
            if (start < bracket)
                parts.Add(new Literal(mask[start..bracket]));
            var remaining = mask.AsSpan(bracket);
            if (remaining.StartsWith("[[]") || remaining.StartsWith("[]]"))
            {
                parts.Add(new Literal(mask.Substring(bracket + 1, 1)));
                start = bracket + 3;
                continue;
            }
            var close = mask.IndexOf(']', bracket + 1);
            if (close < 0)
                return new Parsed.Error(new(field, bracket, mask.Length - bracket, RenameMaskError.Unclosed));
            var part = Placeholder(mask[(bracket + 1)..close]);
            if (part is null)
                return new Parsed.Error(new(field, bracket, close + 1 - bracket, RenameMaskError.Unknown));
            if (part is not Ignore)
                parts.Add(part);
            start = close + 1;
        }
        return new Parsed.Ok(new(parts.ToImmutable()));
    }

    private static Part? Placeholder(string text)
    {
        if (text.Length == 0)
            return null;
        var tail = text.AsSpan(1);
        var kind = text[0];
        return kind switch
        {
            'N' or 'E' or 'A' or 'P' or 'G' => CharacterRange.Parse(tail) is { } range
                ? new Slice(kind, range, new(kind == 'G' ? 1 : 0)) : null,
            'B' => FolderSlice(tail),
            >= '0' and <= '9' or '-' or ' ' => CharacterRange.Parse(text) is { } path ? new Slice('\\', path) : null,
            'C' => CounterPattern.Parse(tail) is { } counter ? new Counter(counter) : null,
            'T' => DateSource.Parse(tail),
            '%' => Variable.Parse(tail),
            _ => text switch
            {
                "c" or "c1" or "c2" or "c3" => new Count(text[^1]),
                "U" => new CasePart(RenameCase.Upper),
                "L" => new CasePart(RenameCase.Lower),
                "F" => new CasePart(RenameCase.EachWord),
                "f" => new CasePart(RenameCase.Title),
                "n" => new CasePart(RenameCase.Unchanged),
                "u" => new Compose(),
                "I" or "I0" or "I1" => new Ignore(),
                "S" => new Size(),
                "X" or "X+" => new Clipboard(text.Length == 2),
                _ => DatePart.Parse(text)
            }
        };
    }

    private static Slice? FolderSlice(ReadOnlySpan<char> text)
    {
        var fromRoot = text.StartsWith("+");
        if (fromRoot)
            text = text[1..];
        if (text.IsEmpty || !char.IsAsciiDigit(text[0]))
            return null;
        var folder = new FolderPart(text[0] - '0', fromRoot);
        if (text.Length == 1)
            return new('B', default, folder);
        return text[1] == '_' && CharacterRange.Parse(text[2..]) is { } range ? new('B', range, folder) : null;
    }

    private sealed class Mask(ImmutableArray<Part> parts)
    {
        private readonly bool _compose = parts.Any(part => part is Compose);

        internal bool UsesClipboard { get; } = parts.Any(part => part is Clipboard);

        internal bool UsesDateTaken
        {
            get
            {
                var taken = false;
                foreach (var part in parts)
                {
                    if (part is DateSource source)
                        taken = source.Kind == '4';
                    else if (taken && part is DatePart)
                        return true;
                }
                return false;
            }
        }

        internal Text Render(MaskInput input, CancellationToken token)
        {
            var name = input.Name;
            if (_compose)
            {
                try
                {
                    name = name.Normalize();
                }
                catch (ArgumentException)
                {
                    return new Text.Invalid(RenameNameError.InvalidPath);
                }
            }
            var dot = WindowsPath.ExtensionStart(name, input.Row.Entry.IsDirectory);
            var output = new StringBuilder();
            List<CaseAt>? cases = null;
            DateSource? dates = null;
            DateTime? local = null;
            foreach (var part in parts)
            {
                token.ThrowIfCancellationRequested();
                switch (part)
                {
                    case Literal literal:
                        output.Append(literal.Value);
                        break;
                    case Slice slice:
                        ReadOnlySpan<char> value = slice.Source switch
                        {
                            'N' => name.AsSpan(0, dot),
                            'E' => dot < name.Length ? name.AsSpan(dot + 1) : [],
                            'A' => name,
                            '\\' => Path.Join(input.Row.Parent, input.Row.Entry.Name),
                            _ => input.Folder(slice.Folder)
                        };
                        if (!slice.Range.Append(output, value))
                            return new Text.Invalid(RenameNameError.InvalidPath);
                        break;
                    case Size when input.Row.Entry.Size is { } size:
                        output.Append(size.ToString(CultureInfo.InvariantCulture));
                        break;
                    case Clipboard clipboard:
                        if (input.Context.Clipboard is { Length: > MaxPathLength })
                            return new Text.Invalid(RenameNameError.InvalidPath);
                        if (input.Context.Clipboard is { Length: > 0 } clip)
                            output.Append(clip);
                        else if (!clipboard.Optional)
                            return new Text.Invalid(RenameNameError.MissingClipboard);
                        break;
                    case Variable variable:
                        if (!variable.Append(output, input.Context))
                            return new Text.Invalid(RenameNameError.InvalidPath);
                        break;
                    case Counter counter:
                        input.Counter.Append(output, counter.Pattern);
                        break;
                    case Count count:
                        input.Counter.AppendCount(output, count.Kind);
                        break;
                    case DateSource source:
                        dates = source;
                        local = null;
                        break;
                    case DatePart date:
                        dates ??= new('1', 0, '\0');
                        try
                        {
                            local ??= dates.Read(input);
                        }
                        catch (ArgumentOutOfRangeException)
                        {
                            return new Text.Invalid(RenameNameError.DateOutOfRange);
                        }
                        if (local is not { } instant)
                            return new Text.Invalid(dates.Missing);
                        date.Append(output, instant, input.Context.Culture);
                        break;
                    case CasePart change:
                        (cases ??= []).Add(new(output.Length, change.Kind));
                        break;
                }
                if (output.Length > MaxPathLength)
                    return new Text.Invalid(RenameNameError.InvalidPath);
            }
            var text = output.ToString();
            return new Text.Made(cases is null ? text : ApplyCase(text, cases));
        }
    }

    private sealed record Variable(string Name, CharacterRange Range, string? Separator = null) : Part
    {
        internal static Variable? Parse(ReadOnlySpan<char> text)
        {
            var close = text.IndexOf('%');
            if (close <= 0)
                return null;
            var modifiers = text[(close + 1)..];
            if (CharacterRange.Parse(modifiers) is { } range)
                return new(text[..close].ToString(), range);
            if (modifiers.IsEmpty)
                return null;
            Rune.DecodeFromUtf16(modifiers, out _, out var width);
            return CharacterRange.Parse(modifiers[width..]) is { } tail
                ? new(text[..close].ToString(), tail, modifiers[..width].ToString()) : null;
        }

        internal bool Append(StringBuilder output, RenameContext context)
        {
            if (!context.Variables.TryGetValue(Name, out var value))
                return true;
            if (Separator == "\\")
            {
                var path = value.AsSpan().TrimEnd('\\');
                return Range.Append(output, path[(path.LastIndexOf('\\') + 1)..]);
            }
            if (Separator is not null)
                value = value.Replace(":", "", StringComparison.Ordinal).Replace("\\", Separator, StringComparison.Ordinal);
            return Range.Append(output, value);
        }
    }
}
