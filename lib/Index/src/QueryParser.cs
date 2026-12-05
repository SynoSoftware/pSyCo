using System.Text;

namespace Syno.Index;

internal sealed partial class QueryParser
{
    private const int MaxTerms = 256;
    private const int MaxDepth = 32;
    private static readonly UTF8Encoding TextEncoding = new(false, throwOnInvalidBytes: true);
    private readonly List<Token> _tokens = [];
    private readonly QueryOptions _options;
    private readonly DateTimeOffset _start;
    private int _position;

    private enum Operator { Word, Not, Or, Open, Close }
    private enum Filter { None, Kind, Size, Extension }
    private sealed record Word(string Value, int Column, int? QuoteAt, Modifiers Global = default);
    private sealed record Token(Operator Operator, int Column, Word? Word = null);
    private sealed record Item(bool Negated, Word? Word, List<List<Item>>? Children, int Column);
    private sealed record Operand(QueryTerm[][] Clauses, QueryTest? FilterTest = null, Filter Filter = Filter.None);

    private QueryParser(QueryOptions options)
    {
        _options = options;
        _start = options.Start ?? DateTimeOffset.UtcNow;
    }

    internal static SearchQuery Parse(string text, QueryOptions options)
    {
        ValidateText(text);
        var parser = new QueryParser(options);
        if (options.Match == QueryMatch.Regex)
            return parser.Complete(text.Length == 0 ? [] : [Single(Regex(text, options.MatchPath))], options.MatchCase);

        parser.Lex(text);
        parser.ApplyGlobalModifiers();
        var matchCase = options.MatchCase;
        foreach (var token in parser._tokens)
            if (token.Word is { QuoteAt: null } word && CaseDirective(word.Value) is bool directive)
                matchCase = directive;
        return parser.Complete(parser.Compile(parser.Groups()), matchCase);
    }

    internal static SearchQuery Literal(string text, QueryOptions options)
    {
        ValidateText(text);
        var test = options.Match == QueryMatch.Regex ? Regex(text, options.MatchPath) :
            Text(text, options.MatchPath, options.Match, wildcard: false);
        return new QueryParser(options).Complete(text.Length == 0 ? [] : [Single(test)], options.MatchCase);
    }

    private SearchQuery Complete(List<QueryTerm[]> clauses, bool matchCase)
    {
        var scope = _options.Scope;
        if (scope is not null)
            scope = AbsoluteFolder(scope, workingDirectory: null, 1);
        if (_options.DirectChildren)
        {
            if (scope is null)
                throw new QuerySyntaxException("Direct-child search requires a scope.", 1);
            clauses.Insert(0, Single(new QueryTest.Text(QueryField.Parent, scope)));
        }
        CheckTerms(CountTerms(clauses), 1);
        return new SearchQuery(scope, matchCase, [.. clauses], _options.DirectChildren);
    }

    private void Lex(string input)
    {
        var text = new StringBuilder();
        int? quoteAt = null;
        var column = 1;
        var quoted = false;
        var valueEnd = -1;
        var regexValue = false;

        void Flush()
        {
            if (text.Length != 0 || quoteAt is not null)
                _tokens.Add(new(Operator.Word, column, new Word(text.ToString(), column, quoteAt)));
            text.Clear();
            quoteAt = null;
            regexValue = false;
        }

        for (var at = 0; at < input.Length; at++)
        {
            var ch = input[at];
            if (text.Length == 0 && quoteAt is null)
                column = at + 1;
            if (quoted)
            {
                if (ch == '"')
                    quoted = false;
                else
                    text.Append(ch);
                continue;
            }
            if (at <= valueEnd)
            {
                text.Append(ch);
                continue;
            }
            if (ch == '"')
            {
                quoteAt ??= text.Length;
                quoted = true;
                continue;
            }
            if (char.IsWhiteSpace(ch))
            {
                Flush();
                continue;
            }
            if (ch is not ('|' or '!' or '<' or '>'))
            {
                text.Append(ch);
                continue;
            }

            if (regexValue && (ch is not ('<' or '>') || quoteAt is null))
            {
                text.Append(ch);
                continue;
            }
            var word = LexicalWord(new Word(text.ToString(), column, quoteAt));
            var (name, value) = Function(RemoveModifiers(word, LeadingModifiers(word).Start));
            regexValue = IsRegex(name, value);
            if (regexValue && (ch is not ('<' or '>') || quoteAt is null) ||
                (ch == '!' && value.Length == 0 && TakesOwnNegation(name)))
            {
                text.Append(ch);
                continue;
            }
            if ((ch is '<' or '>') && (value is "" or "!") && IsComparison(name))
            {
                if (ch == '<' && FindValueGroup(input.AsSpan(at + 1)) is int length)
                    valueEnd = at + length;
                text.Append(ch);
                continue;
            }
            if (ch == '!' && (text.Length != 0 || quoteAt is not null))
                throw new QuerySyntaxException("Negation must appear before a search term.", at + 1);

            Flush();
            var op = ch switch { '|' => Operator.Or, '!' => Operator.Not, '<' => Operator.Open, _ => Operator.Close };
            _tokens.Add(new(op, at + 1));
        }
        Flush();
    }

    private static int? FindValueGroup(ReadOnlySpan<char> rest)
    {
        var pipe = false;
        var previous = '<';
        for (var at = 0; at < rest.Length; at++)
        {
            var ch = rest[at];
            if (ch == '"' || ch == ':' || char.IsWhiteSpace(ch))
                break;
            if (ch == '>' && previous is not ('<' or '|'))
                return pipe ? at + 1 : null;
            pipe |= ch == '|';
            previous = ch;
        }
        return null;
    }

    private List<List<Item>> Groups(int depth = 0, int openedAt = 0)
    {
        if (depth > MaxDepth)
            throw new QuerySyntaxException($"Search groups can be nested up to {MaxDepth} levels.", openedAt);
        List<List<Item>> groups = [];
        var nots = 0;
        var joined = false;
        var closed = false;
        var column = openedAt;
        while (_position < _tokens.Count)
        {
            var token = _tokens[_position++];
            column = token.Column;
            if (token.Operator == Operator.Close)
            {
                if (depth == 0)
                    throw Unbalanced(column);
                closed = true;
                break;
            }
            if (token.Operator == Operator.Not)
            {
                nots++;
                continue;
            }
            if (token.Operator == Operator.Or)
            {
                if (groups.Count == 0 || joined || nots != 0)
                    throw MissingAlternative(column);
                joined = true;
                continue;
            }

            var children = token.Operator == Operator.Open ? Groups(depth + 1, column) : null;
            var negated = nots % 2 != 0;
            if (children is not null && !negated && !joined &&
                (_position == _tokens.Count || _tokens[_position].Operator != Operator.Or))
                groups.AddRange(children);
            else if (joined)
                groups[^1].Add(new(negated, token.Word, children, column));
            else
                groups.Add([new(negated, token.Word, children, column)]);
            nots = 0;
            joined = false;
        }

        if (depth != 0 && (!closed || groups.Count == 0))
            throw Unbalanced(openedAt);
        if (joined)
            throw MissingAlternative(column);
        if (nots != 0)
            throw new QuerySyntaxException("Negation needs a search term.", column);
        return groups;
    }

    private List<QueryTerm[]> Compile(List<List<Item>> groups)
    {
        List<QueryTerm[]> clauses = [];
        List<string> ordered = [];
        Dictionary<Filter, QueryTest> filters = [];
        foreach (var group in groups)
        {
            if (group is [{ Negated: false, Word: { } word }])
            {
                var operand = ReadOperand(word);
                if (operand.FilterTest is { } filter)
                    filters[operand.Filter] = filter;
                if (_options.OrderedTerms && IsOrderedWord(word, operand))
                    ordered.Add(word.Value);
                else
                    clauses.AddRange(operand.Clauses);
                CheckTerms(CountTerms(clauses) + ordered.Count, word.Column);
                continue;
            }

            var alternatives = group.Select(item =>
            {
                var value = item.Word is { } term ? AllClauses(ReadOperand(term)) : Compile(item.Children!);
                if (value.Count == 0)
                    throw new QuerySyntaxException("The operator needs a term that matches entries.", item.Column);
                return item.Negated ? Negate(value, item.Column) : value;
            }).ToArray();
            clauses.AddRange(AnyOf(alternatives, group[0].Column));
            CheckTerms(CountTerms(clauses) + ordered.Count, group[0].Column);
        }

        if (ordered is [{ Length: > 0 } onlyWord])
            clauses.Add(Single(Text(onlyWord, _options.MatchPath, _options.Match, wildcard: false)));
        else if (ordered.Count > 1)
            clauses.Add(Single(new QueryTest.Ordered([.. ordered], _options.Match, _options.MatchPath)));
        foreach (var filter in new[] { Filter.Kind, Filter.Size, Filter.Extension })
            if (filters.TryGetValue(filter, out var test))
                clauses.AddRange(FilterClauses(test));
        CheckTerms(CountTerms(clauses), 1);
        return clauses;
    }

    private static List<QueryTerm[]> AllClauses(Operand operand) =>
        operand.FilterTest is { } test ? [.. FilterClauses(test), .. operand.Clauses] : [.. operand.Clauses];

    private static QueryTerm[][] FilterClauses(QueryTest test) => test is QueryTest.Extensions { Values.Length: 0 }
        ? [Single(new QueryTest.Kind(EntryKind.File)), Single(new QueryTest.Text(QueryField.NameWildcard, "*.*"), negated: true)]
        : [Single(test)];

    private static List<QueryTerm[]> Negate(List<QueryTerm[]> clauses, int column) =>
        AnyOf(clauses.Select(clause => clause.Select(term => new[] { term with { Negated = !term.Negated } }).ToList()),
            column);

    private static List<QueryTerm[]> AnyOf(IEnumerable<List<QueryTerm[]>> alternatives, int column)
    {
        List<QueryTerm[]> combined = [[]];
        foreach (var alternative in alternatives)
        {
            // Distribution grows by a product. Check it before allocating the new clauses.
            CheckTerms(CountTerms(combined) * alternative.Count + CountTerms(alternative) * combined.Count, column);
            List<QueryTerm[]> next = [];
            foreach (var left in combined)
                foreach (var right in alternative)
                    next.Add([.. left, .. right]);
            combined = next;
        }
        return combined;
    }

    private static QueryTerm[] Single(QueryTest test, bool negated = false) => [new(test, negated)];

    private static int CountTerms(IEnumerable<QueryTerm[]> clauses) =>
        clauses.Sum(clause => clause.Sum(term => term.Test.TermCount));

    private static void CheckTerms(int terms, int column)
    {
        if (terms > MaxTerms)
            throw new QuerySyntaxException($"Search supports up to {MaxTerms} terms.", column);
    }

    private static void ValidateText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > Frames.MaxRequestLength || !CanEncode(text))
            throw new QuerySyntaxException("The index cannot represent this search text.", 1);
    }

    private static bool CanEncode(string text)
    {
        try { return TextEncoding.GetByteCount(text) <= Frames.MaxRequestLength; }
        catch (EncoderFallbackException) { return false; }
    }

    private static QuerySyntaxException MissingAlternative(int column) => new("The OR operator needs two terms.", column);
    private static QuerySyntaxException Unbalanced(int column) => new("Unbalanced or empty search group.", column);
}
