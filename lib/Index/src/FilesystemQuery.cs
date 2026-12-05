namespace Syno.Index;

public sealed class FilesystemQuery
{
    private readonly Term[][] _clauses;

    private FilesystemQuery(Term[][] clauses, bool readsModified, bool readsCreated)
    {
        _clauses = clauses;
        ReadsModified = readsModified;
        ReadsCreated = readsCreated;
    }

    public bool ReadsModified { get; }
    public bool ReadsCreated { get; }

    public abstract record Compilation
    {
        public sealed record Supported(FilesystemQuery Query) : Compilation;
        public sealed record Unsupported(IReadOnlyList<string> Predicates) : Compilation;
    }

    public static Compilation Compile(SearchQuery query)
    {
        var filesOnly = query.Clauses.Any(clause => clause.Length != 0 && clause.All(FilesOnly));
        var unsupported = new SortedSet<string>(StringComparer.Ordinal);
        var clauses = new Term[query.Clauses.Length][];
        var readsModified = false;
        var readsCreated = false;
        for (var at = 0; at < clauses.Length; at++)
        {
            var source = query.Clauses[at];
            var compiled = new Term[source.Length];
            for (var index = 0; index < source.Length; index++)
            {
                var (test, matchCase) = source[index].Test is QueryTest.Cased cased
                    ? (cased.Test, cased.MatchCase) : (source[index].Test, query.MatchCase);
                readsModified |= test.Field == QueryField.DateModified || test is QueryTest.Missing { Metadata: QueryField.DateModified };
                readsCreated |= test.Field == QueryField.DateCreated || test is QueryTest.Missing { Metadata: QueryField.DateCreated };
                if (CompileTest(test, matchCase, filesOnly) is { } predicate)
                    compiled[index] = new Term(predicate, source[index].Negated);
                else
                    unsupported.Add(test.Field.ToString());
            }
            clauses[at] = compiled;
        }
        return unsupported.Count == 0 ? new Compilation.Supported(new FilesystemQuery(clauses, readsModified, readsCreated))
            : new Compilation.Unsupported(Array.AsReadOnly(unsupported.ToArray()));
    }

    public bool Matches(string parent, string name, FileAttributes attributes, ulong? bytes,
        long? modified, long? created)
    {
        var entry = new Entry(parent, name, attributes, bytes, modified, created);
        foreach (var clause in _clauses)
        {
            var matches = false;
            foreach (var term in clause)
            {
                if (term.Check(ref entry) is not bool value || value == term.Negated)
                    continue;
                matches = true;
                break;
            }
            if (!matches)
                return false;
        }
        return true;
    }

    private delegate bool? Check(ref Entry entry);
    private readonly record struct Term(Check Check, bool Negated);

    private static bool FilesOnly(QueryTerm term) => term switch
    {
        { Negated: false, Test: QueryTest.Kind { Value: EntryKind.File } or QueryTest.Extensions } => true,
        { Negated: true, Test: QueryTest.Kind { Value: EntryKind.Folder } } => true,
        _ => false
    };

    private static Check? CompileTest(QueryTest test, bool matchCase, bool filesOnly) => test switch
    {
        QueryTest.Kind kind => (ref Entry entry) => entry.IsDirectory == (kind.Value == EntryKind.Folder),
        QueryTest.Attributes attr => (ref Entry entry) => (entry.Attributes & attr.Value) == attr.Value,
        QueryTest.Numbers { Field: QueryField.Size } size when filesOnly =>
            (ref Entry entry) => !entry.IsDirectory && entry.Bytes is ulong bytes ? InRange(bytes, size.Range) : null,
        QueryTest.Dates { Field: QueryField.DateModified } modified =>
            (ref Entry entry) => entry.Modified is long time ? time >= modified.Range.Min && time <= modified.Range.Max : null,
        QueryTest.Dates { Field: QueryField.DateCreated } created =>
            (ref Entry entry) => entry.Created is long time ? time >= created.Range.Min && time <= created.Range.Max : null,
        QueryTest.Missing { Metadata: QueryField.Size } when filesOnly => (ref Entry entry) => entry.Bytes is null,
        QueryTest.Missing { Metadata: QueryField.DateModified } => (ref Entry entry) => entry.Modified is null,
        QueryTest.Missing { Metadata: QueryField.DateCreated } => (ref Entry entry) => entry.Created is null,
        QueryTest.Length length => (ref Entry entry) =>
            InRange((ulong)(length.FullPath ? entry.Path.Length : entry.Name.Length), length.Range),
        QueryTest.Extensions extensions => CompileExtensions(extensions.Values),
        QueryTest.Ordered ordered => CompileOrdered(ordered, matchCase),
        QueryTest.Text text => CompileText(text, matchCase),
        _ => null
    };

    private static bool InRange(ulong value, QueryRange range) => value >= range.Min && value <= range.Max;

    private static Check CompileExtensions(string[] values)
    {
        var extensions = values.Select(SearchText.Fold).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (ref Entry entry) =>
        {
            if (entry.IsDirectory)
                return false;
            var dot = entry.Name.LastIndexOf('.');
            return dot >= 0 && extensions.Contains(SearchText.Fold(entry.Name[(dot + 1)..]));
        };
    }

    private static Check? CompileText(QueryTest.Text test, bool matchCase)
    {
        var needle = matchCase ? test.Value : SearchText.Fold(test.Value);
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (test.Field == QueryField.Parent)
        {
            needle = needle.TrimEnd('\\', '/');
            return (ref Entry entry) => entry.ParentText(matchCase).AsSpan().TrimEnd('\\').Equals(needle, comparison);
        }
        if (test.Field is QueryField.NameWildcard or QueryField.PathWildcard)
            return (ref Entry entry) => SearchText.Glob(entry.Text(test.Field == QueryField.PathWildcard, matchCase), needle, matchCase);
        var path = test.Field is QueryField.Path or QueryField.PathWholeWord or QueryField.PathWordStart or QueryField.PathStart;
        var mode = test.Field switch
        {
            QueryField.Name or QueryField.Path => QueryMatch.Anywhere,
            QueryField.NameWholeWord or QueryField.PathWholeWord => QueryMatch.WholeWords,
            QueryField.NameWordStart or QueryField.PathWordStart => SearchText.StartsWithWord(needle) ? QueryMatch.WordStart : QueryMatch.Anywhere,
            QueryField.NameStart or QueryField.PathStart => QueryMatch.NameStart,
            _ => (QueryMatch?)null
        };
        return mode is { } match ? (ref Entry entry) =>
            SearchText.Find(entry.Text(path, matchCase), needle, 0, comparison, match) >= 0 : null;
    }

    private static Check CompileOrdered(QueryTest.Ordered ordered, bool matchCase)
    {
        var terms = ordered.Words.Select(word => matchCase ? word : SearchText.Fold(word)).ToArray();
        var modes = terms.Select((term, at) => ordered.Match switch
        {
            QueryMatch.NameStart when at == 0 => QueryMatch.NameStart,
            QueryMatch.NameStart or QueryMatch.WordStart =>
                SearchText.StartsWithWord(term) ? QueryMatch.WordStart : QueryMatch.Anywhere,
            _ => ordered.Match
        }).ToArray();
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return (ref Entry entry) =>
        {
            var text = entry.Text(ordered.MatchPath, matchCase);
            var offset = 0;
            for (var at = 0; at < terms.Length; at++)
            {
                var index = SearchText.Find(text, terms[at], offset, comparison, modes[at]);
                if (index < 0)
                    return false;
                offset = index + terms[at].Length;
            }
            return true;
        };
    }

    private struct Entry(string parent, string name, FileAttributes attributes, ulong? bytes, long? modified, long? created)
    {
        private string? _path;
        private string? _foldedParent;
        private string? _foldedName;
        private string? _foldedPath;

        internal string Name { get; } = name;
        internal FileAttributes Attributes { get; } = attributes;
        internal ulong? Bytes { get; } = bytes;
        internal long? Modified { get; } = modified;
        internal long? Created { get; } = created;
        internal bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
        internal string Path => _path ??= System.IO.Path.Join(parent, Name);
        internal string ParentText(bool matchCase) => matchCase ? parent : _foldedParent ??= SearchText.Fold(parent);
        internal string Text(bool path, bool matchCase) => path
            ? matchCase ? Path : _foldedPath ??= SearchText.Fold(Path)
            : matchCase ? Name : _foldedName ??= SearchText.Fold(Name);
    }
}
