namespace Syno.Index;

public enum QueryMatch
{
    Anywhere,
    WholeWords,
    WordStart,
    NameStart,
    Regex
}

public sealed record QueryOptions(
    string? Scope = null,
    bool DirectChildren = false,
    bool MatchPath = false,
    bool MatchCase = false,
    QueryMatch Match = QueryMatch.Anywhere,
    string? WorkingDirectory = null,
    bool OrderedTerms = true,
    bool NameWildcards = true,
    DateTimeOffset? Start = null,
    TimeZoneInfo? TimeZone = null,
    DayOfWeek? WeekStart = null);

public sealed class QuerySyntaxException(string message, int column) : FormatException(message)
{
    public int Column { get; } = column;
}

public sealed class SearchQuery
{
    internal SearchQuery(string? scope, bool matchCase, QueryTerm[][] clauses, bool directChildren = false)
    {
        Scope = scope;
        MatchCase = matchCase;
        Clauses = clauses;
        DirectChildren = directChildren;
    }

    public string? Scope { get; }
    public bool MatchCase { get; }
    public bool DirectChildren { get; }
    internal QueryTerm[][] Clauses { get; }

    public static SearchQuery Parse(string text, QueryOptions? options = null) =>
        QueryParser.Parse(text, options ?? new());

    public static SearchQuery Literal(string text, QueryOptions? options = null) =>
        QueryParser.Literal(text, options ?? new());

    /// <summary>
    /// The entries that match this query and <paramref name="filter"/>, which is parsed on its own, as gozler-ui
    /// adds each filter's clauses to those of the typed text. The scope is the filter's when it has one. Each
    /// query keeps its own case rule, so Match case or a typed <c>case:</c> does not change what a filter matches.
    /// </summary>
    public SearchQuery And(SearchQuery filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var added = filter.MatchCase == MatchCase ? filter.Clauses : filter.Clauses
            .Select(clause => clause.Select(term => term.Test is QueryTest.Text or QueryTest.Related
                ? term with { Test = new QueryTest.Cased(filter.MatchCase, term.Test) } : term).ToArray())
            .ToArray();
        return new SearchQuery(filter.Scope ?? Scope, MatchCase, [.. Clauses, .. added], filter.DirectChildren || DirectChildren);
    }
}

internal readonly record struct QueryTerm(QueryTest Test, bool Negated = false);
internal readonly record struct QueryRange(ulong Min, ulong Max);
internal readonly record struct QueryDateRange(long Min, long Max);

internal enum QueryField
{
    Name, Path, NameWholeWord, PathWholeWord, NameWordStart, PathWordStart, NameStart, PathStart,
    NameWildcard, PathWildcard, NameRegex, PathRegex, Parent, Child, AncestorName, Stem, Diacritics,
    Kind, Extension, Size, Unknown, Attributes, Ordered, Cased, Depth, Writes, Written, Repeats,
    ChildCount, DescendantCount, SiblingCount, ChildSize, TotalChildSize, Related, Length,
    DateModified, DateCreated, DateChanged, ChildDateModified
}

internal enum EntryKind { File, Folder }
internal enum QueryRelation { Descendant, Sibling, ParentChild, ParentSibling, AncestorChild, AncestorSibling }

internal abstract record QueryTest(QueryField Field)
{
    internal sealed record Text(QueryField Field, string Value) : QueryTest(Field);
    internal sealed record Kind(EntryKind Value) : QueryTest(QueryField.Kind);
    internal sealed record Extensions(string[] Values) : QueryTest(QueryField.Extension);
    internal sealed record Numbers(QueryField Field, QueryRange Range) : QueryTest(Field);
    internal sealed record RelativeRange(QueryField Field, EntryKind? RequiredKind, QueryRange Range) : QueryTest(Field);
    internal sealed record Missing(QueryField Metadata) : QueryTest(QueryField.Unknown);
    internal sealed record Attributes(FileAttributes Value) : QueryTest(QueryField.Attributes);
    internal sealed record Ordered(string[] Words, QueryMatch Match, bool MatchPath) : QueryTest(QueryField.Ordered);
    internal sealed record Cased(bool MatchCase, QueryTest Test) : QueryTest(QueryField.Cased);
    internal sealed record Length(bool FullPath, QueryRange Range) : QueryTest(QueryField.Length);
    internal sealed record Related(QueryRelation Relation, EntryKind? RequiredKind, string Value) : QueryTest(QueryField.Related);
    internal sealed record Dates(QueryField Field, QueryDateRange Range, EntryKind? RequiredKind = null) : QueryTest(Field);

    internal int TermCount => this switch
    {
        Extensions ext => Math.Max(1, ext.Values.Length),
        Ordered ordered => ordered.Words.Length,
        _ => 1
    };
}
