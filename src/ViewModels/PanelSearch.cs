using System.ComponentModel;
using System.Diagnostics;
using Syno.Files;
using Syno.Index;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// One search of a panel's folder and its subfolders by name. It walks the disk without the index, so it also
/// searches a drive or a share that gozler does not index. The results arrive in batches while the walk runs.
/// </summary>
internal sealed class PanelSearch(string text, string folder, string? returnTo)
{
    internal const int RowLimit = 100_000;
    private static readonly TimeSpan PublishInterval = TimeSpan.FromMilliseconds(250);
    private readonly ReadCancellation _stop = new();
    private readonly List<EntryRow> _found = [];
    private readonly List<EntryRow> _ordinary = [];
    private IReadOnlyList<EntryRow> _shown = [];
    private IReadOnlyList<EntryRow> _shownOrdinary = [];
    private ulong _visited;
    private ulong _unfollowedLinks;
    private FolderReadFailure? _firstFailure;
    private string? _problem;

    internal string Text { get; } = text;

    /// <summary>The searched folder, which the panel's path box keeps showing.</summary>
    internal string Folder { get; } = folder;

    /// <summary>The name of the folder's entry that had the cursor before the search, where the cursor returns after it.</summary>
    internal string? ReturnTo { get; } = returnTo;
    internal PanelSearchState State { get; private set; }

    /// <summary>Raised on the thread that runs <see cref="RunAsync"/>, at most every 250 ms and once when the walk ends.</summary>
    internal event Action? Changed;

    /// <summary>The results published so far; without hidden and system entries unless the panel shows them.</summary>
    internal IReadOnlyList<EntryRow> Rows(bool showHiddenFiles) => showHiddenFiles ? _shown : _shownOrdinary;

    internal bool Holds(EntryRow row) => row is FoundRow && _found.Contains(row);

    /// <summary>
    /// Stops the walk and keeps the results found so far. It says so at once, because a read of a slow share
    /// ends only when the share answers.
    /// </summary>
    internal void Stop()
    {
        if (State != PanelSearchState.Searching)
            return;
        _stop.Cancel();
        End(PanelSearchState.Stopped);
    }

    /// <summary>Walks until the end, the row limit or <see cref="Stop"/>.</summary>
    internal async Task RunAsync()
    {
        var token = _stop.Token;
        try
        {
            SearchQuery query;
            try
            {
                query = SearchQuery.Parse(Text, new QueryOptions(Scope: Folder, Match: QueryMatch.WordStart));
            }
            catch (QuerySyntaxException error)
            {
                End(PanelSearchState.Failed, $"column {error.Column}: {error.Message}");
                return;
            }

            var opening = await new FileSearch(index: null).OpenAsync(query, default, cancellationToken: token);
            if (opening is SearchOpening.Filesystem started && token.IsCancellationRequested)
                await started.Search.DisposeAsync();
            token.ThrowIfCancellationRequested();
            if (opening is not SearchOpening.Filesystem disk)
            {
                End(PanelSearchState.Failed, Describe(opening));
                return;
            }

            await using var walk = disk.Search;
            var page = disk.Page;
            // The first page shows at once; later pages wait for the interval.
            var published = 0L;
            while (true)
            {
                Take(page);
                if (_found.Count >= RowLimit)
                {
                    End(PanelSearchState.Limited);
                    return;
                }
                if (!page.HasMore)
                {
                    End(PanelSearchState.Finished);
                    return;
                }
                if (Stopwatch.GetElapsedTime(published) >= PublishInterval)
                {
                    Publish();
                    published = Stopwatch.GetTimestamp();
                }
                page = await walk.ReadNextAsync(token);
                token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Stop has already said so.
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
            or InvalidDataException)
        {
            End(PanelSearchState.Failed, error.Message);
        }
        finally
        {
            // An unexpected failure still ends the search, so the panel never says it is searching when it is not.
            if (State == PanelSearchState.Searching)
                End(PanelSearchState.Failed, "the search stopped unexpectedly");
            await _stop.DisposeAsync();
        }
    }

    /// <param name="counts">What the panel's status line counts of the shown results, such as "120 items · 4.2 GB".</param>
    internal string Describe(string counts)
    {
        List<string> parts =
        [
            State switch
            {
                PanelSearchState.Searching => $"Searching for “{Text}”, {_visited:N0} entries read",
                PanelSearchState.Finished => $"Results for “{Text}”",
                PanelSearchState.Stopped => $"Results for “{Text}”, stopped",
                PanelSearchState.Limited => $"The first {RowLimit:N0} results for “{Text}”",
                _ => $"Couldn’t search for “{Text}”: {_problem}"
            }
        ];
        if (State != PanelSearchState.Failed || _found.Count > 0)
            parts.Add(counts);
        if (_firstFailure is { } failure)
            parts.Add($"Some folders couldn’t be read, such as {failure.Folder}");
        if (_unfollowedLinks > 0)
            parts.Add(_unfollowedLinks == 1 ? "1 link not followed" : $"{_unfollowedLinks:N0} links not followed");
        parts.Add(State == PanelSearchState.Searching ? "Esc stops" : "Esc shows the folder");
        return string.Join(" · ", parts);
    }

    private void Take(FilesystemSearchPage page)
    {
        _visited = page.Visited;
        _unfollowedLinks = page.UnfollowedLinks;
        _firstFailure = page.FirstFailure;
        var below = Folder.EndsWith('\\') ? Folder.Length : Folder.Length + 1;
        foreach (var result in page.Rows)
        {
            if (_found.Count == RowLimit)
                return;
            if (result.Path is not { } path)
                continue;
            var parent = Path.GetDirectoryName(path) ?? Folder;
            var attributes = result.Attributes ?? (result.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal);
            var entry = new FolderEntry(Path.GetFileName(path), attributes, result.Bytes is { } bytes ? (long)bytes : null,
                result.Modified);
            var row = new FoundRow(entry, parent, parent.Length > below ? parent[below..] : string.Empty);
            _found.Add(row);
            if (!row.IsHiddenOrSystem)
                _ordinary.Add(row);
        }
    }

    private void End(PanelSearchState state, string? problem = null)
    {
        State = state;
        _problem = problem;
        Publish();
    }

    // Each publication is a new list, because the panel's table takes a membership change as a new source.
    private void Publish()
    {
        _shown = _found.ToArray();
        _shownOrdinary = _ordinary.Count == _found.Count ? _shown : _ordinary.ToArray();
        Changed?.Invoke();
    }

    private static string Describe(SearchOpening opening) => (opening as SearchOpening.Unavailable)?.Fallback switch
    {
        SearchFallback.Unsupported unsupported => $"these terms need the index service: {string.Join(", ", unsupported.Predicates)}",
        SearchFallback.Unreadable unreadable => $"{unreadable.Failure.Folder} can’t be read. {unreadable.Failure.Error.Message}",
        _ => "the folder can’t be searched"
    };
}

/// <summary>A search result in a panel. Its folder is the one that holds it, not the panel's folder.</summary>
internal sealed class FoundRow(FolderEntry entry, string folder, string location) : EntryRow(entry, folder)
{
    public override string Location { get; } = location;
}
