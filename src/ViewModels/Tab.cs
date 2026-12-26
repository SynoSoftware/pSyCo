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
    private NameMask? _maskFilter;
    // The listed rows that the filter by mask shows; null while no mask applies.
    private IReadOnlyList<EntryRow>? _masked;
    private IReadOnlyList<EntryRow>? _shown;
    private PanelSearch? _search;
    private SavedMarks? _restorable;
    private QuickSearch? _quickSearch;
    private PanelStatus? _listingMessage;
    private PanelStatus? _editMessage;
    private PanelStatus? _sizeMessage;
    private EntrySort? _sort;
    // The folder's order while duplicates stand in group order.
    private EntrySort? _folderSort;
    private PanelColumns? _columns;
    private bool _isClosed;
    private int _freeSpaceRead;
    // The visit whose folder watch stopped when the tab became inactive; its rows show until a new read is accepted.
    private Visit? _unwatched;

    public string Path { get; private set; } = path;
    /// <summary>
    /// The rows the panel shows: the folder's listing, or the results of <see cref="Search"/>, without the entries
    /// <see cref="MaskFilter"/> and <see cref="Filter"/> hide.
    /// </summary>
    public IReadOnlyList<EntryRow> Rows => _shown ?? _masked ?? Listed;
    private IReadOnlyList<EntryRow> Listed => ListedFor(showHiddenFiles());

    /// <summary>The temporary filter; it ends when the folder changes.</summary>
    internal RowFilter? Filter => _filter;

    /// <summary>The entries that <see cref="Filter"/> hides among those the mask shows.</summary>
    internal int HiddenCount => _shown is null ? 0 : (_masked ?? Listed).Count - _shown.Count;

    /// <summary>
    /// The filter by mask, Total Commander's Ctrl+F12: it stays when the folder changes and is saved with the tab. It
    /// applies only while the panel shows its folder; search results keep every entry their search found.
    /// </summary>
    internal NameMask? MaskFilter => _maskFilter;

    /// <summary>The entries of the folder that <see cref="MaskFilter"/> hides; 0 while it does not apply.</summary>
    internal int MaskHiddenCount => _masked is null ? 0 : Listed.Count - _masked.Count;

    private NameMask? AppliedMask => _search is null ? _maskFilter : null;
    private PanelFilter ShownFilter => new(AppliedMask, _filter);

    internal EntrySort? Sort
    {
        get => _sort;
        set
        {
            var before = Needs;
            _sort = value;
            AskForNeeds(before);
        }
    }

    /// <summary>
    /// The order kept across restarts and given to a new tab. While duplicates show, the panel stands in group order,
    /// which belongs to the results, so the folder's own order is kept.
    /// </summary>
    internal EntrySort? SavedSort => _search is { Kind: PanelSearchKind.Duplicates } ? _folderSort : Sort;

    internal PanelColumns? Columns
    {
        get => _columns;
        set
        {
            var before = Needs;
            _columns = value;
            AskForNeeds(before);
        }
    }

    /// <summary>What the shown columns and the sort need beyond the listing and its folder sizes.</summary>
    internal ColumnNeeds Needs =>
        Need(EntryColumn.Created, ColumnNeeds.Created) | Need(EntryColumn.Files, ColumnNeeds.Counts) |
        Need(EntryColumn.Folders, ColumnNeeds.Counts) | Need(EntryColumn.Writes, ColumnNeeds.Writes) |
        Need(EntryColumn.Written, ColumnNeeds.Writes);

    private ColumnNeeds Need(EntryColumn column, ColumnNeeds need) =>
        Sort?.Column == column || _columns?.Shown.TryGetValue(column.ToString(), out var shown) == true && shown
            ? need : ColumnNeeds.None;

    /// <summary>
    /// The shown entries that lack a value in a shown column the index fills, as the last answer for the whole folder
    /// left them; null when none lacks one, and while the panel shows search results, whose rows the index is not asked for.
    /// </summary>
    internal IndexGap? IndexGap => _search is null && (Needs & ColumnNeeds.FromIndex) != 0 ? _visit?.Gap : null;

    /// <summary>
    /// The search whose rows the panel shows instead of its folder, Find in folder's results or the branch view; null
    /// while it shows the folder. Its rows lie in other folders, so the commands act on them by their full paths.
    /// </summary>
    internal PanelSearch? Search => _search;
    internal QuickSearch QuickSearch => _quickSearch ??= new(this);
    /// <summary>The status line's text in the current language; null when it has nothing to say.</summary>
    public string? Message => Status?.Text;
    private PanelStatus? Status => _editMessage ?? _sizeMessage ?? _listingMessage;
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

    /// <summary>
    /// Whether the panel shows its `..` line, which <see cref="UpAsync"/> follows: a folder that has a parent, which a
    /// drive's or a share's root has not. An archive's root has one, its archive's folder. Results never show it.
    /// </summary>
    internal bool HasParentFolder => _search is null && Parent is { Length: > 0 };

    /// <summary>Whether <see cref="UpAsync"/> does something: it leaves results, or goes to the folder's parent.</summary>
    internal bool CanGoUp => _search is not null || Parent is { Length: > 0 };

    internal string? Root => _visit is null ? null : System.IO.Path.GetPathRoot(Path);

    /// <summary>The name the person gave the tab; null shows its folder's name.</summary>
    internal string? Name { get; private set; }

    /// <summary>How the tab is locked. A locked tab of either kind does not close.</summary>
    internal TabLock Lock { get; private set; }
    internal bool IsLocked => Lock != TabLock.None;

    /// <summary>The folder a tab locked with folder changes allowed returns to; null for the other locks.</summary>
    internal string? LockedFolder { get; private set; }

    /// <summary>The folder the view state and a tab file keep: the locked folder, where the tab returns, or else its folder.</summary>
    internal string SavedFolder => LockedFolder ?? Path;

    // Another tab of the side showed in this tab's place, so a tab locked with folder changes allowed returns to its
    // locked folder when it shows again.
    private bool _returnsToLockedFolder;

    /// <summary>Opens a new tab beside this locked tab for the folder that a move asks for; the commander supplies it.</summary>
    internal Func<Tab, string, Tab>? OpenBeside { get; init; }

    internal void SetName(string? name)
    {
        if (name == Name)
            return;
        Name = name;
        PropertyChanged?.Invoke(this, new(nameof(Name)));
    }

    /// <param name="lockedFolder">
    /// Where a tab locked with folder changes allowed returns; null locks it to the folder it shows.
    /// </param>
    internal void SetLock(TabLock kind, string? lockedFolder = null)
    {
        var folder = kind == TabLock.FolderChangesAllowed ? lockedFolder ?? Path : null;
        if (kind == Lock && folder == LockedFolder)
            return;
        Lock = kind;
        LockedFolder = folder;
        PropertyChanged?.Invoke(this, new(nameof(Lock)));
    }

    /// <summary>
    /// Another tab of the side shows in this tab's place. As in Total Commander, a tab locked with folder changes allowed
    /// returns to its locked folder when it shows again; a page change or a cover that hides the tab does not count.
    /// </summary>
    internal void Hide()
    {
        SetActive(false);
        _returnsToLockedFolder = Lock == TabLock.FolderChangesAllowed;
    }

    /// <summary>The locked folder that the tab returns to as it shows; null when it reads its own folder again.</summary>
    private string? TakeReturn()
    {
        var returns = _returnsToLockedFolder;
        _returnsToLockedFolder = false;
        return returns && LockedFolder is { } folder && !IsAt(folder) ? folder : null;
    }

    /// <summary>
    /// Shows the locked folder again. When it cannot be opened, the tab reads its own folder again and its status line
    /// keeps the reason, so the listing stays usable and the person learns why the tab did not return.
    /// </summary>
    private async Task ReturnToLockedFolderAsync(string folder)
    {
        if (await NavigateAsync(folder) || _isClosed || !IsActive || _request is not null)
            return;
        var failure = _listingMessage;
        if (await NavigateAsync(new FolderLocation(Path), HistoryIndex >= 0 ? HistoryIndex : null) &&
            failure is not null && _listingMessage is null)
            SetStatus(ref _listingMessage, failure);
    }

    /// <summary>The tab is locked with folder changes allowed and shows another folder than its locked folder.</summary>
    internal bool IsAwayFromLockedFolder => LockedFolder is { } folder && !IsAt(folder);

    /// <summary>
    /// Total Commander's "Go to locked folder", which a click on the tab that already shows also does: a tab locked with
    /// folder changes allowed shows its locked folder again. When the folder cannot be opened, the tab keeps its folder
    /// and its status line says why.
    /// </summary>
    internal Task GoToLockedFolderAsync()
    {
        if (LockedFolder is { } folder && !IsAt(folder))
            return NavigateAsync(folder);
        return Task.CompletedTask;
    }

    /// <summary>The new tab that takes a move to another folder from this locked tab; null when the move stays here.</summary>
    private Tab? Redirect(FolderLocation place)
    {
        if (Lock != TabLock.Locked || _visit is null || _isClosed || OpenBeside is not { } open)
            return null;
        // A relative path, as the command line's cd gives, is always another folder or the same one; a new tab is harmless.
        var path = System.IO.Path.IsPathFullyQualified(place.Path) ? place.Path : null;
        if (path is not null && IsAt(path))
            return null;
        return open(this, path ?? Path);
    }

    private bool IsAt(string folder) => string.Equals(System.IO.Path.TrimEndingDirectorySeparator(folder),
        System.IO.Path.TrimEndingDirectorySeparator(Path), StringComparison.OrdinalIgnoreCase);

    public event PropertyChangedEventHandler? PropertyChanged;
    internal event EventHandler? HistoryChanged;

    /// <summary>The person chose another list, such as another folder or a filter. Raised before its <see cref="Rows"/>.</summary>
    internal event EventHandler? ListChosen;
    internal event EventHandler<IReadOnlyList<EntryRow>>? SizesChanged;

    /// <summary>The rows whose counts or writes changed, which a sort by those columns places again.</summary>
    internal event EventHandler<IReadOnlyList<EntryRow>>? ValuesChanged;
    internal event EventHandler<EntryRow>? RevealRequested;
    internal event EventHandler<IReadOnlyList<EntryRow>>? MarksRequested;
    /// <summary>The panel's table is to sort as asked, or show the listing's own order for null; the table then sets <see cref="Sort"/>.</summary>
    internal event EventHandler<EntrySort?>? SortRequested;

    /// <summary>The tab accepted another folder, and how it got there from the folder it showed before.</summary>
    internal event EventHandler<FolderStep>? Stepped;

    /// <summary>A folder read is under way; its folder shows once the read is accepted.</summary>
    internal bool IsNavigating => _request is not null;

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
        // Inside an archive, an archive file shows its content as Enter shows it on disk; one that holds something else
        // says so in the status line, because opening it with its program would need a second copy.
        if (visit.Folder.Archive is { } archive && !ArchiveNames.Opens(row.Name))
        {
            await OpenArchiveFileAsync(visit, archive, row);
            return;
        }
        if (visit.Folder.Archive is not null)
        {
            await NavigateAsync(new FolderLocation(System.IO.Path.Combine(Path, row.Name)) { OpensArchive = ArchiveRequest.ByContent },
                historyIndex: null);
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
        SetStatus(ref _editMessage, PanelStatus.FromShell(error, row.Name));
    }

    /// <summary>Opens a file of the folder as an archive by its content, whatever its extension, as Ctrl+PgDn does in Total
    /// Commander, also inside an archive. A folder or a result opens as Enter opens it.</summary>
    internal async Task OpenAsArchiveAsync(EntryRow row)
    {
        if (_search is not null || row.Entry.IsDirectory || _visit is null || !CanAddress(row))
        {
            await OpenAsync(row);
            return;
        }
        await NavigateAsync(new FolderLocation(System.IO.Path.Combine(Path, row.Name)) { OpensArchive = ArchiveRequest.ByContent },
            historyIndex: null);
    }

    /// <summary>Shows the content of the archive file at <paramref name="file"/>, as Enter on it does.</summary>
    internal Task<bool> OpenArchiveAsync(string file) =>
        NavigateAsync(new FolderLocation(file) { OpensArchive = ArchiveRequest.ByExtension }, historyIndex: null);

    /// <summary>The archive the panel shows a folder of; null for a folder on disk.</summary>
    internal OpenedArchive? Archive => _visit?.Folder.Archive;

    /// <summary>Whether <paramref name="path"/> lies inside the archive the panel shows or any archive around it, such as
    /// C:\a.zip while the panel shows C:\a.zip\b.tar: nothing can be written there.</summary>
    internal bool IsInsideArchive(string path) => Archive is { } archive &&
        FolderRows.InnerPath(archive.DiskPath, System.IO.Path.TrimEndingDirectorySeparator(path)) is not null;

    /// <summary>The folder that takes files dropped on the tab or on its listing's empty area; null when the tab shows results
    /// or an archive, or has not read its folder.</summary>
    internal string? DropFolder => HasFolder && _search is null ? DropInto(Path) : null;

    /// <returns><paramref name="folder"/> when files dropped on it can go in; null inside an archive.</returns>
    internal string? DropInto(string? folder) => folder is { Length: > 0 } && !IsInsideArchive(folder) ? folder : null;

    /// <summary>The subfolders of <paramref name="folder"/>, a folder of <see cref="Path"/>, as the panel shows them.</summary>
    internal Task<SubfolderNames> ReadSubfoldersAsync(string folder, int limit, string? onPath, CancellationToken cancellationToken) =>
        engine.ReadSubfoldersAsync(folder, Archive, showHiddenFiles(), limit, onPath, cancellationToken);

    /// <summary>
    /// Writes a file of the archive into the view folder and opens that copy with its program, as Total Commander does.
    /// The copy stays until pSyCo next starts, because the program may still read it.
    /// </summary>
    private async Task OpenArchiveFileAsync(Visit visit, OpenedArchive archive, EntryRow row)
    {
        if (engine.ViewFolder is not { } viewFolder)
            return;
        SetStatus(ref _editMessage, new PanelStatus.Unpacking(row.Name));
        PanelStatus? message;
        try
        {
            var copy = await archive.ExtractForViewAsync(System.IO.Path.Join(visit.Folder.ArchiveFolder, row.Name), viewFolder,
                cancellationToken: visit.Stop.Token);
            if (_visit != visit)
                return;
            if (copy.File is { } file)
                message = PanelStatus.FromShell(await ShellOpen.OpenAsync(file, System.IO.Path.GetDirectoryName(file)!), row.Name);
            else
                message = copy.Report.Items is [{ Outcome: ExtractOutcome.Damaged }]
                    ? new PanelStatus.DamagedInArchive(row.Name) : new PanelStatus.NotUnpacked(row.Name, Detail: null);
        }
        catch (OperationCanceledException) when (visit.Stop.Token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            message = new PanelStatus.NotUnpacked(row.Name, error.Message);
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
        SetStatus(ref _editMessage, PanelStatus.FromShell(error, row.Name));
    }

    /// <summary>
    /// Shows the entries below the panel's folder whose names match <paramref name="text"/>, read from the disk
    /// while the panel shows them. A new search replaces the one before.
    /// </summary>
    internal Task FindAsync(string text) =>
        _visit is null || _isClosed ? Task.CompletedTask : ShowAsync(PanelSearch.Find(text, Path, ReturnTo()));

    /// <summary>Shows the groups of duplicate files below <paramref name="folders"/> in place of the panel's folder, each
    /// group as soon as it is confirmed. A new search replaces the one before.</summary>
    /// <param name="start">Starts the engine's search with the stop token; null when file operations can't start.</param>
    internal Task FindDuplicatesAsync(IReadOnlyList<string> folders, Func<CancellationToken, Task<DuplicateFinding?>> start) =>
        _visit is null || _isClosed ? Task.CompletedTask : ShowAsync(PanelSearch.Duplicates(folders, ReturnTo(), start));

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
        search.Changed += rowsChanged =>
        {
            if (_search != search)
                return;
            if (rowsChanged)
            {
                ApplyFilters();
                PropertyChanged?.Invoke(this, new(nameof(Rows)));
            }
            PropertyChanged?.Invoke(this, new(nameof(Search)));
            // A Move, a Delete or a rename can take the cursor's row out of the list.
            if (rowsChanged && _search == search && _current is { } cursor && !search.Holds(cursor))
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
        KeepFolderSort(previous, search);
        previous?.Stop();
        _quickSearch?.Close();
        _filter = null;
        // The filter by mask leaves results whole and applies to the folder again when it shows.
        ApplyFilters();
        _restorable = null;
        SetMarksAndFocus([], null);
        PropertyChanged?.Invoke(this, new(nameof(Search)));
        PropertyChanged?.Invoke(this, new(nameof(Rows)));
    }

    /// <summary>
    /// Duplicates stand in group order, which belongs to the results, so the folder's own order is kept while they show
    /// and is the tab's order again before the panel learns that they no longer show.
    /// </summary>
    private void KeepFolderSort(PanelSearch? previous, PanelSearch? next)
    {
        var wasGrouped = previous is { Kind: PanelSearchKind.Duplicates };
        var grouped = next is { Kind: PanelSearchKind.Duplicates };
        if (grouped && !wasGrouped)
            _folderSort = Sort;
        else if (wasGrouped && !grouped)
            Sort = _folderSort;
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
            var lockedFolder = TakeReturn();
            if (_search is null)
                _ = Work.ObserveAsync(lockedFolder is null ? ReadAgainAsync(reveal: null) : ReturnToLockedFolderAsync(lockedFolder));
        }
        else
        {
            StopMeasuring();
            var request = _request;
            _request = null;
            request?.Cancel();
            if (_visit is { } visit)
            {
                // Commands that act on the folder stay off until the new read is accepted, because the listing is released.
                visit.IsAvailable = false;
                _unwatched = visit;
                visit.Stop.Cancel();
            }
        }
        PropertyChanged?.Invoke(this, new(nameof(IsActive)));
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
        operations.Renamed += OnRenamed;
        if (_visit is { } visit && operations.Taken.Values.Any(item => item.IsSource(visit.Folder.Listing.Reference)))
            ProjectTaken(visit);
    }

    /// <summary>A Multi-Rename batch or its Undo renamed entries that the search's rows may show, so the rows take the names
    /// the entries have now.</summary>
    private void OnRenamed(RenameReport report) => _search?.Rename(report.Renames);

    /// <summary>An operation took entries of this folder, so their rows leave the panel and Num / can mark them again.
    /// The search's rows hear of every operation, whichever panel or page started it.</summary>
    private void OnEntriesTaken(OperationFolders folders)
    {
        _search?.Take([folders]);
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
        // A search the tab has left never hears of the operation, so its late outcome is dropped.
        if (_search is { } search)
            _ = Work.ObserveAsync(search.ReturnLeftAsync(folders.Activity.Id));
    }

    internal void PublishVisibility()
    {
        if (_visit is not null && !ReferenceEquals(ListedFor(true), ListedFor(false)))
        {
            ApplyFilters();
            PublishChosenList();
        }
    }

    /// <summary>Shows the rows of the person's new choice; the cursor's row stays in view, because the table starts a chosen list at its top.</summary>
    private void PublishChosenList()
    {
        ListChosen?.Invoke(this, EventArgs.Empty);
        PropertyChanged?.Invoke(this, new(nameof(Rows)));
        if (Current is { } current && CanAddress(current) && ShownFilter.Shows(current))
            RevealRequested?.Invoke(this, current);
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
        ? new ResultSnapshot(search.Rows(showHiddenFiles()), showHiddenFiles(), _marks, Current, ShownFilter)
        : _visit is { IsAvailable: true } visit ? new FolderSnapshot(visit.View, showHiddenFiles(), _marks, Current, ShownFilter) : null;

    internal FolderSnapshot? CaptureComparison() => CanCompare ? CaptureSelection() as FolderSnapshot : null;

    /// <summary>Takes the rows of the entries that a Move or Delete of <see cref="Search"/>'s rows took out of the list.</summary>
    internal void TakeResults(IEnumerable<OperationFolders> started) => _search?.Take(started);

    internal bool Matches(FolderSnapshot snapshot) => CanCompare && ReferenceEquals(Listed, snapshot.Visible) &&
        ReferenceEquals(_marks, snapshot.Marks) && ReferenceEquals(Current, snapshot.Focus);

    internal void RequestMarks(IReadOnlyList<EntryRow> marks) => MarksRequested?.Invoke(this, marks);

    /// <summary>Sorts by <paramref name="column"/> as a click on its header does.</summary>
    internal void SortBy(EntryColumn column) => SortRequested?.Invoke(this, EntrySort.By(column, Sort));

    /// <summary>Shows the listing's own order, folders first and then files, each by name, as Total Commander's Ctrl+F7 shows the folder's order.</summary>
    internal void ClearSort() => SortRequested?.Invoke(this, null);

    /// <summary>The status line says why this tab did not follow the other panel's folder change, until its next folder read.</summary>
    internal void ShowFollowFailure(FollowFailure reason, string? name = null) =>
        SetStatus(ref _editMessage, new PanelStatus.NotFollowed(reason, name));

    /// <summary>Replaces the panel's temporary filter; null ends it. The filter by mask stays.</summary>
    internal void SetFilter(RowFilter? filter) => Refilter(_maskFilter, filter);

    /// <summary>Replaces the filter by mask; null ends it. The temporary filter stays.</summary>
    internal void SetMaskFilter(NameMask? mask) => Refilter(mask, _filter);

    /// <summary>Shows every entry the temporary filter hides and ends a quick filter that is being typed; the filter by mask stays.</summary>
    internal void ClearFilter()
    {
        _quickSearch?.Close();
        SetFilter(null);
    }

    /// <summary>Shows every entry again, as Total Commander's Show all files (Ctrl+F10): ends the filter by mask too.</summary>
    internal void ShowAll()
    {
        _quickSearch?.Close();
        Refilter(null, null);
    }

    /// <remarks>
    /// The panel's table keeps marks on shown rows only, and <see cref="PanelSnapshot.Contains"/> refuses hidden rows,
    /// so no operation acts on an entry a filter hides. The panel says when a filter hides marked entries, and
    /// Num / (<see cref="RestoreMarks"/>) marks them again once they show.
    /// </remarks>
    private void Refilter(NameMask? mask, RowFilter? filter)
    {
        var maskChanged = !ReferenceEquals(mask, _maskFilter);
        if (!maskChanged && Equals(filter, _filter))
            return;

        // A longer quick filter text can only hide more, so it reads the rows the shorter one shows.
        var narrowed = !maskChanged && filter is RowFilter.Text next && _filter is RowFilter.Text previous &&
            next.Narrows(previous) ? _shown : null;
        _maskFilter = mask;
        _filter = filter;
        if (maskChanged)
            _masked = Filtered(Listed, new(AppliedMask, null));
        _shown = Filtered(narrowed ?? _masked ?? Listed, new(null, filter));
        var shown = ShownFilter;
        var hidden = 0;
        foreach (var mark in _marks)
        {
            if (mark is EntryRow row && !shown.Shows(row))
                hidden++;
        }
        // A selection of the cursor's row alone only follows the cursor, so losing it loses nothing the person selected.
        if (hidden > 0 && !(_marks is [var only] && ReferenceEquals(only, Current)))
        {
            _restorable = new(Path, _marks.OfType<EntryRow>().Select(static row => row.Name).ToArray());
            SetStatus(ref _editMessage, new PanelStatus.MarksHidden(hidden));
        }
        if (maskChanged)
            PropertyChanged?.Invoke(this, new(nameof(MaskFilter)));
        PublishChosenList();
    }

    /// <summary>Filters the listing again: the mask tests each listed entry once, and the temporary filter the entries it shows.</summary>
    private void ApplyFilters()
    {
        _masked = Filtered(Listed, new(AppliedMask, null));
        _shown = Filtered(_masked ?? Listed, new(null, _filter));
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

    /// <summary>
    /// The files Show only programs shows: Total Commander's programs, and the PowerShell scripts and installers that
    /// Windows runs today. Script types that are mostly source, such as *.js, are left out.
    /// </summary>
    internal static readonly NameMask ProgramsMask = NameMask.Parse("*.exe;*.com;*.bat;*.cmd;*.ps1;*.msi")!;

    internal bool ShowsOnlyPrograms => _maskFilter?.Text == ProgramsMask.Text;

    /// <summary>Shows only programs, as Total Commander's Ctrl+F11; while it is on, ends it.</summary>
    internal void ToggleOnlyPrograms() => SetMaskFilter(ShowsOnlyPrograms ? null : ProgramsMask);

    /// <returns>Null when <paramref name="filter"/> hides nothing, so no row is tested.</returns>
    private static IReadOnlyList<EntryRow>? Filtered(IReadOnlyList<EntryRow> rows, PanelFilter filter)
    {
        if (filter is { Mask: null, Temporary: null })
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

    /// <summary>Takes every mark off, folders too, as Total Commander's Unselect all does.</summary>
    internal void ClearMarks() => RequestMarks([]);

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

    /// <summary>
    /// Select by mask and the Select same … commands also mark the folders that match; off, they leave folders as they
    /// are. The window sets it from the settings. Their Unselect forms always take matching folders out, as in gozler-ui,
    /// because a folder left marked would be deleted by the next Delete with the rest.
    /// </summary>
    internal static bool MaskSelectsFolders { get; set; } = true;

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
        SetStatus(ref _editMessage, new PanelStatus.Duplicates(selection));
    }

    /// <summary>
    /// Adds the rows that share <paramref name="same"/> with the cursor's entry to the marks, or takes them out, as Total
    /// Commander's Select same extension, name, name and extension and path do. Names compare without regard to case,
    /// as Windows names do. <see cref="SameAs.Folder"/> acts only on results, whose rows lie in many folders.
    /// </summary>
    internal void MarkSame(SameAs same, bool select)
    {
        if (Current is not { } focus || same == SameAs.Folder && _search is null)
            return;
        var key = Key(focus, same).ToString();
        Mark(row => Key(row, same).Equals(key, StringComparison.OrdinalIgnoreCase), select);
    }

    /// <remarks>A folder has no extension, as the Ext column shows, so its name is all of it.</remarks>
    private static ReadOnlySpan<char> Key(EntryRow row, SameAs same)
    {
        switch (same)
        {
            case SameAs.Name when !row.Entry.IsDirectory:
                // Nothing stands before the dot of .gitignore; its whole name keeps it apart from .env.
                var stem = System.IO.Path.GetFileNameWithoutExtension(row.Name.AsSpan());
                return stem.IsEmpty ? row.Name : stem;
            case SameAs.Name or SameAs.NameAndExtension:
                return row.Name;
            case SameAs.Extension:
                return row.Entry.IsDirectory ? default : System.IO.Path.GetExtension(row.Name.AsSpan()).TrimStart('.');
            default:
                return row.Folder;
        }
    }

    /// <summary>Adds the shown rows that match to the marks, or takes them out; a folder is added only by <see cref="MaskSelectsFolders"/>.</summary>
    private void Mark(Func<EntryRow, bool> matches, bool select)
    {
        var marked = MarkedRows();
        List<EntryRow> marks = [];
        foreach (var row in Rows)
        {
            if (matches(row) && (!select || MaskSelectsFolders || !row.Entry.IsDirectory) ? select : marked.Contains(row))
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
    /// Marks again, and only, the entries the last operation took from this folder, the marks a filter hid, or the
    /// marks <see cref="SaveMarks"/> kept, whichever came last, as Total Commander's Restore selection does.
    /// </summary>
    internal void RestoreMarks()
    {
        if (_visit is not { } visit || _search is not null)
            return;
        if (_restorable is not { } saved || !StringComparer.OrdinalIgnoreCase.Equals(saved.Folder, Path))
        {
            SetStatus(ref _editMessage, new PanelStatus.NoEarlierSelection());
            return;
        }

        List<EntryRow> marks = [];
        var total = 0;
        var filter = ShownFilter;
        foreach (var name in saved.Names)
        {
            total++;
            if (visit.Folder.Find(name) is { } row && CanAddress(row) && filter.Shows(row))
                marks.Add(row);
        }
        RequestMarks(marks);
        SetStatus(ref _editMessage, marks.Count == total ? null : new PanelStatus.PartlyRestored(marks.Count, total));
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

    /// <summary>Keeps the marks for <see cref="RestoreMarks"/>, as Total Commander's Save selection does.</summary>
    internal void SaveMarks()
    {
        if (_visit is not null && _search is null)
            _restorable = new(Path, _marks.OfType<EntryRow>().Select(static row => row.Name).ToArray());
    }

    /// <summary>
    /// The marked entries as Save selection to file writes them, in the panel's order: names in a folder, and full
    /// paths in results, whose rows lie in many folders.
    /// </summary>
    internal string[] ListMarks() =>
        [.. _marks.OfType<EntryRow>().Select(row => _search is null ? row.Name : System.IO.Path.Join(row.Folder, row.Name))];

    /// <summary>
    /// The keys by which <see cref="MarkListed"/> finds the rows that a list's lines name. In a folder a line is a name,
    /// or a full path in that folder; in results it is a full path, or a path relative to <paramref name="folder"/>. A
    /// line that names an entry elsewhere stays a key that no row has. Call it off the window thread for a long list.
    /// </summary>
    internal static HashSet<string> ListKeys(IEnumerable<string> lines, string folder, bool inResults)
    {
        HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);
        var parent = System.IO.Path.TrimEndingDirectorySeparator(folder);
        foreach (var line in lines)
        {
            if (!System.IO.Path.IsPathFullyQualified(line))
                keys.Add(inResults ? System.IO.Path.Join(folder, line) : line);
            else if (!inResults && string.Equals(System.IO.Path.GetDirectoryName(line), parent, StringComparison.OrdinalIgnoreCase))
                keys.Add(System.IO.Path.GetFileName(line));
            else
                keys.Add(line);
        }
        return keys;
    }

    /// <summary>
    /// Marks the shown rows that <paramref name="keys"/> name and takes every other mark off, so the next Delete takes
    /// only what the list names. The status line says how many keys named no shown entry. The list names entries one by
    /// one, so folders are marked whatever <see cref="MaskSelectsFolders"/> says.
    /// </summary>
    /// <param name="folder">The panel's folder when the keys were made.</param>
    /// <param name="search">The results the panel showed when the keys were made; null for its folder.</param>
    /// <returns>False when the panel no longer shows them, so the list marks nothing.</returns>
    internal bool MarkListed(IReadOnlySet<string> keys, string folder, PanelSearch? search)
    {
        if (_isClosed || (_visit is null && _search is null) || !ReferenceEquals(_search, search) || !IsAt(folder))
            return false;
        List<EntryRow> marks = [];
        HashSet<string> found = new(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Rows)
        {
            var key = search is null ? row.Name : System.IO.Path.Join(row.Folder, row.Name);
            if (keys.Contains(key))
            {
                marks.Add(row);
                found.Add(key);
            }
        }
        RequestMarks(marks);
        SetStatus(ref _editMessage, found.Count == keys.Count ? null : new PanelStatus.PartlyRestored(found.Count, keys.Count));
        return true;
    }

    /// <summary>
    /// Moves the cursor to the nearest marked row after it in the panel's order, or before it. Past the last marked row
    /// the cursor stays, so the person sees that there are no more.
    /// </summary>
    internal void GoToMark(bool forward)
    {
        // Without a cursor the person is on the `..` line, above every row.
        if (!HasMarks || Current is null && !forward)
            return;
        if (Nearest(MarkedRows().Contains, Current, forward) is { } row)
            RevealRequested?.Invoke(this, row);
    }

    /// <summary>
    /// The nearest shown row that <paramref name="matches"/> takes, after <paramref name="from"/> in the panel's order,
    /// or before it when <paramref name="forward"/> is false; without <paramref name="from"/>, the first such row, or
    /// the last.
    /// </summary>
    /// <returns>Null when no such row shows, or <paramref name="from"/> no longer shows.</returns>
    internal EntryRow? Nearest(Func<EntryRow, bool> matches, EntryRow? from, bool forward)
    {
        var rows = Rows;
        var sort = Sort;
        var fromIndex = -1;
        if (from is not null)
        {
            var position = 0;
            foreach (var row in rows)
            {
                if (ReferenceEquals(row, from))
                {
                    fromIndex = position;
                    break;
                }
                position++;
            }
            if (fromIndex < 0)
                return null;
        }

        EntryRow? best = null;
        var bestIndex = -1;
        var index = -1;
        foreach (var row in rows)
        {
            index++;
            if (!matches(row))
                continue;
            if (from is not null &&
                (forward ? !Precedes(from, fromIndex, row, index) : !Precedes(row, index, from, fromIndex)))
                continue;
            if (best is null || (forward ? Precedes(row, index, best, bestIndex) : Precedes(best, bestIndex, row, index)))
            {
                best = row;
                bestIndex = index;
            }
        }
        return best;

        // The table orders equal keys by their place in the listing, in both directions.
        bool Precedes(EntryRow first, int firstIndex, EntryRow second, int secondIndex) =>
            (sort?.Compare(first, second) ?? 0) is var order && order != 0 ? order < 0 : firstIndex < secondIndex;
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
                    (false, _, _) => new PanelStatus.NoSizes(),
                    (_, true, _) => new PanelStatus.SizesPartial(SomeUnavailable: unavailable),
                    (_, _, true) => new PanelStatus.SizesUnavailable(),
                    _ => (PanelStatus?)null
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
            var sized = entry.ApplySize(new FolderTotals(tally.Bytes, tally.Files, tally.Folders, source), out var counted);
            if (sized && IsCurrent())
                SizesChanged?.Invoke(this, [entry]);
            if (counted && IsCurrent())
                ValuesChanged?.Invoke(this, [entry]);
        }
    }

    internal void StopMeasuring()
    {
        if (_visit is not { Measurement: { } request } visit)
            return;

        request.Cancel();
        SetMeasurement(visit, null);
        if (_visit == visit && visit.Measurement is null)
            SetStatus(ref _sizeMessage, new PanelStatus.SizesStopped());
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
            case EntryEditOutcome.NameInUse or EntryEditOutcome.InvalidName or EntryEditOutcome.SourceChanged
                or EntryEditOutcome.UnresolvedPath or EntryEditOutcome.InvalidParent or EntryEditOutcome.Refused:
                SetStatus(ref _editMessage, new PanelStatus.EditRefused(prompt.Action, outcome));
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
            // The status line shows how far the copy of an archive inside another is written, until the read ends.
            var isReading = true;
            var unpacking = new Progress<ArchiveUnpacking>(progress =>
            {
                if (isReading && _request == request)
                    SetStatus(ref _listingMessage, new PanelStatus.OpeningInnerArchive(progress.Archive, progress.Bytes));
            });
            var read = await engine.ReadPlaceAsync(requested with { ReadsCreated = (Needs & ColumnNeeds.Created) != 0 },
                _visit?.Folder, changedOnDisk: false, request.Token, unpacking);
            isReading = false;
            if (_request != request)
            {
                if (read is FolderRead.Listed stale)
                    await stale.Rows.DisposeAsync();
                return null;
            }
            if (_listingMessage is PanelStatus.OpeningInnerArchive)
                SetStatus(ref _listingMessage, null);
            switch (read)
            {
                case FolderRead.Listed listed:
                    return listed.Rows;
                case FolderRead.NeedsPassword asked when engine.RequestPassword is { } ask:
                    // The password of another level was only tried here, so its refusal is not the person's mistake.
                    var wasWrong = asked.WasWrong && requested.Passwords?.Given.ContainsKey(asked.Archive) == true;
                    if (await ask(new PasswordPrompt(asked.Archive, wasWrong)) is not { } password)
                    {
                        if (_request == request)
                            SetStatus(ref _listingMessage, new PanelStatus.PasswordRefused(asked.Archive));
                        return null;
                    }
                    if (_request != request)
                        return null;
                    requested = requested with { Passwords = ArchivePasswords.Add(requested.Passwords, asked.Archive, password) };
                    break;
                // A file with an archive's extension that holds something else opens with its program, as Enter does.
                case FolderRead.NotArchive notArchive when requested.OpensArchive == ArchiveRequest.ByContent:
                    SetStatus(ref _listingMessage, new PanelStatus.NotArchive(notArchive.File));
                    return null;
                case FolderRead.NotArchive notArchive when requested.OpensArchive == ArchiveRequest.ByExtension:
                    var folder = System.IO.Path.GetDirectoryName(notArchive.File) ?? notArchive.File;
                    var error = await ShellOpen.OpenAsync(notArchive.File, folder);
                    if (_request == request)
                        SetStatus(ref _editMessage, PanelStatus.FromShell(error, System.IO.Path.GetFileName(notArchive.File)));
                    return null;
                case FolderRead.Unavailable { Problem: { } problem }:
                    SetStatus(ref _listingMessage, new PanelStatus.ArchiveUnavailable(problem));
                    return null;
                default:
                    SetStatus(ref _listingMessage, new PanelStatus.NotOpened(requested.Path));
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
            operations.Renamed -= OnRenamed;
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

    /// <summary>
    /// The names of the entries on screen that the index is asked about again every few seconds: the folders, and the
    /// files too while <see cref="Needs"/> holds the writes.
    /// </summary>
    internal void SetVisibleFolders(IReadOnlyList<string> names) => _visibleFolders = _search is null ? names : [];

    /// <summary>
    /// A column that now shows, or a sort, can need what the folder was read without: Date created reads the folder
    /// again from the disk when the index listed it, and a change of the index's columns asks the index again for the
    /// whole folder, so the values fill in and the count of missing ones is right.
    /// </summary>
    private void AskForNeeds(ColumnNeeds before)
    {
        var needs = Needs;
        if (needs == before || _visit is not { } visit || visit == _unwatched)
            return;
        if ((needs & ~before & ColumnNeeds.Created) != 0 && visit.Folder.Listing.Source == ListingSource.Index)
            visit.RequestRefresh();
        else if (((needs ^ before) & ColumnNeeds.FromIndex) != 0)
            visit.QueueAllSizes();
        if (((needs ^ before) & ColumnNeeds.FromIndex) != 0)
            PropertyChanged?.Invoke(this, new(nameof(IndexGap)));
    }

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
        _unwatched = null;
        previous?.Measurement?.Cancel();
        previous?.Stop.Cancel();

        var location = view.Folder.Listing.Folder;
        var left = Path;
        var pathChanged = !StringComparer.Ordinal.Equals(Path, location);
        // A new read of the same folder keeps the rows' values from the index until it answers again.
        if (!pathChanged && previous is not null)
        {
            visit.Written.UnionWith(previous.Written);
            visit.Gap = previous.Gap;
        }
        Path = location;
        var historyChanged = RecordVisit(location, historyIndex);
        var search = _search;
        _search = null;
        KeepFolderSort(search, null);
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
        if (pathChanged)
            ListChosen?.Invoke(this, EventArgs.Empty);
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
            if (_visit == visit && !Equals(previous?.Gap, visit.Gap))
                PropertyChanged?.Invoke(this, new(nameof(IndexGap)));
        }
        if (previous is null && _visit == visit)
            PropertyChanged?.Invoke(this, new(nameof(HasFolder)));
        if (pathChanged && _visit == visit)
            PropertyChanged?.Invoke(this, new(nameof(Path)));
        if (historyChanged && _visit == visit)
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        if (pathChanged && _visit == visit)
            Stepped?.Invoke(this, FolderStep.Between(left, location));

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
        ApplyFilters();
        PropertyChanged?.Invoke(this, new(nameof(Rows)));
        _ = Work.ObserveAsync(ReadFreeSpaceAsync(visit.Folder.Archive is { } archive
            ? System.IO.Path.GetDirectoryName(archive.DiskPath)! : visit.Folder.Listing.Folder));
        if (_visit == visit)
            SetStatus(ref _listingMessage, ListingStatus(visit.Folder));
    }

    /// <summary>What the status line says about a listing. Inside an archive it says why only View and Copy act there, or
    /// why the panel shows the nearest folder that opened instead of the place asked for.</summary>
    private static PanelStatus? ListingStatus(FolderRows folder) => folder.Archive switch
    {
        null => folder.Listing.Completeness == ListingCompleteness.Incomplete ? new PanelStatus.Incomplete() : null,
        _ when folder.Fallback is { } problem => new PanelStatus.ArchiveUnavailable(problem),
        { } archive => new PanelStatus.ReadOnlyArchive(archive.Failure?.Message, archive.RenamedEntries.Count),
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
                        var hadSelection = HasSelection;
                        visit.IsAvailable = false;
                        if (wasComparable)
                            PropertyChanged?.Invoke(this, new(nameof(CanCompare)));
                        if (hadSelection)
                            PropertyChanged?.Invoke(this, new(nameof(HasSelection)));
                        if (_visit == visit && _request is null)
                            SetStatus(ref _listingMessage, new PanelStatus.FolderUnavailable());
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
        // A folder of files alone has writes to ask for, but no size.
        if (visit.Folder.FoldedNames.Count > 0 || (Needs & ColumnNeeds.Writes) != 0)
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

    /// <summary>
    /// Asks the index once for the folder, or for the named entries, and puts the values in place. The rows, their
    /// order and the selection stay; a sort by a column that changed places its rows again.
    /// </summary>
    private async Task ApplySizesAsync(Visit visit, IReadOnlyList<string>? names)
    {
        var folder = visit.Folder;
        var needs = Needs;
        var writes = (needs & ColumnNeeds.Writes) != 0;
        var answer = await engine.ReadSizesAsync(folder, names, needs, showHiddenFiles(), visit.Stop.Token);
        var changes = answer.Changes;
        List<EntryRow>? resized = null;
        List<EntryRow>? changed = null;
        HashSet<string>? written = writes && answer.IsAnswered ? new(StringComparer.Ordinal) : null;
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
                var counted = false;
                if (change.Totals is { } totals && change.Row.ApplySize(totals, out counted))
                    (resized ??= []).Add(change.Row);
                var rewritten = writes && change.Row.ApplyWrites(change.Writes);
                if (counted || rewritten)
                    (changed ??= []).Add(change.Row);
                if (change.Row.Writes is not null)
                    written?.Add(change.Row.Name);
            }
            if (end < changes.Count)
                await Task.Yield();
        }
        if (_visit != visit)
            return;
        if (written is not null)
            ClearWrites(visit, names, written, ref changed);
        if (names is null && !Equals(visit.Gap, answer.Gap))
        {
            visit.Gap = answer.Gap;
            PropertyChanged?.Invoke(this, new(nameof(IndexGap)));
        }
        if (resized is not null)
            SizesChanged?.Invoke(this, resized);
        if (changed is not null)
            ValuesChanged?.Invoke(this, changed);
    }

    /// <summary>
    /// An entry the answer left out was not written in the last hour, so the writes it showed go; an entry the request
    /// did not name keeps them.
    /// </summary>
    private static void ClearWrites(Visit visit, IReadOnlyList<string>? names, HashSet<string> written,
        ref List<EntryRow>? changed)
    {
        HashSet<string>? asked = names is null ? null : new(names, StringComparer.Ordinal);
        foreach (var name in visit.Written)
        {
            if (written.Contains(name) || asked?.Contains(name) == false)
                continue;
            if (visit.Folder.Find(name) is { } row && row.ApplyWrites(null))
                (changed ??= []).Add(row);
        }
        visit.Written.RemoveWhere(name => !written.Contains(name) && asked?.Contains(name) != false);
        visit.Written.UnionWith(written);
    }

    private void SetStatus(ref PanelStatus? message, PanelStatus? value)
    {
        var previous = Status;
        message = value;
        if (!Equals(previous, Status))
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

        /// <summary>What the last answer of the index for the whole folder left without a value.</summary>
        internal IndexGap? Gap { get; set; }

        /// <summary>The names of the rows that show writes, so an answer that leaves one out takes its writes away.</summary>
        internal HashSet<string> Written { get; } = new(StringComparer.Ordinal);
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
