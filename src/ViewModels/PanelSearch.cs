using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using Syno.Files;
using Syno.Index;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The entries below a panel's folder that the panel shows instead of the folder: the results of Find in folder, the
/// branch view's every file, or the groups of duplicate files. Find and the branch view add rows in batches while
/// they read; the duplicates arrive when the engine's search ends or stops.
/// </summary>
/// <remarks>
/// Find in folder walks the disk without the index, so it also searches a drive or a share that gozler does not
/// index. The branch view asks the index first and takes its answer only where the index proves that it covers the
/// whole branch; otherwise it walks the disk too.
/// </remarks>
internal sealed class PanelSearch
{
    internal const int RowLimit = 100_000;
    private const string BranchQuery = "file:";
    private static readonly TimeSpan PublishInterval = TimeSpan.FromMilliseconds(250);
    private readonly FileSearch? _files;
    private readonly Func<CancellationToken, Task<Operation<DuplicateProgress, DuplicateReport>?>>? _findDuplicates;
    private readonly ReadCancellation _stop = new();
    private readonly List<EntryRow> _found = [];
    private readonly List<EntryRow> _ordinary = [];
    private readonly HashSet<EntryRow> _held = [];

    // Every path read, taken ones included, so a path that the index and the disk both name, or that an operation
    // took while the walk still runs, never comes back as a row.
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _folders = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<EntryRow> _shown = [];
    private IReadOnlyList<EntryRow> _shownOrdinary = [];
    private RowOrigin _origin;
    private ulong _visited;
    private ulong _unfollowedLinks;
    private FolderReadFailure? _firstFailure;
    private string? _problem;
    private DuplicateProgress _duplicateProgress;
    private DuplicateReport? _duplicateReport;
    private int _duplicateGroups;

    private PanelSearch(string text, string folder, string? returnTo, PanelSearchKind kind, FileSearch? files,
        Func<CancellationToken, Task<Operation<DuplicateProgress, DuplicateReport>?>>? findDuplicates = null)
    {
        Text = text;
        Folder = folder;
        ReturnTo = returnTo;
        Kind = kind;
        _files = files;
        _findDuplicates = findDuplicates;
    }

    /// <summary>Find in folder: the entries whose names match <paramref name="text"/>, read from the disk.</summary>
    internal static PanelSearch Find(string text, string folder, string? returnTo) =>
        new(text, folder, returnTo, PanelSearchKind.Find, new FileSearch(index: null));

    /// <summary>The branch view: every file below <paramref name="folder"/>, folders left out, as in Total Commander.</summary>
    internal static PanelSearch Branch(string folder, string? returnTo, FileSearch files) =>
        new(BranchQuery, folder, returnTo, PanelSearchKind.Branch, files);

    /// <summary>The duplicate files below <paramref name="folder"/>, the copies of one file together, as Total
    /// Commander's Find duplicate files feeds them to a list.</summary>
    /// <param name="start">Starts the engine's search with the stop token; null when file operations can't start.</param>
    internal static PanelSearch Duplicates(string folder, string? returnTo,
        Func<CancellationToken, Task<Operation<DuplicateProgress, DuplicateReport>?>> start) =>
        new(string.Empty, folder, returnTo, PanelSearchKind.Duplicates, files: null, start);

    internal string Text { get; }
    internal PanelSearchKind Kind { get; }
    internal bool IsBranch => Kind == PanelSearchKind.Branch;

    /// <summary>The searched folder, which the panel's path box keeps showing.</summary>
    internal string Folder { get; }

    /// <summary>The name of the folder's entry that had the cursor before the search, where the cursor returns after it.</summary>
    internal string? ReturnTo { get; }
    internal PanelSearchState State { get; private set; }

    /// <summary>Raised on the window's thread, at most every 250 ms while the search reads, once when it ends, and
    /// after each change of the rows.</summary>
    internal event Action? Changed;

    /// <summary>The rows published so far; without hidden and system entries unless the panel shows them.</summary>
    internal IReadOnlyList<EntryRow> Rows(bool showHiddenFiles) => showHiddenFiles ? _shown : _shownOrdinary;

    internal bool Holds(EntryRow row) => _held.Contains(row);

    /// <summary>
    /// Stops the search and keeps the rows read so far. It says so at once, because a read of a slow share
    /// ends only when the share answers.
    /// </summary>
    internal void Stop()
    {
        if (State != PanelSearchState.Searching)
            return;
        _stop.Cancel();
        End(PanelSearchState.Stopped);
    }

    /// <summary>
    /// Takes out the rows of the entries that operations took, so a moved or deleted file leaves the list without a
    /// new search. A row stays out even where its operation later fails; a new search lists it again.
    /// </summary>
    internal void Take(IEnumerable<OperationFolders> started)
    {
        HashSet<string> taken = new(started.SelectMany(static folders => folders.TakenPaths), StringComparer.OrdinalIgnoreCase);
        if (taken.Count == 0 || _found.RemoveAll(row => taken.Contains(Path.Join(row.Folder, row.Name))) == 0)
            return;

        Reindex();
        _ordinary.RemoveAll(row => !_held.Contains(row));
        Publish();
    }

    /// <summary>
    /// Gives a row the name its entry got in its own folder, so the row stays in the list. A renamed folder also
    /// moves the rows below it, so each row keeps the path of its entry.
    /// </summary>
    /// <returns>The renamed row; null when the list no longer holds <paramref name="row"/>.</returns>
    internal EntryRow? Rename(EntryRow row, string name)
    {
        if (!_held.Contains(row))
            return null;
        var renamed = row is DuplicateRow copy
            ? new DuplicateRow(row.Entry with { Name = name }, row.Folder, row.Location, copy.Group)
            : new FoundRow(row.Entry with { Name = name }, row.Folder, row.Location);
        Dictionary<EntryRow, EntryRow> replaced = new() { [row] = renamed };
        if (row.Entry.IsDirectory)
        {
            var before = Path.Join(row.Folder, row.Name);
            var after = Path.Join(row.Folder, name);
            foreach (var below in _found)
            {
                if (!IsWithin(below.Folder, before))
                    continue;
                var folder = after + below.Folder[before.Length..];
                replaced[below] = new FoundRow(below.Entry, folder, LocationOf(folder));
            }
        }
        foreach (var rows in new[] { _found, _ordinary })
        {
            for (var index = 0; index < rows.Count; index++)
            {
                if (replaced.TryGetValue(rows[index], out var replacement))
                    rows[index] = replacement;
            }
        }
        foreach (var replacement in replaced.Values)
            _paths.Add(Path.Join(replacement.Folder, replacement.Name));
        Reindex();
        Publish();
        return renamed;
    }

    private static bool IsWithin(string folder, string path) =>
        folder.StartsWith(path, StringComparison.OrdinalIgnoreCase) && (folder.Length == path.Length || folder[path.Length] == '\\');

    private void Reindex()
    {
        _held.Clear();
        _folders.Clear();
        foreach (var row in _found)
        {
            _held.Add(row);
            _folders.Add(row.Folder);
        }
    }

    /// <summary>Reads until the end, the row limit or <see cref="Stop"/>.</summary>
    internal async Task RunAsync()
    {
        var token = _stop.Token;
        try
        {
            if (_findDuplicates is { } findDuplicates)
            {
                await FindDuplicatesAsync(findDuplicates, token);
                return;
            }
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

            var opening = await _files!.OpenAsync(query, default, cancellationToken: token);
            while (true)
            {
                if (opening is SearchOpening.Filesystem late && token.IsCancellationRequested)
                    await late.Search.DisposeAsync();
                token.ThrowIfCancellationRequested();
                switch (opening)
                {
                    case SearchOpening.Filesystem disk:
                        await WalkAsync(disk, token);
                        return;
                    case SearchOpening.Indexed indexed:
                        if (await ReadIndexAsync(indexed, token) is not { } next)
                            return;
                        opening = next;
                        break;
                    default:
                        End(PanelSearchState.Failed, Describe(opening));
                        return;
                }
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

    private async Task WalkAsync(SearchOpening.Filesystem disk, CancellationToken token)
    {
        await using var walk = disk.Search;
        _origin = disk.Index is IndexOutcome<SearchPage>.Available ? RowOrigin.DiskOutsideIndex : RowOrigin.Disk;
        var page = disk.Page;
        // The first page shows at once; later pages wait for the interval.
        var published = 0L;
        while (true)
        {
            _visited = page.Visited;
            _unfollowedLinks = page.UnfollowedLinks;
            _firstFailure = page.FirstFailure;
            Add(page.Rows);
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

    /// <summary>Reads the index's answer window by window, because a branch can hold millions of files.</summary>
    /// <returns>The answer to go on with when the index no longer answers from its snapshot; null when the read ended.</returns>
    private async Task<SearchOpening?> ReadIndexAsync(SearchOpening.Indexed opening, CancellationToken token)
    {
        var current = opening;
        var published = 0L;
        while (true)
        {
            var page = current.Page;
            if (_origin != RowOrigin.PartialIndex)
                _origin = current is { Fallback: null, CoverageFailure: null } && page.IndexReady &&
                    !page.HasIncompleteCoverage && page.SkippedParts.Count == 0 ? RowOrigin.Index : RowOrigin.PartialIndex;
            Add(page.Rows);
            if (_found.Count >= RowLimit)
            {
                End(PanelSearchState.Limited);
                return null;
            }
            var next = page.Offset + (ulong)page.Rows.Count;
            if (page.Rows.Count == 0 || next >= page.Total)
            {
                End(PanelSearchState.Finished);
                return null;
            }
            if (Stopwatch.GetElapsedTime(published) >= PublishInterval)
            {
                Publish();
                published = Stopwatch.GetTimestamp();
            }
            var read = await _files!.ReadAsync(current, new SearchRange((uint)next, SearchRange.Limit), cancellationToken: token);
            if (read is not SearchOpening.Indexed indexed)
                return read;
            // A new snapshot can order the matches differently, so a window may skip some.
            if (indexed.Page.Snapshot != page.Snapshot)
                _origin = RowOrigin.PartialIndex;
            current = indexed;
        }
    }

    /// <summary>Runs the engine's duplicate search and shows its groups when it ends, the groups found so far when it
    /// stops. Its progress shows in the status line meanwhile.</summary>
    private async Task FindDuplicatesAsync(
        Func<CancellationToken, Task<Operation<DuplicateProgress, DuplicateReport>?>> start, CancellationToken token)
    {
        if (await start(token) is not { } operation)
        {
            End(PanelSearchState.Failed, "file operations aren’t available");
            return;
        }
        var seen = operation.ReadProgress();
        try
        {
            while (!seen.Ended)
            {
                var observed = seen;
                // The engine updates on every read; the window's thread wakes once per interval.
                seen = await Task.Run(async () =>
                {
                    await operation.WaitForProgressAsync(observed, token).ConfigureAwait(false);
                    await Task.Delay(PublishInterval, token).ConfigureAwait(false);
                    return operation.ReadProgress();
                }, token);
                _duplicateProgress = seen.Progress;
                Publish();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The stop token also stops the operation, which reports the groups it confirmed.
        }
        var report = await operation.Completion;
        _duplicateProgress = operation.ReadProgress().Progress;
        _duplicateReport = report;
        _firstFailure = report.FolderFailure;
        var limited = AddGroups(report.Groups);
        End(report.Stopped ? PanelSearchState.Stopped : limited ? PanelSearchState.Limited : PanelSearchState.Finished);
    }

    /// <summary>Adds whole groups, in the report's order, up to the row limit.</summary>
    /// <returns>True when the limit left groups out.</returns>
    private bool AddGroups(ImmutableArray<DuplicateGroup> groups)
    {
        foreach (var group in groups)
        {
            if (_found.Count + group.Files.Length > RowLimit)
                return true;
            _duplicateGroups++;
            foreach (var file in group.Files)
            {
                var parent = Path.GetDirectoryName(file.Path) ?? Folder;
                var entry = new FolderEntry(Path.GetFileName(file.Path), file.Attributes, file.Size, file.Modified);
                var row = new DuplicateRow(entry, parent, LocationOf(parent), _duplicateGroups);
                _paths.Add(file.Path);
                _found.Add(row);
                _held.Add(row);
                _folders.Add(parent);
                if (!row.IsHiddenOrSystem)
                    _ordinary.Add(row);
            }
        }
        return false;
    }

    /// <param name="counts">What the panel's status line counts of the shown rows, such as "120 items · 4.2 GB".</param>
    internal string Describe(string counts)
    {
        if (Kind == PanelSearchKind.Duplicates)
            return DescribeDuplicates(counts);
        List<string> parts = [IsBranch ? DescribeBranch() : DescribeFind()];
        if (State != PanelSearchState.Failed || _found.Count > 0)
            parts.Add(counts);
        if (IsBranch && _folders.Count > 0)
            parts.Add(_folders.Count == 1 ? "in 1 folder" : $"in {_folders.Count:N0} folders");
        if (_firstFailure is { } failure)
            parts.Add($"Some folders couldn’t be read, such as {failure.Folder}");
        if (_unfollowedLinks > 0)
            parts.Add(_unfollowedLinks == 1 ? "1 link not followed" : $"{_unfollowedLinks:N0} links not followed");
        parts.Add(State == PanelSearchState.Searching ? "Esc stops"
            : IsBranch ? "Esc or Ctrl+B shows the folder" : "Esc shows the folder");
        return string.Join(" · ", parts);
    }

    /// <summary>The progress while the search reads; afterwards the groups, and what the groups may lack.</summary>
    private string DescribeDuplicates(string counts)
    {
        var progress = _duplicateProgress;
        List<string> parts = [State switch
        {
            PanelSearchState.Searching when progress is { Candidates: 0, Compared: 0 } =>
                $"Finding duplicates, {progress.Listed:N0} files listed",
            PanelSearchState.Searching =>
                $"Comparing {progress.Compared:N0} of {progress.Candidates:N0} files · {Groups(progress.Groups)} found",
            PanelSearchState.Finished => $"Duplicates: {Groups(_duplicateGroups)}",
            PanelSearchState.Stopped => $"Duplicates, stopped: {Groups(_duplicateGroups)} found",
            PanelSearchState.Limited => $"Duplicates: the first {Groups(_duplicateGroups)} of {_duplicateReport!.Groups.Length:N0}",
            _ => $"Couldn’t find duplicates: {_problem}"
        }];
        if (State != PanelSearchState.Searching && _found.Count > 0)
            parts.Add(counts);
        if (_duplicateReport is { } report)
        {
            if (report.Unread.Length > 0)
                parts.Add(report.Unread.Length == 1 ? "1 file couldn’t be read" : $"{report.Unread.Length:N0} files couldn’t be read");
            if (report.UnknownSizes > 0)
                parts.Add($"{report.UnknownSizes:N0} files left out because the index doesn’t know their size yet");
            if (report.HardLinks > 0)
                parts.Add(report.HardLinks == 1 ? "1 hard link left out" : $"{report.HardLinks:N0} hard links left out");
            if (report.Listing == DuplicateListing.PartialIndex)
                parts.Add("listed from the index, which may miss some files");
        }
        if (_firstFailure is { } failure)
            parts.Add($"Some folders couldn’t be read, such as {failure.Folder}");
        parts.Add(State == PanelSearchState.Searching ? "Esc stops" : "Esc shows the folder");
        return string.Join(" · ", parts);

        static string Groups(int count) => count == 1 ? "1 group" : $"{count:N0} groups";
    }

    private string DescribeFind() => State switch
    {
        PanelSearchState.Searching => $"Searching for “{Text}”, {_visited:N0} entries read",
        PanelSearchState.Finished => $"Results for “{Text}”",
        PanelSearchState.Stopped => $"Results for “{Text}”, stopped",
        PanelSearchState.Limited => $"The first {RowLimit:N0} results for “{Text}”",
        _ => $"Couldn’t search for “{Text}”: {_problem}"
    };

    private string DescribeBranch() => (State, _origin) switch
    {
        (PanelSearchState.Searching, RowOrigin.None) => "Branch view, opening",
        (PanelSearchState.Searching, RowOrigin.Index or RowOrigin.PartialIndex) => "Branch view, reading the index",
        (PanelSearchState.Searching, _) => $"Branch view, reading the disk, {_visited:N0} entries read",
        (PanelSearchState.Finished, RowOrigin.Index) => "Branch view from the index, which covers the whole branch",
        (PanelSearchState.Finished, RowOrigin.PartialIndex) => "Branch view from the index, which may miss some files of the branch",
        (PanelSearchState.Finished, RowOrigin.DiskOutsideIndex) =>
            "Branch view read from the disk, because the index doesn’t cover the whole branch",
        (PanelSearchState.Finished, _) => "Branch view read from the disk",
        (PanelSearchState.Stopped, _) => "Branch view, stopped",
        (PanelSearchState.Limited, _) => $"Branch view of the first {RowLimit:N0} files",
        _ => $"Couldn’t show the branch: {_problem}"
    };

    /// <returns>The folder below the searched folder that <paramref name="parent"/> names; empty for the searched folder.</returns>
    private string LocationOf(string parent)
    {
        var below = Folder.EndsWith('\\') ? Folder.Length : Folder.Length + 1;
        return parent.Length > below ? parent[below..] : string.Empty;
    }

    private void Add(IReadOnlyList<SearchRow> rows)
    {
        foreach (var result in rows)
        {
            if (_found.Count == RowLimit)
                return;
            if (result.Path is not { } path || !_paths.Add(path))
                continue;
            var parent = Path.GetDirectoryName(path) ?? Folder;
            var attributes = result.Attributes ?? (result.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal);
            var entry = new FolderEntry(Path.GetFileName(path), attributes, result.Bytes is { } bytes ? (long)bytes : null,
                result.Modified);
            var row = new FoundRow(entry, parent, LocationOf(parent));
            _found.Add(row);
            _held.Add(row);
            _folders.Add(parent);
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

    /// <summary>Where the rows come from, which the branch view's status line names, so a listing that may miss
    /// files never looks complete.</summary>
    private enum RowOrigin
    {
        None,
        Index,
        PartialIndex,
        Disk,
        DiskOutsideIndex
    }
}

/// <summary>A search result in a panel. Its folder is the one that holds it, not the panel's folder.</summary>
internal class FoundRow(FolderEntry entry, string folder, string location) : EntryRow(entry, folder)
{
    public override string Location { get; } = location;
}

/// <summary>A copy of a file in the results of Find duplicates.</summary>
/// <param name="group">The number of its group of copies, from 1, in the order the groups were found.</param>
internal sealed class DuplicateRow(FolderEntry entry, string folder, string location, int group) : FoundRow(entry, folder, location)
{
    public int Group { get; } = group;
    public override int GroupOrder => Group;
}
