using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The File operations page's state: the Transfers and Deletes lanes in the engine's queue order, which lane's tab
/// is open, the selection in it, the selected operation's details, and what waits for the person.
/// <see cref="Operations"/> stays the owner of every operation; this state observes it only while the File operations
/// page is the window's visible page.
/// </summary>
public sealed class OperationLanes : INotifyPropertyChanged
{
    private readonly Operations _operations;
    private readonly MainViewModel _shell;
    private readonly Func<InterruptedOperation, Task<bool>> _confirmDelete;
    private readonly Dictionary<OperationActivity, OperationRow> _rows = [];
    private readonly OperationCommand[] _commands;
    private double? _transfersFraction;
    private double? _deletesFraction;
    private IReadOnlyList<OperationRow> _selection = [];
    private OperationCounts _counts;
    private bool _isAttached;

    /// <param name="shell">The window's model, whose visible page decides whether the lanes observe.</param>
    internal OperationLanes(Operations operations, MainViewModel shell, Func<InterruptedOperation, Task<bool>> confirmDelete)
    {
        _operations = operations;
        _shell = shell;
        _confirmDelete = confirmDelete;
        Detail = new(new UnlockOffer(operations));
        Pause = new(() => SetPaused(true), () => _selection.Any(static row => row.Activity.Turn is { IsPaused: false, CanOrder: true }));
        Resume = new(() => SetPaused(false), () => _selection.Any(static row => row.Activity.Turn is { IsPaused: true }));
        Stop = new(StopSelected, () => _selection.Any(static row => row.Activity is { HasEnded: false, CanAct: true }));
        Clear = new(ClearSelected, () => _selection.Any(static row => row.Activity.HasEnded));
        MoveUp = new(() => Move(-1), () => Neighbour(-1) is not null);
        MoveDown = new(() => Move(1), () => Neighbour(1) is not null);
        RunNow = new(RunSelectedNow, () => LaneHead() is not null);
        StopTransfers = new(() => StopLane(OperationLane.Transfers), () => IsQueued(OperationLane.Transfers));
        StopDeletes = new(() => StopLane(OperationLane.Deletes), () => IsQueued(OperationLane.Deletes));
        _commands = [Pause, Resume, Stop, Clear, MoveUp, MoveDown, RunNow, StopTransfers, StopDeletes];
        shell.PropertyChanged += OnShellChanged;
        FollowVisiblePage();
    }

    public IReadOnlyList<OperationRow> Transfers { get; private set; } = [];
    public IReadOnlyList<OperationRow> Deletes { get; private set; } = [];
    /// <summary>The lane whose tab is open. The commands and the details follow the selection in it.</summary>
    public OperationLane OpenLane { get; private set; }
    public bool ShowsTransfers => OpenLane == OperationLane.Transfers;
    public bool ShowsDeletes => OpenLane == OperationLane.Deletes;
    /// <summary>A tab's words: the lane's name, and how far its queue is while it works, such as "Transfers · 10%".</summary>
    public string TransfersLabel => TabLabel("transfers", _transfersFraction);
    public string DeletesLabel => TabLabel("deletes", _deletesFraction);
    public ObservableCollection<InterruptedRow> Interrupted { get; } = [];
    public ObservableCollection<MirrorPrompt> MirrorQuestions { get; } = [];
    public bool HasInterrupted => Interrupted.Count != 0;
    public bool HasMirrorQuestions => MirrorQuestions.Count != 0;
    /// <summary>The counts beside the page title, such as "2 running · 1 waiting · 3 questions".</summary>
    public string Summary => OperationText.Summary(_counts);
    public OperationDetail Detail { get; }

    public OperationCommand Pause { get; }
    public OperationCommand Resume { get; }
    public OperationCommand Stop { get; }
    public OperationCommand Clear { get; }
    public OperationCommand MoveUp { get; }
    public OperationCommand MoveDown { get; }
    public OperationCommand RunNow { get; }
    public OperationCommand StopTransfers { get; }
    public OperationCommand StopDeletes { get; }

    /// <summary>The first transfer whose file questions wait, in lane order.</summary>
    internal OperationRow? FirstAsking => Transfers.FirstOrDefault(static row => row.Activity is { Questions.IsEmpty: false });

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised before Clear removes rows, so the view can apply the removal at once.</summary>
    internal event Action<IReadOnlyList<OperationRow>>? Clearing;

    /// <summary>The lanes observe the operations, because the File operations page is the window's visible page.</summary>
    internal bool IsAttached => _isAttached;

    private void OnShellChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(MainViewModel.VisiblePage))
            FollowVisiblePage();
    }

    private void FollowVisiblePage()
    {
        if (_shell.VisiblePage == PageId.Operations)
            Attach();
        else
            Detach();
    }

    /// <summary>Starts observing, after reading the current state, so nothing missed while detached is replayed.</summary>
    private void Attach()
    {
        if (_isAttached)
            return;
        _isAttached = true;
        _operations.PropertyChanged += OnOperationsChanged;
        _operations.Items.CollectionChanged += OnItemsChanged;
        foreach (var row in _rows.Values)
            row.Activity.PropertyChanged += OnActivityChanged;
        ReadItems();
        PublishInterrupted();
        Detail.Read(property: null);
        Open(LaneToOpen());
        Notify(nameof(IsAttached));
    }

    private void Detach()
    {
        if (!_isAttached)
            return;
        _isAttached = false;
        _operations.PropertyChanged -= OnOperationsChanged;
        _operations.Items.CollectionChanged -= OnItemsChanged;
        foreach (var row in _rows.Values)
            row.Activity.PropertyChanged -= OnActivityChanged;
        Notify(nameof(IsAttached));
    }

    /// <summary>Announces every text of the page's rows and details again, after the language changed.</summary>
    internal void RefreshText()
    {
        foreach (var row in _rows.Values)
            row.RefreshText();
        foreach (var row in Interrupted)
            row.RefreshText();
        foreach (var prompt in MirrorQuestions)
            prompt.RefreshText();
        Notify(nameof(Summary));
        Notify(nameof(TransfersLabel));
        Notify(nameof(DeletesLabel));
        Detail.RefreshText();
    }

    /// <summary>
    /// Opens a lane's tab. The selection is empty until the view gives that lane's selection with
    /// <see cref="Select"/>, so no command acts on a row of the lane that is no longer shown.
    /// </summary>
    internal void Open(OperationLane lane)
    {
        if (lane == OpenLane)
            return;
        OpenLane = lane;
        _selection = [];
        Detail.Show(null);
        RefreshCommands();
        Notify(nameof(OpenLane));
        Notify(nameof(ShowsTransfers));
        Notify(nameof(ShowsDeletes));
    }

    /// <summary>
    /// The selection of a lane's table. Only the open lane's selection counts. The details show it when it is one
    /// operation.
    /// </summary>
    internal void Select(OperationLane lane, IReadOnlyList<object> items)
    {
        if (lane != OpenLane)
            return;
        var rows = items.OfType<OperationRow>().ToArray();
        if (rows.SequenceEqual(_selection))
            return;
        _selection = rows;
        Detail.Show(rows is [var single] ? single : null);
        RefreshCommands();
    }

    internal void Continue(InterruptedRow row) =>
        _ = Work.ObserveAsync(_operations.ContinueAsync(row.Operation.Id, _confirmDelete));

    internal void Dismiss(InterruptedRow row) =>
        _ = Work.ObserveAsync(_operations.DismissAsync(row.Operation.Id));

    internal void Answer(MirrorPrompt prompt, MirrorDecision decision) =>
        _ = Work.ObserveAsync(prompt.Operation.AnswerAsync(decision));

    private void OnOperationsChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(Operations.Queue))
        {
            PublishLanes();
            RefreshCommands();
        }
        else if (change.PropertyName == nameof(Operations.Recovery))
            PublishInterrupted();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs change) => ReadItems();

    private void OnActivityChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (sender is not OperationActivity activity || !_rows.TryGetValue(activity, out var row))
            return;

        var property = change.PropertyName;
        if (property == nameof(OperationActivity.OverallFraction))
        {
            row.ReadDone();
            PublishTabs();
        }
        else if (property == nameof(OperationActivity.State))
        {
            if (row.ReadState())
            {
                PublishLanes();
                RefreshCommands();
                PublishSummary();
            }
        }
        else if (property == nameof(OperationActivity.CanAct))
            RefreshCommands();
        else if (property is nameof(TransferActivity.Questions) or nameof(TransferActivity.MirrorQuestion))
        {
            PublishSummary();
            if (property == nameof(TransferActivity.MirrorQuestion))
                PublishMirrorQuestions();
        }

        if (ReferenceEquals(Detail.Row, row))
            Detail.Read(property);
    }

    // Brings the rows in line with Operations.Items: one row per activity for its whole life.
    private void ReadItems()
    {
        var items = _operations.Items;
        foreach (var activity in items)
        {
            if (_rows.TryGetValue(activity, out var row))
            {
                row.ReadState();
                row.ReadDone();
                continue;
            }
            _rows.Add(activity, new OperationRow(activity));
            activity.PropertyChanged += OnActivityChanged;
        }

        if (_rows.Count != items.Count)
        {
            foreach (var gone in _rows.Keys.Where(activity => !items.Contains(activity)).ToArray())
            {
                gone.PropertyChanged -= OnActivityChanged;
                _rows.Remove(gone);
            }
            if (_selection.Any(row => !_rows.ContainsKey(row.Activity)))
                _selection = _selection.Where(row => _rows.ContainsKey(row.Activity)).ToArray();
            if (Detail.Row is { } shown && !_rows.ContainsKey(shown.Activity))
                Detail.Show(null);
        }

        PublishLanes();
        PublishMirrorQuestions();
        PublishSummary();
        RefreshCommands();
    }

    // Queued operations in the engine's turn order, then operations without a turn, then ended ones, each in start order.
    private void PublishLanes()
    {
        var turns = _operations.Queue.Turns;
        var positions = new Dictionary<OperationId, int>(turns.Length);
        for (var index = 0; index < turns.Length; index++)
            positions[turns[index].Id] = index;

        var ordered = _operations.Items.Select(activity => _rows[activity])
            .OrderBy(row => positions.TryGetValue(row.Activity.Id, out var position) ? position
                : row.Activity.HasEnded ? int.MaxValue : int.MaxValue - 1)
            .ToArray();
        var transfers = ordered.Where(static row => row.Lane == OperationLane.Transfers).ToArray();
        var deletes = ordered.Where(static row => row.Lane == OperationLane.Deletes).ToArray();

        if (!Transfers.SequenceEqual(transfers))
        {
            Transfers = transfers;
            Notify(nameof(Transfers));
        }
        if (!Deletes.SequenceEqual(deletes))
        {
            Deletes = deletes;
            Notify(nameof(Deletes));
        }
        PublishTabs();
    }

    // The progress arrives ten times a second for each operation, so a tab's words are announced only when its whole
    // percent changed.
    private void PublishTabs()
    {
        ForgetEnded(Transfers);
        ForgetEnded(Deletes);
        if (TakeFraction(ref _transfersFraction, QueueFraction(Transfers)))
            Notify(nameof(TransfersLabel));
        if (TakeFraction(ref _deletesFraction, QueueFraction(Deletes)))
            Notify(nameof(DeletesLabel));

        static bool TakeFraction(ref double? shown, double? fraction)
        {
            if (WholePercent(shown) == WholePercent(fraction))
                return false;
            shown = fraction;
            return true;
        }

        static double? WholePercent(double? fraction) => fraction is { } value ? Math.Floor(value * 100) : null;

        // A lane that stands still counts its next operations from zero.
        static void ForgetEnded(IReadOnlyList<OperationRow> lane)
        {
            if (Works(lane))
                return;
            foreach (var row in lane)
                row.LeaveQueue();
        }
    }

    private static bool Works(IReadOnlyList<OperationRow> lane)
    {
        foreach (var row in lane)
        {
            if (!row.Activity.HasEnded)
                return true;
        }
        return false;
    }

    private static string TabLabel(string name, double? fraction) => fraction is { } value
        ? OperationText.Join(Strings.Get("operations", name), OperationText.Percent(value))
        : Strings.Get("operations", name);

    /// <summary>
    /// How far a lane's queue is: the amounts of its operations that have not ended, together with what the ended ones
    /// did since the lane last stood still. Without the ended ones the percent would fall back when one operation of
    /// several ends. Amounts in bytes count when an operation has one; otherwise the counts of items do. Null while
    /// the lane stands still or no amount is known.
    /// </summary>
    private static double? QueueFraction(IReadOnlyList<OperationRow> lane)
    {
        if (!Works(lane))
            return null;

        UInt128 bytesDone = 0, bytesTotal = 0, itemsDone = 0, itemsTotal = 0;
        foreach (var row in lane)
        {
            if (row.QueueAmount is not { } amount)
                continue;
            if (amount.Unit == ProgressUnit.Bytes)
            {
                bytesDone += amount.Done;
                bytesTotal += amount.Total;
            }
            else
            {
                itemsDone += amount.Done;
                itemsTotal += amount.Total;
            }
        }
        return bytesTotal != 0 ? (double)bytesDone / (double)bytesTotal
            : itemsTotal != 0 ? (double)itemsDone / (double)itemsTotal : null;
    }

    // The tab that opens with the page: Transfers while a Mirror asks, otherwise the lane that works. When both work
    // or neither does, the tab that was open stays, unless it is empty and the other one is not.
    private OperationLane LaneToOpen()
    {
        if (HasMirrorQuestions)
            return OperationLane.Transfers;
        var transfers = Works(Transfers);
        if (transfers != Works(Deletes))
            return transfers ? OperationLane.Transfers : OperationLane.Deletes;
        var (open, other, otherLane) = OpenLane == OperationLane.Transfers
            ? (Transfers, Deletes, OperationLane.Deletes) : (Deletes, Transfers, OperationLane.Transfers);
        return open.Count == 0 && other.Count != 0 ? otherLane : OpenLane;
    }

    private void PublishInterrupted()
    {
        var hadAny = HasInterrupted;
        IReadOnlyList<InterruptedOperation> operations = _operations.Recovery is { } recovery ? recovery.Operations : [];
        var wanted = operations.Select(operation =>
            Interrupted.FirstOrDefault(row => row.Operation == operation) ?? new InterruptedRow(operation)).ToArray();
        Reconcile(Interrupted, wanted);
        if (hadAny != HasInterrupted)
            Notify(nameof(HasInterrupted));
        PublishSummary();
    }

    private void PublishMirrorQuestions()
    {
        var hadAny = HasMirrorQuestions;
        var wanted = new List<MirrorPrompt>();
        foreach (var activity in _operations.Items)
        {
            if (activity is not TransferActivity { MirrorQuestion: { } question } transfer)
                continue;
            wanted.Add(MirrorQuestions.FirstOrDefault(prompt => ReferenceEquals(prompt.Question, question))
                ?? new MirrorPrompt(transfer, question));
        }
        Reconcile(MirrorQuestions, wanted);
        if (hadAny != HasMirrorQuestions)
            Notify(nameof(HasMirrorQuestions));
    }

    // Changes the shown collection in place, so rows that stay keep their controls and focus.
    private static void Reconcile<T>(ObservableCollection<T> shown, IReadOnlyList<T> wanted)
    {
        for (var index = shown.Count - 1; index >= 0; index--)
        {
            if (!wanted.Contains(shown[index]))
                shown.RemoveAt(index);
        }
        for (var index = 0; index < wanted.Count; index++)
        {
            var at = shown.IndexOf(wanted[index]);
            if (at == index)
                continue;
            if (at > index)
                shown.Move(at, index);
            else
                shown.Insert(index, wanted[index]);
        }
    }

    private void PublishSummary()
    {
        int running = 0, waiting = 0, paused = 0, questions = 0;
        foreach (var row in _rows.Values)
        {
            switch (row.State)
            {
                case OperationState.Running:
                    running++;
                    break;
                case OperationState.Preparing or OperationState.Queued or OperationState.Waiting:
                    waiting++;
                    break;
                case OperationState.Paused:
                    paused++;
                    break;
            }
            questions += row.Activity.QuestionCount;
        }

        var counts = new OperationCounts(running, waiting, paused, questions, Interrupted.Count);
        if (counts == _counts)
            return;
        _counts = counts;
        Notify(nameof(Summary));
    }

    private void RefreshCommands()
    {
        foreach (var command in _commands)
            command.Refresh();
    }

    private void SetPaused(bool paused)
    {
        foreach (var row in _selection)
        {
            if (row.Activity.Turn is { } turn && turn.IsPaused != paused)
                _ = Work.ObserveAsync(_operations.SetPausedAsync(row.Activity.Id, paused));
        }
    }

    private void StopSelected()
    {
        foreach (var row in _selection)
        {
            if (row.Activity is { HasEnded: false, CanAct: true } activity)
                _ = Work.ObserveAsync(activity.StopAsync());
        }
    }

    private void ClearSelected()
    {
        var ended = _selection.Where(static row => row.Activity.HasEnded).ToArray();
        Clearing?.Invoke(ended);
        foreach (var row in ended)
            _operations.Clear(row.Activity);
    }

    private void StopLane(OperationLane lane) => _ = Work.ObserveAsync(_operations.StopLaneAsync(lane));

    private bool IsQueued(OperationLane lane) => _operations.Queue.Turns.Any(turn => turn.Lane == lane);

    // The turn next to the one selected operation in its lane, in the direction of step, that the engine can order.
    private OperationTurn? Neighbour(int step)
    {
        if (_selection is not [{ Activity.Turn: { CanOrder: true } selected }])
            return null;
        var turns = _operations.Queue.Turns;
        var index = 0;
        while (index < turns.Length && turns[index].Id != selected.Id)
            index++;
        if (index == turns.Length)
            return null;
        for (index += step; index >= 0 && index < turns.Length; index += step)
        {
            if (turns[index].Lane == selected.Lane)
                return turns[index].CanOrder ? turns[index] : null;
        }
        return null;
    }

    // Moving an operation down is the same request as moving the one below it ahead of it.
    private void Move(int step)
    {
        if (_selection is not [var row] || Neighbour(step) is not { } neighbour)
            return;
        var request = step < 0
            ? _operations.MoveBeforeAsync(row.Activity.Id, neighbour.Id)
            : _operations.MoveBeforeAsync(neighbour.Id, row.Activity.Id);
        _ = Work.ObserveAsync(request);
    }

    // The first turn of the one selected waiting operation's lane that the engine can order, when that is another operation.
    private OperationTurn? LaneHead()
    {
        if (_selection is not [{ Activity.Turn: { Mode: TurnMode.Waiting, IsPaused: false } selected }])
            return null;
        foreach (var turn in _operations.Queue.Turns)
        {
            if (turn.Lane == selected.Lane && turn.CanOrder)
                return turn.Id == selected.Id ? null : turn;
        }
        return null;
    }

    // Placed ahead of its lane's first operation, it starts at once: the engine makes a running operation that shares
    // its disk yield, and that one resumes with its progress when this one ends.
    private void RunSelectedNow()
    {
        if (_selection is [var row] && LaneHead() is { } head)
            _ = Work.ObserveAsync(_operations.MoveBeforeAsync(row.Activity.Id, head.Id));
    }

    private void Notify(string property) => PropertyChanged?.Invoke(this, new(property));
}

/// <summary>A page command: the button, the row menu and the key run the same one.</summary>
public sealed class OperationCommand(Action execute, Func<bool> canExecute) : ICommand
{
    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => canExecute();

    public void Execute(object? parameter)
    {
        if (canExecute())
            execute();
    }

    internal void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>One operation in a lane, for its whole life. Its values change in place.</summary>
public sealed class OperationRow : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs StateChanged = new(nameof(State));
    private static readonly PropertyChangedEventArgs StatusTextChanged = new(nameof(StatusText));
    private static readonly PropertyChangedEventArgs DoneChanged = new(nameof(Done));
    private static readonly PropertyChangedEventArgs TitleChanged = new(nameof(Title));

    private OperationAmount? _lastAmount;
    private OperationAmount? _settled;

    internal OperationRow(OperationActivity activity)
    {
        Activity = activity;
        State = activity.State;
        _lastAmount = activity.Overall;
        Done = ReadDoneText();
    }

    internal OperationActivity Activity { get; }
    internal OperationLane Lane => Activity.Kind == FileOperationKind.Delete ? OperationLane.Deletes : OperationLane.Transfers;
    public string Title => OperationText.Title(Activity.Kind, Activity.Source, Activity.Destination);
    public OperationState State { get; private set; }
    public string StatusText => OperationText.Word(State);
    /// <summary>The overall percentage, or a dash while the total is unknown or the operation has ended.</summary>
    public string Done { get; private set; }

    /// <summary>
    /// What the operation adds to its lane's progress: its amount while it has not ended, and afterwards what it had
    /// done, until the lane stands still and <see cref="LeaveQueue"/> runs. Null while no amount is known.
    /// </summary>
    internal OperationAmount? QueueAmount => Activity.HasEnded ? _settled : Activity.Overall;

    public event PropertyChangedEventHandler? PropertyChanged;

    // The table and UI Automation read a row's name from it.
    public override string ToString() => Title;

    /// <summary>The lane stands still, so the next operations of the lane count from zero.</summary>
    internal void LeaveQueue() => _settled = null;

    /// <summary>Takes the activity's state. Returns whether it changed.</summary>
    internal bool ReadState()
    {
        var state = Activity.State;
        if (state == State)
            return false;
        State = state;
        if (Activity.HasEnded && _lastAmount is { } last)
        {
            // An ended operation has no amount any more. One that finished did all of its last known total.
            _settled = state == OperationState.Finished ? last with { Done = last.Total } : last;
            _lastAmount = null;
        }
        PropertyChanged?.Invoke(this, StateChanged);
        PropertyChanged?.Invoke(this, StatusTextChanged);
        return true;
    }

    /// <summary>Announces the row's text and its report's again, after the language changed.</summary>
    internal void RefreshText()
    {
        PropertyChanged?.Invoke(this, TitleChanged);
        PropertyChanged?.Invoke(this, StatusTextChanged);
        ReadDone();
        foreach (var line in Activity.ReportLines)
            line.RefreshText();
    }

    internal void ReadDone()
    {
        if (Activity.Overall is { } amount)
            _lastAmount = amount;
        var done = ReadDoneText();
        if (done == Done)
            return;
        Done = done;
        PropertyChanged?.Invoke(this, DoneChanged);
    }

    private string ReadDoneText() => Activity.OverallFraction is { } fraction ? OperationText.Percent(fraction) : OperationText.None;
}

/// <summary>
/// The selected operation's facts. With no single operation selected every value is a dash, so the area keeps its
/// height and nothing under it moves.
/// </summary>
public sealed class OperationDetail : INotifyPropertyChanged
{
    private string _message = OperationText.None;
    private string _from = OperationText.None;
    private string _to = OperationText.None;
    private double _fraction;
    private bool _isIndeterminate;
    private string _percent = OperationText.None;
    private string _amount = OperationText.None;
    private string _file = OperationText.None;
    private string _filePercent = OperationText.None;
    private bool _hasQuestions;
    private IReadOnlyList<ReportLine> _report = [];

    internal OperationDetail(UnlockOffer unlock) => Unlock = unlock;

    internal OperationRow? Row { get; private set; }
    /// <summary>The offer to finish the selected operation when programs kept it from its items.</summary>
    public UnlockOffer Unlock { get; }
    public string Message { get => _message; private set => Set(ref _message, value); }
    public string From { get => _from; private set => Set(ref _from, value); }
    public string To { get => _to; private set => Set(ref _to, value); }
    public double Fraction { get => _fraction; private set => Set(ref _fraction, value); }
    public bool IsIndeterminate { get => _isIndeterminate; private set => Set(ref _isIndeterminate, value); }
    public string Percent { get => _percent; private set => Set(ref _percent, value); }
    /// <summary>How much is done of the total, such as "1.2 GiB of 2.6 GiB" or "37 of 120 items".</summary>
    public string Amount { get => _amount; private set => Set(ref _amount, value); }
    public string File { get => _file; private set => Set(ref _file, value); }
    public string FilePercent { get => _filePercent; private set => Set(ref _filePercent, value); }

    /// <summary>Whether the operation asks about files. The Problems page takes the answers.</summary>
    public bool HasQuestions { get => _hasQuestions; private set => Set(ref _hasQuestions, value); }
    public IReadOnlyList<ReportLine> Report
    {
        get => _report;
        private set
        {
            var had = HasReport;
            if (Set(ref _report, value) && had != HasReport)
                Notify(nameof(HasReport));
        }
    }
    public bool HasReport => _report.Count != 0;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Show(OperationRow? row)
    {
        if (ReferenceEquals(Row, row))
            return;
        Row = row;
        Read(property: null);
    }

    /// <summary>Words every value again after the language changed. The report keeps its rows.</summary>
    internal void RefreshText() => Read(property: null);

    /// <summary>Reads the values that the named activity property affects, or every value when it is null.</summary>
    internal void Read(string? property)
    {
        var activity = Row?.Activity;
        if (property is null)
        {
            From = activity?.Source ?? OperationText.None;
            To = activity?.Destination ?? OperationText.None;
        }
        if (property is null or nameof(OperationActivity.Message))
            Message = activity?.Message ?? OperationText.None;
        if (property is null or nameof(OperationActivity.Overall) or nameof(OperationActivity.IsAdvancing) or nameof(OperationActivity.Action))
            ReadOverall(activity);
        if (property is null or nameof(TransferActivity.CurrentFile))
            ReadFile(activity as TransferActivity);
        if (property is null or nameof(TransferActivity.Questions) or nameof(OperationActivity.Action))
            HasQuestions = activity is { Questions.IsEmpty: false };
        if (property is null or nameof(OperationActivity.Action))
            Report = activity?.ReportLines ?? [];
        if (property is null or nameof(OperationActivity.InUse) or nameof(OperationActivity.Action))
            Unlock.Show(activity);
    }

    private void ReadOverall(OperationActivity? activity)
    {
        var amount = activity?.Overall;
        Fraction = amount?.Fraction ?? (Row?.State == OperationState.Finished ? 1 : 0);
        IsIndeterminate = amount is null && activity is { IsAdvancing: true };
        Percent = amount is { } known ? OperationText.Percent(known.Fraction) : OperationText.None;
        Amount = amount switch
        {
            { Unit: ProgressUnit.Bytes } bytes => Strings.Format("operations", "bytes_of_total",
                ByteSize.Format((double)bytes.Done), ByteSize.Format((double)bytes.Total)),
            { } items => Strings.Format("operations", "items_of_total", items.Done, items.Total),
            null => OperationText.None
        };
    }

    private void ReadFile(TransferActivity? transfer)
    {
        var file = transfer?.CurrentFile;
        File = file?.Name ?? OperationText.None;
        FilePercent = file is { BytesVerified: { } verified, TotalBytes: { } size and > 0 }
            ? OperationText.Percent(Math.Min(1, (double)verified / size))
            : file is { TotalBytes: { } total and > 0 } current
            ? OperationText.Percent((double)current.BytesReady / total) : OperationText.None;
    }

    private bool Set<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string property = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        Notify(property);
        return true;
    }

    private void Notify(string property) => PropertyChanged?.Invoke(this, new(property));
}

/// <summary>One item of an ended operation's report: what it is, its full path, and why it needs attention.</summary>
public sealed class ReportLine : INotifyPropertyChanged
{
    private readonly string? _path;
    private readonly int _item;
    private readonly Func<string> _wordReason;

    /// <param name="path">The item's path; null when the report names none.</param>
    /// <param name="reason">Words why the item needs attention, in the current language.</param>
    internal ReportLine(string? path, Func<string> reason)
    {
        _path = path;
        _wordReason = reason;
        Reason = reason();
    }

    /// <param name="item">The item's number in its batch, from 1, for an item the report names by no path.</param>
    internal ReportLine(int item, Func<string> reason)
    {
        _item = item;
        _wordReason = reason;
        Reason = reason();
    }

    public string Name => _path is null ? Label : Path.GetFileName(_path) is { Length: > 0 } name ? name : _path;
    public string FullPath => _path ?? Label;

    /// <summary>
    /// Worded when the line is made and again when the language changes, not when the table shows the line, because
    /// a reason can hold Windows' own message, which Windows formats for each request.
    /// </summary>
    public string Reason { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    private string Label => _item == 0 ? OperationText.None : Strings.Format("outcomes", "item_number", _item);

    internal void RefreshText()
    {
        Reason = _wordReason();
        if (_path is null)
        {
            PropertyChanged?.Invoke(this, new(nameof(Name)));
            PropertyChanged?.Invoke(this, new(nameof(FullPath)));
        }
        PropertyChanged?.Invoke(this, new(nameof(Reason)));
    }

    public override string ToString() => Name;
}

/// <summary>The one question a Mirror asks before it deletes destination files that the source lacks.</summary>
public sealed class MirrorPrompt : INotifyPropertyChanged
{
    internal MirrorPrompt(TransferActivity operation, MirrorQuestion question)
    {
        Operation = operation;
        Question = question;
    }

    internal TransferActivity Operation { get; }
    public MirrorQuestion Question { get; }
    public string Title => Strings.Format("operations", "mirror_title", Question.Source, Question.Destination);
    public string DeleteText => Strings.Get("operations", "delete_them");
    public string DeleteTip => Strings.Get("operations", "delete_them_tip");
    public string CancelText => Strings.Get("operations", "cancel_mirror");
    public string CancelTip => Strings.Get("operations", "cancel_mirror_tip");
    public string KeepText => Strings.Get("operations", "keep_them");
    public string KeepTip => Strings.Get("operations", "keep_them_tip");

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Announces the texts again after the language changed. It announces <see cref="Question"/> too, because
    /// the page words the description from it.</summary>
    internal void RefreshText()
    {
        foreach (var property in new[] { nameof(Question), nameof(Title), nameof(DeleteText), nameof(DeleteTip),
            nameof(CancelText), nameof(CancelTip), nameof(KeepText), nameof(KeepTip) })
            PropertyChanged?.Invoke(this, new(property));
    }
}

/// <summary>An operation that the last exit interrupted, which waits for Continue or Dismiss.</summary>
public sealed class InterruptedRow : INotifyPropertyChanged
{
    internal InterruptedRow(InterruptedOperation operation) => Operation = operation;

    internal InterruptedOperation Operation { get; }
    public string Title => OperationText.Title(Operation.Kind, Operation.Source, Operation.Destination);
    /// <summary>The copy filter that Continue applies again; empty without one.</summary>
    public string Description => Operation.Filter is { } filter
        ? Strings.Format("operations", "interrupted_filter", filter) : string.Empty;
    public string ContinueText => Strings.Get("operations", "continue");
    public string ContinueTip => Strings.Get("operations", "continue_tip");
    public string DismissText => Strings.Get("operations", "dismiss");
    public string DismissTip => Strings.Get("operations", "dismiss_tip");

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void RefreshText()
    {
        foreach (var property in new[] { nameof(Title), nameof(Description), nameof(ContinueText), nameof(ContinueTip),
            nameof(DismissText), nameof(DismissTip) })
            PropertyChanged?.Invoke(this, new(property));
    }
}

/// <summary>How many operations of the lanes are in each state, and how many questions and interrupted operations wait.</summary>
internal readonly record struct OperationCounts(int Running, int Waiting, int Paused, int Questions, int Interrupted);

/// <summary>The page's words for operations, their questions and their report items.</summary>
internal static class OperationText
{
    internal const string None = "—";

    internal static string Percent(double fraction) => Strings.Format("status", "percent", Math.Floor(fraction * 100));

    /// <summary>Two parts of a status line, such as "Copying" and "3 completed", in one.</summary>
    internal static string Join(string first, string second) => Strings.Format("operations", "join", first, second);

    /// <summary>What an archive operation has read or written so far.</summary>
    internal static string ArchiveProgress(int files, long bytes) =>
        Join(Strings.Format("operations", "files_progress", files), ByteSize.Format(bytes));

    internal static string Title(FileOperationKind kind, string? source, string? destination) => kind switch
    {
        FileOperationKind.Sync or FileOperationKind.Mirror when source is not null && destination is not null =>
            Strings.Format("operations", "title_from_to", Name(kind), source, destination),
        _ when destination is not null => Strings.Format("operations", "title_to", Name(kind), destination),
        _ when source is not null => Strings.Format("operations", "title_in", Name(kind), source),
        _ => Name(kind)
    };

    /// <summary>The operation's word, its command's caption where one command starts it: the engine's Extract is the
    /// window's Unpack.</summary>
    internal static string Name(FileOperationKind kind) => kind switch
    {
        FileOperationKind.Sync => Strings.Get("operations", "kind_sync"),
        FileOperationKind.Mirror => Strings.Get("operations", "kind_mirror"),
        FileOperationKind.Copy => Strings.Caption(CommandId.Copy),
        FileOperationKind.Move => Strings.Caption(CommandId.Move),
        FileOperationKind.Delete => Strings.Caption(CommandId.Delete),
        FileOperationKind.Rename => Strings.Caption(CommandId.Rename),
        FileOperationKind.Extract => Strings.Caption(CommandId.Unpack),
        FileOperationKind.Attributes => Strings.Caption(CommandId.ChangeAttributes),
        FileOperationKind.Checksums => Strings.Get("operations", "kind_checksums"),
        FileOperationKind.Pack => Strings.Caption(CommandId.Pack),
        FileOperationKind.Test => Strings.Get("operations", "kind_test"),
        _ => kind.ToString()
    };

    /// <summary>The word the lanes show for a state.</summary>
    internal static string Word(OperationState state) => state switch
    {
        OperationState.Preparing => Strings.Get("operations", "state_preparing"),
        OperationState.Queued => Strings.Get("operations", "state_queued"),
        OperationState.Running => Strings.Get("operations", "state_running"),
        OperationState.Paused => Strings.Get("operations", "state_paused"),
        OperationState.Question => Strings.Get("operations", "state_question"),
        OperationState.Waiting => Strings.Get("operations", "state_waiting"),
        OperationState.Stopping => Strings.Get("operations", "state_stopping"),
        OperationState.Finished => Strings.Get("operations", "state_finished"),
        OperationState.Stopped => Strings.Get("operations", "state_stopped"),
        OperationState.Issues => Strings.Get("operations", "state_issues"),
        _ => Strings.Get("operations", "state_failed")
    };

    /// <summary>The counts beside the page title, each only when it is not 0.</summary>
    internal static string Summary(OperationCounts counts)
    {
        string? text = null;
        if (counts.Running != 0)
            text = Append(text, Strings.Format("operations", "summary_running", counts.Running));
        if (counts.Waiting != 0)
            text = Append(text, Strings.Format("operations", "summary_waiting", counts.Waiting));
        if (counts.Paused != 0)
            text = Append(text, Strings.Format("operations", "summary_paused", counts.Paused));
        if (counts.Questions != 0)
            text = Append(text, Strings.FormatCount("operations", "summary_questions", counts.Questions));
        if (counts.Interrupted != 0)
            text = Append(text, Strings.Format("operations", "summary_interrupted", counts.Interrupted));
        return text ?? string.Empty;

        static string Append(string? text, string part) => text is null ? part : Join(text, part);
    }

    internal static string Reason(TransferConflict conflict) => conflict switch
    {
        TransferConflict.Replacement => Strings.Get("outcomes", "replacement"),
        TransferConflict.DifferentKind => Strings.Get("outcomes", "different_kind"),
        TransferConflict.AmbiguousName => Strings.Get("outcomes", "ambiguous_name"),
        TransferConflict.ContentMismatch => Strings.Get("outcomes", "content_mismatch"),
        TransferConflict.UnverifiedContent => Strings.Get("outcomes", "unverified_content"),
        _ => Strings.Get("outcomes", "name_in_use")
    };

    internal static IReadOnlyList<ReportLine> Report(OperationActivity activity)
    {
        List<ReportLine> lines = [];
        switch (activity)
        {
            case DeleteActivity { Report: { } report }:
                if (report.Failure is { } failure)
                    lines.Add(new(PathOf(failure) ?? activity.Source, () => Reason(failure)));
                foreach (var issue in report.Issues)
                    lines.Add(new(issue.Path, () => Reason(issue.Outcome)));
                break;
            case AttributeActivity { Report: { } report }:
                foreach (var issue in report.Issues)
                    lines.Add(new(issue.Path, () => Reason(issue.Failure)));
                break;
            case ExtractActivity { Report: { } extracted }:
                foreach (var (archive, destination, report) in extracted)
                {
                    if (report.Failure is { } extractFailure)
                        lines.Add(new(archive, () => Strings.Format("outcomes", "unpack_failed", extractFailure.Message.TrimEnd('.'))));
                    if (report.RecoveryFailure is { } extractRecovery)
                        lines.Add(new(PathOf(extractRecovery) ?? destination, () => Reason(extractRecovery)));
                    foreach (var item in report.Items)
                    {
                        if (ExtractActivity.NeedsAttention(item.Outcome))
                            lines.Add(new(Path.Join(destination, item.Path), () => Reason(item.Outcome)));
                    }
                }
                break;
            case ArchiveTestActivity { Report: { } report }:
                if (report.Failure is { } testFailure)
                    lines.Add(new(activity.Source, () => Strings.Format("outcomes", "reading_stopped", testFailure.Message.TrimEnd('.'))));
                foreach (var problem in report.Problems)
                {
                    lines.Add(new(Path.Join(activity.Source, problem.Path), () => problem.Outcome is ExtractOutcome.Damaged
                        ? Strings.Get("outcomes", "damaged_checksum") : Reason(problem.Outcome)));
                }
                break;
            case PackActivity { Report: { } packed }:
                foreach (var report in packed)
                {
                    if (report.Result is ArchiveWrite.Failed failedWrite)
                    {
                        var windows = WindowsMessage(failedWrite.HResult);
                        lines.Add(new(failedWrite.Path, () => Strings.Format("outcomes", "no_archive_written", windows)));
                    }
                    else if (report.Result is ArchiveWrite.NameInUse)
                        lines.Add(new(report.Target, static () => Strings.Get("outcomes", "archive_name_in_use")));
                    foreach (var skip in report.Skipped)
                    {
                        var windows = WindowsMessage(skip.HResult);
                        lines.Add(new(skip.Path, () => Strings.Format("outcomes", "left_out", windows)));
                    }
                }
                break;
            case ChecksumCreateActivity { Report: { } report }:
                foreach (var issue in report.Issues)
                    lines.Add(new(issue.Path, () => Strings.Format("outcomes", "left_out", Reason(issue.Outcome))));
                foreach (var output in report.Outputs)
                {
                    if (output.Write is ChecksumWrite.Exists)
                        lines.Add(new(output.Path, static () => Strings.Get("outcomes", "checksum_file_kept")));
                    else if (output.Write is ChecksumWrite.Failed failed)
                    {
                        var windows = WindowsMessage(failed.HResult);
                        lines.Add(new(output.Path, () => Strings.Format("outcomes", "not_written", windows)));
                    }
                }
                break;
            case ChecksumVerifyActivity { Report: { } report }:
                foreach (var check in report.Checks)
                {
                    if (check.Outcome is not ChecksumOutcome.Match)
                        lines.Add(new(check.Path, () => Reason(check.Outcome)));
                }
                break;
            case RenameActivity { Report: { } report }:
                if (report.RecoveryFailure is { } recovery)
                    lines.Add(new(PathOf(recovery) ?? activity.Source, () => Reason(recovery)));
                for (var index = 0; index < report.Outcomes.Length; index++)
                {
                    if (report.Outcomes[index] is RenameOutcome.Failed failed)
                    {
                        lines.Add((failed.RelativePath ?? PathOf(failed.Outcome)) is { } path
                            ? new ReportLine(path, () => Reason(failed.Outcome))
                            : new ReportLine(index + 1, () => Reason(failed.Outcome)));
                    }
                    else if (report.Outcomes[index] is RenameOutcome.Duplicate)
                        lines.Add(new(index + 1, static () => Strings.Get("outcomes", "listed_twice")));
                }
                break;
            case TransferActivity { Report: { } report }:
                if (report.PreparationFailure is { } preparation)
                    lines.Add(new(PathOf(preparation) ?? activity.Source, () => Reason(preparation)));
                if (report.DestinationFailure is { } full)
                    lines.Add(new(full.Path, () => Reason(full)));
                if (report.RecoveryFailure is { } recoveryFailure)
                    lines.Add(new(PathOf(recoveryFailure) ?? activity.Source, () => Reason(recoveryFailure)));
                foreach (var item in report.Details)
                {
                    if (NeedsAttention(item))
                        lines.Add(new(item.Source, () => Reason(item)));
                }
                if (report.Mirror is { } mirror)
                {
                    if (mirror.Failure is { } mirrorFailure)
                        lines.Add(new(PathOf(mirrorFailure) ?? activity.Destination, () => Reason(mirrorFailure)));
                    foreach (var refusal in mirror.Refusals)
                        lines.Add(new(PathOf(refusal), () => Strings.Format("outcomes", "not_deleted_because", Reason(refusal))));
                }
                break;
        }
        return lines;
    }

    /// <summary>The items a transfer's report lists: those not done as the person asked.</summary>
    private static bool NeedsAttention(TransferItem item) =>
        item is TransferItem.Kept { AlreadyCurrent: false } or TransferItem.Folder { Completed: false } || item.HasFailed;

    /// <summary>Why a transfer's item needs attention, for an item that <see cref="NeedsAttention(TransferItem)"/> lists.</summary>
    internal static string Reason(TransferItem item) => item switch
    {
        TransferItem.Edit edit => Reason(edit.Outcome),
        TransferItem.Kept => Strings.Get("outcomes", "skipped"),
        TransferItem.Conflict conflict => Reason(conflict.Reason),
        TransferItem.Folder => Strings.Get("outcomes", "not_finished"),
        TransferItem.Copied copied => Strings.Format("outcomes", "source_stays", Reason(copied.RemovalFailure)),
        _ => Strings.Get("outcomes", "needs_attention")
    };

    internal static string Reason(ChecksumOutcome outcome) => outcome switch
    {
        ChecksumOutcome.Match => Strings.Get("outcomes", "checksum_matches"),
        ChecksumOutcome.Mismatch => Strings.Get("outcomes", "checksum_differs"),
        ChecksumOutcome.Missing => Strings.Get("outcomes", "not_found"),
        ChecksumOutcome.ReadFailed failed => WindowsMessage(failed.HResult),
        ChecksumOutcome.Unsupported unsupported => Strings.Format("outcomes", "method_unsupported", unsupported.Method),
        _ => Strings.Get("outcomes", "checksum_unreadable")
    };

    private static string Reason(ExtractOutcome outcome) => outcome switch
    {
        ExtractOutcome.NameInUse => Strings.Get("outcomes", "unpack_name_in_use"),
        ExtractOutcome.Link => Strings.Get("outcomes", "link"),
        ExtractOutcome.Unsupported => Strings.Get("outcomes", "entry_unsupported"),
        ExtractOutcome.Failed failed => WindowsMessage(failed.WindowsError),
        ExtractOutcome.ReadFailed read => Strings.Format("outcomes", "archive_unreadable", read.Error.Message.TrimEnd('.')),
        ExtractOutcome.Damaged => Strings.Get("outcomes", "damaged"),
        _ => Strings.Get("outcomes", "not_unpacked")
    };

    private static string Reason(AttributeFailure failure) => failure switch
    {
        AttributeFailure.Changed => Strings.Get("outcomes", "attributes_changed"),
        AttributeFailure.VolumeUnavailable => Strings.Get("outcomes", "drive_unavailable"),
        AttributeFailure.Failed failed => WindowsMessage(failed.WindowsError),
        _ => Strings.Get("outcomes", "attributes_not_changed")
    };

    private static string Reason(DeleteOutcome outcome) => outcome switch
    {
        DeleteOutcome.Changed => Strings.Get("outcomes", "delete_changed"),
        DeleteOutcome.KeptForTransfer => Strings.Get("outcomes", "kept_for_transfer"),
        DeleteOutcome.VolumeUnavailable => Strings.Get("outcomes", "drive_unavailable"),
        DeleteOutcome.Failed failed => WindowsMessage(failed.WindowsError),
        _ => Strings.Get("outcomes", "not_deleted")
    };

    internal static string Reason(EntryEditOutcome outcome) => outcome switch
    {
        EntryEditOutcome.Applied => Strings.Get("outcomes", "done"),
        EntryEditOutcome.Unchanged => Strings.Get("outcomes", "unchanged"),
        EntryEditOutcome.InvalidName => Strings.Get("outcomes", "invalid_name"),
        EntryEditOutcome.InvalidParent => Strings.Get("outcomes", "invalid_parent"),
        EntryEditOutcome.NameInUse => Strings.Get("outcomes", "name_in_use"),
        EntryEditOutcome.SourceChanged => Strings.Get("outcomes", "source_changed"),
        EntryEditOutcome.DestinationChanged => Strings.Get("outcomes", "destination_changed"),
        EntryEditOutcome.DifferentVolume => Strings.Get("outcomes", "different_volume"),
        EntryEditOutcome.UnsupportedEntry => Strings.Get("outcomes", "unsupported_entry"),
        EntryEditOutcome.DestinationInsideSource => Strings.Get("outcomes", "destination_inside_source"),
        EntryEditOutcome.UnresolvedPath => Strings.Get("outcomes", "not_found"),
        // Only making a symbolic link asks for this right, ERROR_PRIVILEGE_NOT_HELD.
        EntryEditOutcome.CopyFailed { HResult: unchecked((int)0x80070522) } => Strings.Get("outcomes", "symbolic_link_right"),
        // ERROR_FILE_TOO_LARGE.
        EntryEditOutcome.CopyFailed { HResult: unchecked((int)0x800700DF) } => Strings.Get("outcomes", "file_too_large"),
        EntryEditOutcome.CopyFailed failed => WindowsMessage(failed.HResult),
        EntryEditOutcome.DestinationFull { Needed: { } needed, Free: { } free } =>
            Strings.Format("outcomes", "destination_too_small", ByteSize.Format(needed), ByteSize.Format(free)),
        EntryEditOutcome.DestinationFull => Strings.Get("outcomes", "destination_full"),
        EntryEditOutcome.Interrupted => Strings.Get("outcomes", "interrupted"),
        EntryEditOutcome.RecoveryFailed failed => Strings.Format("outcomes", "recovery_failed", WindowsMessage(failed.HResult)),
        EntryEditOutcome.RecoveryStorageOverlap => Strings.Get("outcomes", "recovery_storage_overlap"),
        EntryEditOutcome.ReplacementIncomplete incomplete =>
            Strings.Format("outcomes", "replacement_incomplete", Reason(incomplete.Failure)),
        EntryEditOutcome.Refused refused => WindowsMessage(refused.WindowsError),
        EntryEditOutcome.OutsideBase => Strings.Get("outcomes", "outside_base"),
        EntryEditOutcome.CopyDiffers differs => Strings.Format("outcomes", "copy_differs", differs.Path),
        _ => Strings.Get("outcomes", "needs_attention")
    };

    private static string? PathOf(EntryEditOutcome outcome) => outcome switch
    {
        EntryEditOutcome.Applied applied => applied.Path,
        EntryEditOutcome.Unchanged unchanged => unchanged.Path,
        EntryEditOutcome.InvalidName invalid => invalid.Name,
        EntryEditOutcome.InvalidParent invalid => invalid.Parent,
        EntryEditOutcome.NameInUse inUse => inUse.Path,
        EntryEditOutcome.SourceChanged changed => changed.Path,
        EntryEditOutcome.DestinationChanged changed => changed.Path,
        EntryEditOutcome.DifferentVolume volume => volume.Path,
        EntryEditOutcome.UnsupportedEntry unsupported => unsupported.Path,
        EntryEditOutcome.DestinationInsideSource inside => inside.Path,
        EntryEditOutcome.UnresolvedPath unresolved => unresolved.Path,
        EntryEditOutcome.CopyFailed failed => failed.Path,
        EntryEditOutcome.Interrupted interrupted => interrupted.Path,
        EntryEditOutcome.RecoveryFailed failed => failed.Path,
        EntryEditOutcome.RecoveryStorageOverlap overlap => overlap.Path,
        EntryEditOutcome.ReplacementIncomplete incomplete => incomplete.Path,
        EntryEditOutcome.Refused refused => refused.Path,
        EntryEditOutcome.OutsideBase outside => outside.Path,
        EntryEditOutcome.CopyDiffers differs => differs.Path,
        EntryEditOutcome.DestinationFull full => full.Path,
        _ => null
    };

    // Windows' own words for an error code or an HRESULT, without the closing full stop.
    internal static string WindowsMessage(int code)
    {
        const int Win32Facility = unchecked((int)0x80070000);
        var text = (code & unchecked((int)0xFFFF0000)) switch
        {
            0 => Marshal.GetPInvokeErrorMessage(code),
            Win32Facility => Marshal.GetPInvokeErrorMessage(code & 0xFFFF),
            _ => Marshal.GetExceptionForHR(code)?.Message ?? Strings.Format("outcomes", "error_code", code)
        };
        return text.TrimEnd('.', ' ', '\r', '\n');
    }
}
