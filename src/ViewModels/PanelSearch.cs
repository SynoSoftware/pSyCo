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
/// branch view's every file, or the groups of duplicate files. Each adds rows in batches while it reads; a group of
/// duplicates arrives whole once the engine confirms it.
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
    // The created date comes with the directory record of a disk walk, so asking for it adds no read.
    private const SearchFields Fields = SearchFields.Basic | SearchFields.DateCreated;
    private readonly FileSearch? _files;
    private readonly Func<CancellationToken, Task<DuplicateFinding?>>? _findDuplicates;
    private readonly ReadCancellation _stop = new();
    // Every row read, taken ones included, in the order read, so a row that comes back stands in its place.
    private readonly List<EntryRow> _found = [];
    private readonly List<EntryRow> _ordinary = [];
    // The rows the list shows: the rows read, without the taken ones.
    private readonly HashSet<EntryRow> _held = [];
    // The rows a Move or Delete took, by its operation. A row whose entry the ended operation left comes back.
    private readonly Dictionary<EntryRow, OperationId> _taken = [];

    // Every path read, taken ones included, so a path that the index and the disk both name, or that an operation
    // took while the walk still runs, never comes back as a row.
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _folders = new(StringComparer.OrdinalIgnoreCase);
    // Every folder that holds a row read, and each folder above it, so an operation that took a folder above no row
    // costs a lookup instead of a pass over the rows.
    private readonly HashSet<string> _branches = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<EntryRow> _shown = [];
    private IReadOnlyList<EntryRow> _shownOrdinary = [];
    private RowOrigin _origin;
    private ulong _visited;
    private ulong _unfollowedLinks;
    private FolderReadFailure? _firstFailure;
    private Problem? _problem;
    private bool _rowsChanged;
    private DuplicateProgress _duplicateProgress;
    private DuplicateReport? _duplicateReport;
    // Groups read from the engine, and of those the groups shown; the row limit stops the second count.
    private int _readGroups;
    private int _duplicateGroups;
    private bool _groupsLimited;

    private PanelSearch(string text, string folder, string? returnTo, PanelSearchKind kind, FileSearch? files,
        Func<CancellationToken, Task<DuplicateFinding?>>? findDuplicates = null)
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

    /// <summary>The duplicate files below <paramref name="folders"/>, the copies of one file together, as Total
    /// Commander's Find duplicate files feeds them to a list. The rows name their folders from the deepest folder
    /// that holds every one of <paramref name="folders"/>.</summary>
    /// <param name="start">Starts the engine's search with the stop token; null when file operations can't start.</param>
    internal static PanelSearch Duplicates(IReadOnlyList<string> folders, string? returnTo,
        Func<CancellationToken, Task<DuplicateFinding?>> start) =>
        new(string.Empty, SourceFolder.CommonFolder(folders.Select(static folder => Path.TrimEndingDirectorySeparator(folder))), returnTo,
            PanelSearchKind.Duplicates, files: null, start);

    internal string Text { get; }
    internal PanelSearchKind Kind { get; }
    internal bool IsBranch => Kind == PanelSearchKind.Branch;

    /// <summary>The searched folder, which the panel's path box keeps showing.</summary>
    internal string Folder { get; }

    /// <summary>The name of the folder's entry that had the cursor before the search, where the cursor returns after it.</summary>
    internal string? ReturnTo { get; }
    internal PanelSearchState State { get; private set; }

    /// <summary>Raised on the window's thread, at most every 250 ms while the search reads, once when it ends, and
    /// after each change of the rows. The argument is true when the rows changed; otherwise only the state or the
    /// progress did, and <see cref="Rows"/> returns the lists it returned before.</summary>
    internal event Action<bool>? Changed;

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
    /// Takes out the rows of the entries that operations took, and the rows below a taken folder, so a moved or deleted
    /// file leaves the list without a new search, whichever panel or page started the operation. When an operation ends,
    /// <see cref="ReturnLeftAsync"/> shows again, in its place, each row whose entry it left where it was.
    /// </summary>
    internal void Take(IEnumerable<OperationFolders> started)
    {
        var takenBefore = _taken.Count;
        List<OperationActivity> ended = [];
        foreach (var folders in started)
        {
            if (folders.Taken is not { } taken || !Reaches(taken))
                continue;
            TakeRows(taken, folders.Activity.Id);
            // An operation can end before its rows are taken, and then its end has passed without returning any.
            if (folders.Activity.HasEnded)
                ended.Add(folders.Activity);
        }
        if (_taken.Count == takenBefore)
            return;

        Reindex();
        _rowsChanged = true;
        Publish();
        foreach (var activity in ended)
            _ = Work.ObserveAsync(ReturnLeftAsync(activity.Id));
    }

    /// <returns>True when a shown row lies in a folder that <paramref name="taken"/> took from, or a row read lies below
    /// a folder that it took a folder from.</returns>
    private bool Reaches(TakenEntries taken)
    {
        foreach (var source in taken.Folders)
        {
            if (_folders.Contains(source.Folder.Path) ||
                _branches.Contains(source.Folder.Path) && source.Entries.Any(static entry => entry.IsDirectory))
                return true;
        }
        return false;
    }

    /// <summary>Takes each shown row whose entry <paramref name="operation"/> took, or whose folder it took or lies below
    /// one it took. Rows are compared by folder and name, so the pass builds no path per row.</summary>
    private void TakeRows(TakenEntries taken, OperationId operation)
    {
        Dictionary<string, HashSet<string>> names = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> takenFolders = new(StringComparer.OrdinalIgnoreCase);
        foreach (var source in taken.Folders)
        {
            if (!names.TryGetValue(source.Folder.Path, out var named))
                names[source.Folder.Path] = named = new(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in source.Entries)
            {
                named.Add(entry.Name);
                if (entry.IsDirectory)
                    takenFolders.Add(Path.Join(source.Folder.Path, entry.Name));
            }
        }
        var folderLookup = takenFolders.GetAlternateLookup<ReadOnlySpan<char>>();
        // A path shorter than every taken folder lies above them all, so the walk up from a row's folder stops there.
        var shortest = takenFolders.Count == 0 ? int.MaxValue : takenFolders.Min(static path => path.Length);

        // Rows are read folder by folder, so the folder's answer is kept for the rows after it.
        string? folder = null;
        HashSet<string>? folderNames = null;
        var isBelowTaken = false;
        foreach (var row in _found)
        {
            if (!_held.Contains(row))
                continue;
            if (!string.Equals(row.Folder, folder, StringComparison.Ordinal))
            {
                folder = row.Folder;
                folderNames = names.GetValueOrDefault(folder);
                isBelowTaken = IsTakenOrBelow(folder);
            }
            if (isBelowTaken || folderNames is not null && folderNames.Contains(row.Name))
                _taken[row] = operation;
        }

        bool IsTakenOrBelow(ReadOnlySpan<char> path)
        {
            for (; path.Length >= shortest; path = Path.GetDirectoryName(path))
            {
                if (folderLookup.Contains(path))
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Shows again, each in its place, the rows that <paramref name="operation"/> took and whose entries are still where
    /// they were once it ended: the entries a Move or Delete refused, skipped or did not reach when stopped. The disk
    /// answers for every kind of operation and outcome alike; it is read once for each such row, off the window's thread.
    /// </summary>
    internal async Task ReturnLeftAsync(OperationId operation)
    {
        EntryRow[] rows = [.. _taken.Where(item => item.Value == operation).Select(static item => item.Key)];
        if (rows.Length == 0)
            return;
        var left = await Task.Run(() => Array.FindAll(rows, static row => Path.Exists(Path.Join(row.Folder, row.Name))));
        var returned = false;
        foreach (var row in left)
        {
            // A rename while the disk was read can have replaced the row.
            if (_taken.TryGetValue(row, out var taker) && taker == operation)
                returned |= _taken.Remove(row);
        }
        if (!returned)
            return;
        Reindex();
        _rowsChanged = true;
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
        return Relocate([new RenamedPath(Path.Join(row.Folder, row.Name), Path.Join(row.Folder, name), row.Entry.IsDirectory)])
            .GetValueOrDefault(row, row);
    }

    /// <summary>
    /// Gives the rows the names their entries have after a Multi-Rename batch or its Undo, so each row keeps naming its
    /// own entry, also through a swap and a name the batch left behind. A row whose entry was not renamed is left alone.
    /// </summary>
    /// <param name="renames">Each rename on the disk, in the order it was made.</param>
    internal void Rename(IEnumerable<RenamedPath> renames) => Relocate([.. renames]);

    /// <summary>Follows each row through the renames in the order they were made, as the disk saw them, and publishes the
    /// rows once.</summary>
    /// <returns>Each moved row and the row that replaced it.</returns>
    private Dictionary<EntryRow, EntryRow> Relocate(IReadOnlyList<RenamedPath> renames)
    {
        // Only a row in the folder of a renamed entry, or below a renamed folder, can move, so only those rows get a path.
        HashSet<string> parents = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> folders = new(StringComparer.OrdinalIgnoreCase);
        foreach (var rename in renames)
        {
            parents.Add(Path.GetDirectoryName(rename.From) ?? rename.From);
            if (rename.IsDirectory)
                folders.Add(rename.From);
        }
        var renamedFolders = folders.GetAlternateLookup<ReadOnlySpan<char>>();
        Dictionary<EntryRow, string> before = [];
        // Each reached row by the path its entry has as the renames go by.
        Dictionary<string, EntryRow> current = new(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _found)
        {
            if (!parents.Contains(row.Folder) && (folders.Count == 0 || !IsBelowRenamed(row.Folder)))
                continue;
            var path = Path.Join(row.Folder, row.Name);
            before[row] = path;
            current[path] = row;
        }
        foreach (var rename in renames)
        {
            if (current.Remove(rename.From, out var renamed))
                current[rename.To] = renamed;
            if (!rename.IsDirectory)
                continue;
            var prefix = rename.From + '\\';
            foreach (var path in current.Keys.Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                current.Remove(path, out var below);
                current[rename.To + path[rename.From.Length..]] = below!;
            }
        }

        Dictionary<EntryRow, EntryRow> replaced = [];
        foreach (var (after, row) in current)
        {
            if (string.Equals(after, before[row], StringComparison.Ordinal))
                continue;
            var folder = Path.GetDirectoryName(after) ?? row.Folder;
            var entry = row.Entry with { Name = Path.GetFileName(after) };
            replaced[row] = row is DuplicateRow copy
                ? new DuplicateRow(entry, folder, LocationOf(folder), copy.Group)
                : new FoundRow(entry, folder, LocationOf(folder));
            _paths.Add(after);
            AddBranch(folder);
        }
        if (replaced.Count == 0)
            return replaced;

        foreach (var rows in new[] { _found, _ordinary })
        {
            for (var index = 0; index < rows.Count; index++)
            {
                if (replaced.TryGetValue(rows[index], out var replacement))
                    rows[index] = replacement;
            }
        }
        foreach (var (row, replacement) in replaced)
        {
            if (_taken.Remove(row, out var operation))
                _taken[replacement] = operation;
        }
        Reindex();
        _rowsChanged = true;
        Publish();
        return replaced;

        // The folder or a folder above it was renamed; read without a new string.
        bool IsBelowRenamed(string folder)
        {
            ReadOnlySpan<char> path = folder;
            while (!renamedFolders.Contains(path))
            {
                var end = path.LastIndexOf('\\');
                if (end <= 0)
                    return false;
                path = path[..end];
            }
            return true;
        }
    }

    private void Reindex()
    {
        _held.Clear();
        _folders.Clear();
        foreach (var row in _found)
        {
            if (_taken.ContainsKey(row))
                continue;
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
                End(PanelSearchState.Failed, new Problem.Syntax(error.Column, error.Message));
                return;
            }

            var opening = await _files!.OpenAsync(query, default, fields: Fields, cancellationToken: token);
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
                        End(PanelSearchState.Failed, ProblemOf(opening));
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
            End(PanelSearchState.Failed, new Problem.Failed(error.Message));
        }
        finally
        {
            // An unexpected failure still ends the search, so the panel never says it is searching when it is not.
            if (State == PanelSearchState.Searching)
                End(PanelSearchState.Failed, new Problem.Unexpected());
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
            var read = await _files!.ReadAsync(current, new SearchRange((uint)next, SearchRange.Limit), fields: Fields,
                cancellationToken: token);
            if (read is not SearchOpening.Indexed indexed)
                return read;
            // A new snapshot can order the matches differently, so a window may skip some.
            if (indexed.Page.Snapshot != page.Snapshot)
                _origin = RowOrigin.PartialIndex;
            current = indexed;
        }
    }

    /// <summary>Runs the engine's duplicate search and shows each group the engine confirms, at most once per interval,
    /// with the search's progress in the status line. A stop keeps the groups confirmed so far.</summary>
    /// <remarks>Groups are numbered in the order they arrive and only ever added, so a shown group keeps its number and
    /// its place: a new group sorts after it in group order.</remarks>
    private async Task FindDuplicatesAsync(Func<CancellationToken, Task<DuplicateFinding?>> start, CancellationToken token)
    {
        if (await start(token) is not { } finding)
        {
            End(PanelSearchState.Failed, new Problem.NoOperations());
            return;
        }
        var seen = finding.ReadProgress();
        try
        {
            while (!seen.Ended)
            {
                var observed = seen;
                // The engine updates on every read; the window's thread wakes once per interval.
                seen = await Task.Run(async () =>
                {
                    await finding.WaitForProgressAsync(observed, token).ConfigureAwait(false);
                    await Task.Delay(PublishInterval, token).ConfigureAwait(false);
                    return finding.ReadProgress();
                }, token);
                _duplicateProgress = seen.Progress;
                AddGroups(finding.ReadGroups(_readGroups));
                Publish();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The stop token also stops the operation, which keeps the groups it confirmed.
        }
        var report = await finding.Completion;
        _duplicateProgress = finding.ReadProgress().Progress;
        _duplicateReport = report;
        _firstFailure = report.FolderFailure;
        AddGroups(finding.ReadGroups(_readGroups));
        End(report.Stopped ? PanelSearchState.Stopped : _groupsLimited ? PanelSearchState.Limited : PanelSearchState.Finished);
    }

    /// <summary>Adds the groups the engine confirmed since the last read, whole, until the first group that the row
    /// limit leaves out; no later group follows it, so the shown groups stay the first ones found.</summary>
    private void AddGroups(ImmutableArray<DuplicateGroup> groups)
    {
        _readGroups += groups.Length;
        foreach (var group in groups)
        {
            if (_groupsLimited || _found.Count + group.Files.Length > RowLimit)
            {
                _groupsLimited = true;
                return;
            }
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
                AddBranch(parent);
                if (!row.IsHiddenOrSystem)
                    _ordinary.Add(row);
            }
            _rowsChanged = true;
        }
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
            parts.Add(Strings.FormatCount("panel", "in_folders", _folders.Count));
        if (_firstFailure is { } failure)
            parts.Add(Strings.Format("panel", "unread_folders", failure.Folder));
        if (_unfollowedLinks > 0)
            parts.Add(Strings.FormatCount("panel", "unfollowed_links", (long)_unfollowedLinks));
        parts.Add(State == PanelSearchState.Searching ? Strings.Get("panel", "esc_stops")
            : IsBranch ? Strings.Get("panel", "esc_shows_folder_branch") : Strings.Get("panel", "esc_shows_folder"));
        return string.Join(Strings.Get("panel", "separator"), parts);
    }

    /// <summary>The progress while the search reads, with the groups shown so far, which more may join; afterwards the
    /// groups, and what the groups may lack.</summary>
    private string DescribeDuplicates(string counts)
    {
        var progress = _duplicateProgress;
        List<string> parts = [State switch
        {
            PanelSearchState.Searching when progress is { Candidates: 0, Compared: 0 } =>
                Strings.Format("panel", "duplicates_listing", progress.Listed),
            PanelSearchState.Searching =>
                Strings.FormatCount("panel", "duplicates_so_far", progress.Groups, progress.Compared, progress.Candidates),
            PanelSearchState.Finished => Strings.FormatCount("panel", "duplicates_found", _duplicateGroups),
            PanelSearchState.Stopped => Strings.FormatCount("panel", "duplicates_stopped", _duplicateGroups),
            PanelSearchState.Limited =>
                Strings.FormatCount("panel", "duplicates_limited", _duplicateGroups, _duplicateReport!.Groups.Length),
            _ => Strings.Format("panel", "duplicates_failed", ProblemText())
        }];
        if (_found.Count > 0)
            parts.Add(counts);
        if (_duplicateReport is { } report)
        {
            if (report.Unread.Length > 0)
                parts.Add(Strings.FormatCount("panel", "unread_files", report.Unread.Length));
            if (report.UnknownSizes > 0)
                parts.Add(Strings.Format("panel", "unknown_sizes", report.UnknownSizes));
            if (report.HardLinks > 0)
                parts.Add(Strings.FormatCount("panel", "hard_links", report.HardLinks));
            if (report.Listing == DuplicateListing.PartialIndex)
                parts.Add(Strings.Get("panel", "partial_index"));
        }
        if (_firstFailure is { } failure)
            parts.Add(Strings.Format("panel", "unread_folders", failure.Folder));
        parts.Add(State == PanelSearchState.Searching ? Strings.Get("panel", "esc_stops") : Strings.Get("panel", "esc_shows_folder"));
        return string.Join(Strings.Get("panel", "separator"), parts);
    }

    private string DescribeFind() => State switch
    {
        PanelSearchState.Searching => Strings.Format("panel", "find_searching", Text, _visited),
        PanelSearchState.Finished => Strings.Format("panel", "find_results", Text),
        PanelSearchState.Stopped => Strings.Format("panel", "find_stopped", Text),
        PanelSearchState.Limited => Strings.Format("panel", "find_limited", RowLimit, Text),
        _ => Strings.Format("panel", "find_failed", Text, ProblemText())
    };

    private string DescribeBranch() => (State, _origin) switch
    {
        (PanelSearchState.Searching, RowOrigin.None) => Strings.Get("panel", "branch_opening"),
        (PanelSearchState.Searching, RowOrigin.Index or RowOrigin.PartialIndex) => Strings.Get("panel", "branch_reading_index"),
        (PanelSearchState.Searching, _) => Strings.Format("panel", "branch_reading_disk", _visited),
        (PanelSearchState.Finished, RowOrigin.Index) => Strings.Get("panel", "branch_from_index"),
        (PanelSearchState.Finished, RowOrigin.PartialIndex) => Strings.Get("panel", "branch_from_partial_index"),
        (PanelSearchState.Finished, RowOrigin.DiskOutsideIndex) => Strings.Get("panel", "branch_from_disk_outside_index"),
        (PanelSearchState.Finished, _) => Strings.Get("panel", "branch_from_disk"),
        (PanelSearchState.Stopped, _) => Strings.Get("panel", "branch_stopped"),
        (PanelSearchState.Limited, _) => Strings.Format("panel", "branch_limited", RowLimit),
        _ => Strings.Format("panel", "branch_failed", ProblemText())
    };

    private string ProblemText() => _problem switch
    {
        Problem.Syntax syntax => Strings.Format("panel", "problem_syntax", syntax.Column, syntax.Detail),
        Problem.NeedsIndex needs => Strings.Format("panel", "problem_needs_index", needs.Terms),
        Problem.Unreadable unreadable => Strings.Format("panel", "problem_unreadable", unreadable.Folder, unreadable.Detail),
        Problem.NotSearchable => Strings.Get("panel", "problem_not_searchable"),
        Problem.Unexpected => Strings.Get("panel", "problem_unexpected"),
        Problem.NoOperations => Strings.Get("panel", "problem_no_operations"),
        Problem.Failed failed => failed.Detail,
        _ => string.Empty
    };

    /// <returns>The folder below the searched folder that <paramref name="parent"/> names; empty for the searched folder,
    /// and the whole path of a folder outside it, as another drive of a duplicate search is.</returns>
    private string LocationOf(string parent)
    {
        if (!parent.StartsWith(Folder, StringComparison.OrdinalIgnoreCase))
            return parent;
        if (parent.Length == Folder.Length)
            return string.Empty;
        if (Folder.EndsWith('\\'))
            return parent[Folder.Length..];
        return parent[Folder.Length] == '\\' ? parent[(Folder.Length + 1)..] : parent;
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
                result.Modified, Created: result.Details?.Created);
            var row = new FoundRow(entry, parent, LocationOf(parent));
            _found.Add(row);
            _held.Add(row);
            _folders.Add(parent);
            AddBranch(parent);
            if (!row.IsHiddenOrSystem)
                _ordinary.Add(row);
            _rowsChanged = true;
        }
    }

    /// <summary>Adds <paramref name="folder"/> and each folder above it to <see cref="_branches"/>; the walk up stops at
    /// the first folder already there.</summary>
    private void AddBranch(string folder)
    {
        if (!_branches.Add(folder))
            return;
        var lookup = _branches.GetAlternateLookup<ReadOnlySpan<char>>();
        var parent = Path.GetDirectoryName(folder.AsSpan());
        while (!parent.IsEmpty && lookup.Add(parent))
            parent = Path.GetDirectoryName(parent);
    }

    private void End(PanelSearchState state, Problem? problem = null)
    {
        State = state;
        _problem = problem;
        Publish();
    }

    // A publication with new rows is a new list, because the panel's table takes a membership change as a new source.
    // One with only new progress copies nothing, so a long comparison costs no work per row while it reads.
    private void Publish()
    {
        var rowsChanged = _rowsChanged;
        if (rowsChanged)
        {
            _shown = _taken.Count == 0 ? _found.ToArray() : [.. _found.Where(_held.Contains)];
            _shownOrdinary = _ordinary.Count == _found.Count ? _shown
                : _taken.Count == 0 ? _ordinary.ToArray() : [.. _ordinary.Where(_held.Contains)];
            _rowsChanged = false;
        }
        Changed?.Invoke(rowsChanged);
    }

    private static Problem ProblemOf(SearchOpening opening) => (opening as SearchOpening.Unavailable)?.Fallback switch
    {
        // The terms are search syntax, which stays English.
        SearchFallback.Unsupported unsupported => new Problem.NeedsIndex(string.Join(", ", unsupported.Predicates)),
        SearchFallback.Unreadable unreadable => new Problem.Unreadable(unreadable.Failure.Folder, unreadable.Failure.Error.Message),
        _ => new Problem.NotSearchable()
    };

    /// <summary>Why a search failed, kept as facts so the status line words it in the current language.</summary>
    private abstract record Problem
    {
        internal sealed record Syntax(int Column, string Detail) : Problem;
        internal sealed record NeedsIndex(string Terms) : Problem;
        internal sealed record Unreadable(string Folder, string Detail) : Problem;
        internal sealed record NotSearchable : Problem;
        internal sealed record Unexpected : Problem;
        internal sealed record NoOperations : Problem;

        /// <param name="Detail">Windows' message, shown as it is.</param>
        internal sealed record Failed(string Detail) : Problem;
    }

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
