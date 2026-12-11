using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

internal sealed record EntryNamePrompt(EntryNameAction Action, string Parent, FolderEntry? Source);

public sealed class Tab(Engine engine, string path, ImmutableArray<string> recent, Func<bool> showHiddenFiles)
    : INotifyPropertyChanged, IInspectorSource
{
    private static readonly TimeSpan ChangeDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan VisibleRefresh = TimeSpan.FromSeconds(3);
    private const int SizeBatch = 128;
    private const int HistoryLimit = 50;
    private ReadCancellation? _request;
    private Visit? _visit;
    private Operations? _operations;
    private ImmutableDictionary<OperationId, EndedWork> _ended = ImmutableDictionary<OperationId, EndedWork>.Empty;
    private long _operationVersion;
    private EntryRow? _current;
    private IReadOnlyList<object> _marks = [];
    private IReadOnlyList<string> _visibleFolders = [];
    private RowFilter? _filter;
    private IReadOnlyList<EntryRow>? _shown;
    private PanelSearch? _search;
    private SavedMarks? _restorable;
    private QuickSearch? _quickSearch;
    private string? _listingMessage;
    private string? _editMessage;
    private string? _sizeMessage;
    private bool _isClosed;
    private int _freeSpaceRead;
    // The visit whose folder watch stopped when the tab became inactive; its rows show until a new read is accepted.
    private Visit? _unwatched;

    public string Path { get; private set; } = path;
    /// <summary>
    /// The rows the panel shows: the folder's listing, or the results of <see cref="Search"/>, without the entries
    /// <see cref="Filter"/> hides.
    /// </summary>
    public IReadOnlyList<EntryRow> Rows => _shown ?? Listed;
    private IReadOnlyList<EntryRow> Listed => ListedFor(showHiddenFiles());
    internal RowFilter? Filter => _filter;
    internal int HiddenCount => _shown is null ? 0 : Listed.Count - _shown.Count;
    internal EntrySort? Sort { get; set; }

    /// <summary>The order kept across restarts and given to a new tab. Group order belongs to the results of Find duplicates, so it is not kept.</summary>
    internal EntrySort? SavedSort => Sort is { Column: EntryColumn.Group } ? null : Sort;
    internal PanelColumns? Columns { get; set; }

    /// <summary>
    /// The search whose rows the panel shows instead of its folder, Find in folder's results or the branch view; null
    /// while it shows the folder. Its rows lie in other folders, so the commands act on them by their full paths.
    /// </summary>
    internal PanelSearch? Search => _search;
    internal QuickSearch QuickSearch => _quickSearch ??= new(this);
    public string? Message => _editMessage ?? _sizeMessage ?? _listingMessage;
    internal ImmutableArray<string> Recent { get; private set; } = recent;
    internal ImmutableArray<string> History { get; private set; } = [];
    internal int HistoryIndex { get; private set; } = -1;
    internal bool CanGoBack => HistoryIndex > 0;
    internal bool CanGoForward => HistoryIndex + 1 < History.Length;
    internal bool HasFolder => _visit is not null;

    /// <summary>The bytes free on the folder's volume as last read; null while Windows has not said.</summary>
    internal ulong? FreeBytes { get; private set; }
    internal bool IsMeasuring => _visit?.Measurement is not null;
    internal bool CanCompare => _search is null &&
        _visit is { IsAvailable: true, Folder.Listing.Completeness: ListingCompleteness.Complete };
    internal bool HasSelection => (_search is not null || _visit is { IsAvailable: true }) && (_marks.Count != 0 || Current is not null);
    internal bool HasMarks => _marks.Count != 0;

    /// <summary>The marked rows as the listing last published them.</summary>
    internal IReadOnlyList<object> Marks => _marks;
    internal EntryRow? Current => _current is { } row && CanAddress(row) ? row : null;
    EntryRow? IInspectorSource.Current => Current;
    IReadOnlyList<object> IInspectorSource.Marks => Marks;
    bool IInspectorSource.IsInArchive => Archive is not null;
    string IInspectorSource.DescribeMarks(IReadOnlyList<object> marks) => PanelSummary.Describe(PanelSummary.Tally.Of(marks), default);
    internal string? Parent => _visit is null ? null : System.IO.Path.GetDirectoryName(Path);
    internal string? Root => _visit is null ? null : System.IO.Path.GetPathRoot(Path);

    /// <summary>The name the person gave the tab; null shows its folder's name.</summary>
    internal string? Name { get; private set; }

    /// <summary>
    /// Whether the tab is locked, as Total Commander's "Lock this tab": it does not close, and a move to another folder
    /// opens that folder in a new tab instead.
    /// </summary>
    internal bool IsLocked { get; private set; }

    /// <summary>Opens a new tab beside this locked tab for the folder that a move asks for; the commander supplies it.</summary>
    internal Func<Tab, string, Tab>? OpenBeside { get; init; }

    internal void SetName(string? name)
    {
        if (name == Name)
            return;
        Name = name;
        PropertyChanged?.Invoke(this, new(nameof(Name)));
    }

    internal void SetLocked(bool locked)
    {
        if (locked == IsLocked)
            return;
        IsLocked = locked;
        PropertyChanged?.Invoke(this, new(nameof(IsLocked)));
    }

    /// <summary>The new tab that takes a move to another folder from this locked tab; null when the move stays here.</summary>
    private Tab? Redirect(FolderLocation place)
    {
        if (!IsLocked || _visit is null || _isClosed || OpenBeside is not { } open)
            return null;
        // A relative path, as the command line's cd gives, is always another folder or the same one; a new tab is harmless.
        var path = System.IO.Path.IsPathFullyQualified(place.Path) ? place.Path : null;
        if (path is not null && string.Equals(System.IO.Path.TrimEndingDirectorySeparator(path),
                System.IO.Path.TrimEndingDirectorySeparator(Path), StringComparison.OrdinalIgnoreCase))
            return null;
        return open(this, path ?? Path);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    internal event EventHandler? HistoryChanged;
    internal event EventHandler<IReadOnlyList<EntryRow>>? SizesChanged;
    internal event EventHandler<EntryRow>? RevealRequested;
    internal event EventHandler<IReadOnlyList<EntryRow>>? MarksRequested;
    /// <summary>The panel's table is to sort as asked; the table then sets <see cref="Sort"/>.</summary>
    internal event EventHandler<EntrySort>? SortRequested;

    internal Task<bool> NavigateAsync(string requested, string? relativeTo = null) =>
        NavigateAsync(new FolderLocation(requested, relativeTo), historyIndex: null);

    internal Task GoToHistoryAsync(int index) => index >= 0 && index < History.Length && index != HistoryIndex
        ? NavigateAsync(new FolderLocation(History[index]), index) : Task.CompletedTask;

    /// <summary>Goes to the parent folder; from search results, shows the searched folder again.</summary>
    internal Task UpAsync()
    {
        if (_search is not null)
        {
            EndSearch();
            return Task.CompletedTask;
        }
        return Parent is { Length: > 0 } parent ? NavigateAsync(parent) : Task.CompletedTask;
    }

    /// <summary>Opens the folder that holds <paramref name="path"/> with the cursor on the entry.</summary>
    /// <returns>False when the folder could not be opened.</returns>
    internal async Task<bool> ShowEntryAsync(string path)
    {
        if (System.IO.Path.GetDirectoryName(path) is not { } folder)
            return await NavigateAsync(path);
        if (Redirect(new FolderLocation(folder)) is { } beside)
            return await beside.ShowEntryAsync(path);
        if (!await NavigateAsync(folder))
            return false;
        if (_visit is { } visit)
        {
            visit.Reveal = new(System.IO.Path.GetFileName(path));
            if (!TryReveal(visit))
                visit.Reveal = null;
        }
        return true;
    }

    /// <summary>Opens a folder in this tab, or a file with its program, as Enter does in Total Commander.</summary>
    internal async Task OpenAsync(EntryRow row)
    {
        if (_search is { } search)
        {
            await OpenResultAsync(search, row);
            return;
        }
        if (ChildPath(row) is { } folder)
        {
            await NavigateAsync(folder);
            return;
        }
        if (_visit is not { } visit || !CanAddress(row))
            return;
        if (visit.Folder.Archive is { } archive)
        {
            await OpenArchiveFileAsync(visit, archive, row);
            return;
        }
        if (ArchiveNames.Opens(row.Name))
        {
            await NavigateAsync(new FolderLocation(System.IO.Path.Combine(Path, row.Name)) { OpensArchive = ArchiveRequest.ByExtension },
                historyIndex: null);
            return;
        }

        SetStatus(ref _editMessage, null);
        var error = await ShellOpen.OpenAsync(System.IO.Path.Combine(Path, row.Name), Path);
        if (_visit != visit)
            return;
        SetStatus(ref _editMessage, ShellOpen.Describe(error, row.Name));
    }

    /// <summary>Opens a file of the folder as an archive by its content, whatever its extension, as Ctrl+PgDn does in Total
    /// Commander. A folder, a result or a file inside an archive opens as Enter opens it.</summary>
    internal async Task OpenAsArchiveAsync(EntryRow row)
    {
        if (_search is not null || row.Entry.IsDirectory || _visit is not { Folder.Archive: null } || !CanAddress(row))
        {
            await OpenAsync(row);
            return;
        }
        await NavigateAsync(new FolderLocation(System.IO.Path.Combine(Path, row.Name)) { OpensArchive = ArchiveRequest.ByContent },
            historyIndex: null);
    }

    /// <summary>The archive the panel shows a folder of; null for a folder on disk.</summary>
    internal OpenedArchive? Archive => _visit?.Folder.Archive;

    /// <summary>The subfolders of <paramref name="folder"/>, a folder of <see cref="Path"/>, as the panel shows them.</summary>
    /// <returns>Null when the folder cannot be read.</returns>
    internal Task<SubfolderNames?> ReadSubfoldersAsync(string folder, int limit, CancellationToken cancellationToken) =>
        engine.ReadSubfoldersAsync(folder, Archive, showHiddenFiles(), limit, cancellationToken);

    /// <summary>
    /// Writes a file of the archive into the view folder and opens that copy with its program, as Total Commander does.
    /// The copy stays until pSyCo next starts, because the program may still read it.
    /// </summary>
    private async Task OpenArchiveFileAsync(Visit visit, OpenedArchive archive, EntryRow row)
    {
        if (engine.ViewFolder is not { } viewFolder)
            return;
        SetStatus(ref _editMessage, $"Unpacking “{row.Name}”…");
        string? message;
        try
        {
            var copy = await archive.ExtractForViewAsync(System.IO.Path.Join(visit.Folder.ArchiveFolder, row.Name), viewFolder,
                cancellationToken: visit.Stop.Token);
            if (_visit != visit)
                return;
            if (copy.File is { } file)
                message = ShellOpen.Describe(await ShellOpen.OpenAsync(file, System.IO.Path.GetDirectoryName(file)!), row.Name);
            else
                message = copy.Report.Items is [{ Outcome: ExtractOutcome.Damaged }]
                    ? $"“{row.Name}” is damaged in the archive." : $"Couldn’t unpack “{row.Name}”.";
        }
        catch (OperationCanceledException) when (visit.Stop.Token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            message = $"Couldn’t unpack “{row.Name}”: {error.Message}";
        }
        if (_visit == visit)
            SetStatus(ref _editMessage, message);
    }

    /// <summary>A folder result shows that folder, which ends the search; a file result opens as Windows opens it.</summary>
    private async Task OpenResultAsync(PanelSearch search, EntryRow row)
    {
        if (!search.Holds(row))
            return;
        var path = System.IO.Path.Join(row.Folder, row.Name);
        if (row.Entry.IsDirectory)
        {
            await NavigateAsync(path);
            return;
        }
        SetStatus(ref _editMessage, null);
        var error = await ShellOpen.OpenAsync(path, row.Folder);
        if (_search != search)
            return;
        SetStatus(ref _editMessage, ShellOpen.Describe(error, row.Name));
    }

    /// <summary>
    /// Shows the entries below the panel's folder whose names match <paramref name="text"/>, read from the disk
    /// while the panel shows them. A new search replaces the one before.
    /// </summary>
    internal Task FindAsync(string text) =>
        _visit is null || _isClosed ? Task.CompletedTask : ShowAsync(PanelSearch.Find(text, Path, ReturnTo()));

    /// <summary>Shows the groups of duplicate files below <paramref name="folder"/> in place of the panel's folder. A new
    /// search replaces the one before.</summary>
    /// <param name="start">Starts the engine's search with the stop token; null when file operations can't start.</param>
    internal Task FindDuplicatesAsync(string folder,
        Func<CancellationToken, Task<Operation<DuplicateProgress, DuplicateReport>?>> start) =>
        _visit is null || _isClosed ? Task.CompletedTask : ShowAsync(PanelSearch.Duplicates(folder, ReturnTo(), start));

    /// <summary>
    /// Shows every file below the panel's folder, Total Commander's branch view; in the branch view, shows a folder
    /// again. With the cursor on a file, that is the file's own folder with the file under the cursor, as in Total
    /// Commander.
    /// </summary>
    internal Task ToggleBranchAsync()
    {
        if (_search is { IsBranch: true })
        {
            if (Current is not { } row)
            {
                EndSearch();
                return Task.CompletedTask;
            }
            return ShowEntryAsync(System.IO.Path.Join(row.Folder, row.Name));
        }
        return _visit is null || _isClosed ? Task.CompletedTask
            : ShowAsync(PanelSearch.Branch(Path, ReturnTo(), engine.Search));
    }

    /// <summary>The entry of the folder where the cursor returns when the panel shows its folder again.</summary>
    private string? ReturnTo() => _search is { } previous ? previous.ReturnTo : Current?.Name;

    private async Task ShowAsync(PanelSearch search)
    {
        ReplaceSearch(search);
        search.Changed += () =>
        {
            if (_search != search)
                return;
            _shown = Filtered(Listed, _filter);
            PropertyChanged?.Invoke(this, new(nameof(Rows)));
            PropertyChanged?.Invoke(this, new(nameof(Search)));
            // A Move, a Delete or a rename can take the cursor's row out of the list.
            if (_search == search && _current is { } cursor && !search.Holds(cursor))
            {
                _current = null;
                PropertyChanged?.Invoke(this, new(nameof(Current)));
                PropertyChanged?.Invoke(this, new(nameof(HasSelection)));
            }
        };
        await search.RunAsync();
    }

    /// <summary>Stops the search and shows the folder again, with the cursor on the entry it had before the search.</summary>
    internal void EndSearch()
    {
        if (_search is not { } search || _visit is not { } visit)
            return;
        ReplaceSearch(null);
        if (visit == _unwatched)
        {
            if (IsActive)
                _ = Work.ObserveAsync(ReadAgainAsync(search.ReturnTo));
            return;
        }
        if (search.ReturnTo is { } name)
        {
            visit.Reveal = new(name);
            if (!TryReveal(visit))
                visit.Reveal = null;
        }
    }

    /// <remarks>The panel learns of the other search before its rows, so it shows them as a new list.</remarks>
    private void ReplaceSearch(PanelSearch? search)
    {
        var previous = _search;
        _search = search;
        previous?.Stop();
        _quickSearch?.Close();
        _filter = null;
        _shown = null;
        _restorable = null;
        SetMarksAndFocus([], null);
        PropertyChanged?.Invoke(this, new(nameof(Search)));
        PropertyChanged?.Invoke(this, new(nameof(Rows)));
    }

    internal void Refresh()
    {
        if (_visit is { } visit && visit != _unwatched)
            visit.RequestRefresh();
    }

    /// <summary>
    /// Whether the tab is shown. An inactive tab keeps its folder, rows, marks, cursor, filter, sort, history and
    /// Find results, and starts no read: its folder watch, folder sizes and size calculation stop. A Find in
    /// folder or Branch view that the person started runs to its end, so a long search is not lost by a look at
    /// another page. When the tab becomes active it reads its folder again, or, while it shows Find results,
    /// when the person leaves them.
    /// </summary>
    internal bool IsActive { get; private set; } = true;

    internal void SetActive(bool active)
    {
        if (_isClosed || active == IsActive)
            return;
        IsActive = active;
        if (active)
        {
            if (_search is null)
                _ = Work.ObserveAsync(ReadAgainAsync(reveal: null));
            return;
        }

        StopMeasuring();
        var request = _request;
        _request = null;
        request?.Cancel();
        if (_visit is not { } visit)
            return;
        // Commands that act on the folder stay off until the new read is accepted, because the listing is released.
        visit.IsAvailable = false;
        _unwatched = visit;
        visit.Stop.Cancel();
    }

    /// <summary>Reads the folder of an inactive tab again, as a visit of the same place in its history.</summary>
    private async Task ReadAgainAsync(string? reveal)
    {
        if (!await NavigateAsync(new FolderLocation(Path), HistoryIndex >= 0 ? HistoryIndex : null) ||
            reveal is null || _visit is not { } visit)
            return;
        visit.Reveal = new(reveal);
        if (!TryReveal(visit))
            visit.Reveal = null;
    }

    internal void ObserveOperations(Operations operations)
    {
        _operations = operations;
        operations.EntriesTaken += OnEntriesTaken;
        operations.Ended += OnOperationEnded;
        if (_visit is { } visit && operations.Taken.Values.Any(item => item.IsSource(visit.Folder.Listing.Reference)))
            ProjectTaken(visit);
    }

    /// <summary>An operation took entries of this folder, so their rows leave the panel and Num / can mark them again.</summary>
    private void OnEntriesTaken(OperationFolders folders)
    {
        if (_visit is not { } visit || !folders.IsSource(visit.Folder.Listing.Reference))
            return;
        if (folders.TakenIn(visit.Folder.Listing.Reference) is { } taken)
            _restorable = new(Path, taken.Select(static entry => entry.Name));
        if (!visit.Projecting && visit != _unwatched)
            ProjectTaken(visit);
    }

    private void ProjectTaken(Visit visit)
    {
        visit.Projecting = true;
        _ = Work.ObserveAsync(UpdateTakenAsync(visit));
    }

    private void OnOperationEnded(OperationFolders folders)
    {
        var ended = ++_operationVersion;
        var affectsVisit = _visit is { } current && folders.Affects(current.Folder.Listing.Reference);
        if (affectsVisit || _request is not null)
            _ended = _ended.Add(folders.Activity.Id, new(folders, ended));

        if (affectsVisit)
            Refresh();
    }

    internal void PublishVisibility()
    {
        if (_visit is not null && !ReferenceEquals(ListedFor(true), ListedFor(false)))
        {
            _shown = Filtered(Listed, _filter);
            PropertyChanged?.Invoke(this, new(nameof(Rows)));
        }
    }

    internal void SetMarksAndFocus(IReadOnlyList<object> marks, EntryRow? row)
    {
        var hadSelection = HasSelection;
        var hadMarks = HasMarks;
        var marksChanged = !ReferenceEquals(_marks, marks);
        _marks = marks;
        if (hadMarks != HasMarks)
            PropertyChanged?.Invoke(this, new(nameof(HasMarks)));
        if (!ReferenceEquals(_current, row))
        {
            _current = row;
            PropertyChanged?.Invoke(this, new(nameof(Current)));
        }
        if (marksChanged)
            PropertyChanged?.Invoke(this, new(nameof(Marks)));
        if (hadSelection != HasSelection)
            PropertyChanged?.Invoke(this, new(nameof(HasSelection)));
    }

    /// <returns>The rows of <see cref="Search"/> while the panel shows them, so each command acts on a result in its own
    /// folder; otherwise the folder's rows. Null while the folder is unavailable.</returns>
    internal PanelSnapshot? CaptureSelection() => _search is { } search
        ? new ResultSnapshot(search.Rows(showHiddenFiles()), showHiddenFiles(), _marks, Current, _filter)
        : _visit is { IsAvailable: true } visit ? new FolderSnapshot(visit.View, showHiddenFiles(), _marks, Current, _filter) : null;

    internal FolderSnapshot? CaptureComparison() => CanCompare ? CaptureSelection() as FolderSnapshot : null;

    /// <summary>Takes the rows of the entries that a Move or Delete of <see cref="Search"/>'s rows took out of the list.</summary>
    internal void TakeResults(IEnumerable<OperationFolders> started) => _search?.Take(started);

    internal bool Matches(FolderSnapshot snapshot) => CanCompare && ReferenceEquals(Listed, snapshot.Visible) &&
        ReferenceEquals(_marks, snapshot.Marks) && ReferenceEquals(Current, snapshot.Focus);

    internal void RequestMarks(IReadOnlyList<EntryRow> marks) => MarksRequested?.Invoke(this, marks);

    /// <summary>Sorts by <paramref name="column"/> as a click on its header does.</summary>
    internal void SortBy(EntryColumn column) => SortRequested?.Invoke(this, EntrySort.By(column, Sort));

    /// <summary>Replaces the panel's filter; null shows every entry again.</summary>
    /// <remarks>
    /// The panel's table keeps marks on shown rows only, and <see cref="PanelSnapshot.Contains"/> refuses hidden rows,
    /// so no operation acts on an entry a filter hides. The panel says when a filter hides marked entries, and
    /// Num / (<see cref="RestoreMarks"/>) marks them again once they show.
    /// </remarks>
    internal void SetFilter(RowFilter? filter)
    {
        if (Equals(filter, _filter))
            return;

        // A longer quick filter text can only hide more, so it reads the rows the shorter one shows.
        var source = filter is RowFilter.Text next && _filter is RowFilter.Text previous && next.Narrows(previous)
            ? _shown : null;
        _filter = filter;
        _shown = Filtered(source ?? Listed, filter);
        var hidden = 0;
        foreach (var mark in _marks)
        {
            if (mark is EntryRow row && filter?.Shows(row) == false)
                hidden++;
        }
        if (hidden > 0)
        {
            _restorable = new(Path, _marks.OfType<EntryRow>().Select(static row => row.Name).ToArray());
            SetStatus(ref _editMessage, hidden == 1
                ? "A marked entry is hidden, so it is no longer marked. Num / marks it again."
                : $"{hidden:N0} marked entries are hidden, so they are no longer marked. Num / marks them again.");
        }
        PropertyChanged?.Invoke(this, new(nameof(Rows)));
    }

    /// <summary>Shows every entry again and ends a quick filter that is being typed.</summary>
    internal void ClearFilter()
    {
        _quickSearch?.Close();
        SetFilter(null);
    }

    /// <summary>
    /// Hides every entry that is not marked, as Total Commander's Show only selected files does; while that filter is
    /// on, shows every entry again.
    /// </summary>
    /// <remarks>Search results of the same name lie in different folders, which a filter by name cannot tell apart.</remarks>
    internal void ToggleOnlyMarked()
    {
        if (_search is not null)
            return;
        if (_filter is RowFilter.Marked)
        {
            ClearFilter();
            return;
        }
        _quickSearch?.Close();
        SetFilter(new RowFilter.Marked(MarkedRows().Select(static row => row.Name).ToHashSet(StringComparer.Ordinal)));
    }

    /// <summary>Hides the rows a comparison found equal to their counterpart in the other panel.</summary>
    internal void HideEqual(IReadOnlyList<EntryRow> rows)
    {
        if (_search is not null)
            return;
        _quickSearch?.Close();
        SetFilter(new RowFilter.Equal(rows.Select(static row => row.Name).ToHashSet(StringComparer.Ordinal)));
    }

    private static IReadOnlyList<EntryRow>? Filtered(IReadOnlyList<EntryRow> rows, RowFilter? filter)
    {
        if (filter is null)
            return null;
        List<EntryRow> shown = [];
        foreach (var row in rows)
        {
            if (filter.Shows(row))
                shown.Add(row);
        }
        return shown;
    }

    internal void MarkAll() => RequestMarks(Rows);

    internal void InvertMarks()
    {
        var marked = MarkedRows();
        List<EntryRow> marks = [];
        foreach (var row in Rows)
        {
            if (!marked.Contains(row))
                marks.Add(row);
        }
        RequestMarks(marks);
    }

    /// <summary>Adds the rows whose names match <paramref name="mask"/> to the marks, or takes them out.</summary>
    internal void MarkMatching(NameMask mask, bool select) => Mark(row => mask.Matches(row.Name), select);

    /// <summary>Marks every shown copy of each group of duplicates but the ones <paramref name="keep"/> keeps, as Total
    /// Commander's Select duplicate files does, and says how much deleting them frees.</summary>
    internal void MarkDuplicates(DuplicateKeep keep)
    {
        if (_search is not { Kind: PanelSearchKind.Duplicates })
            return;
        var selection = DuplicateSelection.Choose(Rows, keep);
        RequestMarks(selection.Marks);
        SetStatus(ref _editMessage, selection.Describe());
    }

    /// <summary>
    /// Adds the rows with the extension of the focused entry to the marks, or takes them out. A folder has no
    /// extension, as the Ext column shows, so on a folder this takes the names without one.
    /// </summary>
    internal void MarkSameExtension(bool select)
    {
        if (Current is not { } focus)
            return;
        var extension = focus.Extension;
        Mark(row => string.Equals(row.Extension, extension, StringComparison.OrdinalIgnoreCase), select);
    }

    private void Mark(Func<EntryRow, bool> matches, bool select)
    {
        var marked = MarkedRows();
        List<EntryRow> marks = [];
        foreach (var row in Rows)
        {
            if (matches(row) ? select : marked.Contains(row))
                marks.Add(row);
        }
        RequestMarks(marks);
    }

    /// <summary>Marks only the shown rows named in <paramref name="names"/>, as Verify checksums marks the files with problems.</summary>
    /// <returns>How many rows it marked; null when the panel no longer shows <paramref name="folder"/> on disk.</returns>
    internal int? MarkOnly(string folder, IReadOnlySet<string> names)
    {
        if (_visit is null || _search is not null || _isClosed || Archive is not null ||
            !StringComparer.OrdinalIgnoreCase.Equals(System.IO.Path.TrimEndingDirectorySeparator(folder),
                System.IO.Path.TrimEndingDirectorySeparator(Path)))
            return null;
        List<EntryRow> marks = [.. Rows.Where(row => !row.Entry.IsDirectory && names.Contains(row.Name) && CanAddress(row))];
        RequestMarks(marks);
        return marks.Count;
    }

    /// <summary>
    /// Marks again, and only, the entries the last operation took from this folder, or the marks a filter hid,
    /// whichever came last, as Total Commander's Restore selection does.
    /// </summary>
    internal void RestoreMarks()
    {
        if (_visit is not { } visit || _search is not null)
            return;
        if (_restorable is not { } saved || !StringComparer.OrdinalIgnoreCase.Equals(saved.Folder, Path))
        {
            SetStatus(ref _editMessage, "No earlier selection in this folder.");
            return;
        }

        List<EntryRow> marks = [];
        var total = 0;
        foreach (var name in saved.Names)
        {
            total++;
            if (visit.Folder.Find(name) is { } row && CanAddress(row) && _filter?.Shows(row) != false)
                marks.Add(row);
        }
        RequestMarks(marks);
        var missing = total - marks.Count;
        SetStatus(ref _editMessage, missing == 0 ? null
            : $"Selected {marks.Count:N0} of {total:N0}. {missing:N0} {(missing == 1 ? "entry isn’t" : "entries aren’t")} shown in this folder.");
    }

    private HashSet<EntryRow> MarkedRows()
    {
        HashSet<EntryRow> marked = [];
        foreach (var mark in _marks)
        {
            if (mark is EntryRow row)
                marked.Add(row);
        }
        return marked;
    }

    internal async Task MeasureSizesAsync(FolderSizeScope scope)
    {
        if (_visit is not { Measurement: null } visit)
            return;

        var showHidden = showHiddenFiles();
        IReadOnlyList<object> targets = scope == FolderSizeScope.Panel ? Rows
            : _marks.Count > 0 ? _marks : Current is { } row ? [row] : [];
        await using var request = new ReadCancellation();
        var view = visit.View;
        var measured = false;
        var partial = false;
        var unavailable = false;
        try
        {
            SetMeasurement(visit, request);
            if (!IsCurrent())
                return;
            SetStatus(ref _sizeMessage, null);
            await foreach (var result in engine.MeasureSizesAsync(view, targets, showHidden, request.Token))
            {
                if (!IsCurrent())
                    return;
                var entry = result.Row;
                if (entry.HasIndexedSize || !visit.View.Contains(entry, showHidden: true))
                    continue;

                measured = true;
                switch (result.Measurement)
                {
                    case FolderMeasurement.Complete complete:
                        Apply(entry, complete.Tally, FolderSizeSource.Disk);
                        break;
                    case FolderMeasurement.Partial incomplete:
                        partial = true;
                        Apply(entry, incomplete.Tally, FolderSizeSource.PartialDisk);
                        break;
                    case FolderMeasurement.Unavailable:
                        unavailable = true;
                        break;
                }
            }
            if (IsCurrent())
                SetStatus(ref _sizeMessage, (measured, partial, unavailable) switch
                {
                    (false, _, _) => "No folder sizes to calculate.",
                    (_, true, true) => "Some folder sizes are partial or unavailable.",
                    (_, true, _) => "Some folder sizes are partial.",
                    (_, _, true) => "Some folder sizes couldn’t be read.",
                    _ => null
                });
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        finally
        {
            if (IsCurrent())
                SetMeasurement(visit, null);
        }

        bool IsCurrent() => _visit == visit && visit.Measurement == request;

        void Apply(EntryRow entry, FolderTally tally, FolderSizeSource source)
        {
            if (entry.ApplySize(new FolderTotals(tally.Bytes, tally.Files, tally.Folders, source)) && IsCurrent())
                SizesChanged?.Invoke(this, [entry]);
        }
    }

    internal void StopMeasuring()
    {
        if (_visit is not { Measurement: { } request } visit)
            return;

        request.Cancel();
        SetMeasurement(visit, null);
        if (_visit == visit && visit.Measurement is null)
            SetStatus(ref _sizeMessage, "Folder size calculation stopped.");
    }

    private void SetMeasurement(Visit visit, ReadCancellation? request)
    {
        visit.Measurement = request;
        PropertyChanged?.Invoke(this, new(nameof(IsMeasuring)));
    }

    /// <returns>The path of the entry the edit created or renamed, or of the file that New file found; otherwise null.</returns>
    internal async Task<string?> EditNameAsync(EntryNameAction action, Func<EntryNamePrompt, Task<string?>> requestName)
    {
        if (_visit is not { } visit)
            return null;

        var row = action == EntryNameAction.Rename ? Current : null;
        if (action == EntryNameAction.Rename && row is null)
            return null;
        // A search result is renamed in the folder that holds it, and its row stays in the list.
        var result = row is not null && _search is { } search ? new RenamedResult(search, row) : null;
        var parent = row?.Folder ?? visit.Folder.Listing.Folder;
        var source = row?.Entry;

        var prompt = new EntryNamePrompt(action, parent, source);
        visit.Edit = prompt;
        EntryEdits.PreparedRename? capture = null;
        if (source is { Identity: null } selected)
        {
            var preparation = await EntryEdits.PrepareRenameAsync(parent, selected.Name);
            if (preparation is RenamePreparation.Failed failure)
            {
                ReportEdit(visit, prompt, failure.Outcome, result);
                return null;
            }
            capture = ((RenamePreparation.Ready)preparation).Rename;
        }

        await using var rename = capture;
        if (_visit != visit || !ReferenceEquals(visit.Edit, prompt))
            return null;

        var name = await requestName(prompt);
        if (name is null || _isClosed)
            return null;

        if (_visit == visit && ReferenceEquals(visit.Edit, prompt))
        {
            visit.Reveal = null;
            SetStatus(ref _editMessage, null);
        }
        EntryEditOutcome outcome;
        if (rename is not null)
            outcome = await rename.ApplyAsync(name);
        else
        {
            EntryEdit edit = source is { } entry ? new EntryEdit.Rename(parent, entry.Name, name, entry.Identity)
                : action == EntryNameAction.CreateFile ? new EntryEdit.CreateFile(parent, name)
                : new EntryEdit.CreateFolder(parent, name);
            outcome = await EntryEdits.ApplyAsync(edit);
        }
        ReportEdit(visit, prompt, outcome, result);
        return EditedPath(outcome);
    }

    private static string? EditedPath(EntryEditOutcome outcome) => outcome switch
    {
        EntryEditOutcome.Applied applied => applied.Path,
        EntryEditOutcome.Unchanged existing => existing.Path,
        _ => null
    };

    /// <param name="result">The search result that a rename renames; null for an entry of the folder.</param>
    private void ReportEdit(Visit visit, EntryNamePrompt prompt, EntryEditOutcome outcome, RenamedResult? result = null)
    {
        if (_visit != visit || !ReferenceEquals(visit.Edit, prompt))
            return;

        switch (outcome)
        {
            // The folder's entry of the same name is another file, so the cursor never goes there.
            case EntryEditOutcome.Applied or EntryEditOutcome.Unchanged when result is not null:
                if (outcome is EntryEditOutcome.Applied applied && _search == result.Search &&
                    result.Search.Rename(result.Row, System.IO.Path.GetFileName(applied.Path)) is { } renamed)
                    RevealRequested?.Invoke(this, renamed);
                break;
            case EntryEditOutcome.Applied or EntryEditOutcome.Unchanged:
                visit.Reveal = new(System.IO.Path.GetFileName(EditedPath(outcome)!));
                if (!TryReveal(visit))
                    visit.Folder.Listing.RequestRefresh();
                break;
            case EntryEditOutcome.NameInUse collision:
                SetStatus(ref _editMessage, $"“{System.IO.Path.GetFileName(collision.Path)}” already exists. Choose another name.");
                break;
            case EntryEditOutcome.InvalidName:
                SetStatus(ref _editMessage, "Enter a valid name.");
                break;
            case EntryEditOutcome.SourceChanged changed:
                SetStatus(ref _editMessage, $"“{System.IO.Path.GetFileName(changed.Path)}” was moved or replaced. Select it again.");
                break;
            case EntryEditOutcome.UnresolvedPath:
                SetStatus(ref _editMessage, "The selected entry could not be verified. Select it again.");
                break;
            case EntryEditOutcome.InvalidParent or EntryEditOutcome.Refused { WindowsError: 3 }:
                SetStatus(ref _editMessage, "The destination folder is unavailable.");
                break;
            case EntryEditOutcome.Refused { WindowsError: 5 }:
                SetStatus(ref _editMessage, "Access denied.");
                break;
            case EntryEditOutcome.Refused failure:
                var action = prompt.Action switch
                {
                    EntryNameAction.Rename => "Rename",
                    EntryNameAction.CreateFile => "New file",
                    _ => "New folder"
                };
                SetStatus(ref _editMessage, $"{action} failed (Windows error {failure.WindowsError}).");
                break;
        }
    }

    private bool TryReveal(Visit visit)
    {
        if (_visit != visit || visit.Reveal is not { } target ||
            visit.Folder.Find(target.Name) is not { } row || !CanAddress(row))
            return false;

        visit.Reveal = null;
        RevealRequested?.Invoke(this, row);
        return true;
    }

    /// <summary>
    /// Reads the place a navigation asks for. An archive that holds encrypted entries asks for its password, and asks
    /// again after a wrong one, until it opens or the person cancels; the password stays only with the opened archive.
    /// </summary>
    /// <returns>Null when the place did not open, and the status says why, or when a newer request replaced this one.</returns>
    private async Task<FolderRows?> ReadPlaceAsync(FolderLocation requested, ReadCancellation request)
    {
        while (true)
        {
            var read = await engine.ReadPlaceAsync(requested, _visit?.Folder, changedOnDisk: false, request.Token);
            if (_request != request)
            {
                if (read is FolderRead.Listed stale)
                    await stale.Rows.DisposeAsync();
                return null;
            }
            switch (read)
            {
                case FolderRead.Listed listed:
                    return listed.Rows;
                case FolderRead.NeedsPassword asked when engine.RequestPassword is { } ask:
                    if (await ask(new PasswordPrompt(asked.Archive, asked.WasWrong)) is not { } password)
                    {
                        if (_request == request)
                            SetStatus(ref _listingMessage, $"“{System.IO.Path.GetFileName(asked.Archive)}” stays closed without its password.");
                        return null;
                    }
                    if (_request != request)
                        return null;
                    requested = requested with { Password = password };
                    break;
                // A file with an archive's extension that holds something else opens with its program, as Enter does.
                case FolderRead.NotArchive notArchive when requested.OpensArchive == ArchiveRequest.ByContent:
                    SetStatus(ref _listingMessage, $"“{System.IO.Path.GetFileName(notArchive.File)}” isn’t an archive that pSyCo can read.");
                    return null;
                case FolderRead.NotArchive notArchive when requested.OpensArchive == ArchiveRequest.ByExtension:
                    var folder = System.IO.Path.GetDirectoryName(notArchive.File) ?? notArchive.File;
                    var error = await ShellOpen.OpenAsync(notArchive.File, folder);
                    if (_request == request)
                        SetStatus(ref _editMessage, ShellOpen.Describe(error, System.IO.Path.GetFileName(notArchive.File)));
                    return null;
                case FolderRead.Unavailable { Reason: { } reason }:
                    SetStatus(ref _listingMessage, reason);
                    return null;
                default:
                    SetStatus(ref _listingMessage, $"Couldn’t open {requested.Path}");
                    return null;
            }
        }
    }

    private async Task<bool> NavigateAsync(FolderLocation requested, int? historyIndex)
    {
        if (_isClosed)
            return false;
        if (Redirect(requested) is { } beside)
            return await beside.NavigateAsync(requested, historyIndex: null);

        var previous = _request;
        await using var request = new ReadCancellation();
        _request = request;
        previous?.Cancel();
        SetStatus(ref _listingMessage, null);
        SetStatus(ref _editMessage, null);

        try
        {
            var started = _operationVersion;
            if (await ReadPlaceAsync(requested, request) is not { } folder)
                return false;

            var accepted = false;
            try
            {
                return await ApplyViewAsync(folder, started, request.Token, view =>
                {
                    if (_request != request)
                        return false;

                    accepted = true;
                    Accept(view, historyIndex, started);
                    return true;
                });
            }
            finally
            {
                if (!accepted)
                    await folder.DisposeAsync();
            }
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            if (_request == request)
            {
                _request = null;
                var current = _visit?.Folder.Listing.Reference;
                _ended = _ended.RemoveRange(_ended.Where(item => current is null || !item.Value.Folders.Affects(current.Value))
                    .Select(item => item.Key));
            }
        }
    }

    internal void Close()
    {
        _isClosed = true;
        if (_operations is { } operations)
        {
            operations.EntriesTaken -= OnEntriesTaken;
            operations.Ended -= OnOperationEnded;
            _operations = null;
        }
        _ended = _ended.Clear();
        var search = _search;
        _search = null;
        search?.Stop();
        var request = _request;
        _request = null;
        request?.Cancel();
        var visit = _visit;
        _visit = null;
        visit?.Measurement?.Cancel();
        visit?.Stop.Cancel();
    }

    internal void SetVisibleFolders(IReadOnlyList<string> names) => _visibleFolders = _search is null ? names : [];

    internal string? ChildPath(EntryRow row) =>
        row.Entry.IsDirectory && CanAddress(row) ? System.IO.Path.Join(row.Folder, row.Name) : null;

    /// <summary>Whether the panel shows <paramref name="row"/>, so a command may act on its entry.</summary>
    private bool CanAddress(EntryRow row) => _search is { } search
        ? search.Holds(row) && row.IsVisible(showHiddenFiles())
        : _visit?.View.Contains(row, showHiddenFiles()) == true;

    private IReadOnlyList<EntryRow> ListedFor(bool showHidden) =>
        _search?.Rows(showHidden) ?? _visit?.View.Rows(showHidden) ?? [];

    private void Accept(FolderView view, int? historyIndex, long started)
    {
        var previous = _visit;
        var visit = new Visit(view);
        _visit = visit;
        previous?.Measurement?.Cancel();
        previous?.Stop.Cancel();

        var location = view.Folder.Listing.Folder;
        var left = Path;
        var pathChanged = !StringComparer.Ordinal.Equals(Path, location);
        Path = location;
        var historyChanged = RecordVisit(location, historyIndex);
        var search = _search;
        _search = null;
        search?.Stop();
        if (pathChanged || search is not null)
        {
            _visibleFolders = [];
            _filter = null;
            _quickSearch?.Close();
            SetMarksAndFocus([], null);
        }
        if (search is not null)
            PropertyChanged?.Invoke(this, new(nameof(Search)));
        PublishRows(visit);
        // Going up puts the cursor on the folder that was left, as in Total Commander.
        if (pathChanged && _visit == visit && FolderOnTheWay(location, left) is { } child)
        {
            visit.Reveal = new(child);
            if (!TryReveal(visit))
                visit.Reveal = null;
        }
        if (_visit == visit)
        {
            SetStatus(ref _sizeMessage, null);
            if (_visit == visit && previous?.Measurement is not null)
                PropertyChanged?.Invoke(this, new(nameof(IsMeasuring)));
        }
        if (pathChanged && _visit == visit)
            PropertyChanged?.Invoke(this, new(nameof(Path)));
        if (historyChanged && _visit == visit)
            HistoryChanged?.Invoke(this, EventArgs.Empty);

        var listing = view.Folder.Listing;
        if (_ended.Values.Any(item => (item.Version > started || listing.Source == ListingSource.Index) &&
            item.Folders.Affects(listing.Reference)))
            visit.RequestRefresh();
        _ = Work.ObserveAsync(ObserveAsync(visit));
    }

    /// <returns>The name of the folder in <paramref name="folder"/> that leads to <paramref name="path"/>, such as
    /// "b" for C:\a and C:\a\b\c; null when the path is not below the folder.</returns>
    private static string? FolderOnTheWay(string folder, string path)
    {
        var prefix = folder.EndsWith('\\') ? folder : folder + '\\';
        if (path.Length <= prefix.Length || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var rest = path.AsSpan(prefix.Length);
        var end = rest.IndexOf('\\');
        return (end < 0 ? rest : rest[..end]).ToString();
    }

    /// <summary>
    /// Reads the free space again each time the listing is published, because that is when the folder changed.
    /// Only the newest read is kept, so a share that answers late never overwrites a newer figure.
    /// </summary>
    private async Task ReadFreeSpaceAsync(string folder)
    {
        var read = ++_freeSpaceRead;
        var free = await Task.Run(() => DiskSpace.ReadFree(folder));
        if (read != _freeSpaceRead || _isClosed || FreeBytes == free)
            return;
        FreeBytes = free;
        PropertyChanged?.Invoke(this, new(nameof(FreeBytes)));
    }

    private void PublishRows(Visit visit)
    {
        _shown = Filtered(Listed, _filter);
        PropertyChanged?.Invoke(this, new(nameof(Rows)));
        _ = Work.ObserveAsync(ReadFreeSpaceAsync(visit.Folder.Archive is { } archive
            ? System.IO.Path.GetDirectoryName(archive.Path)! : visit.Folder.Listing.Folder));
        if (_visit == visit)
            SetStatus(ref _listingMessage, ListingStatus(visit.Folder));
    }

    /// <summary>What the status line says about a listing. Inside an archive it says why only View and Copy act there.</summary>
    internal static string? ListingStatus(FolderRows folder) => folder.Archive switch
    {
        null => folder.Listing.Completeness == ListingCompleteness.Incomplete ? "Some entries could not be read." : null,
        { Failure: { } failure } => $"Read-only archive, damaged: it shows the entries before the damage. {failure.Message}",
        { RenamedEntries.Count: var renamed and > 0 } =>
            $"Read-only archive: F3 views, F5 copies out. {renamed:N0} stored {(renamed == 1 ? "name was" : "names were")} changed to be valid on Windows.",
        _ => "Read-only archive: F3 views, F5 copies out."
    };

    private bool RecordVisit(string location, int? historyIndex)
    {
        if (historyIndex is int index)
            HistoryIndex = index;
        else
        {
            if (HistoryIndex >= 0 && History[HistoryIndex] == location)
                return false;

            var entries = History.RemoveRange(HistoryIndex + 1, History.Length - HistoryIndex - 1);
            if (entries.Length == HistoryLimit)
                entries = entries.RemoveAt(0);
            History = entries.Add(location);
            HistoryIndex = History.Length - 1;
        }

        var previous = Recent.IndexOf(location);
        var recent = previous >= 0 ? Recent.RemoveAt(previous) : Recent;
        Recent = recent.Length == ViewState.SavedRecentLimit
            ? recent.RemoveAt(recent.Length - 1).Insert(0, location) : recent.Insert(0, location);
        return true;
    }

    private async Task ObserveAsync(Visit visit)
    {
        await using var stop = visit.Stop;
        using var sizesRequested = visit.SizesRequested;
        try
        {
            await Task.WhenAll(WatchAsync(visit), UpdateSizesAsync(visit));
        }
        catch (OperationCanceledException) when (stop.Token.IsCancellationRequested)
        {
        }
        finally
        {
            await visit.Folder.DisposeAsync();
        }
    }

    private async Task UpdateTakenAsync(Visit visit)
    {
        var token = visit.Stop.Token;
        var folder = visit.Folder;
        try
        {
            await ApplyViewAsync(folder, null, token, view =>
            {
                if (_visit != visit || visit.Folder != folder)
                    return false;

                var previous = Listed;
                var focus = Current;
                visit.View = view;
                if (!ReferenceEquals(previous, Listed))
                    PublishRows(visit);
                if (_visit == visit && focus != Current)
                {
                    PropertyChanged?.Invoke(this, new(nameof(Current)));
                    PropertyChanged?.Invoke(this, new(nameof(HasSelection)));
                }
                return true;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            visit.Projecting = false;
        }
    }

    private async Task<bool> ApplyViewAsync(FolderRows folder, long? started, CancellationToken token,
        Func<FolderView, bool> accept)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var active = _operations?.Taken;
            var ended = _ended;
            if ((active is null || active.IsEmpty) && ended.IsEmpty)
                return accept(new(folder));

            var reference = folder.Listing.Reference;
            OperationId[] released = started is long version && folder.Listing is
                { Completeness: ListingCompleteness.Complete, Source: ListingSource.Filesystem }
                ? ended.Where(item => item.Value.Version <= version && item.Value.Folders.Affects(reference))
                    .Select(item => item.Key).ToArray()
                : [];
            var sources = (active?.Values ?? []).Concat(ended.RemoveRange(released).Values.Select(item => item.Folders))
                .Where(item => item.Taken is not null && item.IsSource(reference)).ToArray();
            var view = sources.Length == 0 ? new FolderView(folder) : await Task.Run(() =>
                FolderView.Exclude(folder, sources.SelectMany(item => item.TakenIn(reference) ?? []), token), token);

            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(active, _operations?.Taken) || !ReferenceEquals(ended, _ended))
                continue;
            if (!accept(view))
                return false;

            _ended = _ended.RemoveRange(released);
            return true;
        }
    }

    private async Task WatchAsync(Visit visit)
    {
        var token = visit.Stop.Token;
        long appliedRefresh = 0;
        while (_visit == visit)
        {
            var previous = visit.Folder;
            var change = await previous.Listing.WaitForChangeAsync(token);
            await Task.Delay(change.WatchFailure is null ? ChangeDelay : RetryDelay, token);
            while (_visit == visit)
            {
                var reveal = visit.Reveal;
                var requestedRefresh = visit.RefreshVersion;
                var operationVersion = _operationVersion;
                var refreshed = await engine.ReadFolderAsync(new FolderLocation(previous.Listing.Folder), previous,
                    changedOnDisk: true, token);
                if (refreshed is null)
                {
                    if (_visit == visit)
                    {
                        var wasComparable = CanCompare;
                        visit.IsAvailable = false;
                        if (wasComparable)
                            PropertyChanged?.Invoke(this, new(nameof(CanCompare)));
                        if (_visit == visit && _request is null)
                            SetStatus(ref _listingMessage, "The folder is unavailable. Showing the last listing.");
                    }
                    await Task.Delay(RetryDelay, token);
                    continue;
                }

                var accepted = false;
                try
                {
                    accepted = await ApplyViewAsync(refreshed, operationVersion, token, view =>
                    {
                        if (_visit != visit)
                            return false;
                        visit.View = view;
                        visit.IsAvailable = true;
                        return true;
                    });
                }
                finally
                {
                    if (!accepted)
                        await refreshed.DisposeAsync();
                }
                if (!accepted)
                    return;

                await using var retired = previous;
                PublishRows(visit);
                if (_visit != visit)
                    return;

                if (visit.Reveal is { } pending && !TryReveal(visit) && ReferenceEquals(pending, reveal))
                    visit.Reveal = null;
                if (_visit != visit)
                    return;

                if (requestedRefresh != appliedRefresh)
                {
                    appliedRefresh = requestedRefresh;
                    visit.QueueAllSizes();
                }
                else
                    visit.QueueSizes(refreshed.ChangedDirectories);

                if (visit.RefreshVersion != requestedRefresh || visit.Reveal is not null)
                    refreshed.Listing.RequestRefresh();
                break;
            }
        }
    }

    private async Task UpdateSizesAsync(Visit visit)
    {
        if (visit.Folder.FoldedNames.Count > 0)
            await ApplySizesAsync(visit, names: null);

        var token = visit.Stop.Token;
        while (_visit == visit)
        {
            var hasChangedDirectories = await visit.SizesRequested.WaitAsync(VisibleRefresh, token);
            if (_visit != visit)
                return;

            var names = hasChangedDirectories ? visit.TakeNames(_visibleFolders) : _visibleFolders;
            if (names is null || names.Count > 0)
                await ApplySizesAsync(visit, names);
        }
    }

    private async Task ApplySizesAsync(Visit visit, IReadOnlyList<string>? names)
    {
        var folder = visit.Folder;
        var changes = await engine.ReadSizesAsync(folder, names, visit.Stop.Token);
        List<EntryRow>? resized = null;
        for (var start = 0; start < changes.Count; start += SizeBatch)
        {
            if (_visit != visit)
                return;

            var end = Math.Min(start + SizeBatch, changes.Count);
            for (var index = start; index < end && _visit == visit; index++)
            {
                var change = changes[index];
                if (folder != visit.Folder &&
                    !ReferenceEquals(visit.Folder.Find(change.Row.Name), change.Row))
                    continue;
                if (change.Row.ApplySize(change.Totals))
                    (resized ??= []).Add(change.Row);
            }
            if (end < changes.Count)
                await Task.Yield();
        }
        if (_visit == visit && resized is not null)
            SizesChanged?.Invoke(this, resized);
    }

    private void SetStatus(ref string? message, string? value)
    {
        var previous = Message;
        message = value;
        if (previous != Message)
            PropertyChanged?.Invoke(this, new(nameof(Message)));
    }

    private sealed record Reveal(string Name);
    private sealed record RenamedResult(PanelSearch Search, EntryRow Row);
    private sealed record SavedMarks(string Folder, IEnumerable<string> Names);
    private sealed record EndedWork(OperationFolders Folders, long Version);

    private sealed class Visit(FolderView view)
    {
        private readonly HashSet<string> _changed = new(StringComparer.Ordinal);
        private bool _allSizes;

        internal FolderView View { get; set; } = view;
        internal FolderRows Folder => View.Folder;
        internal bool Projecting { get; set; }
        internal bool IsAvailable { get; set; } = true;
        internal EntryNamePrompt? Edit { get; set; }
        internal Reveal? Reveal { get; set; }
        internal ReadCancellation? Measurement { get; set; }
        internal ReadCancellation Stop { get; } = new();
        internal SemaphoreSlim SizesRequested { get; } = new(0, 1);
        internal long RefreshVersion { get; private set; }

        internal void RequestRefresh()
        {
            RefreshVersion++;
            Folder.Listing.RequestRefresh();
        }

        internal void QueueAllSizes()
        {
            _allSizes = true;
            _changed.Clear();
            SignalSizes();
        }

        internal void QueueSizes(IReadOnlyList<string> names)
        {
            if (_allSizes || names.Count == 0)
                return;

            AddNames(names);
            SignalSizes();
        }

        internal IReadOnlyList<string>? TakeNames(IReadOnlyList<string> visible)
        {
            if (_allSizes)
            {
                _allSizes = false;
                return null;
            }

            AddNames(visible);
            var names = _changed.Count > Folders.VisibleSizeLimit ? null : _changed.ToArray();
            _changed.Clear();
            return names;
        }

        private void SignalSizes()
        {
            if (SizesRequested.CurrentCount == 0)
                SizesRequested.Release();
        }

        private void AddNames(IReadOnlyList<string> names)
        {
            foreach (var name in names)
            {
                if (_changed.Count > Folders.VisibleSizeLimit)
                    break;
                _changed.Add(name);
            }
        }
    }
}
