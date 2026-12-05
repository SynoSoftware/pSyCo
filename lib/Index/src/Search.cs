namespace Syno.Index;

public readonly record struct SearchRange(uint Offset, uint Count)
{
    public const uint Limit = 256;
}

public enum SearchSortKey
{
    Name,
    Path,
    Size,
    DateModified,
    Extension,
    DateCreated,
    Writes,
    Written,
    Files,
    Folders
}

public readonly record struct SearchSort(SearchSortKey Key, bool Descending = false);

public readonly record struct SearchSnapshot(UInt128 Id);

public abstract record SearchRequest(SearchRange Range)
{
    /// <summary>Metadata requested for the rows in this window.</summary>
    public SearchFields Fields { get; init; } = SearchFields.Basic;

    public sealed record Find(SearchQuery Query, SearchRange Range, SearchSort Order = default) : SearchRequest(Range);

    /// <summary>Captures the order when later snapshot reads can use the caller's own permissions.</summary>
    /// <remarks>Returns ordinary rows without a snapshot when the daemon reports broader access.</remarks>
    public sealed record Capture(SearchQuery Query, SearchRange Range, SearchSort Order = default,
        SearchSnapshot? Replaces = null) : SearchRequest(Range);

    public sealed record Read(SearchSnapshot Snapshot, SearchRange Range, bool CheckMatches = false) : SearchRequest(Range);

    public sealed record Sort(SearchSnapshot Snapshot, SearchRange Range, SearchSort Order) : SearchRequest(Range);

    /// <summary>Refreshes the same query and sort after a snapshot read reported changed matches.</summary>
    public sealed record Update(SearchQuery Query, SearchSnapshot Snapshot, SearchRange Range, SearchSort Order) : SearchRequest(Range);
}

public sealed record SearchRow(string? Path, bool IsDirectory, ulong? Bytes, DateTimeOffset? Modified,
    FileAttributes? Attributes, IndexedIdentity? Identity)
{
    public bool IsGone => Path is null;
    public SearchDetails? Details { get; init; }
}

public sealed record SearchDetails(DateTimeOffset? Created, uint? Files, uint? Folders, SearchWrites? Writes);

public readonly record struct SearchWrites(uint Count, ulong? Bytes, bool BytesAtLeast);

[Flags]
public enum SearchFields
{
    None = 0,
    Size = 1,
    DateModified = 2,
    Attributes = 4,
    DateCreated = 8,
    Counts = 16,
    Writes = 32,
    Basic = Size | DateModified | Attributes
}

public sealed record SearchCoverage(
    bool IndexReady, bool HasIncompleteCoverage, bool HasPendingMetadata, bool HasPartialWrites,
    IReadOnlyList<string> SkippedParts, IReadOnlyList<string> ExcludedScopes, IReadOnlyList<string> MissingScopes)
{
    public bool IsUsable => IndexReady && !HasIncompleteCoverage && SkippedParts.Count == 0;
}

public sealed record SearchChunk(IReadOnlyList<SearchRow> Rows, SearchCoverage Coverage);

public sealed record SearchStream(ulong Total, SearchCoverage Coverage, bool Ended);

public sealed record SearchPage(
    uint Offset, ulong Total, IReadOnlyList<SearchRow> Rows, SearchSnapshot? Snapshot,
    bool IndexReady, bool HasIncompleteCoverage, bool HasPendingMetadata, bool MatchesChanged,
    IReadOnlyList<string> SkippedParts, IReadOnlyList<string> ExcludedScopes, IReadOnlyList<string> MissingScopes)
{
    public bool HasPartialWrites { get; init; }
}
