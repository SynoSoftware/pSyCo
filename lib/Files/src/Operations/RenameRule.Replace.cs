using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Syno.Index;

namespace Syno.Files;

public sealed partial class RenameRule
{
    private abstract record TransformParse
    {
        internal sealed record Ready(NameTransform Transform) : TransformParse;
        internal sealed record Invalid(RenameRuleParse.InvalidExpression Issue) : TransformParse;
    }

    private sealed class NameTransform(ImmutableArray<SearchPair> pairs, RenameReplace? replace, RenameCase casing)
    {
        private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

        internal static TransformParse Parse(RenameTransform transform, CancellationToken token)
        {
            var replace = transform.Replace;
            if (replace is null)
                return new TransformParse.Ready(new([], null, transform.Case));
            ArgumentNullException.ThrowIfNull(replace.Search);
            ArgumentNullException.ThrowIfNull(replace.Replacement);
            if (replace.Search.Length == 0)
                return new TransformParse.Ready(new([], null, transform.Case));
            if (replace.Search.Length > MaxMaskLength)
                return new TransformParse.Invalid(new(RenameField.Search, "The search is too long.", MaxMaskLength));
            if (replace.Replacement.Length > MaxMaskLength)
                return new TransformParse.Invalid(new(RenameField.Replacement, "The replacement is too long.", MaxMaskLength));

            var options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
            if (!replace.MatchCase)
                options |= RegexOptions.IgnoreCase;
            // Search for takes the syntax of Search's regex:, so a pattern works the same in both.
            string? translated = null;
            try
            {
                if (replace.RegularExpression)
                {
                    var translation = SearchRegex.Translate(replace.Search);
                    if (translation is RegexTranslation.Unsupported unsupported)
                        return new TransformParse.Invalid(new(RenameField.Search, unsupported.Reason, unsupported.Offset));
                    translated = ((RegexTranslation.Ready)translation).Pattern;
                    var pattern = new Regex(translated, options, MatchTimeout);
                    token.ThrowIfCancellationRequested();
                    return new TransformParse.Ready(new([new(pattern, ReadReplacement(replace.Replacement))], replace, transform.Case));
                }
                var pairs = ImmutableArray.CreateBuilder<SearchPair>();
                var replacements = replace.Replacement.Split('|');
                var searches = replace.Search.Split('|');
                for (var at = 0; at < searches.Length; at++)
                {
                    token.ThrowIfCancellationRequested();
                    if (searches[at].Length == 0)
                        continue;
                    var pattern = new Regex(Wildcards(searches[at]), options, MatchTimeout);
                    pairs.Add(new(pattern, [new LiteralReplacement(at < replacements.Length ? replacements[at] : "")]));
                }
                return new TransformParse.Ready(new(pairs.ToImmutable(), replace, transform.Case));
            }
            catch (RegexParseException error)
            {
                // An offset in a rewritten pattern does not point into what the person typed.
                var offset = translated is null || translated == replace.Search ? error.Offset : (int?)null;
                return new TransformParse.Invalid(new(RenameField.Search, error.Message, offset));
            }
            catch (NotSupportedException error)
            {
                return new TransformParse.Invalid(new(RenameField.Search, error.Message));
            }
        }

        internal Text Apply(string name, string extension, bool isDirectory, CancellationToken token)
        {
            var includesExtension = replace?.IncludeExtension == true;
            var input = includesExtension ? Join(name, extension) : name;
            try
            {
                foreach (var pair in pairs)
                {
                    token.ThrowIfCancellationRequested();
                    if (pair.Replace(input, replace!, token) is not { } changed)
                        return new Text.Invalid(RenameNameError.InvalidPath);
                    input = changed;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return new Text.Invalid(RenameNameError.SearchTimedOut);
            }
            if (!includesExtension)
                input = Join(input, extension);
            if (casing == RenameCase.Unchanged)
                return new Text.Made(input);

            var stem = input.Length;
            if (casing is not (RenameCase.Upper or RenameCase.Lower))
            {
                var leaf = input.LastIndexOf('\\') + 1;
                stem = leaf + WindowsPath.ExtensionStart(input.AsSpan(leaf), isDirectory);
            }
            var output = new StringBuilder(input.Length);
            AppendCase(output, input.AsSpan(0, stem), [], casing);
            output.Append(input.AsSpan(stem));
            return new Text.Made(output.ToString());
        }

        private static string Join(string name, string extension) => extension.Length == 0 ? name : string.Concat(name, ".", extension);

        private static string Wildcards(string search)
        {
            const string scalar = @"(?:[\uD800-\uDBFF][\uDC00-\uDFFF]|[^\n\uD800-\uDFFF])";
            var literal = 0;
            var pattern = new StringBuilder();
            for (var at = 0; at < search.Length; at++)
            {
                var ch = search[at];
                if (ch is not ('*' or '?'))
                    continue;
                pattern.Append(Regex.Escape(search[literal..at])).Append(scalar);
                if (ch == '*')
                    pattern.Append(at == search.Length - 1 ? "*" : "*?");
                literal = at + 1;
            }
            return pattern.Append(Regex.Escape(search[literal..])).ToString();
        }

        private static ImmutableArray<ReplacementPart> ReadReplacement(string text)
        {
            var parts = ImmutableArray.CreateBuilder<ReplacementPart>();
            var literal = new StringBuilder();
            var casing = RenameCase.Unchanged;
            for (var at = 0; at < text.Length; at++)
            {
                var ch = text[at];
                if (ch == '\\' && at + 1 < text.Length && text[at + 1] is 'U' or 'L' or 'F' or 'n')
                {
                    casing = text[++at] switch
                    {
                        'U' => RenameCase.Upper,
                        'L' => RenameCase.Lower,
                        'F' => RenameCase.FirstLetter,
                        _ => RenameCase.Unchanged
                    };
                    continue;
                }
                if (ch == '$' && at + 1 < text.Length)
                {
                    var next = text[at + 1];
                    if (next == '$')
                    {
                        literal.Append('$');
                        at++;
                        continue;
                    }
                    var end = at + 1;
                    if (next == '{')
                        end = text.IndexOf('}', at + 2);
                    if (next is >= '1' and <= '9' || (next == '{' && end > at + 2))
                    {
                        FlushLiteral();
                        var key = next == '{' ? text[(at + 2)..end] : next.ToString();
                        parts.Add(new GroupReplacement(key, casing));
                        casing = RenameCase.Unchanged;
                        at = end;
                        continue;
                    }
                }
                literal.Append(ch);
            }
            FlushLiteral();
            return parts.ToImmutable();

            void FlushLiteral()
            {
                if (literal.Length == 0)
                    return;
                parts.Add(new LiteralReplacement(literal.ToString()));
                literal.Clear();
            }
        }
    }

    private abstract record ReplacementPart;
    private sealed record LiteralReplacement(string Value) : ReplacementPart;
    private sealed record GroupReplacement(string Key, RenameCase Case) : ReplacementPart;

    private sealed record SearchPair(Regex Pattern, ImmutableArray<ReplacementPart> Parts)
    {
        internal string? Replace(string input, RenameReplace settings, CancellationToken token)
        {
            var whole = settings.RegularExpression && settings.WholeName;
            StringBuilder? output = null;
            var end = 0;
            for (var match = Pattern.Match(input); match.Success; match = match.NextMatch())
            {
                token.ThrowIfCancellationRequested();
                var start = match.Index;
                var after = start + match.Length;
                if ((output is not null && start == end && match.Length == 0) ||
                    !IsBoundary(input, start) || !IsBoundary(input, after))
                    continue;
                output ??= new(Math.Min(input.Length, MaxPathLength));
                if (!whole && !Append(output, input.AsSpan(end, start - end)))
                    return null;
                foreach (var part in Parts)
                {
                    if (part is LiteralReplacement literal)
                    {
                        if (!Append(output, literal.Value))
                            return null;
                    }
                    else
                    {
                        var group = (GroupReplacement)part;
                        // Groups["2"] finds no group when group 2 has a name, so a number is looked up as a number.
                        var found = int.TryParse(group.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                            ? match.Groups[number] : match.Groups[group.Key];
                        if (found.Length > MaxPathLength - output.Length)
                            return null;
                        AppendCase(output, found.ValueSpan, [], group.Case);
                        if (output.Length > MaxPathLength)
                            return null;
                    }
                }
                end = after;
                if (whole || settings.FirstOnly)
                    break;
            }
            if (output is null)
                return input;
            return whole || Append(output, input.AsSpan(end)) ? output.ToString() : null;
        }

        private static bool IsBoundary(string input, int at) =>
            at == 0 || at == input.Length || !char.IsSurrogatePair(input[at - 1], input[at]);

        private static bool Append(StringBuilder output, ReadOnlySpan<char> text)
        {
            if (text.Length > MaxPathLength - output.Length)
                return false;
            output.Append(text);
            return true;
        }
    }
}
