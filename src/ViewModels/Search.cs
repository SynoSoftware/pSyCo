using System.ComponentModel;
using Syno.Files;
using Syno.Index;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>The index reads behind <see cref="Search"/>, so its checks can answer without gozlerd.</summary>
internal interface IResultSource
{
    Task<SearchOpening> OpenAsync(SearchQuery query, SearchSort order, CancellationToken cancellationToken);
    Task<SearchOpening> ReadAsync(SearchOpening.Indexed current, SearchRange range, CancellationToken cancellationToken);
    Task<SearchOpening> SortAsync(SearchOpening.Indexed current, SearchSort order, SearchRange range,
        CancellationToken cancellationToken);
}

/// <summary>
/// The Search page's state: the typed text, the answer the index gave for it, and the result
/// windows read for the rows on screen. A reply that no longer belongs to the latest request, or
/// that arrives while the page is hidden, is dropped.
/// </summary>
public sealed class Search : INotifyPropertyChanged
{
    // gozler-ui's delay: a search starts 150 ms after the last keystroke, and "Searching…" shows
    // only for a search that has not answered in 300 ms, so a fast answer changes the page once.
    private static readonly TimeSpan TypingDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan QuietDelay = TimeSpan.FromMilliseconds(300);
    private static readonly QueryOptions Options = new(Match: QueryMatch.WordStart);
    private static readonly SearchRange FirstWindow = new(0, SearchRange.Limit);
    private const int WindowRows = (int)SearchRange.Limit;

    /// <summary>
    /// The most rows one answer lists. The table holds one row object per position, so a broader
    /// answer lists its first rows in the chosen order and its summary gives the full count.
    /// </summary>
    internal const int RowLimit = 100_000;

    private readonly IResultSource _source;
    private readonly Func<string, Task> _showInCommander;
    private ReadCancellation? _request;
    private Answer? _answer;
    private string _text = string.Empty;
    private string _settledText = string.Empty;
    private QuerySyntaxException? _queryError;
    private string? _actionError;
    private SearchSort _order;
    private ResultRow? _current;
    private IReadOnlyList<object> _realized = [];
    private bool _isSearching;
    private bool _isShown = true;
    private bool _isClosed;

    internal Search(FileSearch files, Func<string, Task> showInCommander)
        : this(new FileSearchSource(files), showInCommander) { }

    internal Search(IResultSource source, Func<string, Task> showInCommander)
    {
        _source = source;
        _showInCommander = showInCommander;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The rows of the shown answer, one per position; an entry fills in when its window is read.</summary>
    public IReadOnlyList<ResultRow> Rows => _answer?.Rows ?? [];

    /// <summary>Changes when <see cref="Rows"/> holds another answer, a new search or a new order;
    /// a <see cref="Rows"/> change without it is the same answer with another count.</summary>
    internal long ListVersion { get; private set; }

    internal string Text => _text;

    internal SearchState State => _answer switch
    {
        null => _queryError is null ? SearchState.Waiting : SearchState.InvalidQuery,
        { Slots.Length: > 0 } => SearchState.Found,
        _ when _queryError is not null => SearchState.InvalidQuery,
        { Failure: not null } => SearchState.Unavailable,
        _ => SearchState.NoMatches
    };

    public string Summary => _isSearching ? "Searching…" : _answer is { Slots.Length: > 0 } answer
        ? (ulong)answer.Slots.Length < answer.Total
            ? $"First {answer.Slots.Length:N0} of {answer.Total:N0} results"
            : answer.Total == 1 ? "1 result" : $"{answer.Total:N0} results"
        : string.Empty;

    /// <summary>The one line about the shown answer: a failed action, a query that does not
    /// parse while older results stay listed, or what the answer is missing.</summary>
    public string Notice => _actionError ?? State switch
    {
        SearchState.Found when _queryError is { } error => Describe(error),
        SearchState.Found or SearchState.NoMatches => _answer!.Coverage,
        _ => string.Empty
    };

    public bool IsNoticeError => _actionError is not null || State == SearchState.Found && _queryError is not null;

    public string EmptyTitle => State switch
    {
        SearchState.Waiting => "Type to search",
        SearchState.NoMatches => "No matches",
        SearchState.InvalidQuery => "Check the search",
        SearchState.Unavailable => "Can't search",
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

    /// <summary>Searches for <paramref name="text"/> once typing pauses.</summary>
    /// <returns>Completes when the text's outcome shows, or when a newer request replaced it.</returns>
    internal Task FindAsync(string text)
    {
        if (_isClosed || text == _text)
            return Task.CompletedTask;
        _text = text;
        return RunAsync(text, delay: text.Length > 0);
    }

    /// <summary>Searches for the typed text at once when its outcome is not shown yet, as Enter does.</summary>
    /// <returns>True when the typed text's results are listed.</returns>
    internal async Task<bool> SubmitAsync()
    {
        if (_settledText != _text && !await RunAsync(_text, delay: false))
            return false;
        return _settledText == _text && State == SearchState.Found;
    }

    internal Task RetryAsync() => RunAsync(_text, delay: false);

    internal Task SortAsync(SearchSort order)
    {
        if (_isClosed || order == _order)
            return Task.CompletedTask;
        _order = order;
        return CatchUpAsync();
    }

    /// <summary>The rows the table realizes; the windows that hold them are read.</summary>
    internal Task ReadVisibleAsync(IReadOnlyList<object> realized)
    {
        _realized = realized;
        return ReadWindowsAsync();
    }

    internal void Select(ResultRow? current)
    {
        if (ReferenceEquals(_current, current))
            return;
        var couldAct = CanAct;
        _current = current;
        if (couldAct != CanAct)
            Raise(nameof(CanAct));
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
        SetActionError(ShellOpen.Describe(error, row.Name));
    }

    internal Task ShowInCommanderAsync(ResultRow row) =>
        row.Entry is { Path: { } path } ? _showInCommander(path) : Task.CompletedTask;

    /// <summary>While hidden the page does no work, and replies that arrive are dropped. Shown
    /// again, it searches for text that has no outcome yet and reads the rows on screen.</summary>
    internal void SetShown(bool shown)
    {
        if (_isClosed || shown == _isShown)
            return;
        _isShown = shown;
        if (!shown)
        {
            Stop();
            return;
        }
        _ = Work.ObserveAsync(CatchUpAsync());
        _ = Work.ObserveAsync(ReadWindowsAsync());
    }

    /// <summary>Cancels every search and read. Nothing is retained that needs releasing: a disk
    /// walk that arrives is disposed when it arrives.</summary>
    internal Task CloseAsync()
    {
        _isClosed = true;
        Stop();
        return Task.CompletedTask;
    }

    private void Stop()
    {
        var request = _request;
        _request = null;
        request?.Cancel();
        _answer?.StopReading();
        if (_isSearching)
        {
            _isSearching = false;
            Raise(nameof(Summary));
        }
    }

    /// <summary>Runs what the shown answer lacks: the typed text, or the chosen order.</summary>
    private Task CatchUpAsync()
    {
        if (_settledText != _text)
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

        var previous = _request;
        await using var request = new ReadCancellation();
        _request = request;
        previous?.Cancel();
        try
        {
            if (delay)
                await Task.Delay(TypingDelay, request.Token);

            SearchQuery? query = null;
            if (reorder is null)
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    SettleText(text, null);
                    ShowAnswer(null);
                    return true;
                }
                try
                {
                    query = SearchQuery.Parse(text, Options);
                }
                catch (QuerySyntaxException error)
                {
                    SettleText(text, error);
                    Present();
                    return true;
                }
            }

            _ = Work.ObserveAsync(ShowSearchingAsync(request));
            var opening = await (query is null
                ? _source.SortAsync(reorder!, _order, FirstWindow, request.Token)
                : _source.OpenAsync(query, _order, request.Token));
            if (_request != request)
            {
                await ReleaseAsync(opening);
                return false;
            }
            if (opening is SearchOpening.Filesystem disk)
                await disk.Search.DisposeAsync();
            var answer = await Task.Run(() => Answer.From(opening), request.Token);
            if (_request != request)
                return false;

            if (reorder is null)
                SettleText(text, null);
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

    private void SettleText(string text, QuerySyntaxException? error)
    {
        _settledText = text;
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
        Select(null);
        Present();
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
                var opening = await _source.ReadAsync(answer.Current!, range, reads.Token);
                if (_answer != answer || answer.Reads != reads)
                {
                    await ReleaseAsync(opening);
                    return;
                }
                if (!AcceptWindow(answer, opening))
                    return;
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

    /// <returns>The offset of the first unread window that holds a row on screen.</returns>
    private int? NextWindow(Answer answer)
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
        for (var window = first / WindowRows; window <= last / WindowRows; window++)
        {
            if (!answer.Loaded.Contains(window))
                return window * WindowRows;
        }
        return null;
    }

    /// <returns>True when reading may go on.</returns>
    private bool AcceptWindow(Answer answer, SearchOpening opening)
    {
        if (opening is not SearchOpening.Indexed indexed)
        {
            // Without a scope the engine answers a read with the index or with its failure; the
            // rows already read stay, and the next scroll reads again.
            _ = Work.ObserveAsync(ReleaseAsync(opening));
            if (opening is SearchOpening.Unavailable failed)
            {
                answer.ReadFailure = failed.Index;
                answer.Coverage = Describe(answer.Current!.Page, failed.Index);
                Present();
            }
            return false;
        }

        var page = indexed.Page;
        // Only windows of one retained snapshot share positions, so the other windows are read
        // again; their rows keep the old values until then.
        if (page.Snapshot is { } snapshot && snapshot != answer.Current!.Page.Snapshot)
            answer.Loaded.Clear();
        answer.Current = indexed;
        answer.ReadFailure = null;
        if (answer.Resize(page.Total))
            Raise(nameof(Rows));
        var couldAct = CanAct;
        answer.Fill(page);
        answer.Coverage = Describe(page, null);
        Present();
        if (couldAct != CanAct)
            Raise(nameof(CanAct));
        return true;
    }

    private static async Task ReleaseAsync(SearchOpening opening)
    {
        if (opening is SearchOpening.Filesystem disk)
            await disk.Search.DisposeAsync();
    }

    private void SetActionError(string? message)
    {
        if (_actionError == message)
            return;
        _actionError = message;
        Raise(nameof(Notice));
        Raise(nameof(IsNoticeError));
    }

    private static readonly string[] Presented =
        [nameof(Summary), nameof(Notice), nameof(IsNoticeError), nameof(EmptyTitle), nameof(EmptyDetail), nameof(CanRetry)];

    private void Present()
    {
        foreach (var name in Presented)
            Raise(name);
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new(name));

    private static string Describe(QuerySyntaxException error) => $"Column {error.Column}: {error.Message}";

    private static string Describe(IndexFailure failure) => failure.Kind switch
    {
        IndexFailureKind.Unavailable => "The index service isn't answering.",
        IndexFailureKind.TimedOut => "The index service didn't answer in time.",
        IndexFailureKind.Untrusted => "The index service failed its owner check. Restart Windows so it starts first.",
        IndexFailureKind.Incompatible => "The index service is a version pSyCo can't use.",
        IndexFailureKind.Refused => $"The index service refused this search: {failure.Message}",
        IndexFailureKind.UnknownRequest => $"This search needs a newer index service: {failure.Message}",
        _ => $"The index service failed: {failure.Message}"
    };

    /// <summary>What the answer is missing, so a partial answer says so.</summary>
    private static string Describe(SearchPage page, IndexFailure? readFailure)
    {
        List<string> gaps = [];
        if (readFailure is not null)
            gaps.Add("The index stopped answering, so some rows aren't read");
        if (!page.IndexReady)
            gaps.Add("The index is still being built");
        else if (page.HasIncompleteCoverage)
            gaps.Add("Some drives aren't fully indexed");
        if (page.MissingScopes.Count > 0)
            gaps.Add($"Not indexed: {string.Join(", ", page.MissingScopes)}");
        if (page.SkippedParts.Count > 0)
            gaps.Add($"Ignored by the index: {string.Join(", ", page.SkippedParts)}");
        if (page.HasPendingMetadata)
            gaps.Add("Some sizes and dates aren't read yet");
        return string.Join(" · ", gaps);
    }

    /// <summary>One answer in one order: its rows, the windows read, and the index state that
    /// further reads continue from.</summary>
    private sealed class Answer
    {
        private Answer(ResultRow[] slots, ulong total)
        {
            Slots = slots;
            Rows = Array.AsReadOnly(slots);
            Total = total;
        }

        internal ResultRow[] Slots { get; private set; }
        internal IReadOnlyList<ResultRow> Rows { get; private set; }
        internal ulong Total { get; private set; }

        /// <summary>The index answer that later windows are read from; null when the rows are all
        /// there is, as for a failure or a disk walk.</summary>
        internal SearchOpening.Indexed? Current { get; set; }

        internal IndexFailure? Failure { get; private init; }
        internal IndexFailure? ReadFailure { get; set; }
        internal string Coverage { get; set; } = string.Empty;
        internal HashSet<int> Loaded { get; } = [];
        internal ReadCancellation? Reads { get; set; }
        internal Task Reading { get; set; } = Task.CompletedTask;

        internal static Answer From(SearchOpening opening)
        {
            switch (opening)
            {
                case SearchOpening.Indexed indexed:
                {
                    var answer = new Answer(Positions(Math.Min(indexed.Page.Total, RowLimit)), indexed.Page.Total)
                    {
                        Current = indexed,
                        Coverage = Describe(indexed.Page, null)
                    };
                    answer.Fill(indexed.Page);
                    return answer;
                }
                case SearchOpening.Filesystem disk:
                {
                    // A disk walk needs a scope, which this page does not set yet, so it lists
                    // the first page and says that the walk stopped there.
                    var rows = disk.Page.Rows;
                    var answer = new Answer(Positions((ulong)rows.Count), (ulong)rows.Count)
                    {
                        Coverage = disk.Page.HasMore ? $"Showing the first {rows.Count:N0} found in the folder" : string.Empty
                    };
                    for (var index = 0; index < rows.Count; index++)
                        answer.Slots[index].Fill(rows[index]);
                    return answer;
                }
                case SearchOpening.Unavailable failed:
                    return new Answer([], 0) { Failure = failed.Index };
                default:
                    throw new InvalidOperationException("Unknown search outcome.");
            }
        }

        internal bool Holds(ResultRow row) => row.Position < Slots.Length && ReferenceEquals(Slots[row.Position], row);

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
                slots[position] = new ResultRow(position);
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

        private static ResultRow[] Positions(ulong count)
        {
            var rows = new ResultRow[(int)count];
            for (var position = 0; position < rows.Length; position++)
                rows[position] = new ResultRow(position);
            return rows;
        }
    }

    private sealed class FileSearchSource(FileSearch files) : IResultSource
    {
        public Task<SearchOpening> OpenAsync(SearchQuery query, SearchSort order, CancellationToken cancellationToken) =>
            files.OpenAsync(query, order, cancellationToken: cancellationToken);

        public Task<SearchOpening> ReadAsync(SearchOpening.Indexed current, SearchRange range,
            CancellationToken cancellationToken) =>
            Task.Run(() => files.ReadAsync(current, range, cancellationToken: cancellationToken), cancellationToken);

        public Task<SearchOpening> SortAsync(SearchOpening.Indexed current, SearchSort order, SearchRange range,
            CancellationToken cancellationToken) =>
            Task.Run(() => files.SortAsync(current, order, range, cancellationToken: cancellationToken), cancellationToken);
    }
}
