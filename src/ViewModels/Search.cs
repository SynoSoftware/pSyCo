using System.ComponentModel;
using Syno.Files;
using Syno.Index;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>The index reads behind <see cref="Search"/>, so its checks can answer without gozlerd.</summary>
internal interface IResultSource
{
    Task<SearchOpening> OpenAsync(SearchQuery query, SearchSort order, SearchFields fields, CancellationToken cancellationToken);
    Task<SearchOpening> ReadAsync(SearchOpening.Indexed current, SearchRange range, bool checkMatches, SearchFields fields,
        CancellationToken cancellationToken);
    Task<SearchOpening> SortAsync(SearchOpening.Indexed current, SearchSort order, SearchRange range, SearchFields fields,
        CancellationToken cancellationToken);
    Task<SearchOpening> RefreshAsync(SearchOpening.Indexed current, SearchRange range, SearchFields fields,
        CancellationToken cancellationToken);
    Task<SearchExportOutcome> ExportAsync(SearchQuery query, SearchExport export, IProgress<ulong> progress,
        CancellationToken cancellationToken);
}

/// <summary>
/// The Search page's state: the typed text, match options and filters, the answer the index gave for them,
/// the result windows read for the rows on screen and the selection, and the acts on the selected
/// entries. A reply that no longer belongs to the latest request, or that arrives while the page
/// is hidden, is dropped.
/// </summary>
public sealed partial class Search : INotifyPropertyChanged, IInspectorSource
{
    // gozler-ui's delay: a search starts 150 ms after the last keystroke, and "Searching…" shows
    // only for a search that has not answered in 300 ms, so a fast answer changes the page once.
    private static readonly TimeSpan TypingDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan QuietDelay = TimeSpan.FromMilliseconds(300);
    // gozler-ui's live tick: the rows on screen are read again this often while the page shows.
    private static readonly TimeSpan LiveInterval = TimeSpan.FromSeconds(3);
    private static readonly SearchRange FirstWindow = new(0, SearchRange.Limit);
    private const int WindowRows = (int)SearchRange.Limit;

    // File Explorer asks before it opens more than 15 items, so Open file location stops there.
    private const int OpenLimit = 15;

    /// <summary>
    /// The most rows one answer lists. The table holds one row object per position, so a broader
    /// answer lists its first rows in the chosen order and its summary gives the full count.
    /// </summary>
    internal const int RowLimit = 100_000;

    private readonly IResultSource _source;
    private readonly MainViewModel _shell;
    private readonly Func<string, Task> _showInCommander;
    private ReadCancellation? _request;
    private ReadCancellation? _ticks;
    private Answer? _answer;
    private string _text = string.Empty;
    private QueryOptions _options = new(MatchPath: true, Match: QueryMatch.WordStart);
    private string _settledText = string.Empty;
    private QueryOptions? _settledOptions;
    private SearchFields _fields = SearchFields.Basic;
    private QuerySyntaxException? _queryError;
    private ActionFailure? _actionError;
    private SearchSort _order;
    private ResultRow? _current;
    private ResultRow[] _selected = [];
    private HashSet<int> _selectedWindows = [];
    private SelectionFacts _selection;
    private IReadOnlyList<object> _realized = [];
    private bool _isSearching;
    private bool _isShown;
    private bool _isClosed;

    internal Search(FileSearch files, MainViewModel shell, Func<string, Task> showInCommander,
        Operations? operations = null, SearchFilterPane? filterPane = null, IndexHealth? index = null)
        : this(new FileSearchSource(files), shell, showInCommander, operations, filterPane, index) { }

    /// <param name="shell">The window's model, whose visible page decides whether Search works.</param>
    /// <param name="operations">The window's file operations; null leaves Copy to folder, Move to folder and Delete out.</param>
    /// <param name="filterPane">The filter pane as the last run kept it; null starts it hidden and clear.</param>
    /// <param name="index">The index service's state, whose volumes the Location list names; null lists no volume.</param>
    internal Search(IResultSource source, MainViewModel shell, Func<string, Task> showInCommander,
        Operations? operations = null, SearchFilterPane? filterPane = null, IndexHealth? index = null)
    {
        _source = source;
        _shell = shell;
        _showInCommander = showInCommander;
        _operations = operations;
        _index = index;
        if (filterPane is not null)
        {
            _filters = _savedFilters = filterPane.Filters;
            _latestFolders = filterPane.LatestFolders;
            _isFilterPaneOpen = filterPane.IsOpen;
        }
        Strings.Changed += ApplyText;
        if (operations is not null)
        {
            operations.EntriesTaken += OnEntriesTaken;
            operations.Ended += OnOperationEnded;
            if (!operations.Taken.IsEmpty)
                PublishTaken();
        }
        shell.PropertyChanged += OnShellChanged;
        SetShown(shell.VisiblePage == PageId.Search);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised when the rows at the selected positions now hold other files, as after a
    /// refresh, or when operations took every selected row. The model has already selected the given
    /// row, the focused file at its new position, or nothing; the view shows the same.</summary>
    internal event Action<ResultRow?>? SelectionReplaced;

    /// <summary>The rows of the shown answer, one per position; an entry fills in when its window is read.</summary>
    public IReadOnlyList<ResultRow> Rows => _answer?.Rows ?? [];

    /// <summary>Changes when <see cref="Rows"/> holds another answer, a new search or a new order;
    /// a <see cref="Rows"/> change without it is the same answer with another count.</summary>
    internal long ListVersion { get; private set; }

    internal string Text => _text;

    public bool MatchCase => _options.MatchCase;
    public bool MatchPath => _options.MatchPath;
    public QueryMatch Match => _options.Match;

    internal SearchState State => _answer switch
    {
        null => _queryError is null ? SearchState.Waiting : SearchState.InvalidQuery,
        { Slots.Length: > 0 } => SearchState.Found,
        _ when _queryError is not null => SearchState.InvalidQuery,
        { Failure: not null } => SearchState.Unavailable,
        _ => SearchState.NoMatches
    };

    public string Summary => _isSearching ? Strings.Get("search", "searching") : _answer is { Slots.Length: > 0 } answer
        ? (ulong)answer.Slots.Length < answer.Total
            ? Strings.Format("search", "results_first", answer.Slots.Length, answer.Total)
            : Strings.FormatCount("search", "results", (long)answer.Total)
        : string.Empty;

    /// <summary>How many rows are selected and, once every selected row is read, the files' total
    /// size and how many sizes are unknown: "3 selected, 12.4 MiB, 1 size unknown".</summary>
    public string SelectionSummary
    {
        get
        {
            if (_selected.Length == 0)
                return string.Empty;
            return _selection.Unread == 0 && ByteSize.Total(_selection.Files, _selection.UnknownSizes, _selection.Bytes) is { } size
                ? Strings.FormatCount("search", "selected_size", _selected.Length, size)
                : Strings.FormatCount("search", "selected", _selected.Length);
        }
    }

    /// <summary>The one line about the shown answer: a failed action, a query that does not
    /// parse while older results stay listed, or what the answer is missing.</summary>
    public string Notice => _actionError?.Text ?? State switch
    {
        SearchState.Found when _queryError is { } error => Describe(error),
        SearchState.Found or SearchState.NoMatches => _answer!.Gaps,
        _ => string.Empty
    };

    public bool IsNoticeError => _actionError is not null || State == SearchState.Found && _queryError is not null;

    public string EmptyTitle => State switch
    {
        SearchState.Waiting => Strings.Get("search", "empty_waiting"),
        SearchState.NoMatches => Strings.Get("search", "empty_no_matches"),
        SearchState.InvalidQuery => Strings.Get("search", "empty_invalid"),
        SearchState.Unavailable => Strings.Get("search", "empty_unavailable"),
        _ => string.Empty
    };

    public string EmptyDetail => State switch
    {
        SearchState.InvalidQuery => Describe(_queryError!),
        SearchState.Unavailable => Describe(_answer!.Failure!),
        _ => string.Empty
    };

    public bool CanRetry => State == SearchState.Unavailable;

    /// <summary>The current row names an entry that Open and Show in Commander can act on.</summary>
    public bool CanAct => _current?.Entry is { IsGone: false };

    /// <summary>The selected entries, at most 15, are read, so Explorer can show them.</summary>
    public bool CanOpenLocation => _selection is { Unread: 0, Count: > 0 and <= OpenLimit } && _selection.Gone < _selection.Count;

    /// <summary>The selected entries are read, so their paths or names can be copied.</summary>
    public bool CanCopy => _selection is { Unread: 0, Count: > 0 } && _selection.Gone < _selection.Count;

    /// <summary>Exactly one entry is selected, read and not gone.</summary>
    public bool CanShowProperties => _selection is { Count: 1, Unread: 0, Gone: 0 };

    /// <summary>The selected rows, or the current row when none is selected and no operation took it.</summary>
    private ResultRow[] Targets => _selected.Length > 0 || _current is null || _current.IsTaken ? _selected : [_current];

    /// <summary>
    /// Typing searches once it pauses; off, the typed text waits for Enter, and a change of the match options, the
    /// order or the filters still searches for it, as in gozler-ui. The window sets it from the settings.
    /// </summary>
    internal static bool SearchesAsYouType { get; set; } = true;

    /// <summary>
    /// An empty box with no filter lists every indexed file and folder, as Everything does; off, it lists nothing. The
    /// window sets it from the settings and then calls <see cref="ApplyEmptyBoxAsync"/>.
    /// </summary>
    internal static bool ListsEverythingWhenEmpty { get; set; }

    /// <summary>Takes the typed text, and searches for it once typing pauses when <see cref="SearchesAsYouType"/>.</summary>
    /// <returns>Completes when the text's outcome shows, or when a newer request replaced it.</returns>
    internal Task FindAsync(string text)
    {
        if (_isClosed || text == _text)
            return Task.CompletedTask;
        _text = text;
        return SearchesAsYouType ? RunAsync(text, delay: text.Length > 0) : Task.CompletedTask;
    }

    /// <summary>Shows what an empty box now lists, after <see cref="ListsEverythingWhenEmpty"/> changed. A hidden page
    /// shows it when it shows again.</summary>
    internal Task ApplyEmptyBoxAsync()
    {
        if (_isClosed || !string.IsNullOrWhiteSpace(_text) || !_filters.IsClear)
            return Task.CompletedTask;
        _settledOptions = null;
        return CatchUpAsync();
    }

    /// <summary>Searches again with these match options when they differ from the current ones.</summary>
    internal Task SetMatchAsync(QueryMatch match, bool matchCase, bool matchPath)
    {
        var options = _options with { Match = match, MatchCase = matchCase, MatchPath = matchPath };
        if (_isClosed || options == _options)
            return Task.CompletedTask;
        _options = options;
        return CatchUpAsync();
    }

    /// <summary>Searches for the typed text at once when its outcome is not shown yet, as Enter does.</summary>
    /// <returns>True when the typed text's results are listed.</returns>
    internal async Task<bool> SubmitAsync()
    {
        if (!IsSettled && !await RunAsync(_text, delay: false))
            return false;
        return IsSettled && State == SearchState.Found;
    }

    /// <summary>
    /// Enter in the search box: opens the current result, or the first, as soon as the typed text's results are listed, so a
    /// person types a name and presses Enter to reach it. With <see cref="SearchesAsYouType"/> off, Enter only searches.
    /// </summary>
    /// <param name="locate">Shows the result in Commander in place of opening it.</param>
    internal async Task EnterAsync(bool locate)
    {
        if (!SearchesAsYouType)
        {
            await RefreshAsync();
            return;
        }
        if (!await SubmitAsync())
            return;
        var row = _current is { } current && Holds(current) ? current : Rows[0];
        await (locate ? ShowInCommanderAsync(row) : OpenAsync(row));
    }

    internal Task RetryAsync() => RunAsync(_text, delay: false);

    /// <summary>Runs the shown search again. The rows stay in place and are read again, and the
    /// focused file stays focused where it is still on screen.</summary>
    internal Task RefreshAsync()
    {
        if (_isClosed || !_isShown)
            return Task.CompletedTask;
        return IsSettled && _answer is { Current: not null } answer ? RefreshAnswerAsync(answer) : RunAsync(_text, delay: false);
    }

    internal Task SortAsync(SearchSort order)
    {
        if (_isClosed || order == _order)
            return Task.CompletedTask;
        _order = order;
        return CatchUpAsync();
    }

    /// <summary>The facts the shown columns need. A fact the read rows lack is read again for them.</summary>
    internal Task SetFieldsAsync(SearchFields fields)
    {
        // The selection's total and the inspector read the sizes, dates and attributes whatever columns show.
        fields |= SearchFields.Basic;
        if (_isClosed || fields == _fields)
            return Task.CompletedTask;
        var added = fields & ~_fields;
        _fields = fields;
        if (added == 0)
            return Task.CompletedTask;
        // The search that runs asked for the facts of the columns before this change.
        if (_request is not null && !IsSettled)
            return RunAsync(_text, delay: false);
        if (_answer is not { Current: not null } answer)
            return Task.CompletedTask;
        answer.StopReading();
        answer.Loaded.Clear();
        return ReadWindowsAsync();
    }

    /// <summary>The rows the table realizes; the windows that hold them are read.</summary>
    internal Task ReadVisibleAsync(IReadOnlyList<object> realized)
    {
        _realized = realized;
        return ReadWindowsAsync();
    }

    /// <summary>Accepts the table's selection. The windows of selected rows not read yet are read,
    /// so the size and the acts on the selection follow when they arrive.</summary>
    internal Task SelectAsync(IReadOnlyList<object> items, ResultRow? current)
    {
        // The table can still name rows of the answer this one replaced.
        _current = current is not null && Holds(current) ? current : null;
        _selected = [.. items.OfType<ResultRow>().Where(row => Holds(row) && !row.IsTaken)];
        _selectedWindows = [.. _selected.Select(row => row.Position / WindowRows)];
        PublishSelection();
        return _selected.Length > 0 ? ReadWindowsAsync() : Task.CompletedTask;
    }

    internal bool Holds(ResultRow row) => _answer?.Holds(row) == true;

    /// <summary>Opens a file with its program. A folder shows in Commander rather than in
    /// Explorer, as gozler-ui's Search does.</summary>
    internal async Task OpenAsync(ResultRow row)
    {
        if (row.Entry is not { Path: { } path } entry)
            return;
        if (entry.IsDirectory)
        {
            await ShowInCommanderAsync(row);
            return;
        }

        SetActionError(null);
        var error = await ShellOpen.OpenAsync(path, Path.GetDirectoryName(path) ?? path);
        if (_isClosed)
            return;
        SetActionError(new ActionFailure(error, row.Name));
    }

    internal Task ShowInCommanderAsync(ResultRow row) =>
        row.Entry is { Path: { } path } ? _showInCommander(path) : Task.CompletedTask;

    /// <summary>Opens Explorer at the selected entries, each selected in its folder.</summary>
    internal async Task OpenLocationAsync()
    {
        if (!CanOpenLocation)
            return;
        SetActionError(null);
        var failure = await ShellItem.ShowInExplorerAsync(TargetPaths(Targets));
        if (_isClosed)
            return;
        SetActionError(failure is { } failed ? new ActionFailure(failed.Error, ResultRow.NameOf(failed.Path)) : null);
    }

    /// <summary>Shows the shell's Properties dialog of the selected entry.</summary>
    internal async Task ShowPropertiesAsync()
    {
        if (!CanShowProperties || Targets[0].Entry is not { Path: { } path })
            return;
        SetActionError(null);
        var failure = await ShellItem.ShowPropertiesAsync([path]);
        if (_isClosed)
            return;
        SetActionError(failure is { } failed ? new ActionFailure(failed.Error, ResultRow.NameOf(failed.Path)) : null);
    }

    /// <summary>Puts each selected entry's full path, in double quotes, on its own line of the
    /// clipboard, as File Explorer's Copy as path does.</summary>
    internal Task CopyPathsAsync() => CopyAsync(static path => $"\"{path}\"");

    /// <summary>Puts each selected entry's name on its own line of the clipboard.</summary>
    internal Task CopyNamesAsync() => CopyAsync(ResultRow.NameOf);

    private async Task CopyAsync(Func<string, string> line)
    {
        if (!CanCopy)
            return;
        var rows = Targets;
        SetActionError(null);
        var text = await Task.Run(() => string.Join("\r\n", TargetPaths(rows).Select(line)));
        var error = await ShellItem.CopyTextAsync(text);
        if (_isClosed)
            return;
        SetActionError(new ActionFailure(error, Name: null));
    }

    private static string[] TargetPaths(ResultRow[] rows) => [.. rows.Select(row => row.Entry?.Path).OfType<string>()];

    /// <summary>The Search page is the window's visible page, so Search works.</summary>
    internal bool IsShown => _isShown;

    private void OnShellChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(MainViewModel.VisiblePage))
            SetShown(_shell.VisiblePage == PageId.Search);
    }

    /// <summary>While hidden the page does no work, and replies that arrive are dropped. Shown
    /// again, it searches for text that has no outcome yet and reads the rows on screen.</summary>
    private void SetShown(bool shown)
    {
        if (_isClosed || shown == _isShown)
            return;
        _isShown = shown;
        if (!shown)
            Stop();
        else
        {
            StartTicks();
            FollowVolumes();
            _ = Work.ObserveAsync(CatchUpAsync());
            _ = Work.ObserveAsync(ReadWindowsAsync());
        }
        Raise(nameof(IsShown));
    }

    /// <summary>Cancels every search, read and export, and stops observing file operations. Nothing is
    /// retained that needs releasing: a disk walk that arrives is disposed when it arrives, and an
    /// export deletes its partial file.</summary>
    internal Task CloseAsync()
    {
        _isClosed = true;
        _shell.PropertyChanged -= OnShellChanged;
        Strings.Changed -= ApplyText;
        Stop();
        CancelExport();
        StopObservingOperations();
        return Task.CompletedTask;
    }

    private static readonly string[] Worded =
    [
        nameof(Summary), nameof(SelectionSummary), nameof(Notice), nameof(EmptyTitle), nameof(EmptyDetail), nameof(ExportStatus)
    ];

    /// <summary>Words the page's text again in the new language: the model's own lines and the rows on screen. A row
    /// off screen words its text when a cell shows it.</summary>
    private void ApplyText()
    {
        foreach (var name in Worded)
            Raise(name);
        foreach (var item in _realized)
            (item as ResultRow)?.RefreshText();
    }

    private bool IsSettled => _settledText == _text && _settledOptions == _options && _settledFilters == _filters;

    private void Stop()
    {
        var request = _request;
        _request = null;
        request?.Cancel();
        _ticks?.Cancel();
        _ticks = null;
        FollowVolumes();
        _answer?.StopReading();
        if (_isSearching)
        {
            _isSearching = false;
            Raise(nameof(Summary));
        }
    }

    /// <summary>Runs what the shown answer lacks: the typed text with the current options, or the chosen order.</summary>
    private Task CatchUpAsync()
    {
        if (!IsSettled)
            return RunAsync(_text, delay: false);
        if (_answer is { Current: { } current, Slots.Length: > 1 } && current.Order != _order)
            return RunAsync(_settledText, delay: false, current);
        return Task.CompletedTask;
    }

    /// <returns>True when this request's outcome shows.</returns>
    private async Task<bool> RunAsync(string text, bool delay, SearchOpening.Indexed? reorder = null)
    {
        if (_isClosed || !_isShown)
            return false;

        var options = _options;
        var filters = _filters;
        var previous = _request;
        await using var request = new ReadCancellation();
        _request = request;
        previous?.Cancel();
        try
        {
            if (delay)
                await Task.Delay(TypingDelay, request.Token);

            var query = reorder?.Query;
            if (reorder is null)
            {
                if (string.IsNullOrWhiteSpace(text) && filters.IsClear && !ListsEverythingWhenEmpty)
                {
                    SettleText(text, options, filters, null);
                    ShowAnswer(null);
                    return true;
                }
                try
                {
                    query = Compose(text, options, filters);
                }
                catch (QuerySyntaxException error)
                {
                    SettleText(text, options, filters, error);
                    Present();
                    return true;
                }
            }

            _ = Work.ObserveAsync(ShowSearchingAsync(request));
            var opening = await (reorder is null
                ? _source.OpenAsync(query!, _order, _fields, request.Token)
                : _source.SortAsync(reorder, _order, FirstWindow, _fields, request.Token));
            if (_request != request)
            {
                await ReleaseAsync(opening);
                return false;
            }
            if (opening is SearchOpening.Filesystem disk)
                await disk.Search.DisposeAsync();
            var answer = await Task.Run(() => Answer.From(opening, query!, _taken), request.Token);
            if (_request != request)
                return false;

            if (reorder is null)
                SettleText(text, options, filters, null);
            _isSearching = false;
            ShowAnswer(answer);
            return true;
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            if (_request == request)
                _request = null;
        }
    }

    private async Task ShowSearchingAsync(ReadCancellation request)
    {
        try
        {
            await Task.Delay(QuietDelay, request.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_request == request && !_isSearching)
        {
            _isSearching = true;
            Raise(nameof(Summary));
        }
    }

    /// <summary>Asks for the current matches in the same order and takes them into the shown rows,
    /// so the list keeps its place. The window on screen is read first.</summary>
    private async Task RefreshAnswerAsync(Answer answer)
    {
        var previous = _request;
        await using var request = new ReadCancellation();
        _request = request;
        previous?.Cancel();
        try
        {
            var offset = VisibleWindows(answer) is { } windows ? windows.First * WindowRows : 0;
            var opening = await _source.RefreshAsync(answer.Current!, new SearchRange((uint)offset, SearchRange.Limit),
                _fields, request.Token);
            if (_request != request || _answer != answer)
            {
                await ReleaseAsync(opening);
                return;
            }

            var focused = _current?.Entry?.Path;
            answer.StopReading();
            answer.Loaded.Clear();
            if (!AcceptWindow(answer, opening, replacesSelection: false))
                return;
            ReplaceSelection(focused is null ? null : answer.Find(focused, offset));
            _ = Work.ObserveAsync(ReadWindowsAsync());
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        finally
        {
            if (_request == request)
                _request = null;
        }
    }

    private void StartTicks()
    {
        if (_ticks is not null || _isClosed || !_isShown)
            return;
        var ticks = _ticks = new ReadCancellation();
        _ = Work.ObserveAsync(TickAsync(ticks));
    }

    private async Task TickAsync(ReadCancellation ticks)
    {
        await using var owned = ticks;
        using var timer = new PeriodicTimer(LiveInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ticks.Token))
                await ReadLiveAsync();
        }
        catch (OperationCanceledException) when (ticks.Token.IsCancellationRequested)
        {
        }
    }

    /// <summary>One live tick: the rows on screen are read again, and that read asks whether the
    /// matches changed. Sorted by Writes or Written, the search runs again, because a new writer
    /// rises only in a new search.</summary>
    private Task ReadLiveAsync()
    {
        if (_request is not null || _answer is not { Current: not null } answer)
            return Task.CompletedTask;
        if (_order.Key is SearchSortKey.Writes or SearchSortKey.Written)
            return RefreshAnswerAsync(answer);
        if (VisibleWindows(answer) is not { } windows)
            return Task.CompletedTask;
        for (var window = windows.First; window <= windows.Last; window++)
            answer.Loaded.Remove(window);
        answer.CheckMatches = true;
        return ReadWindowsAsync();
    }

    private void SettleText(string text, QueryOptions options, SearchFilters filters, QuerySyntaxException? error)
    {
        _settledText = text;
        _settledOptions = options;
        _settledFilters = filters;
        _queryError = error;
        _actionError = null;
        _isSearching = false;
    }

    private void ShowAnswer(Answer? answer)
    {
        var previous = _answer;
        _answer = answer;
        previous?.StopReading();
        ListVersion++;
        Raise(nameof(Rows));
        _current = null;
        _selected = [];
        _selectedWindows = [];
        PublishSelection();
        Present();
        ReleaseEnded();
        if (answer?.Current is not null)
            StartTicks();
    }

    private Task ReadWindowsAsync()
    {
        if (!_isShown || _answer is not { Current: not null } answer)
            return Task.CompletedTask;
        // A running loop reads the latest rows on screen after its current window.
        if (answer.Reads is not null)
            return answer.Reading;
        return answer.Reading = ReadAnswerAsync(answer);
    }

    private async Task ReadAnswerAsync(Answer answer)
    {
        await using var reads = new ReadCancellation();
        answer.Reads = reads;
        try
        {
            while (_answer == answer && answer.Reads == reads && NextWindow(answer) is { } offset)
            {
                var range = new SearchRange((uint)offset, (uint)Math.Min(WindowRows, answer.Slots.Length - offset));
                var checkMatches = answer.CheckMatches;
                answer.CheckMatches = false;
                var opening = await _source.ReadAsync(answer.Current!, range, checkMatches, _fields, reads.Token);
                if (_answer != answer || answer.Reads != reads)
                {
                    await ReleaseAsync(opening);
                    return;
                }
                if (!AcceptWindow(answer, opening, replacesSelection: true))
                    return;
                if (checkMatches && answer.Current!.Page.MatchesChanged && _request is null)
                {
                    _ = Work.ObserveAsync(RefreshAnswerAsync(answer));
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (reads.Token.IsCancellationRequested)
        {
        }
        finally
        {
            if (answer.Reads == reads)
                answer.Reads = null;
        }
    }

    /// <returns>The first and last window that hold a row on screen, or null when no row of this answer is.</returns>
    private (int First, int Last)? VisibleWindows(Answer answer)
    {
        int first = int.MaxValue, last = -1;
        foreach (var item in _realized)
        {
            if (item is ResultRow row && answer.Holds(row))
            {
                first = Math.Min(first, row.Position);
                last = Math.Max(last, row.Position);
            }
        }
        return last < 0 ? null : (first / WindowRows, last / WindowRows);
    }

    /// <returns>The offset of the first unread window that holds a row on screen, then of one that
    /// holds a selected row.</returns>
    private int? NextWindow(Answer answer)
    {
        if (VisibleWindows(answer) is { } windows)
        {
            for (var window = windows.First; window <= windows.Last; window++)
            {
                if (!answer.Loaded.Contains(window))
                    return window * WindowRows;
            }
        }
        foreach (var window in _selectedWindows)
        {
            if (!answer.Loaded.Contains(window) && window * WindowRows < answer.Slots.Length)
                return window * WindowRows;
        }
        return null;
    }

    /// <param name="replacesSelection">A new snapshot moves files to other positions, so the
    /// selection is replaced, unless the caller replaces it itself.</param>
    /// <returns>True when reading may go on.</returns>
    private bool AcceptWindow(Answer answer, SearchOpening opening, bool replacesSelection)
    {
        if (opening is not SearchOpening.Indexed indexed)
        {
            // Without a scope the engine answers a read with the index or with its failure; the
            // rows already read stay, and the next scroll reads again.
            _ = Work.ObserveAsync(ReleaseAsync(opening));
            if (opening is SearchOpening.Unavailable failed)
            {
                answer.ReadFailure = failed.Index;
                Present();
            }
            return false;
        }

        var page = indexed.Page;
        // Only windows of one retained snapshot share positions, so the other windows are read
        // again; their rows keep the old values until then.
        var moved = page.Snapshot is { } snapshot && snapshot != answer.Current!.Page.Snapshot;
        if (moved)
            answer.Loaded.Clear();
        answer.Current = indexed;
        answer.ReadFailure = null;
        if (answer.Resize(page.Total))
            Raise(nameof(Rows));
        answer.Fill(page);
        answer.Coverage = CoverageOf(page);
        Present();
        if (moved && replacesSelection && (_selected.Length > 0 || _current is not null))
            ReplaceSelection(null);
        else if (Touches(page))
            PublishSelection();
        return true;
    }

    /// <summary>Selects <paramref name="row"/> alone, or nothing, here and in the view, when the
    /// selected positions now hold other files. The model does not wait for the view, so no act
    /// reaches a file the person did not select.</summary>
    private void ReplaceSelection(ResultRow? row)
    {
        _current = row;
        _selected = row is null ? [] : [row];
        _selectedWindows = row is null ? [] : [row.Position / WindowRows];
        PublishSelection();
        SelectionReplaced?.Invoke(row);
    }

    /// <returns>True when the page holds a selected row or the current row.</returns>
    private bool Touches(SearchPage page)
    {
        var window = (int)page.Offset / WindowRows;
        return _selectedWindows.Contains(window) || _current is { } current && current.Position / WindowRows == window;
    }

    private void PublishSelection()
    {
        var previous = _selection;
        _selection = SelectionFacts.Measure(Targets);
        PublishMarks(previous);
        Raise(nameof(SelectionSummary));
        Raise(nameof(CanAct));
        Raise(nameof(CanOpenLocation));
        Raise(nameof(CanCopy));
        Raise(nameof(CanShowProperties));
        Raise(nameof(CanOperate));
    }

    private static async Task ReleaseAsync(SearchOpening opening)
    {
        if (opening is SearchOpening.Filesystem disk)
            await disk.Search.DisposeAsync();
    }

    /// <param name="failure">An act's result; one with nothing to tell, as a success or a cancelled prompt, clears the line.</param>
    private void SetActionError(ActionFailure? failure)
    {
        if (failure?.Text is null)
            failure = null;
        if (_actionError == failure)
            return;
        _actionError = failure;
        Raise(nameof(Notice));
        Raise(nameof(IsNoticeError));
    }

    private static readonly string[] Presented =
    [
        nameof(Summary), nameof(Notice), nameof(IsNoticeError), nameof(EmptyTitle), nameof(EmptyDetail), nameof(CanRetry),
        nameof(CanExport)
    ];

    private void Present()
    {
        foreach (var name in Presented)
            Raise(name);
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new(name));

    // A filter's error has no column, because the person did not type its text. The parser's message stays English.
    private static string Describe(QuerySyntaxException error) =>
        error.Column > 0 ? Strings.Format("search", "query_error", error.Column, error.Message) : error.Message;

    private static string Describe(IndexFailure failure) => failure.Kind switch
    {
        IndexFailureKind.Unavailable => Strings.Get("search", "index_unavailable"),
        IndexFailureKind.TimedOut => Strings.Get("search", "index_timed_out"),
        IndexFailureKind.Untrusted => Strings.Get("search", "index_untrusted"),
        IndexFailureKind.Incompatible => Strings.Get("search", "index_incompatible"),
        IndexFailureKind.Refused => Strings.Format("search", "index_refused", failure.Message),
        IndexFailureKind.UnknownRequest => Strings.Format("search", "index_unknown_request", failure.Message),
        _ => Strings.Format("search", "index_failed", failure.Message)
    };

    private static SearchCoverage CoverageOf(SearchPage page) =>
        new(page.IndexReady, page.HasIncompleteCoverage, page.HasPendingMetadata, page.HasPartialWrites,
            page.SkippedParts, page.ExcludedScopes, page.MissingScopes);

    /// <summary>What an answer or an export is missing, so a partial answer says so.</summary>
    private static string Describe(SearchCoverage coverage, bool readFailed = false)
    {
        List<string> gaps = [];
        if (readFailed)
            gaps.Add(Strings.Get("search", "gap_read_failed"));
        if (!coverage.IndexReady)
            gaps.Add(Strings.Get("search", "gap_building"));
        else if (coverage.HasIncompleteCoverage)
            gaps.Add(Strings.Get("search", "gap_incomplete"));
        if (coverage.MissingScopes.Count > 0)
            gaps.Add(Strings.Format("search", "gap_not_indexed", string.Join(", ", coverage.MissingScopes)));
        if (coverage.SkippedParts.Count > 0)
            gaps.Add(Strings.Format("search", "gap_ignored", string.Join(", ", coverage.SkippedParts)));
        if (coverage.HasPendingMetadata)
            gaps.Add(Strings.Get("search", "gap_pending"));
        return string.Join(" · ", gaps);
    }

    /// <summary>A shell act or a clipboard copy that failed, worded when the notice line reads it.</summary>
    /// <param name="Name">The entry the act named; null for the clipboard.</param>
    private readonly record struct ActionFailure(int Error, string? Name)
    {
        /// <summary>What to tell the person; null when there is nothing to say, as for a success.</summary>
        internal string? Text => Name is null ? ShellItem.DescribeClipboard(Error) : ShellOpen.Describe(Error, Name);
    }

    /// <summary>What the selected rows, or the current row, hold: how many, how many are not read
    /// yet or gone, and the total of the files' known sizes.</summary>
    private readonly record struct SelectionFacts(int Count, int Unread, int Gone, int Files, int UnknownSizes, ulong Bytes)
    {
        internal static SelectionFacts Measure(ResultRow[] rows)
        {
            int unread = 0, gone = 0, files = 0, unknown = 0;
            ulong bytes = 0;
            foreach (var row in rows)
            {
                switch (row.Entry)
                {
                    case null:
                        unread++;
                        break;
                    case { IsGone: true }:
                        gone++;
                        break;
                    case { IsDirectory: true }:
                        break;
                    case { Bytes: { } size }:
                        files++;
                        bytes += size;
                        break;
                    default:
                        files++;
                        unknown++;
                        break;
                }
            }
            return new(rows.Length, unread, gone, files, unknown, bytes);
        }
    }

    /// <summary>One answer in one order: its rows, the windows read, and the index state that
    /// further reads continue from.</summary>
    private sealed class Answer
    {
        private readonly TakenPaths _taken;

        private Answer(ResultRow[] slots, ulong total, SearchQuery query, TakenPaths taken)
        {
            Slots = slots;
            Rows = Array.AsReadOnly(slots);
            Total = total;
            Query = query;
            _taken = taken;
        }

        internal ResultRow[] Slots { get; private set; }
        internal IReadOnlyList<ResultRow> Rows { get; private set; }
        internal ulong Total { get; private set; }

        /// <summary>The search this answer lists, which Export runs again without a row limit.</summary>
        internal SearchQuery Query { get; }

        /// <summary>The index answer that later windows are read from; null when the rows are all
        /// there is, as for a failure or a disk walk.</summary>
        internal SearchOpening.Indexed? Current { get; set; }

        internal IndexFailure? Failure { get; private init; }
        internal IndexFailure? ReadFailure { get; set; }

        /// <summary>What the index's latest window says it lacks; null for a disk walk or a failure.</summary>
        internal SearchCoverage? Coverage { get; set; }

        /// <summary>The rows a disk walk listed before it stopped; null when it listed every entry.</summary>
        internal int? WalkStoppedAt { get; private init; }

        /// <summary>What the answer is missing, in the current language.</summary>
        internal string Gaps => Coverage is { } coverage ? Describe(coverage, ReadFailure is not null)
            : WalkStoppedAt is { } shown ? Strings.Format("search", "walk_first", shown) : string.Empty;
        internal HashSet<int> Loaded { get; } = [];
        internal ReadCancellation? Reads { get; set; }
        internal Task Reading { get; set; } = Task.CompletedTask;

        /// <summary>The next window read also asks whether the matches changed since the snapshot.</summary>
        internal bool CheckMatches { get; set; }

        internal static Answer From(SearchOpening opening, SearchQuery query, TakenPaths taken)
        {
            switch (opening)
            {
                case SearchOpening.Indexed indexed:
                {
                    var answer = new Answer(Positions(Math.Min(indexed.Page.Total, RowLimit), taken), indexed.Page.Total, query,
                        taken)
                    {
                        Current = indexed,
                        Coverage = CoverageOf(indexed.Page)
                    };
                    answer.Fill(indexed.Page);
                    return answer;
                }
                case SearchOpening.Filesystem disk:
                {
                    // A disk walk of the Location folder lists its first page and says that the
                    // walk stopped there.
                    var rows = disk.Page.Rows;
                    var answer = new Answer(Positions((ulong)rows.Count, taken), (ulong)rows.Count, query, taken)
                    {
                        WalkStoppedAt = disk.Page.HasMore ? rows.Count : null
                    };
                    for (var index = 0; index < rows.Count; index++)
                        answer.Slots[index].Fill(rows[index]);
                    return answer;
                }
                case SearchOpening.Unavailable failed:
                    return new Answer([], 0, query, taken) { Failure = failed.Index };
                default:
                    throw new InvalidOperationException("Unknown search outcome.");
            }
        }

        internal bool Holds(ResultRow row) => row.Position < Slots.Length && ReferenceEquals(Slots[row.Position], row);

        /// <returns>The row of the window at <paramref name="offset"/> that holds <paramref name="path"/>.</returns>
        internal ResultRow? Find(string path, int offset)
        {
            for (var position = offset; position < Math.Min(offset + WindowRows, Slots.Length); position++)
            {
                if (string.Equals(Slots[position].Entry?.Path, path, StringComparison.OrdinalIgnoreCase))
                    return Slots[position];
            }
            return null;
        }

        internal void Fill(SearchPage page)
        {
            var offset = (int)page.Offset;
            var count = Math.Min(page.Rows.Count, Slots.Length - offset);
            for (var index = 0; index < count; index++)
                Slots[offset + index].Fill(page.Rows[index]);
            if (offset % WindowRows == 0)
                Loaded.Add(offset / WindowRows);
        }

        /// <returns>True when the number of rows changed, which publishes a new row list.</returns>
        internal bool Resize(ulong total)
        {
            Total = total;
            var count = (int)Math.Min(total, RowLimit);
            if (count == Slots.Length)
                return false;

            var slots = new ResultRow[count];
            var kept = Math.Min(count, Slots.Length);
            Array.Copy(Slots, slots, kept);
            for (var position = kept; position < count; position++)
                slots[position] = new ResultRow(position, _taken);
            Slots = slots;
            Rows = Array.AsReadOnly(slots);
            Loaded.RemoveWhere(window => window * WindowRows >= count);
            return true;
        }

        internal void StopReading()
        {
            Reads?.Cancel();
            Reads = null;
        }

        private static ResultRow[] Positions(ulong count, TakenPaths taken)
        {
            var rows = new ResultRow[(int)count];
            for (var position = 0; position < rows.Length; position++)
                rows[position] = new ResultRow(position, taken);
            return rows;
        }
    }

    private sealed class FileSearchSource(FileSearch files) : IResultSource
    {
        public Task<SearchOpening> OpenAsync(SearchQuery query, SearchSort order, SearchFields fields,
            CancellationToken cancellationToken) =>
            files.OpenAsync(query, order, fields: fields, cancellationToken: cancellationToken);

        public Task<SearchOpening> ReadAsync(SearchOpening.Indexed current, SearchRange range, bool checkMatches,
            SearchFields fields, CancellationToken cancellationToken) =>
            Task.Run(() => files.ReadAsync(current, range, checkMatches, fields, cancellationToken), cancellationToken);

        public Task<SearchOpening> SortAsync(SearchOpening.Indexed current, SearchSort order, SearchRange range,
            SearchFields fields, CancellationToken cancellationToken) =>
            Task.Run(() => files.SortAsync(current, order, range, fields, cancellationToken), cancellationToken);

        public Task<SearchOpening> RefreshAsync(SearchOpening.Indexed current, SearchRange range, SearchFields fields,
            CancellationToken cancellationToken) =>
            Task.Run(() => files.RefreshAsync(current, range, fields, cancellationToken), cancellationToken);

        public Task<SearchExportOutcome> ExportAsync(SearchQuery query, SearchExport export, IProgress<ulong> progress,
            CancellationToken cancellationToken) =>
            files.ExportAsync(query, export, progress, cancellationToken);
    }
}
