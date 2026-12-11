using System.Globalization;
using System.Text;

namespace Syno.Index;

public abstract record RegexTranslation
{
    private RegexTranslation() { }

    /// <param name="Pattern">The .NET pattern with the same meaning.</param>
    public sealed record Ready(string Pattern) : RegexTranslation;

    /// <param name="Offset">The position in the original pattern of the syntax that has no .NET form.</param>
    public sealed record Unsupported(string Reason, int Offset) : RegexTranslation;
}

/// <summary>
/// Translates a regular expression in the syntax of Search's <c>regex:</c>, which gozlerd reads with Rust's
/// <c>regex</c> crate, into the .NET syntax with the same meaning, so that a pattern works the same in Multi-Rename.
/// </summary>
/// <remarks>
/// Most of the syntax is the same in both, and the translation copies it. It rewrites what .NET spells
/// differently, such as <c>(?P&lt;name&gt;…)</c>, <c>\x{…}</c>, <c>\pL</c> and <c>[[:alpha:]]</c>, and refuses what
/// .NET would read with another meaning, such as class intersection <c>[a-z&amp;&amp;[^aeiou]]</c> or
/// <c>\&lt;</c>. One difference remains: <c>.</c> matches one UTF-16 unit in .NET, so a character above U+FFFF
/// takes two.
/// </remarks>
public static class SearchRegex
{
    private static readonly Dictionary<string, string> Categories = BuildCategories();

    private static readonly Dictionary<string, string> AsciiClasses = new(StringComparer.Ordinal)
    {
        ["alnum"] = "0-9A-Za-z", ["alpha"] = "A-Za-z", ["ascii"] = @"\x00-\x7F", ["blank"] = @"\t\x20",
        ["cntrl"] = @"\x00-\x1F\x7F", ["digit"] = "0-9", ["graph"] = "!-~", ["lower"] = "a-z", ["print"] = @"\x20-~",
        ["punct"] = @"!-/:-@\[-`{-~", ["space"] = @"\t\n\v\f\r\x20", ["upper"] = "A-Z", ["word"] = "0-9A-Za-z_",
        ["xdigit"] = "0-9A-Fa-f"
    };

    public static RegexTranslation Translate(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        try
        {
            return new RegexTranslation.Ready(new Translation(pattern).Run());
        }
        catch (UnsupportedSyntax unsupported)
        {
            return new RegexTranslation.Unsupported(unsupported.Message, unsupported.Offset);
        }
    }

    private sealed class UnsupportedSyntax(string message, int offset) : Exception(message)
    {
        internal int Offset { get; } = offset;
    }

    private sealed class Translation(string pattern)
    {
        private readonly StringBuilder _output = new(pattern.Length + 8);
        // Whether the x flag is on in each open group, so a closing parenthesis restores the outer setting.
        private readonly Stack<bool> _groups = new();
        private bool _extended;
        private int _at;

        internal string Run()
        {
            while (_at < pattern.Length)
            {
                var ch = pattern[_at];
                if (_extended && SkipTrivia(copy: true))
                    continue;
                switch (ch)
                {
                    case '\\':
                        Escape(inClass: false);
                        break;
                    case '[':
                        Class();
                        break;
                    case '(':
                        Group();
                        break;
                    case ')':
                        if (_groups.TryPop(out var outer))
                            _extended = outer;
                        _output.Append(ch);
                        _at++;
                        break;
                    default:
                        _output.Append(ch);
                        _at++;
                        break;
                }
            }
            return _output.ToString();
        }

        /// <summary>Passes over the whitespace and <c>#</c> comments that the x flag ignores.</summary>
        private bool SkipTrivia(bool copy)
        {
            var start = _at;
            if (char.IsWhiteSpace(pattern[_at]))
                _at++;
            else if (pattern[_at] == '#')
            {
                var end = pattern.IndexOf('\n', _at);
                _at = end < 0 ? pattern.Length : end + 1;
            }
            else
                return false;
            if (copy)
                _output.Append(pattern, start, _at - start);
            return true;
        }

        private void Group()
        {
            _groups.Push(_extended);
            if (Peek(1) != '?')
            {
                _output.Append('(');
                _at++;
                return;
            }
            if (Peek(2) == 'P' && Peek(3) == '<')
            {
                _output.Append("(?<");
                _at += 4;
                return;
            }

            var on = new StringBuilder();
            var off = new StringBuilder();
            var enabled = true;
            var extended = _extended;
            var at = _at + 2;
            for (; at < pattern.Length && "imsRUux-".Contains(pattern[at]); at++)
            {
                var flag = pattern[at];
                switch (flag)
                {
                    case '-':
                        enabled = false;
                        continue;
                    case 'U':
                        throw new UnsupportedSyntax("The U flag, which swaps greedy and lazy repetition, is not supported.", at);
                    case 'u':
                        if (!enabled)
                            throw new UnsupportedSyntax("Turning off Unicode with -u is not supported.", at);
                        continue;
                    case 'R':
                        // CRLF mode changes only where ^ and $ match around \r, and a name holds no \r.
                        continue;
                    case 'x':
                        extended = enabled;
                        break;
                }
                (enabled ? on : off).Append(flag);
            }
            var end = Peek(at - _at);
            if (end is not (':' or ')'))
            {
                // Another construct, such as a named group or a look-around, which .NET reads or refuses itself.
                _output.Append("(?");
                _at += 2;
                return;
            }

            var flags = off.Length == 0 ? on.ToString() : $"{on}-{off}";
            if (end == ')')
            {
                // The flags change the rest of the current group, so this is not a group of its own.
                _groups.Pop();
                if (flags.Length != 0)
                    _output.Append("(?").Append(flags).Append(')');
            }
            else
                _output.Append("(?").Append(flags).Append(':');
            _extended = extended;
            _at = at + 1;
        }

        private void Class()
        {
            var start = _at;
            _output.Append('[');
            _at++;
            if (Peek(0) == '^')
            {
                _output.Append('^');
                _at++;
            }
            if (Peek(0) == ']')
            {
                _output.Append(@"\]");
                _at++;
            }
            while (true)
            {
                if (_at >= pattern.Length)
                    throw new UnsupportedSyntax("The character class is not closed.", start);
                var ch = pattern[_at];
                if (_extended && SkipTrivia(copy: false))
                    continue;
                switch (ch)
                {
                    case ']':
                        _output.Append(']');
                        _at++;
                        return;
                    case '\\':
                        Escape(inClass: true);
                        continue;
                    case '[' when Peek(1) == ':':
                        AsciiClass();
                        continue;
                    case '[':
                        throw new UnsupportedSyntax("A character class inside another is not supported.", _at);
                    case '&' or '-' or '~' when Peek(1) == ch:
                        throw new UnsupportedSyntax("Intersection, difference and symmetric difference of character classes are not supported.", _at);
                    default:
                        _output.Append(ch);
                        _at++;
                        continue;
                }
            }
        }

        private void AsciiClass()
        {
            var end = pattern.IndexOf(":]", _at + 2, StringComparison.Ordinal);
            if (end < 0)
                throw new UnsupportedSyntax("A character class inside another is not supported.", _at);
            var name = pattern[(_at + 2)..end];
            if (name.StartsWith('^'))
                throw new UnsupportedSyntax($"Write [^[:{name[1..]}:]] instead of [[:{name}:]].", _at);
            if (!AsciiClasses.TryGetValue(name, out var ranges))
                throw new UnsupportedSyntax($"[:{name}:] is not an ASCII class.", _at);
            _output.Append(ranges);
            _at = end + 2;
        }

        private void Escape(bool inClass)
        {
            var start = _at;
            if (_at + 1 >= pattern.Length)
            {
                // .NET refuses a pattern that ends with \ as Rust does.
                _output.Append('\\');
                _at++;
                return;
            }
            var ch = pattern[_at + 1];
            switch (ch)
            {
                case 'x' when Peek(2) == '{':
                case 'u' when Peek(2) == '{':
                case 'U' when Peek(2) == '{':
                    CodePoint(start, _at + 3, braced: true, 0, inClass);
                    return;
                case 'U':
                    CodePoint(start, _at + 2, braced: false, 8, inClass);
                    return;
                case 'p' or 'P':
                    Property(start, negated: ch == 'P');
                    return;
                case '<' or '>':
                    throw new UnsupportedSyntax("The word start and word end assertions \\< and \\> are not supported. Use \\b.", start);
                case 'b' when !inClass && Peek(2) == '{':
                    throw new UnsupportedSyntax("The word boundary forms \\b{…} are not supported. Use \\b.", start);
                default:
                    _output.Append('\\').Append(ch);
                    _at += 2;
                    return;
            }
        }

        private void CodePoint(int start, int digits, bool braced, int length, bool inClass)
        {
            var end = braced ? pattern.IndexOf('}', digits) : Math.Min(digits + length, pattern.Length);
            if (end < 0 || end - digits is 0 or > 8 || !braced && end - digits != length ||
                !int.TryParse(pattern.AsSpan(digits, end - digits), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out var value) || !Rune.IsValid(value))
                throw new UnsupportedSyntax("The escape does not name a Unicode character.", start);
            _at = braced ? end + 1 : end;

            var rune = new Rune(value);
            if (rune.IsBmp)
            {
                _output.Append(CultureInfo.InvariantCulture, $@"\u{value:X4}");
                return;
            }
            if (inClass)
                throw new UnsupportedSyntax("A character above U+FFFF cannot be part of a character class.", start);
            Span<char> pair = stackalloc char[2];
            rune.EncodeToUtf16(pair);
            _output.Append(CultureInfo.InvariantCulture, $@"(?:\u{(int)pair[0]:X4}\u{(int)pair[1]:X4})");
        }

        private void Property(int start, bool negated)
        {
            string name;
            if (Peek(2) == '{')
            {
                var end = pattern.IndexOf('}', _at + 3);
                if (end < 0)
                    throw new UnsupportedSyntax("The Unicode class is not closed.", start);
                name = pattern[(_at + 3)..end];
                _at = end + 1;
            }
            else
            {
                name = _at + 2 < pattern.Length ? pattern[_at + 2].ToString() : "";
                _at += 3;
            }

            if (name.StartsWith('^'))
            {
                negated = !negated;
                name = name[1..];
            }
            var separator = name.IndexOfAny(['=', ':']);
            if (separator >= 0)
            {
                var property = Normalize(name[..separator].TrimEnd('!'));
                if (property is not ("gc" or "generalcategory"))
                    throw new UnsupportedSyntax($"\\p{{{name}}} is not supported. Use a general category such as \\p{{L}}.", start);
                if (name[..separator].EndsWith('!'))
                    negated = !negated;
                name = name[(separator + 1)..];
            }
            if (!Categories.TryGetValue(Normalize(name), out var category))
                throw new UnsupportedSyntax($"\\p{{{name}}} is not supported. Use a general category such as \\p{{L}}.", start);
            _output.Append(negated ? @"\P{" : @"\p{").Append(category).Append('}');
        }

        private char Peek(int distance) => _at + distance < pattern.Length ? pattern[_at + distance] : '\0';
    }

    /// <summary>Unicode's loose matching of property names: case, spaces, hyphens and underscores do not count.</summary>
    private static string Normalize(string name)
    {
        var normalized = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch is not (' ' or '-' or '_'))
                normalized.Append(char.ToLowerInvariant(ch));
        }
        return normalized.ToString();
    }

    private static Dictionary<string, string> BuildCategories()
    {
        (string Short, string[] Long)[] names =
        [
            ("L", ["letter"]), ("Lu", ["uppercaseletter"]), ("Ll", ["lowercaseletter"]), ("Lt", ["titlecaseletter"]),
            ("Lm", ["modifierletter"]), ("Lo", ["otherletter"]),
            ("M", ["mark", "combiningmark"]), ("Mn", ["nonspacingmark"]), ("Mc", ["spacingmark"]), ("Me", ["enclosingmark"]),
            ("N", ["number"]), ("Nd", ["decimalnumber", "digit"]), ("Nl", ["letternumber"]), ("No", ["othernumber"]),
            ("P", ["punctuation", "punct"]), ("Pc", ["connectorpunctuation"]), ("Pd", ["dashpunctuation"]),
            ("Ps", ["openpunctuation"]), ("Pe", ["closepunctuation"]), ("Pi", ["initialpunctuation"]),
            ("Pf", ["finalpunctuation"]), ("Po", ["otherpunctuation"]),
            ("S", ["symbol"]), ("Sm", ["mathsymbol"]), ("Sc", ["currencysymbol"]), ("Sk", ["modifiersymbol"]),
            ("So", ["othersymbol"]),
            ("Z", ["separator"]), ("Zs", ["spaceseparator"]), ("Zl", ["lineseparator"]), ("Zp", ["paragraphseparator"]),
            ("C", ["other"]), ("Cc", ["control", "cntrl"]), ("Cf", ["format"]), ("Cs", ["surrogate"]),
            ("Co", ["privateuse"]), ("Cn", ["unassigned"])
        ];
        var categories = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (abbreviation, aliases) in names)
        {
            categories.Add(abbreviation.ToLowerInvariant(), abbreviation);
            foreach (var alias in aliases)
                categories.Add(alias, abbreviation);
        }
        return categories;
    }
}
