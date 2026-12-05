using System.Globalization;
using System.Text;

namespace Syno.Index;

internal sealed partial class QueryParser
{
    private static (string Name, string Value) Function(Word word)
    {
        var colon = word.Value.IndexOf(':');
        if (colon < 2 || word.QuoteAt is int quote && quote <= colon)
            return ("", word.Value);
        var name = word.Value[..colon];
        return name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? (name.ToLowerInvariant(), word.Value[(colon + 1)..])
            : ("", word.Value);
    }

    private static bool? CaseDirective(string text) => text.ToLowerInvariant() switch
    {
        "case:" or "case:1" => true,
        "case:0" => false,
        _ => null
    };

    private static bool IsRegex(string name, string value) =>
        name == "regex" || IsWholeName(name) && value.StartsWith("regex:", StringComparison.OrdinalIgnoreCase);

    private static bool IsWholeName(string name) => name is "wfn" or "wholefilename" or "whole-filename" or "whole" or "entire";

    private static bool TakesOwnNegation(string name) =>
        name is "size" or "file" or "folder" or "dir" or "stem" or "ancestorname" or "ancestor-name" ||
        DateField(name) is not null || Related(name) is not null || TypeExtensions(name) is not null;

    private static bool IsComparison(string name) => name is "size" or "depth" or "parent-count" or "parents" or
        "writes" or "written" or "repeats" or "name-length" or "namelen" or "full-path-length" or "fullpathlen" or
        "total-child-size" or "totalchildsize" || DateField(name) is not null || RelativeField(name) is not null;

    private static bool IsOrderedWord(Word word, Operand operand) =>
        word.Global == default && LeadingModifiers(word).Start == 0 &&
        Function(word).Name.Length == 0 && !HasSeparator(word.Value) &&
        operand.Clauses is [[{ Test: QueryTest.Text { Field: not (QueryField.NameWildcard or QueryField.PathWildcard) } }]];

    private Operand ReadOperand(Word word)
    {
        if (word.QuoteAt is null && CaseDirective(word.Value) is not null)
            return new([]);
        var (own, start) = LeadingModifiers(word);
        var mods = own.Over(word.Global);
        var operand = ReadOperand(RemoveModifiers(word, start), mods, removedPrefix: start != 0);
        if (mods.Case is not bool matchCase)
            return operand;

        return operand with
        {
            Clauses = operand.Clauses.Select(clause => clause.Select(term =>
                term.Test is QueryTest.Text or QueryTest.Related
                    ? term with { Test = new QueryTest.Cased(matchCase, term.Test) } : term).ToArray()).ToArray()
        };
    }

    private Operand ReadOperand(Word word, Modifiers mods, bool removedPrefix)
    {
        var (name, value) = Function(word);
        if (name == "")
        {
            if (removedPrefix && value.Length == 0 && word.QuoteAt is null)
                return new([]);
            return ModifiedText(value, word.QuoteAt is not null, mods, word.Column);
        }
        if (IsComparison(name) && ValueList(value) is { } list)
        {
            var alternatives = list.Values.Select(part =>
            {
                var clause = AllClauses(ReadFunction(name, part, word.Column, mods));
                if (clause is not [[{ Negated: false } term]])
                    throw new QuerySyntaxException("Negate the list as a whole.", word.Column);
                return term with { Negated = list.Negated };
            }).ToArray();
            return new(list.Negated ? alternatives.Select(term => new[] { term }).ToArray() : [alternatives]);
        }
        return ReadFunction(name, value, word.Column, mods);
    }

    private Operand ReadFunction(string name, string value, int column, Modifiers mods)
    {
        var valueMode = BeyondName(_options.Match);
        var kilo = mods.Metric == true ? 1000UL : 1024UL;
        switch (name)
        {
            case "case":
                return One(ReadText(name + ":" + value, false, _options.Match, column));
            case "ext":
                return new([], new QueryTest.Extensions(SplitExtensions(value)), Filter.Extension);
            case "size":
            {
                var (negated, size) = OwnNegation(value);
                QueryTest test = size.Equals("unknown", StringComparison.OrdinalIgnoreCase)
                    ? new QueryTest.Missing(QueryField.Size) : new QueryTest.Numbers(QueryField.Size, Size(size, column, kilo));
                return negated ? One(test, true) : new([], test, Filter.Size);
            }
            case "file":
            case "folder":
            case "dir":
            {
                var test = new QueryTest.Kind(name == "file" ? EntryKind.File : EntryKind.Folder);
                var (negated, text) = OwnNegation(value);
                return new(text.Length == 0 ? [] : [Single(ReadText(text, false, valueMode, column), negated)], test, Filter.Kind);
            }
            case "regex":
                return value.Length == 0 ? new([]) : One(Regex(value, _options.MatchPath));
            case "path":
            case "full-path":
                return value.Length == 0 ? new([]) : One(Text(PathText(value, column), true, valueMode, HasWildcard(value)));
            case "name":
            case "nopath":
                return value.Length == 0 ? new([]) : One(Text(value.Replace('/', '\\'), false, valueMode, HasWildcard(value)));
            case "ww":
            case "wordstart":
            case "startwith":
                return value.Length == 0 ? new([]) : One(ReadText(value, false, name switch
                {
                    "ww" => QueryMatch.WholeWords, "wordstart" => QueryMatch.WordStart, _ => QueryMatch.NameStart
                }, column, explicitPathMode: true));
            case "endwith":
            case "end-with":
                if (value.Length == 0)
                    return new([]);
                var path = HasSeparator(value);
                return One(Text("*" + (path ? PathText(value, column) : value), path, valueMode, wildcard: true));
            case "parent":
                return One(HasWildcard(value) ? ParentPattern(value, column) :
                    new QueryTest.Text(QueryField.Parent, AbsoluteFolder(value, _options.WorkingDirectory, column)));
            case "ancestor":
                var folders = value.Split(';', StringSplitOptions.RemoveEmptyEntries);
                if (folders.Length == 0)
                    throw new QuerySyntaxException("Enter a folder for ancestor:.", column);
                return new([folders.Select(folder => new QueryTerm(new QueryTest.Text(QueryField.PathStart,
                    AbsoluteFolder(folder, _options.WorkingDirectory, column).TrimEnd('\\') + "\\"))).ToArray()]);
            case "ancestorname":
            case "ancestor-name":
                return One(new QueryTest.Text(QueryField.AncestorName, value));
            case "stem":
                return One(new QueryTest.Text(QueryField.Stem, value.Length == 0 ? "?*" : value));
            case "child":
                return One(new QueryTest.Text(QueryField.Child, value));
            case "diacritics":
                if (value.Length == 0)
                    return new([]);
                var accented = new QueryTest.Text(QueryField.Diacritics, value);
                return HasWildcard(value) || SearchText.IsDiacritic(value[0])
                    ? One(accented) : new([Single(new QueryTest.Text(QueryField.Name, value)), Single(accented)]);
            case "attrib":
            case "attributes":
            case "attr":
                return value.Length == 0 ? new([]) : One(new QueryTest.Attributes(ReadAttributes(value, column)));
            case "depth":
            case "parent-count":
            case "parents":
                return One(new QueryTest.Numbers(QueryField.Depth, Count(value, column)));
            case "writes":
                return One(new QueryTest.Numbers(QueryField.Writes, Count(value, column)));
            case "written":
                return One(new QueryTest.Numbers(QueryField.Written, Size(value, column, kilo)));
            case "repeats":
                return One(new QueryTest.Numbers(QueryField.Repeats, Repeats(value, column)));
            case "empty":
                if (value.Trim().Length != 0)
                    throw new QuerySyntaxException("The empty: filter takes no value.", column);
                return One(new QueryTest.RelativeRange(QueryField.ChildCount, null, new(0, 0)));
            case "name-length":
            case "namelen":
            case "full-path-length":
            case "fullpathlen":
                return One(new QueryTest.Length(name.StartsWith("full", StringComparison.Ordinal), Count(value, column)));
            case "total-child-size":
            case "totalchildsize":
                return One(new QueryTest.Numbers(QueryField.TotalChildSize, Size(value, column, kilo)));
        }

        if (IsWholeName(name))
        {
            if (value.Length == 0)
                return new([]);
            var colon = value.IndexOf(':');
            if (colon > 1)
            {
                if (!IsRegex(name, value))
                    throw new QuerySyntaxException($"Unknown search function 'wfn:{value[..colon]}:'.", column);
                var pattern = value[(colon + 1)..];
                return pattern.Length == 0 ? new([]) : One(Regex(AnchorRegex(pattern), _options.MatchPath));
            }
            var path = HasSeparator(value);
            return One(Text(path ? PathText(value, column) : value, path || _options.MatchPath, valueMode, wildcard: true));
        }
        if (DateField(name) is { } date)
            return ReadDate(date, value, column);
        if (RelativeField(name) is { } relative)
            return ReadRelative(relative.Field, relative.Kind, value, column, kilo);
        if (Related(name) is { } related)
            return One(new QueryTest.Related(related.Relation, related.Kind, value));
        if (TypeExtensions(name) is { } extensions)
        {
            var (negated, text) = OwnNegation(value);
            var type = Single(new QueryTest.Extensions(SplitExtensions(extensions)));
            return new(text.Length == 0 ? [type] : [type, Single(ReadText(text, false, valueMode, column), negated)]);
        }
        throw new QuerySyntaxException($"Unknown search function '{name}:'.", column);
    }

    private QueryTest ReadText(string value, bool quoted, QueryMatch mode, int column, bool explicitPathMode = false)
    {
        if (value.Length == 0)
            return new QueryTest.Text(QueryField.Name, "");
        var path = HasSeparator(value);
        var wildcard = HasWildcard(value) && (path || !quoted);
        return Text(path ? PathText(value, column) : value,
            path || _options.MatchPath && !(wildcard && _options.NameWildcards),
            path && !explicitPathMode ? BeyondName(mode) : mode, wildcard);
    }

    private static QueryTest.Text Text(string value, bool path, QueryMatch mode, bool wildcard) =>
        new(wildcard ? (path ? QueryField.PathWildcard : QueryField.NameWildcard) : (mode, path) switch
        {
            (QueryMatch.WholeWords, true) => QueryField.PathWholeWord,
            (QueryMatch.WholeWords, false) => QueryField.NameWholeWord,
            (QueryMatch.WordStart, true) => QueryField.PathWordStart,
            (QueryMatch.WordStart, false) => QueryField.NameWordStart,
            (QueryMatch.NameStart, true) => QueryField.PathStart,
            (QueryMatch.NameStart, false) => QueryField.NameStart,
            (_, true) => QueryField.Path,
            _ => QueryField.Name
        }, value);

    private string PathText(string value, int column)
    {
        var text = value.Replace('/', '\\');
        if (!text.StartsWith(@".\", StringComparison.Ordinal) && !text.StartsWith(@"..\", StringComparison.Ordinal))
            return text;
        var path = AbsoluteFolder(text, _options.WorkingDirectory, column);
        return text.EndsWith('\\') && !path.EndsWith('\\') ? path + "\\" : path;
    }

    private static string AbsoluteFolder(string value, string? workingDirectory, int column)
    {
        var path = value.Replace('/', '\\');
        if (path.Length == 0 || !CanEncode(path))
            throw new QuerySyntaxException("Enter a valid folder path.", column);
        try
        {
            if (Path.IsPathFullyQualified(path))
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (workingDirectory is not null)
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, workingDirectory));
        }
        catch (Exception error) when (error is ArgumentException or IOException)
        {
            throw new QuerySyntaxException("Enter a valid folder path.", column);
        }
        throw new QuerySyntaxException("A relative folder needs a working folder.", column);
    }

    private QueryTest ParentPattern(string value, int column)
    {
        var pattern = value.Replace('/', '\\').TrimEnd('\\');
        if (pattern[0] is not ('*' or '?'))
            pattern = AbsoluteFolder(pattern, _options.WorkingDirectory, column).TrimEnd('\\');
        var regex = new StringBuilder(@"\A");
        foreach (var character in pattern.EnumerateRunes())
            switch (character.Value)
            {
                case '*': regex.Append(".*"); break;
                case '?': regex.Append('.'); break;
                default: AppendRegexLiteral(regex, character.ToString()); break;
            }
        regex.Append(@"\\[^\\]+\z");
        return new QueryTest.Text(QueryField.PathRegex, regex.ToString());
    }

    private static bool HasSeparator(string text) => text.AsSpan().IndexOfAny('/', '\\') >= 0;
    private static bool HasWildcard(string text) => text.AsSpan().IndexOfAny('*', '?') >= 0;
    private static QueryMatch BeyondName(QueryMatch match) => match == QueryMatch.WholeWords ? match : QueryMatch.Anywhere;
    private static Operand One(QueryTest test, bool negated = false) => new([Single(test, negated)]);
    private static (bool Negated, string Text) OwnNegation(string text) => text.StartsWith('!') ? (true, text[1..]) : (false, text);

    private static string[] SplitExtensions(string value) => value.Split(';')
        .Select(ext => (ext.StartsWith("*.", StringComparison.Ordinal) ? ext[2..] : ext).TrimStart('.'))
        .Where(ext => ext.Length != 0).ToArray();

    private static (bool Negated, string[] Values)? ValueList(string value)
    {
        var (negated, text) = OwnNegation(value);
        var parts = text.StartsWith('<') && text.EndsWith('>') && text.Contains('|')
            ? text[1..^1].Split('|', StringSplitOptions.RemoveEmptyEntries)
            : text.Contains(';') ? text.Split(';', StringSplitOptions.RemoveEmptyEntries) : [];
        return parts.Length == 0 ? null : (negated, parts);
    }
}
