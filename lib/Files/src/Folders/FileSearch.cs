using System.Runtime.Versioning;
using Syno.Index;

namespace Syno.Files;

public abstract record SearchFallback
{
    public sealed record ScopeRequired : SearchFallback;
    public sealed record Unsupported(IReadOnlyList<string> Predicates) : SearchFallback;
    public sealed record Unreadable(FolderReadFailure Failure) : SearchFallback;
}

[SupportedOSPlatform("windows")]
public abstract record SearchOpening
{
    public sealed record Indexed(SearchQuery Query, SearchSort Order, SearchPage Page,
        SearchFallback? Fallback = null, IndexFailure? CoverageFailure = null) : SearchOpening;
    public sealed record Filesystem(FilesystemSearch Search, FilesystemSearchPage Page, IndexOutcome<SearchPage> Index)
        : SearchOpening;
    public sealed record Unavailable(IndexFailure Index, SearchFallback Fallback) : SearchOpening;
}

/// <summary>Opens and navigates index-first searches, with a disk walk only inside an explicit scope.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class FileSearch(IndexClient? index)
{
    private static readonly TimeSpan IndexTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CoverageTimeout = TimeSpan.FromMilliseconds(300);
    private readonly IndexClient? _index = index;

    public Task<SearchOpening> OpenAsync(SearchQuery query, SearchSort order, uint pageSize = SearchRange.Limit,
        SearchFields fields = SearchFields.Basic, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var request = new SearchRequest.Find(query, new(0, pageSize), order) { Fields = fields };
        return OpenAsync(query, order, request, cancellationToken);
    }

    private Task<SearchOpening> OpenAsync(SearchQuery query, SearchSort order, SearchRequest request, CancellationToken token)
    {
        return Task.Run(async () =>
        {
            var reply = await ReadIndexAsync(request, token).ConfigureAwait(false);
            if (request is SearchRequest.Capture && reply is IndexOutcome<SearchPage>.Failed { Failure.Kind: IndexFailureKind.UnknownRequest })
            {
                var find = new SearchRequest.Find(query, request.Range, order) { Fields = request.Fields };
                reply = await ReadIndexAsync(find, token).ConfigureAwait(false);
            }
            return await AcceptSearchAsync(query, order, request, reply, token).ConfigureAwait(false);
        }, token);
    }

    private async Task<SearchOpening> AcceptSearchAsync(SearchQuery query, SearchSort order, SearchRequest request,
        IndexOutcome<SearchPage> reply, CancellationToken token)
    {
        IndexFailure? coverageFailure = null;
        var scope = query.Scope;
        if (reply is IndexOutcome<SearchPage>.Available available)
        {
            var page = available.Value;
            if (scope is null)
                return page is { IndexReady: true, HasIncompleteCoverage: false, SkippedParts.Count: 0 }
                    ? new SearchOpening.Indexed(query, order, page)
                    : new SearchOpening.Indexed(query, order, page, new SearchFallback.ScopeRequired());

            if (page is { IndexReady: true, HasIncompleteCoverage: false, SkippedParts.Count: 0 })
            {
                var coverage = await _index!.CheckCoverageAsync(scope, !query.DirectChildren, CoverageTimeout, token).ConfigureAwait(false);
                if (coverage is IndexOutcome<bool>.Available { Value: true })
                    return new SearchOpening.Indexed(query, order, page);
                coverageFailure = (coverage as IndexOutcome<bool>.Failed)?.Failure;
            }
            reply = new IndexOutcome<SearchPage>.Available(page with { HasIncompleteCoverage = true });
        }

        var local = await OpenFilesystemAsync(query, (int)request.Range.Count, request.Fields, token).ConfigureAwait(false);
        return local switch
        {
            DiskOpening.Ready ready => new SearchOpening.Filesystem(ready.Search, ready.Page, reply),
            DiskOpening.Blocked blocked => reply is IndexOutcome<SearchPage>.Available partial
                ? new SearchOpening.Indexed(query, order, partial.Value, blocked.Reason, coverageFailure)
                : new SearchOpening.Unavailable(((IndexOutcome<SearchPage>.Failed)reply).Failure, blocked.Reason),
            _ => throw new InvalidOperationException("Unknown filesystem search outcome.")
        };
    }

    private static async Task<DiskOpening> OpenFilesystemAsync(SearchQuery query, int pageSize, SearchFields fields,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (query.Scope is not { } scope)
            return new DiskOpening.Blocked(new SearchFallback.ScopeRequired());
        var compilation = FilesystemQuery.Compile(query);
        if (compilation is FilesystemQuery.Compilation.Unsupported unsupported)
            return new DiskOpening.Blocked(new SearchFallback.Unsupported(unsupported.Predicates));

        var local = (FilesystemQuery.Compilation.Supported)compilation;
        var search = new FilesystemSearch(scope, query.DirectChildren, local.Query, pageSize, fields);
        var retained = false;
        try
        {
            var page = await search.ReadNextAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (page.ScopeReadable)
            {
                retained = true;
                return new DiskOpening.Ready(search, page);
            }
            if (page.FirstFailure is { } failure)
                return new DiskOpening.Blocked(new SearchFallback.Unreadable(failure));
            throw new InvalidOperationException("The filesystem returned no outcome for the selected scope.");
        }
        finally
        {
            if (!retained)
                await search.DisposeAsync().ConfigureAwait(false);
        }
    }

    private abstract record DiskOpening
    {
        internal sealed record Ready(FilesystemSearch Search, FilesystemSearchPage Page) : DiskOpening;
        internal sealed record Blocked(SearchFallback Reason) : DiskOpening;
    }
}
