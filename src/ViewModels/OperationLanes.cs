using System.Collections.Immutable;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The File operations page's state: the Transfers and Deletes lanes in the engine's queue order, which lane's tab
/// is open, the selection in it, the selected operations' facts, and what waits for the person.
/// <see cref="Operations"/> stays the owner of every operation; this state observes it only while the File operations
/// page is the window's visible page.
/// </summary>
public sealed class OperationLanes : INotifyPropertyChanged
{
    private readonly Operations _operations;
    private readonly Problems _problems;
    private readonly MainViewModel _shell;
    private readonly Func<InterruptedOperation, Task<bool>> _confirmDelete;
    private readonly Func<LaneQuestion, Task<bool>> _ask;
    private readonly Dictionary<OperationActivity, OperationRow> _rows = [];
    private readonly List<InterruptedRow> _interrupted = [];
    private readonly List<MirrorPrompt> _mirrors = [];
    private readonly OperationCommand[] _commands;
    private readonly QueueLines _transferLines = new();
    private readonly QueueLines _deleteLines = new();
    // The operations of this run in each lane, without the interrupted rows: the lines and the counts read them.
    private IReadOnlyList<OperationRow> _transferOperations = [];
    private IReadOnlyList<OperationRow> _deleteOperations = [];
    private IReadOnlyList<LaneRow> _selection = [];
    // The row whose facts show while no row is selected, or null.
    private LaneRow? _foremost;
    private bool _isAttached;
    // What the operations that Retry takes did not do, read once for all commands.
    private bool _hasProblems;
    private bool _canRetry;

    /// <param name="problems">What the operations did not do, for Retry and Show files.</param>
    /// <param name="shell">The window's model, whose visible page decides whether the lanes observe.</param>
    /// <param name="ask">Asks the person before a command that cannot be taken back; false leaves everything as it is.</param>
    internal OperationLanes(Operations operations, Problems problems, MainViewModel shell,
        Func<InterruptedOperation, Task<bool>> confirmDelete, Func<LaneQuestion, Task<bool>> ask)
    {
        _operations = operations;
        _problems = problems;
        _shell = shell;
        _confirmDelete = confirmDelete;
        _ask = ask;
        Unlock = new(operations);
        Drives = new(operations);
        Pause = new(() => SetPaused(true), () => Targets().Any(static row => row.Activity.Turn is { IsPaused: false, CanOrder: true }));
        Resume = new(ResumeTargets, () => TargetRows.Any(CanResume));
        PauseOrResume = new(() => (PauseAct == PauseAct.Pause ? Pause : Resume).Execute(null),
            () => Pause.CanExecute(null) || Resume.CanExecute(null));
        Stop = new(() => _ = Work.ObserveAsync(StopAsync(_selection.Where(CanStop).ToArray())), () => _selection.Any(CanStop));
        Clear = new(() => _ = Work.ObserveAsync(ClearAsync(Targets().Where(static row => row.Activity.HasEnded).ToArray())),
            () => Targets().Any(static row => row.Activity.HasEnded));
        Remove = new(RemoveSelected, () => Selected().Any(static row => row.Activity.HasEnded || HasNotStarted(row)));
        MoveUp = new(() => Move(-1), () => Neighbour(-1) is not null);
        MoveDown = new(() => Move(1), () => Neighbour(1) is not null);
        RunNow = new(RunSelectedNow, () => LaneHead() is not null);
        Edit = new(() => _ = Work.ObserveAsync(operations.EditAsync(SelectedToEdit()!)), () => SelectedToEdit() is not null);
        Retry = new(() => _ = Work.ObserveAsync(problems.AnswerAsync(ProblemAnswer.Retry, TargetProblems())),
            () => _canRetry);
        ShowFiles = new(() => FilesRequested?.Invoke(((OperationRow)_selection[0]).Activity),
            () => _hasProblems && _selection is [OperationRow]);
        Open = new(() => (Edit.CanExecute(null) ? Edit : ShowFiles).Execute(null),
            () => Edit.CanExecute(null) || ShowFiles.CanExecute(null));
        StopTransfers = new(() => StopLane(OperationLane.Transfers), () => IsQueued(OperationLane.Transfers));
        StopDeletes = new(() => StopLane(OperationLane.Deletes), () => IsQueued(OperationLane.Deletes));
        _commands = [Pause, Resume, PauseOrResume, Stop, Clear, Remove, MoveUp, MoveDown, RunNow, Edit, Retry, ShowFiles, Open,
            StopTransfers, StopDeletes];
        operations.Replacing += (old, changed) =>
        {
            if (_rows.TryGetValue(old, out var oldRow) && _rows.TryGetValue(changed, out var row))
                Replacing?.Invoke(oldRow, row);
        };
        shell.PropertyChanged += OnShellChanged;
        FollowVisiblePage();
    }

    /// <summary>
    /// A lane's rows: its operations in the queue's order, then the operations that the last exit interrupted, then
    /// the ended ones.
    /// </summary>
    public IReadOnlyList<LaneRow> Transfers { get; private set; } = [];
    public IReadOnlyList<LaneRow> Deletes { get; private set; } = [];
    /// <summary>The lane whose tab is open, or was open last while a Not done tab shows. The commands and the facts
    /// follow the selection in it.</summary>
    public OperationLane OpenLane { get; private set; }
    /// <summary>A Not done tab is open in the place of a lane. No lane shows then, and no command acts on a row.</summary>
    public bool ShowsNotDone { get; private set; }
    public bool ShowsTransfers => !ShowsNotDone && OpenLane == OperationLane.Transfers;
    public bool ShowsDeletes => !ShowsNotDone && OpenLane == OperationLane.Deletes;
    /// <summary>A tab's words: the lane's name, and how far its queue is while it works, such as "Transfers · 10%".</summary>
    public string TransfersLabel => TabLabel(Strings.Get("operations", "transfers"), _transferLines);
    public string DeletesLabel => TabLabel(Strings.Get("operations", "deletes"), _deleteLines);
    /// <summary>The lines under the tabs: what the open lane's queue does now.</summary>
    public QueueLines Now => OpenLane == OperationLane.Deletes ? _deleteLines : _transferLines;
    /// <summary>The first Mirror question that waits, or null. The next one shows after the answer.</summary>
    public MirrorPrompt? Mirror => _mirrors.Count != 0 ? _mirrors[0] : null;
    public bool HasMirrorQuestions => _mirrors.Count != 0;
    /// <summary>The Mirror question stands under the Transfers table, so it shows with that tab only.</summary>
    public bool ShowsMirror => HasMirrorQuestions && ShowsTransfers;
    /// <summary>The question's operation, with "1 of 2" before it while several wait.</summary>
    public string MirrorTitle => Mirror is not { } first ? string.Empty
        : _mirrors.Count == 1 ? first.Title
        : Strings.Format("operations", "mirror_position", 1, _mirrors.Count, first.Title);
    /// <summary>The facts of the selected transfers.</summary>
    public OperationFacts Facts { get; } = new();
    /// <summary>The offer to finish the one selected Delete when programs kept it from its items.</summary>
    public UnlockOffer Unlock { get; }
    /// <summary>How busy the drives are that the operations need.</summary>
    internal DriveCards Drives { get; }
    /// <summary>The drives of the one selected operation whose number of files at once the person can choose.</summary>
    internal ImmutableArray<DriveCard> SelectedDrives => _selection is [OperationRow row] ? Drives.Of(row.Activity) : [];

    /// <summary>
    /// Pause, Resume, Retry and Clear take the selected rows, and with no row selected every row of the open tab that
    /// they can act on: the buttons stand beside the page's title, so without a selection they are the page's.
    /// Stop, Run now and Edit take selected rows only.
    /// </summary>
    public OperationCommand Pause { get; }
    /// <summary>Resumes the paused operations and continues the interrupted ones.</summary>
    public OperationCommand Resume { get; }
    /// <summary>The page's first button: <see cref="Pause"/>, or <see cref="Resume"/> when nothing can pause.</summary>
    public OperationCommand PauseOrResume { get; }
    /// <summary>What <see cref="PauseOrResume"/> does now, so the button says it.</summary>
    public PauseAct PauseAct { get; private set; }
    /// <summary>Stops the selected operations and dismisses the selected interrupted ones.</summary>
    public OperationCommand Stop { get; }
    /// <summary>The selection holds interrupted operations only, so Stop dismisses and its button says so.</summary>
    public bool StopDismisses { get; private set; }
    public OperationCommand Clear { get; }
    /// <summary>
    /// The Delete key: stops the selected operations that have not started and clears the ended ones. It never stops an
    /// operation that runs, so a key press cannot end a long copy.
    /// </summary>
    public OperationCommand Remove { get; }
    public OperationCommand MoveUp { get; }
    public OperationCommand MoveDown { get; }
    public OperationCommand RunNow { get; }
    /// <summary>Changes what the one selected copy or move will do, while it has not started.</summary>
    public OperationCommand Edit { get; }
    /// <summary>Does the files again that the operations did not do.</summary>
    public OperationCommand Retry { get; }
    /// <summary>Opens Not done by reason on the files of the one selected operation.</summary>
    public OperationCommand ShowFiles { get; }
    /// <summary>What Enter and a double-click do: <see cref="Edit"/> before the start, otherwise <see cref="ShowFiles"/>.</summary>
    public OperationCommand Open { get; }
    public OperationCommand StopTransfers { get; }
    public OperationCommand StopDeletes { get; }

    /// <summary>The first transfer whose file questions wait, in lane order.</summary>
    internal OperationRow? FirstAsking =>
        _transferOperations.FirstOrDefault(static row => row.Activity is { Questions.IsEmpty: false });

    /// <summary>The first interrupted operation of a lane, or null.</summary>
    internal InterruptedRow? FirstInterrupted(OperationLane lane) => _interrupted.FirstOrDefault(row => row.Lane == lane);

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised by <see cref="ShowFiles"/> with the operation whose files the page has to show.</summary>
    internal event Action<OperationActivity>? FilesRequested;

    /// <summary>Raised before Clear removes rows, so the view can apply the removal at once.</summary>
    internal event Action<IReadOnlyList<OperationRow>>? Clearing;

    /// <summary>Raised before Edit removes a row, with the row that has its place, so the view can select that one.</summary>
    internal event Action<OperationRow, OperationRow>? Replacing;

    /// <summary>
    /// Raised with the rows of a lane whose place in the queue, state, progress or speed changed. A sorted table reads
    /// their sort keys again; a table in the queue's own order needs nothing.
    /// </summary>
    internal event Action<OperationLane, IReadOnlyList<OperationRow>>? SortKeysChanged;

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
        _problems.Changed += RefreshCommands;
        Drives.Attach();
        foreach (var row in _rows.Values)
            row.Activity.PropertyChanged += OnActivityChanged;
        ReadItems();
        PublishInterrupted();
        ReadSelected();
        // A Not done tab that was open stays while no queue has something to show first.
        if (!ShowsNotDone || HasMirrorQuestions || Works(_transferOperations) || Works(_deleteOperations))
            OpenTab(LaneToOpen());
        Notify(nameof(IsAttached));
    }

    private void Detach()
    {
        if (!_isAttached)
            return;
        _isAttached = false;
        _operations.PropertyChanged -= OnOperationsChanged;
        _operations.Items.CollectionChanged -= OnItemsChanged;
        _problems.Changed -= RefreshCommands;
        Drives.Detach();
        foreach (var row in _rows.Values)
            row.Activity.PropertyChanged -= OnActivityChanged;
        Notify(nameof(IsAttached));
    }

    /// <summary>Announces every text of the page's rows and details again, after the language changed.</summary>
    internal void RefreshText()
    {
        foreach (var row in _rows.Values)
            row.RefreshText();
        foreach (var row in _interrupted)
            row.RefreshText();
        // The page words the question from the prompt, so it reads the prompt again.
        Notify(nameof(Mirror));
        Notify(nameof(MirrorTitle));
        PublishProgress();
        Notify(nameof(TransfersLabel));
        Notify(nameof(DeletesLabel));
        ReadSelected();
        RefreshCommands();
        Drives.RefreshText();
    }

    /// <summary>
    /// Opens a lane's tab. The selection is empty until the view gives that lane's selection with
    /// <see cref="Select"/>, so no command acts on a row of the lane that is no longer shown.
    /// </summary>
    internal void OpenTab(OperationLane lane)
    {
        if (lane == OpenLane && !ShowsNotDone)
            return;
        OpenLane = lane;
        ShowsNotDone = false;
        ShowOpenTab();
    }

    /// <summary>Opens a Not done tab in the place of the lanes. The view shows which of the two.</summary>
    internal void OpenNotDone()
    {
        if (ShowsNotDone)
            return;
        ShowsNotDone = true;
        ShowOpenTab();
    }

    private void ShowOpenTab()
    {
        _selection = [];
        ReadSelected();
        RefreshCommands();
        Notify(nameof(OpenLane));
        Notify(nameof(ShowsNotDone));
        Notify(nameof(ShowsTransfers));
        Notify(nameof(ShowsDeletes));
        Notify(nameof(ShowsMirror));
        Notify(nameof(Now));
    }

    /// <summary>
    /// The selection of a lane's table. Only the open lane's selection counts.
    /// </summary>
    internal void Select(OperationLane lane, IReadOnlyList<object> items)
    {
        if (lane != OpenLane || ShowsNotDone)
            return;
        var rows = items.OfType<LaneRow>().ToArray();
        if (rows.SequenceEqual(_selection))
            return;
        _selection = rows;
        ReadSelected();
        RefreshCommands();
        // With several operations at work, the lines show the selected one.
        PublishProgress(lane);
    }

    /// <summary>Answers the Mirror question that shows. The next question shows when the operation takes the answer.</summary>
    internal void Answer(MirrorDecision decision)
    {
        if (Mirror is { } prompt)
            _ = Work.ObserveAsync(prompt.Operation.AnswerAsync(decision));
    }

    /// <summary>
    /// Takes the order that a drag of rows asked for: each dragged operation goes before
    /// <paramref name="before"/>, or to the end of its queue when that is null or has no place in the queue. The
    /// engine decides; the rows move when it publishes the new order.
    /// </summary>
    internal void Reorder(IReadOnlyList<object> items, object? before) => _ = Work.ObserveAsync(ReorderAsync(
        [.. items.OfType<OperationRow>().Where(static row => row.CanOrder).Select(static row => row.Activity.Id)],
        before is OperationRow { CanOrder: true } target ? target.Activity.Id : null));

    // One request after the other, so the dragged operations keep their order among themselves.
    private async Task ReorderAsync(IReadOnlyList<OperationId> operations, OperationId? before)
    {
        foreach (var operation in operations)
            await _operations.MoveBeforeAsync(operation, before);
    }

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
        if (property == nameof(OperationActivity.Overall))
        {
            row.ReadProgress();
            Publish(row);
        }
        else if (property == nameof(OperationActivity.State))
        {
            if (row.ReadState())
            {
                PublishLanes();
                RefreshCommands();
                SortKeysChanged?.Invoke(row.Lane, [row]);
            }
        }
        // The status line holds the speed, so it changes whenever the speed does.
        else if (property == nameof(OperationActivity.Message))
        {
            row.ReadSpeed();
            Publish(row);
        }
        else if (property == nameof(TransferActivity.CurrentFile))
            PublishProgress(row.Lane);
        else if (property == nameof(OperationActivity.CanAct))
            RefreshCommands();
        // The Status says whether the operation works, what it waits for, how many items failed and how many ask.
        else if (property is nameof(OperationActivity.IsAdvancing) or nameof(OperationActivity.Turn)
                 or nameof(TransferActivity.Questions) or nameof(TransferActivity.MirrorQuestion)
                 or nameof(TransferActivity.Failures))
        {
            ReadWait(row);
            row.ReadStatus();
            Publish(row);
            if (property == nameof(TransferActivity.MirrorQuestion))
                PublishMirrorQuestions();
        }

        if (_selection.Contains(row) || ReferenceEquals(row, _foremost))
            ReadSelected();
    }

    private void ReadSelected()
    {
        if (OpenLane == OperationLane.Transfers)
        {
            _foremost = _selection.Count == 0 ? Foremost(Transfers) : null;
            Facts.Read(_selection, _foremost);
        }
        else
        {
            _foremost = null;
            Unlock.Show(_selection is [OperationRow deleting] ? deleting.Activity : null);
        }
    }

    // The transfer that matters most while no row is selected: one that works, else one that has not ended, else an
    // interrupted one, else the ended one that started last.
    private static LaneRow? Foremost(IReadOnlyList<LaneRow> rows)
    {
        LaneRow? waiting = null, interrupted = null, ended = null;
        foreach (var row in rows)
        {
            if (row is not OperationRow operation)
                interrupted ??= row;
            else if (operation.Activity.HasEnded)
                ended = row;
            else if (operation.Activity.IsAdvancing)
                return row;
            else
                waiting ??= row;
        }
        return waiting ?? interrupted ?? ended;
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
                row.ReadProgress();
                row.ReadSpeed();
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
            PruneSelection();
        }

        PublishLanes();
        PublishMirrorQuestions();
        RefreshCommands();
    }

    // A row that left the page cannot stay selected: a command would act on an operation that the person no longer sees.
    private void PruneSelection()
    {
        if (_selection.Any(row => !IsShown(row)))
            _selection = [.. _selection.Where(IsShown)];
    }

    private bool IsShown(LaneRow row) => row switch
    {
        OperationRow operation => _rows.ContainsKey(operation.Activity),
        InterruptedRow interrupted => _interrupted.Contains(interrupted),
        _ => false
    };

    // Queued operations in the engine's turn order, then operations without a turn, then the interrupted ones, then
    // ended ones, each in start order. A row's number is its place among the operations of its lane that have a turn.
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
        var transferOperations = ordered.Where(static row => row.Lane == OperationLane.Transfers).ToArray();
        var deleteOperations = ordered.Where(static row => row.Lane == OperationLane.Deletes).ToArray();
        _transferOperations = transferOperations;
        _deleteOperations = deleteOperations;
        var transfers = WithInterrupted(transferOperations, OperationLane.Transfers);
        var deletes = WithInterrupted(deleteOperations, OperationLane.Deletes);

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
        Number(transferOperations, OperationLane.Transfers);
        Number(deleteOperations, OperationLane.Deletes);
        foreach (var row in ordered)
            ReadWait(row);
        ReadSelected();
        PublishProgress();

        // The interrupted operations started before this run, so they stand before the operations that ended in it.
        LaneRow[] WithInterrupted(OperationRow[] operations, OperationLane lane)
        {
            var rows = new List<LaneRow>(operations.Length + _interrupted.Count);
            rows.AddRange(operations.Where(static row => !row.Activity.HasEnded));
            rows.AddRange(_interrupted.Where(row => row.Lane == lane));
            rows.AddRange(operations.Where(static row => row.Activity.HasEnded));
            return [.. rows];
        }

        void Number(OperationRow[] lane, OperationLane which)
        {
            List<OperationRow>? moved = null;
            var place = 0;
            foreach (var row in lane)
            {
                if (row.ReadPlace(positions.ContainsKey(row.Activity.Id) ? ++place : null))
                    (moved ??= []).Add(row);
            }
            if (moved is not null)
                SortKeysChanged?.Invoke(which, moved);
        }
    }

    // A row names the operation that it waits for by its place in the same table.
    private void ReadWait(OperationRow row) => row.ReadWait(row.Activity.Turn?.WaitsFor is { } first
        ? _rows.Values.FirstOrDefault(other => other.Activity.Id == first) : null);

    // A row's values changed: its lane's lines read them, and a sorted table places the row again.
    private void Publish(OperationRow row)
    {
        PublishProgress(row.Lane);
        SortKeysChanged?.Invoke(row.Lane, [row]);
    }

    private void PublishProgress()
    {
        PublishProgress(OperationLane.Transfers);
        PublishProgress(OperationLane.Deletes);
    }

    // Reads a lane's lines and its tab's percent again. The progress arrives ten times a second for each operation,
    // so the tab's words are announced only when its whole percent changed.
    private void PublishProgress(OperationLane lane)
    {
        var (rows, lines, label) = lane == OperationLane.Deletes
            ? (_deleteOperations, _deleteLines, nameof(DeletesLabel))
            : (_transferOperations, _transferLines, nameof(TransfersLabel));
        var selected = _selection is [OperationRow single] && single.Lane == lane ? single : null;
        if (lines.Read(rows, selected, Count(rows, lane), _operations.LaneRun(lane)))
            Notify(label);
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

    // While a queue shows no percent because a total is unknown, its tab counts the operations that have not ended.
    private static string TabLabel(string name, QueueLines lines) =>
        lines.Unfinished is { } count ? OperationText.Join(name, count.ToString("N0", CultureInfo.CurrentCulture)) : TabLabel(name, lines.Working);

    private static string TabLabel(string name, double? fraction) =>
        fraction is { } value ? OperationText.Join(name, OperationText.Percent(value)) : name;

    /// <summary>The widest words of a lane's tab: its name with "100%". The view keeps that width for the tab.</summary>
    internal static string WidestLabel(OperationLane lane) => TabLabel(
        lane == OperationLane.Deletes ? Strings.Get("operations", "deletes") : Strings.Get("operations", "transfers"), 1);

    // The tab that opens with the page: Transfers while a Mirror asks, otherwise the lane that works. When both work
    // or neither does, the tab that was open stays, unless it is empty and the other one is not.
    private OperationLane LaneToOpen()
    {
        if (HasMirrorQuestions)
            return OperationLane.Transfers;
        var transfers = Works(_transferOperations);
        if (transfers != Works(_deleteOperations))
            return transfers ? OperationLane.Transfers : OperationLane.Deletes;
        var (open, other, otherLane) = OpenLane == OperationLane.Transfers
            ? (Transfers, Deletes, OperationLane.Deletes) : (Deletes, Transfers, OperationLane.Transfers);
        return open.Count == 0 && other.Count != 0 ? otherLane : OpenLane;
    }

    // An interrupted operation keeps its row while its record stays, so the table keeps its selection and focus.
    private void PublishInterrupted()
    {
        IReadOnlyList<InterruptedOperation> operations = _operations.Recovery is { } recovery ? recovery.Operations : [];
        var wanted = operations.Select(operation =>
            _interrupted.FirstOrDefault(row => row.Operation == operation) ?? new InterruptedRow(operation)).ToArray();
        _interrupted.Clear();
        _interrupted.AddRange(wanted);
        PruneSelection();
        PublishLanes();
        RefreshCommands();
    }

    // The questions stand in the order they came, and a new one goes to the end. So the question that shows changes
    // only when it is answered or its operation ends: no other question takes its place under the pointer.
    private void PublishMirrorQuestions()
    {
        var first = Mirror;
        var count = _mirrors.Count;
        var waiting = new List<MirrorPrompt>();
        foreach (var activity in _operations.Items)
        {
            if (activity is TransferActivity { MirrorQuestion: { } question } transfer)
                waiting.Add(_mirrors.FirstOrDefault(prompt => ReferenceEquals(prompt.Question, question))
                    ?? new MirrorPrompt(transfer, question));
        }
        var wanted = _mirrors.Where(waiting.Contains).ToList();
        wanted.AddRange(waiting.Where(prompt => !_mirrors.Contains(prompt)));
        _mirrors.Clear();
        _mirrors.AddRange(wanted);
        if (!ReferenceEquals(first, Mirror))
            Notify(nameof(Mirror));
        if (!ReferenceEquals(first, Mirror) || count != _mirrors.Count)
            Notify(nameof(MirrorTitle));
        if ((count != 0) != HasMirrorQuestions)
        {
            Notify(nameof(HasMirrorQuestions));
            Notify(nameof(ShowsMirror));
        }
    }

    // The counts that lead a lane's lines. An interrupted delete counts for Deletes, every other kind for Transfers.
    private OperationCounts Count(IReadOnlyList<OperationRow> rows, OperationLane lane)
    {
        int running = 0, stopping = 0, waiting = 0, paused = 0, questions = 0, interrupted = 0;
        foreach (var row in rows)
        {
            switch (row.State)
            {
                // An operation that asks about some files and copies the others runs. One that only waits for
                // the answer counts with the questions alone.
                case OperationState.Running:
                case OperationState.Question when row.Activity.IsAdvancing:
                    running++;
                    break;
                case OperationState.Stopping:
                    stopping++;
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
        foreach (var row in _interrupted)
        {
            if (row.Lane == lane)
                interrupted++;
        }
        return new OperationCounts(running, stopping, waiting, paused, questions, interrupted);
    }

    private void RefreshCommands()
    {
        _hasProblems = _canRetry = false;
        var asksPermission = false;
        int unpaused = 0, paused = 0, ended = 0, retried = 0;
        foreach (var row in Targets())
        {
            var (any, canRetry, asks) = _problems.Has(row.Activity);
            asksPermission |= asks;
            _hasProblems |= any;
            _canRetry |= canRetry;
            if (canRetry)
                retried++;
            if (row.Activity.HasEnded)
                ended++;
            else if (row.Activity.Turn is { } turn)
                _ = turn.IsPaused ? paused++ : unpaused++;
        }
        var interrupted = TargetRows.Count(static row => row is InterruptedRow);
        var act = Pause.CanExecute(null) ? PauseAct.Pause
            : paused != 0 ? PauseAct.Resume
            : interrupted != 0 ? PauseAct.Continue
            : PauseAct.Pause;
        if (act != PauseAct)
        {
            PauseAct = act;
            Notify(nameof(PauseAct));
        }
        var dismisses = _selection.Count != 0 && _selection.All(static row => row is InterruptedRow);
        if (dismisses != StopDismisses)
        {
            StopDismisses = dismisses;
            Notify(nameof(StopDismisses));
        }

        // With no row selected a tooltip says how many operations the button takes. While a button is off, it says what
        // the button needs.
        var all = _selection.Count == 0;
        PauseTip = !PauseOrResume.CanExecute(null) ? all ? Strings.Get("operations", "pause_none_tip") : Strings.Get("operations", "pause_off_tip")
            : act switch
            {
                // Resume takes the paused operations and the interrupted ones together.
                PauseAct.Resume => all ? Strings.FormatCount("operations", "resume_all_tip", paused + interrupted) : Strings.Get("operations", "resume_tip"),
                PauseAct.Continue => all ? Strings.FormatCount("operations", "continue_all_tip", interrupted) : Strings.Get("operations", "continue_tip"),
                _ => all ? Strings.FormatCount("operations", "pause_all_tip", unpaused) : Strings.Get("operations", "pause_tip")
            };
        StopTip = (Stop.CanExecute(null), dismisses, all) switch
        {
            (true, true, _) => Strings.Get("operations", "dismiss_tip"),
            (true, false, _) => Strings.Get("operations", "stop_tip"),
            (false, _, true) => Strings.Get("operations", "stop_off_tip"),
            _ => Strings.Get("operations", "stop_ended_tip")
        };
        RunNowTip = RunNow.CanExecute(null) ? Strings.Get("operations", "run_now_tip") : Strings.Get("operations", "run_now_off_tip");
        EditTip = Edit.CanExecute(null) ? Strings.Get("operations", "edit_tip") : Strings.Get("operations", "edit_off_tip");
        RetryTip = !Retry.CanExecute(null) ? all ? Strings.Get("operations", "retry_none_tip") : Strings.Get("operations", "retry_off_tip")
            : (all, asksPermission) switch
            {
                (true, true) => Strings.FormatCount("operations", "retry_all_permission_tip", retried),
                (true, false) => Strings.FormatCount("operations", "retry_all_tip", retried),
                (false, true) => Strings.Get("operations", "retry_permission_tip"),
                _ => Strings.Get("operations", "retry_tip")
            };
        ClearTip = !Clear.CanExecute(null) ? all ? Strings.Get("operations", "clear_none_tip") : Strings.Get("operations", "clear_off_tip")
            : all ? Strings.FormatCount("operations", "clear_all_tip", ended) : Strings.Get("operations", "clear_tip");
        foreach (var command in _commands)
            command.Refresh();
    }

    /// <summary>What a button of the title line does, or while it is off, why.</summary>
    public string PauseTip { get; private set => SetTip(ref field, value); } = string.Empty;
    public string StopTip { get; private set => SetTip(ref field, value); } = string.Empty;
    public string RunNowTip { get; private set => SetTip(ref field, value); } = string.Empty;
    public string EditTip { get; private set => SetTip(ref field, value); } = string.Empty;
    public string RetryTip { get; private set => SetTip(ref field, value); } = string.Empty;
    public string ClearTip { get; private set => SetTip(ref field, value); } = string.Empty;

    private void SetTip(ref string field, string value, [CallerMemberName] string property = "")
    {
        if (field == value)
            return;
        field = value;
        Notify(property);
    }

    // The selected operations of this run; an interrupted row has no activity.
    private IEnumerable<OperationRow> Selected() => _selection.OfType<OperationRow>();

    // The rows that Pause, Resume, Retry and Clear take: the selected ones, or with no row selected every row of the
    // open tab. A Not done tab shows no rows, so no command takes one.
    private IReadOnlyList<LaneRow> TargetRows => ShowsNotDone ? [] : _selection.Count != 0 ? _selection
        : OpenLane == OperationLane.Deletes ? Deletes : Transfers;

    private IEnumerable<OperationRow> Targets() => TargetRows.OfType<OperationRow>();

    private TransferActivity? SelectedToEdit() =>
        _selection is [OperationRow { Activity: TransferActivity { CanEdit: true } transfer }] ? transfer : null;

    private IEnumerable<Problem> TargetProblems() => Targets().Select(static row => row.Activity).ToHashSet() is { Count: > 0 } operations
        ? _problems.Of(operations) : [];

    private static bool CanResume(LaneRow row) => row is InterruptedRow or OperationRow { Activity.Turn.IsPaused: true };

    private static bool CanStop(LaneRow row) => row is InterruptedRow or OperationRow { Activity: { HasEnded: false, CanAct: true } };

    // The operation waits for its first turn, so no file of it was touched.
    private static bool HasNotStarted(OperationRow row) =>
        row.Activity is { HasEnded: false, CanAct: true, Turn: { Mode: TurnMode.Waiting } };

    private void SetPaused(bool paused)
    {
        // The rows as they stand at the press: a request changes the engine's queue, and the lanes with it.
        foreach (var row in Targets().ToArray())
        {
            if (row.Activity.Turn is { } turn && turn.IsPaused != paused)
                _ = Work.ObserveAsync(_operations.SetPausedAsync(row.Activity.Id, paused));
        }
    }

    private void ResumeTargets()
    {
        var interrupted = TargetRows.OfType<InterruptedRow>().ToArray();
        SetPaused(false);
        foreach (var row in interrupted)
            _ = Work.ObserveAsync(_operations.ContinueAsync(row.Operation.Id, _confirmDelete));
    }

    // Stops the operations and dismisses the interrupted ones. The rows are those that were selected when the person
    // chose Stop: the answer to the question never acts on a row that the selection moved to in between.
    // The Delete key passes notStartedOnly, so an operation that got its turn while the question stood goes on.
    private async Task StopAsync(IReadOnlyList<LaneRow> rows, bool notStartedOnly = false)
    {
        if (rows.Count == 0)
            return;
        // One operation stops at once, as its entry in the status bar does. Several ask first.
        if (rows.Count > 1 && !await _ask(rows.All(static row => row is InterruptedRow)
                ? new LaneQuestion.Dismiss(rows.Count) : new LaneQuestion.Stop(rows.Count, rows[0].Lane)))
            return;
        // A row that ended, or that the person continued, while the question stood is left alone.
        foreach (var row in rows)
        {
            if (row is InterruptedRow interrupted && _interrupted.Contains(interrupted))
                _ = Work.ObserveAsync(_operations.DismissAsync(interrupted.Operation.Id));
            else if (row is OperationRow operation && (notStartedOnly ? HasNotStarted(operation) : CanStop(operation)))
                _ = Work.ObserveAsync(operation.Activity.StopAsync());
        }
    }

    // Clear removes an ended operation with its list of the files that were not done. Nothing brings that list back,
    // so the page asks first when there is one.
    private async Task ClearAsync(IReadOnlyList<OperationRow> ended)
    {
        var cleared = ended.Select(static row => row.Activity).ToHashSet();
        var files = _problems.Left.Count(problem => cleared.Contains(problem.Owner));
        if (files != 0 && !await _ask(new LaneQuestion.Clear(files)))
            return;
        // An operation that another Clear took while the question stood is not in the list any more.
        var left = ended.Where(row => _rows.ContainsKey(row.Activity)).ToArray();
        if (left.Length == 0)
            return;
        Clearing?.Invoke(left);
        foreach (var row in left)
            _operations.Clear(row.Activity);
    }

    private void RemoveSelected()
    {
        var selected = Selected().ToArray();
        _ = Work.ObserveAsync(StopAsync(selected.Where(HasNotStarted).ToArray(), notStartedOnly: true));
        _ = Work.ObserveAsync(ClearAsync(selected.Where(static row => row.Activity.HasEnded).ToArray()));
    }

    private void StopLane(OperationLane lane) => _ = Work.ObserveAsync(StopLaneAsync(lane));

    // Stop all takes every operation of the queue, so it always asks.
    private async Task StopLaneAsync(OperationLane lane)
    {
        if (await _ask(new LaneQuestion.StopAll(lane)))
            await _operations.StopLaneAsync(lane);
    }

    private bool IsQueued(OperationLane lane) => _operations.Queue.Turns.Any(turn => turn.Lane == lane);

    // The turn next to the one selected operation in its lane, in the direction of step, that the engine can order.
    private OperationTurn? Neighbour(int step)
    {
        if (_selection is not [OperationRow { Activity.Turn: { CanOrder: true } selected }])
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
        if (_selection is not [OperationRow row] || Neighbour(step) is not { } neighbour)
            return;
        var request = step < 0
            ? _operations.MoveBeforeAsync(row.Activity.Id, neighbour.Id)
            : _operations.MoveBeforeAsync(neighbour.Id, row.Activity.Id);
        _ = Work.ObserveAsync(request);
    }

    // The first turn of the one selected waiting operation's lane that the engine can order, when that is another operation.
    private OperationTurn? LaneHead()
    {
        if (_selection is not [OperationRow { Activity.Turn: { Mode: TurnMode.Waiting, IsPaused: false } selected }])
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
        if (_selection is [OperationRow row] && LaneHead() is { } head)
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

/// <summary>
/// One row of a lane's table: an operation of this run (<see cref="OperationRow"/>) or one that the last exit
/// interrupted (<see cref="InterruptedRow"/>). The cells and the sort read these values; a value that a kind of row
/// does not have is empty.
/// </summary>
public abstract class LaneRow : INotifyPropertyChanged
{
    /// <summary>The row's identity for its table, kept as one object because the table compares it often.</summary>
    internal abstract object Key { get; }
    public abstract FileOperationKind Kind { get; }
    internal OperationLane Lane => OperationActivity.LaneOf(Kind);
    /// <summary>The place in the lane's queue, from 1; null for a row without a turn.</summary>
    internal virtual int? Place => null;
    /// <summary>The engine can move the row's operation in its queue, so a drag takes it and can drop before it.</summary>
    internal virtual bool CanOrder => false;
    public virtual string Position => string.Empty;
    public abstract string Title { get; }
    /// <summary>The filter of a copy or move, as it stands after the name, such as " · only *.jpg"; empty without one.</summary>
    public string FilterText { get; protected set; } = string.Empty;
    public abstract string From { get; }
    public abstract string To { get; }
    /// <summary>The whole name and the folders, which a narrow page does not show.</summary>
    public string ToolTip
    {
        get
        {
            var text = $"{this}\n{Strings.Get("operations", "from")}: {From}";
            return To == OperationText.None ? text : $"{text}\n{Strings.Get("operations", "to")}: {To}";
        }
    }
    public abstract OperationState State { get; }
    public virtual bool HasFailures => false;
    public abstract string StatusText { get; }
    public virtual string Items => OperationText.None;
    public virtual string Left => string.Empty;
    public virtual string Speed => string.Empty;
    public virtual string TimeLeft => string.Empty;
    internal abstract int StatusOrder { get; }
    internal virtual double? ItemsDone => null;
    internal virtual double? AmountLeft => null;
    internal virtual double? SpeedNow => null;
    internal virtual double? SecondsLeft => null;

    public event PropertyChangedEventHandler? PropertyChanged;

    // The table and UI Automation read a row's name from it.
    public override string ToString() => Title + FilterText;

    /// <summary>Words the row again after the language changed.</summary>
    internal abstract void RefreshText();

    protected static readonly PropertyChangedEventArgs ToolTipChanged = new(nameof(ToolTip));

    protected static string WordFilter(string? filter) =>
        filter is null ? string.Empty : OperationText.Join(string.Empty, Strings.Format("transfer", "only", filter));

    protected void Notify(PropertyChangedEventArgs change) => PropertyChanged?.Invoke(this, change);

    /// <summary>States sort in the order of <see cref="OperationState"/>, and operations in one state by their percent.</summary>
    protected static int OrderOf(OperationState state, double fraction) => (int)state * 101 + (int)(fraction * 100);
}

/// <summary>One operation in a lane, for its whole life. Its values change in place.</summary>
public sealed class OperationRow : LaneRow
{
    private static readonly PropertyChangedEventArgs PositionChanged = new(nameof(Position));
    private static readonly PropertyChangedEventArgs TitleChanged = new(nameof(Title));
    private static readonly PropertyChangedEventArgs FilterTextChanged = new(nameof(FilterText));
    private static readonly PropertyChangedEventArgs StateChanged = new(nameof(State));
    private static readonly PropertyChangedEventArgs HasFailuresChanged = new(nameof(HasFailures));
    private static readonly PropertyChangedEventArgs StatusTextChanged = new(nameof(StatusText));
    private static readonly PropertyChangedEventArgs ItemsChanged = new(nameof(Items));
    private static readonly PropertyChangedEventArgs LeftChanged = new(nameof(Left));
    private static readonly PropertyChangedEventArgs SpeedChanged = new(nameof(Speed));
    private static readonly PropertyChangedEventArgs TimeLeftChanged = new(nameof(TimeLeft));

    private int _place;
    private int _statusOrder;
    // The operation that this one waits for, with its place when it was read.
    private OperationRow? _first;
    private int? _firstPlace;
    private double _itemsDone = double.NaN;
    private double _amountLeft = double.NaN;
    private double _speedNow = double.NaN;
    private double _secondsLeft = double.NaN;
    private OperationState _state;
    private bool _hasFailures;
    private string _title;
    private string _statusText = string.Empty;
    private string _items = OperationText.None;
    private string _left = string.Empty;
    private string _speed = string.Empty;
    private string _timeLeft = string.Empty;

    internal OperationRow(OperationActivity activity)
    {
        Activity = activity;
        Key = activity.Id;
        _state = activity.State;
        _title = OperationText.Title(activity);
        FilterText = WordFilter((activity as TransferActivity)?.Terms?.Filter);
        ReadTexts();
    }

    internal OperationActivity Activity { get; }
    internal override object Key { get; }
    public override FileOperationKind Kind => Activity.Kind;
    /// <summary>One number holds the place, because the table reads it on a worker thread when it sorts.</summary>
    internal override int? Place => _place == 0 ? null : _place;
    internal override bool CanOrder => Place is not null && Activity.Turn is { CanOrder: true };
    public override string Position => Place is { } place ? place.ToString("N0", CultureInfo.CurrentCulture) : string.Empty;
    /// <summary>
    /// The operation's word and what it works on, such as "Copy Projects". The row keeps the text, because the table
    /// reads it on a worker thread when it sorts.
    /// </summary>
    public override string Title => _title;
    /// <summary>What an operation that stands still waits for; a dash when it waits for nothing.</summary>
    internal string WaitsFor => Activity switch
    {
        { HasEnded: true } => OperationText.None,
        { WaitsForInterrupted: true } => Strings.Get("operations", "interrupted_operation"),
        { Unreachable: { } location } => Strings.Format("operations", "to_answer", location),
        _ when _first is { } first => first.ToString(),
        { State: OperationState.Question, IsAdvancing: false } => Strings.Get("operations", "your_answer"),
        _ => OperationText.None
    };
    public override string From => Activity.Source ?? OperationText.None;
    public override string To => Activity.Destination ?? OperationText.None;
    public override OperationState State => _state;
    /// <summary>Items failed while the operation runs. Its Status then has the warning icon.</summary>
    public override bool HasFailures => _hasFailures;
    /// <summary>The state's word with the percent and the counts, such as "Copying 25% · 3 failed".</summary>
    public override string StatusText => _statusText;
    /// <summary>A delete's items: how many are gone, of how many. A dash while the total is unknown.</summary>
    public override string Items => _items;
    /// <summary>The amount that is left; empty while it is unknown and after the end.</summary>
    public override string Left => _left;
    public override string Speed => _speed;
    public override string TimeLeft => _timeLeft;

    /// <summary>
    /// The values that the table sorts by. Each is one number that the row writes on the UI thread, because the table
    /// reads it on a worker thread; an unknown value is null and sorts last.
    /// </summary>
    internal override int StatusOrder => _statusOrder;
    internal override double? ItemsDone => Known(_itemsDone);
    internal override double? AmountLeft => Known(_amountLeft);
    internal override double? SpeedNow => Known(_speedNow);
    internal override double? SecondsLeft => Known(_secondsLeft);

    /// <summary>Takes the row's place in its lane's queue. Returns whether it changed.</summary>
    internal bool ReadPlace(int? place)
    {
        var value = place ?? 0;
        if (value == _place)
            return false;
        _place = value;
        Notify(PositionChanged);
        return true;
    }

    /// <summary>Takes the operation that this one waits for, or null.</summary>
    internal void ReadWait(OperationRow? first)
    {
        var place = first?.Place;
        if (ReferenceEquals(first, _first) && place == _firstPlace)
            return;
        (_first, _firstPlace) = (first, place);
        ReadStatus();
    }

    /// <summary>Takes the activity's state. Returns whether it changed.</summary>
    internal bool ReadState()
    {
        var state = Activity.State;
        if (state == _state)
            return false;
        _state = state;
        Notify(StateChanged);
        ReadTexts();
        return true;
    }

    /// <summary>Takes what changes with the amount: the percent in Status, the items, the amount left and the time left.</summary>
    internal void ReadProgress()
    {
        // An ended operation's texts are read once, when its state changes, because its counts come from its whole report.
        if (!Activity.HasEnded)
            ReadTexts();
    }

    /// <summary>Takes the speed and the time left.</summary>
    internal void ReadSpeed()
    {
        var speed = Activity.Speed;
        var time = Activity.TimeLeft;
        _speedNow = speed?.PerSecond ?? double.NaN;
        _secondsLeft = time?.TotalSeconds ?? double.NaN;
        Set(ref _speed, speed is { } known ? OperationText.Speed(known) : string.Empty, SpeedChanged);
        Set(ref _timeLeft, time is { } left ? OperationText.Duration(left) : string.Empty, TimeLeftChanged);
    }

    /// <summary>
    /// Takes the Status of an operation that has not ended, after it started or stopped to work or the number of its
    /// failed items or questions changed. An ended operation's Status counts its whole report, so
    /// <see cref="ReadState"/> words it once.
    /// </summary>
    internal void ReadStatus()
    {
        if (!Activity.HasEnded)
            WordStatus();
    }

    private void WordStatus()
    {
        _statusOrder = OrderOf(_state, Activity.OverallFraction ?? 0);
        Set(ref _statusText, OperationText.Status(Activity, _firstPlace), StatusTextChanged);
        var hasFailures = !Activity.HasEnded && Activity.FailedSoFar != 0;
        if (hasFailures == _hasFailures)
            return;
        _hasFailures = hasFailures;
        Notify(HasFailuresChanged);
    }

    internal override void RefreshText()
    {
        _title = OperationText.Title(Activity);
        FilterText = WordFilter((Activity as TransferActivity)?.Terms?.Filter);
        Notify(TitleChanged);
        Notify(FilterTextChanged);
        Notify(ToolTipChanged);
        Notify(PositionChanged);
        ReadTexts();
    }

    private void ReadTexts()
    {
        WordStatus();
        ReadSpeed();
        var amount = Activity.Overall;
        // Only the Deletes table shows Items, and an ended transfer would count its whole report for them.
        if (Lane == OperationLane.Deletes)
        {
            var (done, total) = OperationText.ItemsOf(Activity);
            _itemsDone = total == 0 ? double.NaN : done;
            Set(ref _items, total == 0 ? OperationText.None : Strings.Format("operations", "done_of_total", done, total),
                ItemsChanged);
        }
        _amountLeft = amount is { } known ? (double)(known.Total - known.Done) : double.NaN;
        Set(ref _left, amount switch
        {
            { Unit: ProgressUnit.Bytes } bytes => ByteSize.Format((double)(bytes.Total - bytes.Done)),
            { } items => Strings.FormatCount("panel", "items", (long)(items.Total - items.Done)),
            null => string.Empty
        }, LeftChanged);
    }

    private static double? Known(double value) => double.IsNaN(value) ? null : value;

    private void Set(ref string field, string value, PropertyChangedEventArgs change)
    {
        if (field == value)
            return;
        field = value;
        Notify(change);
    }
}

/// <summary>
/// An operation that the last exit interrupted. It stands in its lane's table until the person continues or
/// dismisses it; its row has no place in the queue and no progress.
/// </summary>
public sealed class InterruptedRow : LaneRow
{
    private static readonly PropertyChangedEventArgs TitleChanged = new(nameof(Title));
    private static readonly PropertyChangedEventArgs FilterTextChanged = new(nameof(FilterText));
    private static readonly PropertyChangedEventArgs StatusTextChanged = new(nameof(StatusText));

    private string _title;
    private string _statusText;

    internal InterruptedRow(InterruptedOperation operation)
    {
        Operation = operation;
        Key = operation.Id;
        _title = OperationText.Title(operation.Kind, operation.Source, operation.Destination);
        FilterText = WordFilter(operation.Filter);
        _statusText = OperationText.Word(OperationState.Interrupted);
    }

    internal InterruptedOperation Operation { get; }
    internal override object Key { get; }
    public override FileOperationKind Kind => Operation.Kind;
    public override string Title => _title;
    public override string From => Operation.Source;
    public override string To => Operation.Destination ?? OperationText.None;
    public override OperationState State => OperationState.Interrupted;
    public override string StatusText => _statusText;
    internal override int StatusOrder => OrderOf(OperationState.Interrupted, 0);

    internal override void RefreshText()
    {
        _title = OperationText.Title(Operation.Kind, Operation.Source, Operation.Destination);
        FilterText = WordFilter(Operation.Filter);
        _statusText = OperationText.Word(OperationState.Interrupted);
        Notify(TitleChanged);
        Notify(FilterTextChanged);
        Notify(ToolTipChanged);
        Notify(StatusTextChanged);
    }
}

/// <summary>One line under the tabs: a name, a bar with its percent, an amount, and the speed with the time left.</summary>
public sealed class ProgressLine : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private bool _hasBar;
    private double _fraction;
    private string _percent = string.Empty;
    private string _amount = string.Empty;
    private string _end = string.Empty;
    private string _brief = string.Empty;
    private string _briefLeft = string.Empty;
    private bool _isBusy;
    private string _lead = string.Empty;
    private string _left = string.Empty;

    public string Name { get => _name; private set => Set(ref _name, value); }
    /// <summary>False while nothing is known of the amount; the bar's place then stays empty.</summary>
    public bool HasBar { get => _hasBar; private set => Set(ref _hasBar, value); }
    public double Fraction { get => _fraction; private set => Set(ref _fraction, value); }
    public string Percent { get => _percent; private set => Set(ref _percent, value); }
    /// <summary>How much is done of the total, such as "1.2 GiB of 2.6 GiB" or "37 of 120 items".</summary>
    public string Amount { get => _amount; private set => Set(ref _amount, value); }
    /// <summary>The speed and the time left, such as "59.4 MiB/s · 2 min left".</summary>
    public string End { get => _end; private set => Set(ref _end, value); }
    /// <summary>The work has no known total, so the bar moves and shows no share.</summary>
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }
    /// <summary>
    /// <see cref="End"/> in two parts for the queue's line, where the time is the answer and stands in bold: the speed
    /// with the separator after it, such as "59.4 MiB/s · ", and the time left.
    /// </summary>
    public string Lead { get => _lead; private set => Set(ref _lead, value); }
    public string Left { get => _left; private set => Set(ref _left, value); }
    /// <summary>
    /// What a narrow window shows in the place of <see cref="Lead"/> and <see cref="Left"/>: the time left in
    /// <see cref="BriefLeft"/>, or else the speed in <see cref="Brief"/>. One of the two is empty.
    /// </summary>
    public string Brief { get => _brief; private set => Set(ref _brief, value); }
    public string BriefLeft { get => _briefLeft; private set => Set(ref _briefLeft, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <param name="brief">What a narrow window shows in the place of a time left that is too long for it.</param>
    internal void Show(string name, OperationAmount? amount, string speed = "", string left = "", string? brief = null)
    {
        Name = name;
        HasBar = amount is not null;
        IsBusy = false;
        Fraction = amount?.Fraction ?? 0;
        Percent = amount is { } known ? OperationText.Percent(known.Fraction) : string.Empty;
        Amount = amount is { } done ? OperationText.Amount(done) : string.Empty;
        ShowEnd(speed, left, brief);
    }

    /// <summary>Shows work whose total is not known: a moving bar, what is done, and what the amount lacks before the speed.</summary>
    internal void ShowBusy(string name, string done, string lacks, string speed)
    {
        Name = name;
        HasBar = true;
        IsBusy = true;
        Fraction = 0;
        Percent = string.Empty;
        Amount = done;
        ShowEnd(speed.Length == 0 ? lacks : OperationText.Join(lacks, speed), string.Empty, speed.Length == 0 ? lacks : speed);
    }

    private void ShowEnd(string speed, string left, string? brief)
    {
        Lead = speed.Length == 0 || left.Length == 0 ? speed : OperationText.Join(speed, string.Empty);
        Left = left;
        End = speed.Length == 0 ? left : left.Length == 0 ? speed : OperationText.Join(speed, left);
        Brief = brief ?? (left.Length != 0 ? string.Empty : speed);
        BriefLeft = brief is null ? left : string.Empty;
    }

    internal void Clear() => Show(string.Empty, null);

    private void Set<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string property = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new(property));
    }
}

/// <summary>
/// What a lane's queue does now, in the lines under the tabs: the queue, the operation that works, and the file of a
/// transfer. When the queue comes to rest, its line says what it came to, and the lines stay, so nothing moves under
/// the pointer. That result stays until the lane starts its next run, also while the page is away.
/// </summary>
public sealed class QueueLines : INotifyPropertyChanged
{
    // A total that arrives sooner never showed as missing, so nothing flashes when a delete starts.
    private const long BusyAfterMilliseconds = 300;
    private OperationRow? _shown;
    private bool _isShown;
    // The run whose end the lines hold, with what it came to; 0 while they hold none.
    private int _restedRun;
    private OperationAmount? _final;
    private QueueResult? _result;
    // When the queue was first found without a total, in milliseconds of Environment.TickCount64.
    private long? _unknownSince;

    public ProgressLine Queue { get; } = new();
    public ProgressLine Operation { get; } = new();
    public ProgressLine File { get; } = new();

    /// <summary>The lane works, or its last run left a result.</summary>
    public bool IsShown
    {
        get => _isShown;
        private set
        {
            if (_isShown == value)
                return;
            _isShown = value;
            PropertyChanged?.Invoke(this, new(nameof(IsShown)));
        }
    }

    /// <summary>How far the queue is while it works, for its tab; null while it stands still or no amount is known.</summary>
    internal double? Working { get; private set; }

    /// <summary>How many operations have not ended, for the lane's tab while its queue shows no percent; otherwise null.</summary>
    internal int? Unfinished { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Reads the lines from the lane's rows.</summary>
    /// <param name="selected">The one selected row of the lane, or null.</param>
    /// <param name="run">The lane's run that works now or worked last (<see cref="Operations.LaneRun"/>).</param>
    /// <returns>Whether the number for the lane's tab changed.</returns>
    internal bool Read(IReadOnlyList<OperationRow> rows, OperationRow? selected, OperationCounts counts, int run)
    {
        var unended = 0;
        foreach (var row in rows)
        {
            if (!row.Activity.HasEnded)
                unended++;
        }

        double? working = null;
        int? unfinished = null;
        if (unended != 0)
        {
            _restedRun = 0;
            working = ReadQueue(rows, counts, run)?.Fraction;
            if (Queue.IsBusy)
                unfinished = unended;
            ReadOperation(rows, selected);
            IsShown = true;
        }
        else
        {
            _unknownSince = null;
            Rest(rows, counts, run);
        }

        var changed = WholePercent(Working) != WholePercent(working) || Unfinished != unfinished;
        Working = working;
        Unfinished = unfinished;
        return changed;

        static double? WholePercent(double? fraction) => fraction is { } value ? Math.Floor(value * 100) : null;
    }

    /// <summary>
    /// How far the queue is: the amounts of the operations of its run, the ended ones included. Without the ended ones
    /// the percent would fall back when one operation of several ends. What an operation left undone stays in the
    /// total, so a queue with a stopped operation or with failed items rests under 100%. The queue has no amount while
    /// one of its operations has no known total or they count in different units, an ended one included, because
    /// bytes and items do not add up; the operation's own line shows its percent then.
    /// </summary>
    private static OperationAmount? QueueAmount(IReadOnlyList<OperationRow> rows, int run) => OperationAmount.Sum(Counted(rows, run));

    // An ended operation that has no amount adds nothing; one that still runs counts also while its total is unknown.
    private static IEnumerable<OperationAmount?> Counted(IReadOnlyList<OperationRow> rows, int run)
    {
        foreach (var row in rows)
        {
            var activity = row.Activity;
            if (!IsOf(activity, run))
                continue;
            var amount = activity.Reached;
            if (amount is not null || !activity.HasEnded)
                yield return amount;
        }
    }

    // No operation started in run 0: a lane has it before its first run, and an operation of an earlier session keeps it.
    private static bool IsOf(OperationActivity activity, int run) => run != 0 && activity.LaneRun == run;

    private OperationAmount? ReadQueue(IReadOnlyList<OperationRow> rows, OperationCounts counts, int run)
    {
        var name = OperationText.Summary(counts);
        if (QueueAmount(rows, run) is not { } amount)
        {
            ShowWithoutTotal(rows, name, run);
            return null;
        }
        _unknownSince = null;

        // The speeds add up. The time left is of the operations that have not ended: nobody does what a stopped one
        // left. It is known only while each of them can go on by itself and counts in the queue's unit: one that waits
        // for the person would make the time a guess. An operation whose drive does not answer is left out, and the
        // time names that drive: when it comes back is not known, and the others still have their time.
        double speed = 0;
        UInt128 left = 0;
        var isTimeKnown = true;
        List<string>? silent = null;
        foreach (var row in rows)
        {
            var activity = row.Activity;
            if (activity.HasEnded)
                continue;
            if (activity.Unreachable is { } location)
            {
                silent ??= [];
                if (!silent.Contains(location, StringComparer.OrdinalIgnoreCase))
                    silent.Add(location);
                continue;
            }
            if (activity.Speed is { } own && own.Unit == amount.Unit)
                speed += own.PerSecond;
            if (activity.Overall is { } part && part.Unit == amount.Unit)
                left += part.Total - part.Done;
            else
                isTimeKnown = false;
            isTimeKnown &= row.State is not (OperationState.Paused or OperationState.Waiting) &&
                (row.State != OperationState.Question || activity.IsAdvancing);
        }
        var fast = speed > 0 ? OperationText.Speed(new(amount.Unit, speed)) : string.Empty;
        if (!isTimeKnown || speed <= 0 || OperationText.TimeLeft((double)left / speed) is not { } time)
            Queue.Show(name, amount, fast);
        else if (silent is null)
            Queue.Show(name, amount, fast, OperationText.Left(time));
        else
        {
            // The line's last column has room for the time with the drive's name, or for the speed, not for both. The
            // time is the answer, so a wide window shows it; a narrow one has no room for the name and keeps the speed.
            var duration = OperationText.Duration(time);
            Queue.Show(name, amount, left: silent.Count == 1
                ? Strings.Format("operations", "time_left_without", duration, silent[0])
                : Strings.Format("operations", "time_left_without_drives", duration, silent.Count), brief: fast);
        }
        return amount;
    }

    // An operation has no total yet, so the queue has no percent. Where every operation counts its work in one unit,
    // the line still says the part that is known: what is done, with a moving bar, and how many totals it lacks.
    private void ShowWithoutTotal(IReadOnlyList<OperationRow> rows, string name, int run)
    {
        var now = Environment.TickCount64;
        _unknownSince ??= now;
        if (now - _unknownSince < BusyAfterMilliseconds || DoneWithoutTotal(rows, run) is not { } known)
        {
            Queue.Show(name, null);
            return;
        }
        Queue.ShowBusy(name,
            known.Unit == ProgressUnit.Bytes ? ByteSize.Format((double)known.Done) : Strings.FormatCount("panel", "items", (long)known.Done),
            Strings.FormatCount("operations", "totals_unknown", known.Unknown),
            known.Speed > 0 ? OperationText.Speed(new(known.Unit, known.Speed)) : string.Empty);
    }

    // What the run's operations did together, and how many of them have no total. Null when one of them does not count
    // its work before its total is known, or they count in different units.
    private static (ProgressUnit Unit, UInt128 Done, int Unknown, double Speed)? DoneWithoutTotal(IReadOnlyList<OperationRow> rows, int run)
    {
        ProgressUnit? unit = null;
        UInt128 done = 0;
        var unknown = 0;
        double speed = 0;
        foreach (var row in rows)
        {
            var activity = row.Activity;
            if (!IsOf(activity, run) || activity.HasEnded && activity.Reached is null)
                continue;
            if (activity.Counted is not { } part || unit is { } current && current != part.Unit)
                return null;
            unit = part.Unit;
            done += part.Done;
            if (!activity.HasEnded && activity.Reached is null)
                unknown++;
            if (activity.Speed is { } own && own.Unit == part.Unit)
                speed += own.PerSecond;
        }
        return unit is { } counted ? (counted, done, unknown, speed) : null;
    }

    // With several operations at work, the selected one shows; otherwise the first. One that does not work or that
    // stops never shows, so a click on a waiting or an ended row changes nothing in the lines.
    private void ReadOperation(IReadOnlyList<OperationRow> rows, OperationRow? selected)
    {
        var shown = selected is { Activity.IsAdvancing: true, State: not OperationState.Stopping } ? selected : null;
        if (shown is null)
        {
            foreach (var row in rows)
            {
                if (row is { Activity.IsAdvancing: true, State: not OperationState.Stopping })
                {
                    shown = row;
                    break;
                }
            }
        }
        if (shown is null)
        {
            Operation.Clear();
            File.Clear();
            return;
        }

        _shown = shown;
        var activity = shown.Activity;
        Operation.Show(OperationText.Doing(activity), activity.Overall,
            activity.Speed is { } speed ? OperationText.Speed(speed) : string.Empty,
            activity.TimeLeft is { } time ? OperationText.Left(time) : string.Empty);

        if ((activity as TransferActivity)?.CurrentFile is not { } file)
        {
            File.Clear();
            return;
        }
        var name = file.BytesVerified is null ? file.Name : Strings.Format("operations", "verifying_file", file.Name);
        var ready = file.BytesVerified ?? file.BytesReady;
        if (file.TotalBytes is { } total && ready < total)
            File.Show(name, new OperationAmount(ProgressUnit.Bytes, ready, total));
        else
            File.Show(name, null);
    }

    // The queue stands still. Its line says what its last run came to, and the operation's line names the operation
    // that showed last, without a bar. The result is read once, when the run is first seen at rest, so a Clear of its
    // rows changes nothing in the lines and no row moves under the pointer. A lane that has not worked shows no lines.
    private void Rest(IReadOnlyList<OperationRow> rows, OperationCounts counts, int run)
    {
        if (run != _restedRun)
        {
            _restedRun = run;
            _final = QueueAmount(rows, run);
            _result = QueueResult.Of(rows, run);
            // The page was away while the run worked, so no operation of it showed: its last one stands for it.
            if (_shown is null || !IsOf(_shown.Activity, run))
                _shown = rows.LastOrDefault(row => IsOf(row.Activity, run));
        }
        if (_result is not { } result)
        {
            IsShown = false;
            Queue.Clear();
            Operation.Clear();
            File.Clear();
            return;
        }

        var summary = OperationText.Summary(counts);
        var name = OperationText.Result(result);
        Queue.Show(summary.Length == 0 ? name : OperationText.Join(name, summary), _final);
        if (_shown is { } last)
            Operation.Show(OperationText.Did(last.Activity), null);
        else
            Operation.Clear();
        File.Clear();
        IsShown = true;
    }
}

/// <summary>
/// What a run of a lane came to, for the queue's line while the lane stands still: how many operations, their kind
/// when they share one, and how many items failed or were kept.
/// </summary>
/// <param name="Kind">The kind of every operation of the run; null when they differ.</param>
/// <param name="IsStopped">The person stopped every operation of the run.</param>
internal readonly record struct QueueResult(FileOperationKind? Kind, int Operations, long Failed, long Kept, bool IsStopped)
{
    /// <summary>Reads the result from the operations of a run, which have all ended; null when the rows hold none of them.</summary>
    internal static QueueResult? Of(IReadOnlyList<OperationRow> rows, int run)
    {
        if (run == 0)
            return null;
        FileOperationKind? kind = null;
        var isOneKind = true;
        int operations = 0, ended = 0, stopped = 0;
        long failed = 0, kept = 0;
        foreach (var row in rows)
        {
            var activity = row.Activity;
            if (activity.LaneRun != run)
                continue;
            ended++;
            if (activity.State == OperationState.Stopped)
                stopped++;
            // An item that another run took over, or that the person skipped, is not this operation's failure any more.
            failed += Math.Max(0, activity.Settled.Failed - activity.TakenOver);
            if (activity is TransferActivity { Report.Counts.Skipped: var skipped })
                kept += skipped;
            // A run that does an earlier operation's files again is no operation of its own.
            if (activity.Earlier is not null)
                continue;
            operations++;
            isOneKind &= kind is null || kind == activity.Kind;
            kind = activity.Kind;
        }
        return ended == 0 ? null : new(isOneKind ? kind : null, operations, failed, kept, stopped == ended);
    }
}

/// <summary>
/// The facts of the selected transfers, under their table. With several, an amount is their sum and says what it
/// lacks. With none selected the facts are of the transfer that matters most, and <see cref="Label"/> says which one
/// that is. With no transfer at all every value is a dash, so the area keeps its height and nothing moves.
/// </summary>
public sealed class OperationFacts : INotifyPropertyChanged
{
    private string _label = Strings.Get("operations", "selected");
    private string _selected = OperationText.None;
    private string _from = OperationText.None;
    private string _to = OperationText.None;
    private string _rule = OperationText.None;
    private string _replaces = OperationText.None;
    private string _waitsFor = OperationText.None;
    private string _uses = OperationText.None;
    private string _done = OperationText.None;
    private string _result = OperationText.None;

    /// <summary>
    /// The label before <see cref="Selected"/>: "Selected" for selected rows, and for the transfer that shows without a
    /// selection what it does: "Running", "Waiting", "Interrupted" or "Ended".
    /// </summary>
    public string Label { get => _label; private set => Set(ref _label, value); }
    /// <summary>Every word that <see cref="Label"/> can be, so the view keeps the width of the widest.</summary>
    internal static IReadOnlyList<string> Labels =>
    [
        Strings.Get("operations", "selected"), Strings.Get("operations", "ended"), OperationText.Word(OperationState.Running),
        OperationText.Word(OperationState.Waiting), OperationText.Word(OperationState.Interrupted)
    ];
    public string Selected { get => _selected; private set => Set(ref _selected, value); }
    public string From { get => _from; private set => Set(ref _from, value); }
    public string To { get => _to; private set => Set(ref _to, value); }
    /// <summary>What happens to the files that the destination has, and the filter after it.</summary>
    public string Rule { get => _rule; private set => Set(ref _rule, value); }
    public string Replaces { get => _replaces; private set => Set(ref _replaces, value); }
    public string WaitsFor { get => _waitsFor; private set => Set(ref _waitsFor, value); }
    public string Uses { get => _uses; private set => Set(ref _uses, value); }
    public string Done { get => _done; private set => Set(ref _done, value); }
    /// <summary>The whole result of an ended operation; a dash before the end.</summary>
    public string Result { get => _result; private set => Set(ref _result, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <param name="rows">The selected rows.</param>
    /// <param name="foremost">The row that shows while none is selected, or null.</param>
    internal void Read(IReadOnlyList<LaneRow> rows, LaneRow? foremost)
    {
        Label = rows.Count != 0 ? Strings.Get("operations", "selected") : foremost switch
        {
            null => Strings.Get("operations", "selected"),
            OperationRow { Activity.HasEnded: true } => Strings.Get("operations", "ended"),
            OperationRow { Activity.IsAdvancing: true } => OperationText.Word(OperationState.Running),
            OperationRow => OperationText.Word(OperationState.Waiting),
            _ => OperationText.Word(OperationState.Interrupted)
        };
        if ((rows is [var only] ? only : rows.Count == 0 ? foremost : null) is { } one)
        {
            ReadOne(one);
            return;
        }
        Selected = rows.Count == 0 ? OperationText.None : Strings.FormatCount("operations", "operations", rows.Count);
        From = To = Rule = Replaces = WaitsFor = Result = OperationText.None;
        var transfers = rows.OfType<OperationRow>().Select(static row => row.Activity).ToArray();
        var known = transfers.Where(static activity => activity.Reached is { Unit: ProgressUnit.Bytes })
            .Select(static activity => activity.Reached).ToArray();
        Done = OperationAmount.Sum(known) is { } sum ? WithUnknown(OperationText.Amount(sum), rows.Count - known.Length) : OperationText.None;
        var costs = transfers.Select(static activity => (activity as TransferActivity)?.Terms?.Cost).OfType<TransferCost>().ToArray();
        // The amounts go to different drives, so the sum names none.
        Uses = costs.Length == 0 ? OperationText.None : WithUnknown(TransferText.Uses(costs[0] with
        {
            Uses = costs.Aggregate(new KnownAmount(0, 0), static (total, cost) => total + cost.Uses), Drive = null
        }), rows.Count - costs.Length);

        static string WithUnknown(string amount, int unknown) =>
            unknown == 0 ? amount : Strings.FormatCount("search", "size_and_unknown", unknown, amount);
    }

    private void ReadOne(LaneRow row)
    {
        var activity = (row as OperationRow)?.Activity;
        var transfer = activity as TransferActivity;
        Selected = transfer?.Progress.Estimate is { Items: var items }
            ? OperationText.Join(row.Title, Strings.FormatCount("panel", "items", (long)items)) : row.Title;
        From = row.From;
        To = row.To;
        Rule = transfer?.Terms is { } terms ? TransferText.Rule(terms.Rule, terms.Filter)
            : row is InterruptedRow { Operation.Filter: { } filter } ? Strings.Format("transfer", "only", filter) : OperationText.None;
        Replaces = transfer?.Terms is { Cost: { } cost } ? TransferText.Replaces(activity!.Kind, cost) : OperationText.None;
        Uses = TransferText.Uses(transfer?.Terms?.Cost);
        WaitsFor = (row as OperationRow)?.WaitsFor ?? OperationText.None;
        Done = activity?.Reached is { } amount
            ? OperationText.Join(OperationText.Amount(amount), OperationText.Percent(amount.Fraction)) : OperationText.None;
        Result = activity is { HasEnded: true } ? activity.Message : OperationText.None;
    }

    private void Set(ref string field, string value, [System.Runtime.CompilerServices.CallerMemberName] string property = "")
    {
        if (field == value)
            return;
        field = value;
        PropertyChanged?.Invoke(this, new(property));
    }
}

/// <summary>One item of an ended operation's report: what it is, its full path, and why it was not done.</summary>
/// <param name="path">The item's path; null when the report names none.</param>
/// <param name="reason">Words why the item was not done, in the current language.</param>
internal sealed class ReportLine(string? path, ProblemReason cause, Func<string> reason)
{
    internal string? Path => path;
    internal ProblemReason Cause => cause;

    /// <summary>The item's number in its batch, from 1, for an item that the report names by no path.</summary>
    internal int Item { get; init; }

    /// <summary>What a program that uses the item can have kept; null when no program can have caused it.</summary>
    internal BlockedEntry? Blocked { get; init; }

    /// <summary>It stopped the operation as a whole; it is no item.</summary>
    internal bool IsOfOperation { get; init; }

    /// <summary>The operation listed the entry in <see cref="TransferActivity.Failures"/> while it ran.</summary>
    internal bool IsListed { get; init; }

    internal string FullPath => path ?? (Item == 0 ? OperationText.None : Strings.Format("outcomes", "item_number", Item));
    internal string Name => System.IO.Path.GetFileName(path) is { Length: > 0 } name ? name : FullPath;
    internal string Reason => reason();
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
    public string Title => Strings.Format("operations", "mirror_title", Question.Source, Question.Destination);
}

/// <summary>How many operations of the lanes are in each state, and how many questions and interrupted operations wait.</summary>
internal readonly record struct OperationCounts(int Running, int Stopping, int Waiting, int Paused, int Questions,
    int Interrupted);

/// <summary>What the File operations page asks before a command that nothing takes back.</summary>
internal abstract record LaneQuestion
{
    /// <summary>Stop of several selected rows of one lane. Interrupted operations among them are dismissed.</summary>
    internal sealed record Stop(int Operations, OperationLane Lane) : LaneQuestion;

    /// <summary>Stop of several selected rows that are all interrupted operations.</summary>
    internal sealed record Dismiss(int Operations) : LaneQuestion;

    /// <summary>Stop all, for every operation of a lane's queue.</summary>
    internal sealed record StopAll(OperationLane Lane) : LaneQuestion;

    /// <summary>Clear of ended operations whose lists hold this many files that were not done.</summary>
    internal sealed record Clear(int Files) : LaneQuestion;
}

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

    /// <summary>How much is done of the total, such as "1.2 GiB of 2.6 GiB" or "37 of 120 items".</summary>
    internal static string Amount(OperationAmount amount) => amount.Unit == ProgressUnit.Bytes
        ? Strings.Format("operations", "bytes_of_total", ByteSize.Format((double)amount.Done), ByteSize.Format((double)amount.Total))
        : Strings.Format("operations", "items_of_total", amount.Done, amount.Total);

    internal static string Speed(OperationSpeed speed) => speed.Unit == ProgressUnit.Bytes
        ? Strings.Format("operations", "per_second", ByteSize.Format(speed.PerSecond))
        : Strings.Format("operations", "items_per_second", speed.PerSecond);

    /// <summary>
    /// The time that an amount takes at a speed. Null from a hundred days on: a speed that small is a pause, not an
    /// estimate, and a far larger number does not fit a <see cref="TimeSpan"/>.
    /// </summary>
    internal static TimeSpan? TimeLeft(double seconds) => seconds < 100 * 24 * 3600d ? TimeSpan.FromSeconds(seconds) : null;

    /// <summary>A time in its largest unit, rounded up: "7 s", "9 min", "1 h 12 min".</summary>
    internal static string Duration(TimeSpan time)
    {
        var seconds = Math.Ceiling(time.TotalSeconds);
        if (seconds < 60)
            return Strings.Format("operations", "seconds", seconds);
        var minutes = Math.Ceiling(seconds / 60);
        return minutes < 60 ? Strings.Format("operations", "minutes", minutes)
            : Strings.Format("operations", "hours_minutes", Math.Floor(minutes / 60), minutes % 60);
    }

    /// <summary>The time left in a line under the tabs: "9 min left".</summary>
    internal static string Left(TimeSpan time) => Strings.Format("operations", "time_left_of", Duration(time));

    /// <summary>
    /// A row's Operation: the operation's word and what it works on, "Copy Projects" or "Delete bin and 3 more". Where
    /// the operation's starter named nothing to work on, the folders say which operation it is: "Copy to D:\Backup".
    /// </summary>
    internal static string Title(OperationActivity activity) => activity.Subject is { } subject
        ? WithSubject(Name(activity.Kind), subject) : Title(activity.Kind, activity.Source, activity.Destination);

    /// <summary>What an operation does now, in its line under the tabs: "Copying Projects to D:\Backup".</summary>
    internal static string Doing(OperationActivity activity) =>
        WithPlace(activity.Subject is { } subject ? WithSubject(activity.Verb, subject) : activity.Verb, activity);

    /// <summary>The same for an operation that ended: "Copy Projects to D:\Backup".</summary>
    internal static string Did(OperationActivity activity) => activity.Subject is { } subject
        ? WithPlace(WithSubject(Name(activity.Kind), subject), activity) : Title(activity);

    private static string WithSubject(string word, OperationSubject subject) => subject.More == 0
        ? Strings.Format("operations", "title_item", word, subject.Name)
        : Strings.Format("operations", "title_items", word, subject.Name, subject.More);

    // Where the operation works: its destination, or else its source. A Test's source is the archive that the text
    // already names, so its place is the archive's folder.
    private static string WithPlace(string text, OperationActivity activity)
    {
        if (activity.Destination is { } destination)
            return Strings.Format("operations", "title_to", text, destination);
        var place = activity.Kind == FileOperationKind.Test ? Path.GetDirectoryName(activity.Source) : activity.Source;
        return place is { Length: > 0 } ? Strings.Format("operations", "title_in", text, place) : text;
    }

    /// <summary>
    /// A row's Status: the state's word with the percent, then how many items failed or ask. It never holds a name, so
    /// its column keeps one width and a long name cannot push the columns after it out of the table.
    /// </summary>
    /// <param name="first">The place in the same table of the operation that this one waits for.</param>
    internal static string Status(OperationActivity activity, int? first = null)
    {
        if (activity.HasEnded)
            return EndedStatus(activity);

        var text = activity.State switch
        {
            // The status line says this wait with what the person can do; that sentence is too long for a cell.
            OperationState.Waiting when activity.WaitsForInterrupted => Strings.Get("operations", "waiting_for_interrupted"),
            // The location stands under the table.
            OperationState.Waiting when activity.Unreachable is not null => Strings.Get("operations", "drive_not_answering"),
            OperationState.Waiting => activity.WaitingText,
            OperationState.Queued when first is { } place => Strings.Format("operations", "waits_for_place", place),
            OperationState.Question when !activity.IsAdvancing => Strings.Get("operations", "waiting_for_answer"),
            OperationState.Running or OperationState.Question =>
                WithPercent(activity.Earlier is null ? activity.Verb : Strings.Get("problems", "retrying")),
            OperationState.Paused => WithPercent(Word(OperationState.Paused)),
            var state => Word(state)
        };
        if (activity.FailedSoFar is var failed and not 0)
            text = Join(text, Strings.Format("operations", "count_failed", failed));
        if (activity.IsAdvancing && activity.QuestionCount is var questions and not 0)
            text = Join(text, Strings.FormatCount("operations", "summary_questions", questions));
        return text;

        string WithPercent(string word) => activity.OverallFraction is { } fraction
            ? Strings.Format("operations", "word_percent", word, Percent(fraction)) : word;
    }

    // Done, Stopped or Failed, with how many items failed and how many a rule kept. An operation that finished with
    // such items says the counts alone, as its icon already says that it needs attention.
    private static string EndedStatus(OperationActivity activity)
    {
        string? counts = null;
        var (done, failed) = activity.Settled;
        if (activity.Earlier is not null && activity.State is OperationState.Finished or OperationState.Issues)
        {
            var text = Strings.Format("operations", "count_done", done);
            if (failed != 0)
                text = Join(text, Strings.Format("problems", "failed_again_count", failed));
            return activity is TransferActivity { Report.Counts.Skipped: var skipped and not 0 }
                ? Join(text, Strings.Format("operations", "count_kept", skipped)) : text;
        }
        if (failed != 0)
            counts = Strings.Format("operations", "count_failed", failed);
        if (activity is TransferActivity { Report.Counts.Skipped: var kept and not 0 })
        {
            var text = Strings.Format("operations", "count_kept", kept);
            counts = counts is null ? text : Join(counts, text);
        }
        if (counts is null && activity.State == OperationState.Issues)
            counts = Strings.Format("operations", "need_attention", activity.ReportLines.Count);
        return activity.State switch
        {
            OperationState.Finished or OperationState.Issues => counts ?? Word(OperationState.Finished),
            var state => counts is null ? Word(state) : Join(Word(state), counts)
        };
    }

    /// <summary>A delete's items: how many are gone, of how many. The total is 0 while it is unknown.</summary>
    internal static (double Done, double Total) ItemsOf(OperationActivity activity)
    {
        if (!activity.HasEnded)
            return activity.Overall is { Unit: ProgressUnit.Items } amount ? ((double)amount.Done, (double)amount.Total) : default;
        var (done, failed) = activity.Settled;
        return (done, done + failed);
    }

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
        OperationState.Interrupted => Strings.Get("operations", "interrupted"),
        OperationState.Finished => Strings.Get("operations", "state_finished"),
        OperationState.Stopped => Strings.Get("operations", "state_stopped"),
        OperationState.Issues => Strings.Get("operations", "state_issues"),
        _ => Strings.Get("operations", "state_failed")
    };

    /// <summary>The counts that lead a lane's lines, each only when it is not 0.</summary>
    internal static string Summary(OperationCounts counts)
    {
        string? text = null;
        if (counts.Running != 0)
            text = Append(text, Strings.Format("operations", "summary_running", counts.Running));
        if (counts.Stopping != 0)
            text = Append(text, Strings.Format("operations", "summary_stopping", counts.Stopping));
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

    /// <summary>
    /// What a lane's last run came to, in the queue's line: "Finished · 1 move, 76 failed, 156 kept" or
    /// "Finished · 3 copies, none failed". A kind without a word of its own counts as operations.
    /// </summary>
    internal static string Result(QueueResult result)
    {
        var count = result.Kind switch
        {
            FileOperationKind.Copy => Strings.FormatCount("operations", "result_copies", result.Operations),
            FileOperationKind.Move => Strings.FormatCount("operations", "result_moves", result.Operations),
            FileOperationKind.Sync => Strings.FormatCount("operations", "result_syncs", result.Operations),
            FileOperationKind.Mirror => Strings.FormatCount("operations", "result_mirrors", result.Operations),
            FileOperationKind.Delete => Strings.FormatCount("operations", "result_deletes", result.Operations),
            _ => Strings.FormatCount("operations", "operations", result.Operations)
        };
        var failed = result.Failed == 0 ? Strings.Get("operations", "none_failed")
            : Strings.Format("operations", "count_failed", result.Failed);
        // A run that only did files of earlier operations again has no operation of its own to count.
        var text = result.Operations == 0 ? failed : Append(count, failed);
        if (result.Kept != 0)
            text = Append(text, Strings.Format("operations", "count_kept", result.Kept));
        return Join(result.IsStopped ? Word(OperationState.Stopped) : Strings.Get("operations", "queue_finished"), text);

        static string Append(string first, string second) => Strings.Format("operations", "result_list", first, second);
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
                    AddFailure(failure, activity.Source);
                var blocked = report.Blocked.ToLookup(static entry => entry.Entry, StringComparer.Ordinal);
                foreach (var issue in report.Issues)
                {
                    BlockedEntry[] entries = [.. blocked[issue.Path]];
                    lines.Add(new(issue.Path, issue.Outcome is DeleteOutcome.Failed refused ? CauseOf(refused.WindowsError) : ProblemReason.Other,
                        () => Reason(issue.Outcome)) { Blocked = entries is [var entry, ..] ? entry : null });
                }
                break;
            case AttributeActivity { Report: { } report }:
                foreach (var issue in report.Issues)
                {
                    lines.Add(new(issue.Path, issue.Failure is AttributeFailure.Failed refused ? CauseOf(refused.WindowsError) : ProblemReason.Other,
                        () => Reason(issue.Failure)));
                }
                break;
            case ExtractActivity { Report: { } extracted }:
                foreach (var (archive, destination, report) in extracted)
                {
                    if (report.Failure is { } extractFailure)
                    {
                        lines.Add(new(archive, ProblemReason.Other,
                            () => Strings.Format("outcomes", "unpack_failed", extractFailure.Message.TrimEnd('.'))) { IsOfOperation = true });
                    }
                    if (report.RecoveryFailure is { } extractRecovery)
                        AddFailure(extractRecovery, destination);
                    foreach (var item in report.Items)
                    {
                        if (ExtractActivity.NeedsAttention(item.Outcome))
                            lines.Add(new(Path.Join(destination, item.Path), CauseOf(item.Outcome), () => Reason(item.Outcome)));
                    }
                }
                break;
            case ArchiveTestActivity { Report: { } report }:
                if (report.Failure is { } testFailure)
                {
                    lines.Add(new(activity.Source, ProblemReason.Other,
                        () => Strings.Format("outcomes", "reading_stopped", testFailure.Message.TrimEnd('.'))) { IsOfOperation = true });
                }
                foreach (var problem in report.Problems)
                {
                    lines.Add(new(Path.Join(activity.Source, problem.Path), CauseOf(problem.Outcome), () => problem.Outcome is ExtractOutcome.Damaged
                        ? Strings.Get("outcomes", "damaged_checksum") : Reason(problem.Outcome)));
                }
                break;
            case PackActivity { Report: { } packed }:
                foreach (var report in packed)
                {
                    if (report.Result is ArchiveWrite.Failed failedWrite)
                    {
                        lines.Add(new(failedWrite.Path, CauseOf(failedWrite.HResult),
                            () => Strings.Format("outcomes", "no_archive_written", WindowsMessage(failedWrite.HResult))) { IsOfOperation = true });
                    }
                    else if (report.Result is ArchiveWrite.NameInUse)
                    {
                        lines.Add(new(report.Target, ProblemReason.Exists, static () => Strings.Get("outcomes", "archive_name_in_use"))
                        {
                            IsOfOperation = true
                        });
                    }
                    foreach (var skip in report.Skipped)
                    {
                        lines.Add(new(skip.Path, skip.HResult is { } code ? CauseOf(code) : ProblemReason.Other, () => Strings.Format("outcomes", "left_out",
                            skip.HResult is { } error ? WindowsMessage(error) : Strings.Get("outcomes", "folder_link"))));
                    }
                }
                break;
            case ChecksumCreateActivity { Report: { } report }:
                foreach (var issue in report.Issues)
                    lines.Add(new(issue.Path, CauseOf(issue.Outcome), () => Strings.Format("outcomes", "left_out", Reason(issue.Outcome))));
                foreach (var output in report.Outputs)
                {
                    if (output.Write is ChecksumWrite.Exists)
                        lines.Add(new(output.Path, ProblemReason.Exists, static () => Strings.Get("outcomes", "checksum_file_kept")));
                    else if (output.Write is ChecksumWrite.Failed failed)
                    {
                        lines.Add(new(output.Path, CauseOf(failed.HResult),
                            () => Strings.Format("outcomes", "not_written", WindowsMessage(failed.HResult))));
                    }
                }
                break;
            case ChecksumVerifyActivity { Report: { } report }:
                foreach (var check in report.Checks)
                {
                    if (check.Outcome is not ChecksumOutcome.Match)
                        lines.Add(new(check.Path, CauseOf(check.Outcome), () => Reason(check.Outcome)));
                }
                break;
            case RenameActivity { Report: { } report }:
                if (report.RecoveryFailure is { } recovery)
                    AddFailure(recovery, activity.Source);
                for (var index = 0; index < report.Outcomes.Length; index++)
                {
                    if (report.Outcomes[index] is RenameOutcome.Failed failed)
                    {
                        // The entry's own path stands below the folder of the Rename.
                        var path = failed.RelativePath is { } relative ? Path.Join(activity.Source, relative) : PathOf(failed.Outcome);
                        lines.Add(new(path, CauseOf(failed.Outcome), () => Reason(failed.Outcome)) { Item = index + 1 });
                    }
                    else if (report.Outcomes[index] is RenameOutcome.Duplicate)
                        lines.Add(new(null, ProblemReason.Other, static () => Strings.Get("outcomes", "listed_twice")) { Item = index + 1 });
                }
                break;
            case TransferActivity { Report: { } report }:
                if (report.PreparationFailure is { } preparation)
                    AddFailure(preparation, activity.Source);
                if (report.DestinationFailure is { } full)
                    AddFailure(full, full.Path);
                if (report.RecoveryFailure is { } recoveryFailure)
                    AddFailure(recoveryFailure, activity.Source);
                foreach (var item in report.Details)
                {
                    if (NeedsAttention(item))
                    {
                        lines.Add(new(item.Source, CauseOf(item), () => Reason(item)) { IsListed = true });
                    }
                }
                if (report.Mirror is { } mirror)
                {
                    if (mirror.Failure is { } mirrorFailure)
                        AddFailure(mirrorFailure, activity.Destination);
                    foreach (var refusal in mirror.Refusals)
                        lines.Add(new(PathOf(refusal), CauseOf(refusal), () => Strings.Format("outcomes", "not_deleted_because", Reason(refusal))));
                }
                break;
        }
        return lines;

        void AddFailure(EntryEditOutcome outcome, string? path) =>
            lines.Add(new(PathOf(outcome) ?? path, CauseOf(outcome), () => Reason(outcome)) { IsOfOperation = true });
    }

    /// <param name="code">A Windows error code or an HRESULT.</param>
    private static ProblemReason CauseOf(int code) => Problem.ReasonOf(TransferFailure.ReasonOf(code));

    private static ProblemReason CauseOf(TransferItem item) => item is TransferItem.Conflict or TransferItem.Edit { Outcome: EntryEditOutcome.NameInUse }
        ? ProblemReason.Exists : Problem.ReasonOf(TransferFailure.ReasonOf(item));

    private static ProblemReason CauseOf(EntryEditOutcome outcome) => outcome is EntryEditOutcome.NameInUse
        ? ProblemReason.Exists : Problem.ReasonOf(TransferFailure.ReasonOf(outcome));

    private static ProblemReason CauseOf(ExtractOutcome outcome) => outcome switch
    {
        ExtractOutcome.NameInUse => ProblemReason.Exists,
        ExtractOutcome.Failed failed => CauseOf(failed.WindowsError),
        ExtractOutcome.Damaged or ExtractOutcome.ReadFailed => ProblemReason.Damaged,
        _ => ProblemReason.Other
    };

    private static ProblemReason CauseOf(ChecksumOutcome outcome) => outcome switch
    {
        ChecksumOutcome.Mismatch => ProblemReason.Damaged,
        ChecksumOutcome.Missing => ProblemReason.NotFound,
        ChecksumOutcome.ReadFailed failed => CauseOf(failed.HResult),
        _ => ProblemReason.Other
    };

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
        ChecksumOutcome.FolderLink => Strings.Get("outcomes", "folder_link"),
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
