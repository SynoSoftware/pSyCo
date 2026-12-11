using System.Runtime.InteropServices;
using System.Text;

namespace Syno.Files;

public sealed partial class RenameRule
{
    private static readonly HashSet<string> SmallWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "at", "by", "for", "in", "of", "on", "to", "from", "up", "and", "as", "but", "or", "nor", "yet", "so", "vs"
    };

    private readonly record struct CaseAt(int Start, RenameCase Kind);

    private static string ApplyCase(string text, List<CaseAt> cases)
    {
        var output = new StringBuilder(text.Length);
        AppendCase(output, text, CollectionsMarshal.AsSpan(cases));
        return output.ToString();
    }

    private static void AppendCase(StringBuilder output, ReadOnlySpan<char> value, ReadOnlySpan<CaseAt> cases,
        RenameCase kind = RenameCase.Unchanged)
    {
        if (cases.IsEmpty && kind == RenameCase.Unchanged)
        {
            output.Append(value);
            return;
        }
        var title = kind == RenameCase.Title;
        foreach (var change in cases)
            title |= change.Kind == RenameCase.Title;
        var last = title ? LastWord(value) : -1;
        var first = true;
        var small = false;
        var previousWord = false;
        var sawLetter = false;
        var next = 0;
        Span<char> chars = stackalloc char[2];
        for (var at = 0; at < value.Length;)
        {
            while (next < cases.Length && cases[next].Start <= at)
                kind = cases[next++].Kind;
            Rune.DecodeFromUtf16(value[at..], out var rune, out var width);
            var word = Rune.IsLetterOrDigit(rune);
            var starts = word && !previousWord;
            if (title && starts)
            {
                var end = at + width;
                while (end < value.Length)
                {
                    Rune.DecodeFromUtf16(value[end..], out var item, out var units);
                    if (!Rune.IsLetterOrDigit(item))
                        break;
                    end += units;
                }
                small = !first && at != last && SmallWords.GetAlternateLookup<ReadOnlySpan<char>>().Contains(value[at..end]);
                first = false;
            }
            switch (kind)
            {
                case RenameCase.Unchanged:
                    output.Append(value.Slice(at, width));
                    break;
                default:
                    var upper = kind switch
                    {
                        RenameCase.Upper => true,
                        RenameCase.FirstLetter => !sawLetter && Rune.IsLetter(rune),
                        RenameCase.EachWord => starts,
                        RenameCase.Title => starts && !small,
                        _ => false
                    };
                    var changed = upper ? Rune.ToUpperInvariant(rune) : Rune.ToLowerInvariant(rune);
                    output.Append(chars[..changed.EncodeToUtf16(chars)]);
                    break;
            }
            at += width;
            previousWord = word;
            sawLetter |= Rune.IsLetter(rune);
        }
    }

    private static int LastWord(ReadOnlySpan<char> value)
    {
        var remaining = value;
        var start = -1;
        while (!remaining.IsEmpty)
        {
            Rune.DecodeLastFromUtf16(remaining, out var item, out var width);
            remaining = remaining[..^width];
            if (Rune.IsLetterOrDigit(item))
                start = remaining.Length;
            else if (start >= 0)
                break;
        }
        return start;
    }
}
