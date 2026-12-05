using Syno.Index;

namespace Syno.Files;

public sealed partial class FileSearch
{
    private static readonly TimeSpan SnapshotTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Reads a window in the retained order, recovering the search if gozlerd dropped it.</summary>
    /// <remarks>Only equal, non-null snapshots preserve row positions across replies.</remarks>
    public Task<SearchOpening> ReadAsync(SearchOpening.Indexed current, SearchRange range, bool checkMatches = false,
        SearchFields fields = SearchFields.Basic, CancellationToken cancellationToken = default) => current.Page.Snapshot is { } snapshot
        ? NavigateAsync(current, current.Order, new SearchRequest.Read(snapshot, range, checkMatches) { Fields = fields }, cancellationToken)
        : CaptureAsync(current, current.Order, range, fields, cancellationToken);

    /// <summary>Reorders the existing matches when gozlerd still holds them.</summary>
    public Task<SearchOpening> SortAsync(SearchOpening.Indexed current, SearchSort order, SearchRange range,
        SearchFields fields = SearchFields.Basic, CancellationToken cancellationToken = default) => current.Page.Snapshot is { } snapshot
        ? NavigateAsync(current, order, new SearchRequest.Sort(snapshot, range, order) { Fields = fields }, cancellationToken)
        : CaptureAsync(current, order, range, fields, cancellationToken);

    /// <summary>Replaces the order with current matches. The caller owns restoring focus and marks by path.</summary>
    public Task<SearchOpening> RefreshAsync(SearchOpening.Indexed current, SearchRange range,
        SearchFields fields = SearchFields.Basic, CancellationToken cancellationToken = default)
    {
        if (current.Page is not { Snapshot: { } snapshot, MatchesChanged: true })
            return CaptureAsync(current, current.Order, range, fields, cancellationToken);
        var request = new SearchRequest.Update(current.Query, snapshot, range, current.Order) { Fields = fields };
        return NavigateAsync(current, current.Order, request, cancellationToken);
    }

    private Task<SearchOpening> CaptureAsync(SearchOpening.Indexed current, SearchSort order, SearchRange range,
        SearchFields fields, CancellationToken token)
    {
        var request = new SearchRequest.Capture(current.Query, range, order, current.Page.Snapshot) { Fields = fields };
        return OpenAsync(current.Query, order, request, token);
    }

    private async Task<SearchOpening> NavigateAsync(SearchOpening.Indexed current, SearchSort order, SearchRequest request,
        CancellationToken token)
    {
        var result = await ReadIndexAsync(request, token).ConfigureAwait(false);
        if (result is IndexOutcome<SearchPage>.Failed
            { Failure.Kind: IndexFailureKind.SnapshotExpired or IndexFailureKind.Refused or IndexFailureKind.UnknownRequest })
            return await CaptureAsync(current, order, request.Range, request.Fields, token).ConfigureAwait(false);
        if (result is IndexOutcome<SearchPage>.Failed || request is SearchRequest.Update)
            return await AcceptSearchAsync(current.Query, order, request, result, token).ConfigureAwait(false);

        var page = ((IndexOutcome<SearchPage>.Available)result).Value;
        var previous = current.Page;
        return current with
        {
            Order = order,
            Page = page with
            {
                HasIncompleteCoverage = page.HasIncompleteCoverage || previous.HasIncompleteCoverage,
                SkippedParts = previous.SkippedParts.Count == 0 ? page.SkippedParts : previous.SkippedParts,
                ExcludedScopes = previous.ExcludedScopes,
                MissingScopes = previous.MissingScopes
            }
        };
    }

    private Task<IndexOutcome<SearchPage>> ReadIndexAsync(SearchRequest request, CancellationToken token)
    {
        if (request.Range.Count is 0 or > SearchRange.Limit)
            throw new ArgumentOutOfRangeException(nameof(request));
        return _index is { } index
            ? index.SearchAsync(request, request is SearchRequest.Find or SearchRequest.Read ? IndexTimeout : SnapshotTimeout, token)
            : Task.FromResult<IndexOutcome<SearchPage>>(new IndexOutcome<SearchPage>.Failed(
                new(IndexFailureKind.Unavailable, "The index is unavailable.")));
    }
}
