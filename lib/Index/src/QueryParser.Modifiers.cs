using System.Text;

namespace Syno.Index;

internal sealed partial class QueryParser
{
    private readonly record struct Modifiers(bool? Case = null, bool? Prefix = null, bool? Suffix = null,
        bool? SkipPunctuation = null, bool? SkipSpace = null, bool? Wildcards = null, bool? Metric = null, bool? StarAll = null)
    {
        internal Modifiers Over(Modifiers inner) => new(Case ?? inner.Case, Prefix ?? inner.Prefix,
            Suffix ?? inner.Suffix, SkipPunctuation ?? inner.SkipPunctuation, SkipSpace ?? inner.SkipSpace,
            Wildcards ?? inner.Wildcards, Metric ?? inner.Metric, StarAll ?? inner.StarAll);

        internal bool ChangesText =>
            Prefix is not null || Suffix is not null || SkipPunctuation == true || SkipSpace == true || Wildcards == false;
    }

    private static (Modifiers Mods, int Start) LeadingModifiers(Word word)
    {
        var mods = new Modifiers();
        var start = 0;
        while (start < word.Value.Length)
        {
            var prefix = word.Value.AsSpan(start).StartsWith("::", StringComparison.Ordinal) ? 2 : 0;
            var nameAt = start + prefix;
            var colon = word.Value.IndexOf(':', nameAt);
            if (colon < 0 || word.QuoteAt is int quote && quote <= colon)
                break;
            var name = word.Value[nameAt..colon];
            var modifier = ReadModifier(name);
            if (modifier == default)
                return (mods, nameAt);
            mods = mods.Over(modifier);
            start = colon + 1;
        }
        return (mods, start);
    }

    private static Modifiers ReadModifier(string spelling)
    {
        var name = spelling.Replace("-", "").ToLowerInvariant();
        if (name is "nowildcards" or "nowildcard")
            return new(Wildcards: false);
        var on = !name.StartsWith("no", StringComparison.Ordinal);
        if (!on)
            name = name[2..];
        return name switch
        {
            "case" => new(Case: on),
            "prefix" => new(Prefix: on),
            "suffix" => new(Suffix: on),
            "ignorepunctuation" or "ignorepunc" => new(SkipPunctuation: on),
            "punctuation" or "punc" => new(SkipPunctuation: !on),
            "ignorewhitespace" or "ignorews" => new(SkipSpace: on),
            "whitespace" or "ws" => new(SkipSpace: !on),
            "filenamewildcards" or "filenamewildcard" => new(Wildcards: on),
            "metric" => new(Metric: on),
            "starall" => new(StarAll: on),
            _ => default
        };
    }

    private static Word RemoveModifiers(Word word, int count) =>
        count == 0 ? word : word with { Value = word.Value[count..], QuoteAt = word.QuoteAt - count };

    private static Word LexicalWord(Word word)
    {
        if (word.QuoteAt != 0 && word.Value.StartsWith('?'))
        {
            var after = RemoveModifiers(word, 1);
            if (LeadingModifiers(after).Mods != default)
                return after;
        }
        return word;
    }

    private void ApplyGlobalModifiers()
    {
        var global = new Modifiers();
        var retained = 0;
        for (var at = 0; at < _tokens.Count; at++)
        {
            var token = _tokens[at];
            if (token.Word is { } word)
            {
                if (word.QuoteAt != 0 && word.Value.StartsWith('?'))
                {
                    var after = RemoveModifiers(word, 1);
                    var (mods, start) = LeadingModifiers(after);
                    if (mods != default)
                    {
                        global = mods.Over(global);
                        word = RemoveModifiers(after, start);
                        if (word.Value.Length == 0 && word.QuoteAt is null)
                            continue;
                    }
                }
                token = token with { Word = word with { Global = global } };
            }
            _tokens[retained++] = token;
        }
        _tokens.RemoveRange(retained, _tokens.Count - retained);
    }

    private Operand ModifiedText(string value, bool quoted, Modifiers mods, int column)
    {
        var path = HasSeparator(value);
        if (!mods.ChangesText || (mods.Wildcards != false && HasWildcard(value) && (path || !quoted)))
            return One(ReadText(value, quoted, _options.Match, column));

        var fullPath = path || _options.MatchPath;
        var text = path ? PathText(value, column) : value;
        var prefix = mods.Prefix == true;
        var suffix = mods.Suffix == true;
        var punctuation = mods.SkipPunctuation == true;
        var space = mods.SkipSpace == true;
        if (!punctuation && !space && !(suffix && !prefix))
        {
            var mode = (mods.Prefix, mods.Suffix) switch
            {
                (null, null) => path ? BeyondName(_options.Match) : _options.Match,
                (true, true) => QueryMatch.WholeWords,
                (true, _) => QueryMatch.WordStart,
                _ => QueryMatch.Anywhere
            };
            return text.Length == 0 ? new([]) : One(Text(text, fullPath, mode, wildcard: false));
        }

        var gap = (punctuation, space) switch
        {
            (true, true) => @"[^\p{L}\p{N}]*",
            (true, false) => @"[^\p{L}\p{N}\s]*",
            (false, true) => @"\s*",
            _ => ""
        };
        var pattern = new StringBuilder(prefix ? @"(?:\A|[^\p{L}\p{N}])" : "");
        var started = false;
        foreach (var rune in text.EnumerateRunes())
        {
            var whitespace = Rune.IsWhiteSpace(rune);
            if (space && whitespace || punctuation && !Rune.IsLetterOrDigit(rune) && !whitespace && rune.Value != '\\')
                continue;
            if (started)
                pattern.Append(gap);
            AppendRegexLiteral(pattern, rune.ToString());
            started = true;
        }
        if (!started)
            return new([]);
        if (suffix)
            pattern.Append(@"(?:\z|[^\p{L}\p{N}])");
        return One(Regex(pattern.ToString(), fullPath));
    }

    private static void AppendRegexLiteral(StringBuilder pattern, string character)
    {
        if ("\\.+*?()|[]{}^$#&-~".Contains(character, StringComparison.Ordinal))
            pattern.Append('\\');
        pattern.Append(character);
    }
}
