using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The File operations page's state: the Transfers and Deletes lanes in the engine's queue order, the selection in
/// them, the selected operation's details, and what waits for the person. <see cref="Operations"/> stays the owner
/// of every operation; this state observes it only between <see cref="Attach"/> and <see cref="Detach"/>.
/// </summary>
public sealed class OperationLanes : INotifyPropertyChanged
{
    private readonly Operations _operations;
    private readonly Func<InterruptedOperation, Task<bool>> _confirmDelete;
    private readonly Dictionary<OperationActivity, OperationRow> _rows = [];
    private readonly OperationCommand[] _commands;
    private OperationLane _selectedLane;
    private IReadOnlyList<OperationRow> _selection = [];
    private IReadOnlyList<ConflictRow> _selectedConflicts = [];
    private bool _isAttached;

    internal OperationLanes(Operations operations, Func<InterruptedOperation, Task<bool>> confirmDelete)
    {
        _operations = operations;
        _confirmDelete = confirmDelete;
        Pause = new(() => SetPaused(true), () => _selection.Any(static row => row.Activity.Turn is { IsPaused: false, CanOrder: true }));
        Resume = new(() => SetPaused(false), () => _selection.Any(static row => row.Activity.Turn is { IsPaused: true }));
        Stop = new(StopSelected, () => _selection.Any(static row => row.Activity is { HasEnded: false, CanAct: true }));
        Clear = new(ClearSelected, () => _selection.Any(static row => row.Activity.HasEnded));
        MoveUp = new(() => Move(-1), () => Neighbour(-1) is not null);
        MoveDown = new(() => Move(1), () => Neighbour(1) is not null);
        RunNow = new(RunSelectedNow, () => LaneHead() is not null);
        StopTransfers = new(() => StopLane(OperationLane.Transfers), () => IsQueued(OperationLane.Transfers));
        StopDeletes = new(() => StopLane(OperationLane.Deletes), () => IsQueued(OperationLane.Deletes));
        Skip = new(() => Answer(TransferDecision.Skip), () => _selectedConflicts.Count != 0);
        KeepBoth = new(() => Answer(TransferDecision.KeepBoth), () => _selectedConflicts.Count != 0);
        Replace = new(() => Answer(TransferDecision.Replace),
            () => _selectedConflicts.Count != 0 && _selectedConflicts.All(static row => row.Question.CanReplace));
        _commands = [Pause, Resume, Stop, Clear, MoveUp, MoveDown, RunNow, StopTransfers, StopDeletes, Skip, KeepBoth, Replace];
    }

    public IReadOnlyList<OperationRow> Transfers { get; private set; } = [];
    public IReadOnlyList<OperationRow> Deletes { get; private set; } = [];
    public ObservableCollection<InterruptedOperation> Interrupted { get; } = [];
    public ObservableCollection<MirrorPrompt> MirrorQuestions { get; } = [];
    public bool HasInterrupted => Interrupted.Count != 0;
    public bool HasMirrorQuestions => MirrorQuestions.Count != 0;
    /// <summary>The counts beside the page title, such as "2 running · 1 waiting · 3 questions".</summary>
    public string Summary { get; private set; } = string.Empty;
    public OperationDetail Detail { get; } = new();

    public OperationCommand Pause { get; }
    public OperationCommand Resume { get; }
    public OperationCommand Stop { get; }
    public OperationCommand Clear { get; }
    public OperationCommand MoveUp { get; }
    public OperationCommand MoveDown { get; }
    public OperationCommand RunNow { get; }
    public OperationCommand StopTransfers { get; }
    public OperationCommand StopDeletes { get; }
    public OperationCommand Skip { get; }
    public OperationCommand KeepBoth { get; }
    public OperationCommand Replace { get; }

    /// <summary>The first transfer whose file questions wait, in lane order.</summary>
    internal OperationRow? FirstAsking => Transfers.FirstOrDefault(static row => row.Activity is { Questions.IsEmpty: false });

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised before Clear removes rows, so the view can apply the removal at once.</summary>
    internal event Action<IReadOnlyList<OperationRow>>? Clearing;

    /// <summary>Starts observing, after reading the current state, so nothing missed while detached is replayed.</summary>
    internal void Attach()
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
    }

    internal void Detach()
    {
        if (!_isAttached)
            return;
        _isAttached = false;
        _operations.PropertyChanged -= OnOperationsChanged;
        _operations.Items.CollectionChanged -= OnItemsChanged;
        foreach (var row in _rows.Values)
            row.Activity.PropertyChanged -= OnActivityChanged;
    }

    /// <summary>The selection of the lane the person works in. The details show it when it is one operation.</summary>
    internal void Select(OperationLane lane, IReadOnlyList<object> items)
    {
        var rows = items.OfType<OperationRow>().ToArray();
        if (lane == _selectedLane && rows.SequenceEqual(_selection))
            return;
        _selectedLane = lane;
        _selection = rows;
        _selectedConflicts = [];
        Detail.Show(rows is [var single] ? single : null);
        RefreshCommands();
    }

    internal void SelectConflicts(IReadOnlyList<object> items)
    {
        _selectedConflicts = items.OfType<ConflictRow>().ToArray();
        Skip.Refresh();
        KeepBoth.Refresh();
        Replace.Refresh();
    }

    internal void Continue(InterruptedOperation operation) =>
        _ = Work.ObserveAsync(_operations.ContinueAsync(operation.Id, _confirmDelete));

    internal void Dismiss(InterruptedOperation operation) =>
        _ = Work.ObserveAsync(_operations.DismissAsync(operation.Id));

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
            row.ReadDone();
        else if (property is nameof(OperationActivity.Turn) or nameof(OperationActivity.Action) or nameof(OperationActivity.CanAct)
            or nameof(OperationActivity.Message) or nameof(TransferActivity.Questions) or nameof(TransferActivity.MirrorQuestion))
        {
            var stateChanged = row.ReadState();
            if (stateChanged)
                PublishLanes();
            if (stateChanged || property == nameof(OperationActivity.CanAct))
                RefreshCommands();
            if (stateChanged || property is nameof(TransferActivity.Questions) or nameof(TransferActivity.MirrorQuestion))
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
    }

    private void PublishInterrupted()
    {
        var hadAny = HasInterrupted;
        IReadOnlyList<InterruptedOperation> wanted = _operations.Recovery is { } recovery ? recovery.Operations : [];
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
            if (row.Activity is { HasEnded: false } activity)
                questions += activity.Questions.Count + (activity is TransferActivity { MirrorQuestion: not null } ? 1 : 0);
        }

        List<string> parts = [];
        if (running != 0)
            parts.Add($"{running:N0} running");
        if (waiting != 0)
            parts.Add($"{waiting:N0} waiting");
        if (paused != 0)
            parts.Add($"{paused:N0} paused");
        if (questions != 0)
            parts.Add(questions == 1 ? "1 question" : $"{questions:N0} questions");
        if (Interrupted.Count != 0)
            parts.Add($"{Interrupted.Count:N0} interrupted");

        var summary = string.Join(" · ", parts);
        if (summary == Summary)
            return;
        Summary = summary;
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

    private void Answer(TransferDecision decision)
    {
        if (Detail.Row?.Activity is not { } asking || _selectedConflicts.Count == 0)
            return;
        var questions = _selectedConflicts.Select(static row => row.Question.QuestionId).ToArray();
        _ = Work.ObserveAsync(asking.AnswerAsync(questions, decision));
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
    private static readonly PropertyChangedEventArgs DoneChanged = new(nameof(Done));
    private IReadOnlyList<ReportLine>? _report;

    internal OperationRow(OperationActivity activity)
    {
        Activity = activity;
        Title = OperationText.Title(activity.Kind, activity.Source, activity.Destination);
        State = ReadCurrentState();
        Done = ReadDoneText();
    }

    internal OperationActivity Activity { get; }
    internal OperationLane Lane => Activity.Kind == FileOperationKind.Delete ? OperationLane.Deletes : OperationLane.Transfers;
    public string Title { get; }
    public OperationState State { get; private set; }
    /// <summary>The overall percentage, or a dash while the total is unknown or the operation has ended.</summary>
    public string Done { get; private set; }

    /// <summary>What an ended operation failed, skipped or left for attention. Empty while it runs.</summary>
    internal IReadOnlyList<ReportLine> Report => Activity.HasEnded ? _report ??= OperationText.Report(Activity) : [];

    public event PropertyChangedEventHandler? PropertyChanged;

    // The table and UI Automation read a row's name from it.
    public override string ToString() => Title;

    /// <summary>Returns whether the state changed.</summary>
    internal bool ReadState()
    {
        var state = ReadCurrentState();
        if (state == State)
            return false;
        State = state;
        PropertyChanged?.Invoke(this, StateChanged);
        return true;
    }

    internal void ReadDone()
    {
        var done = ReadDoneText();
        if (done == Done)
            return;
        Done = done;
        PropertyChanged?.Invoke(this, DoneChanged);
    }

    private string ReadDoneText() => Activity.OverallFraction is { } fraction ? OperationText.Percent(fraction) : OperationText.None;

    // Follows the order of OperationActivity.PublishMessage, so the word and the status line agree.
    private OperationState ReadCurrentState()
    {
        var activity = Activity;
        if (activity.HasEnded)
            return Outcome();
        if (activity.Turn is { Mode: TurnMode.WaitingForTransfer })
            return OperationState.Waiting;
        if (!activity.CanAct || activity.Turn is { Mode: TurnMode.Stopping or TurnMode.WaitingForCleanup or TurnMode.Cleaning })
            return OperationState.Stopping;
        if (activity.Turn is { IsPaused: true })
            return OperationState.Paused;
        if (activity is { Questions.IsEmpty: false } or TransferActivity { MirrorQuestion: not null })
            return OperationState.Question;
        return activity.Turn switch
        {
            { Mode: TurnMode.Waiting or TurnMode.Yielding or TurnMode.Yielded } => OperationState.Queued,
            { Mode: TurnMode.SetAside, StalledTransfer: not null } => OperationState.Waiting,
            { Mode: TurnMode.SetAside } => OperationState.Question,
            { Mode: TurnMode.Running } => OperationState.Running,
            _ => activity.HasProgress ? OperationState.Running : OperationState.Preparing
        };
    }

    private OperationState Outcome() => Activity switch
    {
        DeleteActivity { Report: null } or DeleteActivity { Report.Failure: not null } => OperationState.Failed,
        DeleteActivity { Report.Stopped: true } => OperationState.Stopped,
        RenameActivity { Report: null } => OperationState.Failed,
        RenameActivity { Report.Stopped: true } => OperationState.Stopped,
        AttributeActivity { Report: null } => OperationState.Failed,
        AttributeActivity { Report.Stopped: true } => OperationState.Stopped,
        ChecksumCreateActivity { Report: null } or ChecksumVerifyActivity { Report: null } => OperationState.Failed,
        ChecksumCreateActivity { Report.Stopped: true } or ChecksumVerifyActivity { Report.Stopped: true } => OperationState.Stopped,
        TransferActivity { Report: null } => OperationState.Failed,
        TransferActivity { Report: { } report } when report.PreparationFailure is not null ||
            report.RecoveryFailure is not null || report.Mirror?.Failure is not null => OperationState.Failed,
        TransferActivity { Report.Stopped: true } => OperationState.Stopped,
        // Of several archives, one that failed is an issue of the operation; it failed when none unpacked or was written.
        ExtractActivity { Report: null } => OperationState.Failed,
        ExtractActivity { Report: { } extracted } when extracted.All(static part => ExtractActivity.Failed(part.Report)) =>
            OperationState.Failed,
        ExtractActivity { Report: { } extracted } when extracted.Any(static part => part.Report.Stopped) => OperationState.Stopped,
        PackActivity { Report: null } => OperationState.Failed,
        PackActivity { Report: { } packed } when packed.Any(static part => part.Result is ArchiveWrite.Stopped) =>
            OperationState.Stopped,
        PackActivity { Report: { } packed } when packed.All(static part => part.Result is not ArchiveWrite.Written) =>
            OperationState.Failed,
        ArchiveTestActivity { Report: null } or ArchiveTestActivity { Report.Failure: not null } => OperationState.Failed,
        ArchiveTestActivity { Report.Stopped: true } => OperationState.Stopped,
        _ => Report.Count != 0 ? OperationState.Issues : OperationState.Finished
    };
}

/// <summary>
/// The selected operation's facts. With no single operation selected every value is a dash, so the area keeps its
/// height and nothing under it moves.
/// </summary>
public sealed class OperationDetail : INotifyPropertyChanged
{
    private readonly Dictionary<TransferQuestionId, ConflictRow> _conflictRows = [];
    private string _message = OperationText.None;
    private string _from = OperationText.None;
    private string _to = OperationText.None;
    private double _fraction;
    private bool _isIndeterminate;
    private string _percent = OperationText.None;
    private string _amount = OperationText.None;
    private string _file = OperationText.None;
    private string _filePercent = OperationText.None;
    private IReadOnlyList<ConflictRow> _conflicts = [];
    private IReadOnlyList<ReportLine> _report = [];

    internal OperationRow? Row { get; private set; }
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
    public IReadOnlyList<ConflictRow> Conflicts
    {
        get => _conflicts;
        private set
        {
            var had = HasConflicts;
            if (Set(ref _conflicts, value) && had != HasConflicts)
                Notify(nameof(HasConflicts));
        }
    }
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
    public bool HasConflicts => _conflicts.Count != 0;
    public bool HasReport => _report.Count != 0;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Show(OperationRow? row)
    {
        if (ReferenceEquals(Row, row))
            return;
        Row = row;
        _conflictRows.Clear();
        Read(property: null);
    }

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
        if (property is null or nameof(OperationActivity.Overall) or nameof(OperationActivity.Turn) or nameof(OperationActivity.Action))
            ReadOverall(activity);
        if (property is null or nameof(TransferActivity.CurrentFile))
            ReadFile(activity as TransferActivity);
        if (property is null or nameof(TransferActivity.Questions) or nameof(OperationActivity.Action))
            ReadConflicts(activity);
        if (property is null or nameof(OperationActivity.Action))
            Report = Row?.Report ?? [];
    }

    private void ReadOverall(OperationActivity? activity)
    {
        var amount = activity?.Overall;
        Fraction = amount?.Fraction ?? (Row?.State == OperationState.Finished ? 1 : 0);
        IsIndeterminate = amount is null && activity is { IsRunning: true };
        Percent = amount is { } known ? OperationText.Percent(known.Fraction) : OperationText.None;
        Amount = amount switch
        {
            { Unit: ProgressUnit.Bytes } bytes => $"{ByteSize.Format((double)bytes.Done)} of {ByteSize.Format((double)bytes.Total)}",
            { } items => $"{items.Done:N0} of {items.Total:N0} items",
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

    // Each question keeps its row while it waits, so the table keeps its selection when others arrive or leave.
    private void ReadConflicts(OperationActivity? activity)
    {
        var questions = activity?.Questions;
        if (questions is null || questions.IsEmpty)
        {
            _conflictRows.Clear();
            Conflicts = [];
            return;
        }

        foreach (var id in _conflictRows.Keys.Where(id => !questions.ContainsKey(id)).ToArray())
            _conflictRows.Remove(id);
        var rows = questions.Values.OrderBy(static question => question.QuestionId.Value)
            .Select(question => _conflictRows.TryGetValue(question.QuestionId, out var row) ? row
                : _conflictRows[question.QuestionId] = new ConflictRow(question))
            .ToArray();
        if (!rows.SequenceEqual(Conflicts))
            Conflicts = rows;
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

/// <summary>A file the transfer asks about: the name in use at its destination and why.</summary>
public sealed class ConflictRow
{
    internal ConflictRow(TransferQuestion question)
    {
        Question = question;
        Name = Path.GetFileName(question.Source) is { Length: > 0 } name ? name : question.Source;
        Destination = question.Destination;
        Reason = OperationText.Reason(question.Reason);
    }

    internal TransferQuestion Question { get; }
    public string Name { get; }
    public string Destination { get; }
    public string Reason { get; }

    public override string ToString() => Name;
}

/// <summary>One item of an ended operation's report: what it is, its full path, and why it needs attention.</summary>
public sealed record ReportLine(string Name, string FullPath, string Reason)
{
    public override string ToString() => Name;
}

/// <summary>The one question a Mirror asks before it deletes destination files that the source lacks.</summary>
public sealed class MirrorPrompt
{
    internal MirrorPrompt(TransferActivity operation, MirrorQuestion question)
    {
        Operation = operation;
        Question = question;
    }

    internal TransferActivity Operation { get; }
    public MirrorQuestion Question { get; }
}

/// <summary>The page's words for operations, their questions and their report items.</summary>
internal static class OperationText
{
    internal const string None = "—";

    internal static string Percent(double fraction) => $"{Math.Floor(fraction * 100):N0}%";

    internal static string Title(FileOperationKind kind, string? source, string? destination) => kind switch
    {
        FileOperationKind.Sync or FileOperationKind.Mirror when source is not null && destination is not null =>
            $"{kind} {source} to {destination}",
        _ when destination is not null => $"{Name(kind)} to {destination}",
        _ when source is not null => $"{Name(kind)} in {source}",
        _ => Name(kind)
    };

    /// <summary>The operation's word, the same as its command's: the engine's Extract is the window's Unpack.</summary>
    internal static string Name(FileOperationKind kind) => kind == FileOperationKind.Extract ? "Unpack" : kind.ToString();

    internal static string Reason(TransferConflict conflict) => conflict switch
    {
        TransferConflict.Replacement => "A file with this name exists",
        TransferConflict.DifferentKind => "An item of another kind has this name",
        TransferConflict.AmbiguousName => "More than one item matches this name",
        TransferConflict.ContentMismatch => "The existing file has other content",
        TransferConflict.UnverifiedContent => "The existing file could not be compared",
        _ => "The name is in use"
    };

    internal static IReadOnlyList<ReportLine> Report(OperationActivity activity)
    {
        List<ReportLine> lines = [];
        switch (activity)
        {
            case DeleteActivity { Report: { } report }:
                if (report.Failure is { } failure)
                    lines.Add(Line(PathOf(failure) ?? activity.Source, Reason(failure)));
                foreach (var issue in report.Issues)
                    lines.Add(Line(issue.Path, Reason(issue.Outcome)));
                break;
            case AttributeActivity { Report: { } report }:
                foreach (var issue in report.Issues)
                    lines.Add(Line(issue.Path, Reason(issue.Failure)));
                break;
            case ExtractActivity { Report: { } extracted }:
                foreach (var (archive, destination, report) in extracted)
                {
                    if (report.Failure is { } extractFailure)
                        lines.Add(Line(archive, extractFailure.Message));
                    if (report.RecoveryFailure is { } extractRecovery)
                        lines.Add(Line(PathOf(extractRecovery) ?? destination, Reason(extractRecovery)));
                    foreach (var item in report.Items)
                    {
                        if (ExtractActivity.NeedsAttention(item.Outcome))
                            lines.Add(Line(Path.Join(destination, item.Path), Reason(item.Outcome)));
                    }
                }
                break;
            case ArchiveTestActivity { Report: { } report }:
                if (report.Failure is { } testFailure)
                    lines.Add(Line(activity.Source, $"Reading stopped before the end: {testFailure.Message.TrimEnd('.')}"));
                foreach (var problem in report.Problems)
                    lines.Add(Line(Path.Join(activity.Source, problem.Path), problem.Outcome is ExtractOutcome.Damaged
                        ? "It is damaged: its data does not match the checksum the archive stores" : Reason(problem.Outcome)));
                break;
            case PackActivity { Report: { } packed }:
                foreach (var report in packed)
                {
                    if (report.Result is ArchiveWrite.Failed failedWrite)
                        lines.Add(Line(failedWrite.Path, $"No archive was written: {WindowsMessage(failedWrite.HResult)}"));
                    else if (report.Result is ArchiveWrite.NameInUse)
                        lines.Add(Line(report.Target, "An item with this name exists, so no archive was written"));
                    foreach (var skip in report.Skipped)
                        lines.Add(Line(skip.Path, $"Left out: {WindowsMessage(skip.HResult)}"));
                }
                break;
            case ChecksumCreateActivity { Report: { } report }:
                foreach (var issue in report.Issues)
                    lines.Add(Line(issue.Path, $"Left out: {Reason(issue.Outcome)}"));
                foreach (var output in report.Outputs)
                {
                    if (output.Write is ChecksumWrite.Exists)
                        lines.Add(Line(output.Path, "A file with this name exists, so it was kept"));
                    else if (output.Write is ChecksumWrite.Failed failed)
                        lines.Add(Line(output.Path, $"Not written: {WindowsMessage(failed.HResult)}"));
                }
                break;
            case ChecksumVerifyActivity { Report: { } report }:
                foreach (var check in report.Checks)
                {
                    if (check.Outcome is not ChecksumOutcome.Match)
                        lines.Add(Line(check.Path, Reason(check.Outcome)));
                }
                break;
            case RenameActivity { Report: { } report }:
                if (report.RecoveryFailure is { } recovery)
                    lines.Add(Line(PathOf(recovery) ?? activity.Source, Reason(recovery)));
                for (var index = 0; index < report.Outcomes.Length; index++)
                {
                    if (report.Outcomes[index] is RenameOutcome.Failed failed)
                        lines.Add(Line(failed.RelativePath ?? PathOf(failed.Outcome) ?? $"Item {index + 1:N0}", Reason(failed.Outcome)));
                    else if (report.Outcomes[index] is RenameOutcome.Duplicate)
                        lines.Add(Line($"Item {index + 1:N0}", "It is listed twice, so it was renamed once"));
                }
                break;
            case TransferActivity { Report: { } report }:
                if (report.PreparationFailure is { } preparation)
                    lines.Add(Line(PathOf(preparation) ?? activity.Source, Reason(preparation)));
                if (report.RecoveryFailure is { } recoveryFailure)
                    lines.Add(Line(PathOf(recoveryFailure) ?? activity.Source, Reason(recoveryFailure)));
                foreach (var item in report.Details)
                {
                    if (Reason(item) is { } reason)
                        lines.Add(Line(item.Source, reason));
                }
                if (report.Mirror is { } mirror)
                {
                    if (mirror.Failure is { } mirrorFailure)
                        lines.Add(Line(PathOf(mirrorFailure) ?? activity.Destination, Reason(mirrorFailure)));
                    foreach (var refusal in mirror.Refusals)
                        lines.Add(Line(PathOf(refusal), $"Not deleted: {Reason(refusal)}"));
                }
                break;
        }
        return lines;
    }

    private static ReportLine Line(string? path, string reason) =>
        path is null ? new(None, None, reason) : new(Path.GetFileName(path) is { Length: > 0 } name ? name : path, path, reason);

    // Null for an outcome that needs no attention.
    private static string? Reason(TransferItem item) => item switch
    {
        TransferItem.Edit { Outcome: EntryEditOutcome.Applied or EntryEditOutcome.Unchanged } => null,
        TransferItem.Edit edit => Reason(edit.Outcome),
        TransferItem.Kept { AlreadyCurrent: false } => "Skipped",
        TransferItem.Conflict conflict => Reason(conflict.Reason),
        TransferItem.Folder { Completed: false } => "Not finished",
        TransferItem.Copied { RemovalFailure: not (EntryEditOutcome.Applied or EntryEditOutcome.Unchanged) } copied =>
            $"Copied, but the source stays: {Reason(copied.RemovalFailure)}",
        _ => null
    };

    internal static string Reason(ChecksumOutcome outcome) => outcome switch
    {
        ChecksumOutcome.Match => "The checksum matches",
        ChecksumOutcome.Mismatch => "The file's checksum is different",
        ChecksumOutcome.Missing => "It wasn't found",
        ChecksumOutcome.ReadFailed failed => WindowsMessage(failed.HResult),
        ChecksumOutcome.Unsupported unsupported => $"{unsupported.Method} isn't supported, so it wasn't checked",
        _ => "The line holds no checksum that can be read"
    };

    private static string Reason(ExtractOutcome outcome) => outcome switch
    {
        ExtractOutcome.NameInUse => "An item with this name exists or changed meanwhile, so it was kept",
        ExtractOutcome.Link => "It is a link, which was not written",
        ExtractOutcome.Unsupported => "This kind of entry isn't supported",
        ExtractOutcome.Failed failed => WindowsMessage(failed.WindowsError),
        ExtractOutcome.ReadFailed read => $"The archive couldn't be read here: {read.Error.Message.TrimEnd('.')}",
        ExtractOutcome.Damaged => "It is damaged in the archive, so it was not kept",
        _ => "Not unpacked"
    };

    private static string Reason(AttributeFailure failure) => failure switch
    {
        AttributeFailure.Changed => "It changed after it was selected, so it was left as it is",
        AttributeFailure.VolumeUnavailable => "The drive isn't available",
        AttributeFailure.Failed failed => WindowsMessage(failed.WindowsError),
        _ => "Not changed"
    };

    private static string Reason(DeleteOutcome outcome) => outcome switch
    {
        DeleteOutcome.Changed => "It changed after it was selected, so it was kept",
        DeleteOutcome.KeptForTransfer => "Kept because its copy didn't finish",
        DeleteOutcome.VolumeUnavailable => "The drive isn't available",
        DeleteOutcome.Failed failed => WindowsMessage(failed.WindowsError),
        _ => "Not deleted"
    };

    internal static string Reason(EntryEditOutcome outcome) => outcome switch
    {
        EntryEditOutcome.Applied => "Done",
        EntryEditOutcome.Unchanged => "Unchanged",
        EntryEditOutcome.InvalidName => "The name isn't valid",
        EntryEditOutcome.InvalidParent => "The folder isn't available",
        EntryEditOutcome.NameInUse => "The name is in use",
        EntryEditOutcome.SourceChanged => "It changed after it was selected",
        EntryEditOutcome.DestinationChanged => "The destination changed meanwhile",
        EntryEditOutcome.DifferentVolume => "It is on another drive",
        EntryEditOutcome.UnsupportedEntry => "This kind of item isn't supported",
        EntryEditOutcome.DestinationInsideSource => "The destination is inside the source",
        EntryEditOutcome.UnresolvedPath => "It wasn't found",
        EntryEditOutcome.CopyFailed failed => WindowsMessage(failed.HResult),
        EntryEditOutcome.Interrupted => "It was interrupted",
        EntryEditOutcome.RecoveryFailed failed => $"Its recovery record failed: {WindowsMessage(failed.HResult)}",
        EntryEditOutcome.RecoveryStorageOverlap => "It holds the recovery folder",
        EntryEditOutcome.ReplacementIncomplete incomplete => $"The old item couldn't be replaced: {Reason(incomplete.Failure)}",
        EntryEditOutcome.Refused refused => WindowsMessage(refused.WindowsError),
        EntryEditOutcome.OutsideBase => "Its folder isn’t inside the folder whose paths are kept, so it stayed",
        EntryEditOutcome.CopyDiffers differs => $"The copy read back differs from the source. Check the copy: {differs.Path}",
        _ => "It needs attention"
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
        _ => null
    };

    // Windows' own words for an error code or an HRESULT, without the closing full stop.
    private static string WindowsMessage(int code)
    {
        const int Win32Facility = unchecked((int)0x80070000);
        var text = (code & unchecked((int)0xFFFF0000)) switch
        {
            0 => Marshal.GetPInvokeErrorMessage(code),
            Win32Facility => Marshal.GetPInvokeErrorMessage(code & 0xFFFF),
            _ => Marshal.GetExceptionForHR(code)?.Message ?? $"Error 0x{code:X8}"
        };
        return text.TrimEnd('.', ' ', '\r', '\n');
    }
}
