namespace Syno.Index;

internal sealed partial class QueryParser
{
    private static QueryTest.Text Regex(string value, bool path)
    {
        for (var at = 0; !path && at + 1 < value.Length; at++)
            if (value[at] == '\\')
                path = value[++at] == '\\';
        return new(path ? QueryField.PathRegex : QueryField.NameRegex, value);
    }

    private static string AnchorRegex(string pattern) =>
        @"\A(?:" + pattern + (EndsInRegexComment(pattern) ? "\n" : "") + @")\z";

    // A trailing extended-mode comment must end before the wrapper's closing
    // group and anchor. The daemon validates the pattern and compiles it.
    private static bool EndsInRegexComment(ReadOnlySpan<char> pattern)
    {
        if (!pattern.Contains('#') || !pattern.Contains('x'))
            return false;

        Stack<bool> groups = new();
        var extended = false;
        var brackets = 0;
        for (var at = 0; at < pattern.Length; at++)
        {
            at = SkipRegexTrivia(pattern, at, extended);
            if (at == pattern.Length)
                break;
            var ch = pattern[at];
            if (extended && ch == '#')
                return true;
            if (ch == '\\')
            {
                at++;
                continue;
            }
            if (ch == '[')
            {
                brackets++;
                var first = SkipRegexTrivia(pattern, at + 1, extended);
                if (first < pattern.Length && pattern[first] == '^')
                    first = SkipRegexTrivia(pattern, first + 1, extended);
                at = first < pattern.Length && pattern[first] == ']' ? first : first - 1;
                continue;
            }
            if (brackets != 0)
            {
                if (ch == ']')
                    brackets--;
                continue;
            }
            if (ch == ')')
            {
                if (groups.TryPop(out var outer))
                    extended = outer;
                continue;
            }
            if (ch != '(')
                continue;

            var prefix = SkipRegexTrivia(pattern, at + 1, extended);
            var scoped = extended;
            if (prefix < pattern.Length && pattern[prefix] == '?')
            {
                var enabled = true;
                var end = prefix + 1;
                for (; end < pattern.Length && "imsRUux-".Contains(pattern[end]); end++)
                {
                    if (pattern[end] == '-')
                        enabled = false;
                    else if (pattern[end] == 'x')
                        scoped = enabled;
                }
                if (end < pattern.Length && pattern[end] == ')')
                {
                    extended = scoped;
                    at = end;
                    continue;
                }
                if (end < pattern.Length && pattern[end] == ':')
                    at = end;
            }
            groups.Push(extended);
            extended = scoped;
        }
        return false;
    }

    private static int SkipRegexTrivia(ReadOnlySpan<char> pattern, int at, bool extended)
    {
        if (!extended)
            return at;
        while (at < pattern.Length)
        {
            if (char.IsWhiteSpace(pattern[at]))
            {
                at++;
                continue;
            }
            if (pattern[at] != '#')
                break;
            var end = pattern[(at + 1)..].IndexOf('\n');
            if (end < 0)
                break;
            at += end + 2;
        }
        return at;
    }
}
