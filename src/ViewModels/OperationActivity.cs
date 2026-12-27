using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Files;

namespace Syno.SyCo.ViewModels;

internal readonly record struct OperationAmount(ProgressUnit Unit, UInt128 Done, UInt128 Total)
{
    internal double Fraction => (double)Done / (double)Total;
    /// <summary>Nothing of the total is left. An operation can still work then, because its total is an estimate.</summary>
    internal bool IsWhole => Done == Total;

    /// <summary>The amount done of a known total; null while the total is unknown. Done never passes the total.</summary>
    internal static OperationAmount? Read(ProgressUnit unit, UInt128 done, UInt128 total) =>
        total == 0 ? null : new(unit, done < total ? done : total, total);

    /// <summary>
    /// The amount of several operations together. Null for no amounts, and when one amount is unknown or the amounts
    /// count in different units: bytes and items do not add up, and an unknown total leaves no whole percent.
    /// </summary>
    internal static OperationAmount? Sum(IEnumerable<OperationAmount?> amounts)
    {
        UInt128 done = 0;
        UInt128 total = 0;
        ProgressUnit? unit = null;
        foreach (var amount in amounts)
        {
            if (amount is not { } known || unit is { } current && current != known.Unit)
                return null;
            unit = known.Unit;
            done += known.Done;
            total += known.Total;
        }

        return unit is { } counted ? new OperationAmount(counted, done, total) : null;
    }
}

/// <summary>How fast an operation works, in the unit that it measures: bytes for a transfer, items for a delete.</summary>
internal readonly record struct OperationSpeed(ProgressUnit Unit, double PerSecond);

/// <summary>What an operation works on: the name of its first entry, and how many more entries it takes.</summary>
internal readonly record struct OperationSubject(string Name, int More)
{
    internal static OperationSubject? Of(ImmutableArray<FolderEntry> entries) =>
        entries.IsDefaultOrEmpty ? null : new(entries[0].Name, entries.Length - 1);

    internal static OperationSubject? Of(ImmutableArray<SourceFolder> sources)
    {
        string? first = null;
        var count = 0;
        foreach (var source in sources)
        {
            first ??= source.Entries.IsDefaultOrEmpty ? null : source.Entries[0].Name;
            count += source.Entries.IsDefault ? 0 : source.Entries.Length;
        }
        return first is null ? null : new(first, count - 1);
    }

    /// <summary>
    /// One folder or one archive that the operation works on, named by the last part of its path. A drive has no name,
    /// so its path stands for it.
    /// </summary>
    internal static OperationSubject OfPath(string path) =>
        new(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path, 0);
}

internal abstract class OperationActivity(FileOperationKind kind, OperationId id, Func<Task> stop) : INotifyPropertyChanged
{
    private const int ProgressIntervalMilliseconds = 100;
    private string _message = string.Empty;
    private string? _messageLanguage;
    private OperationState _endedState;
    private OperationAmount? _endedAmount;
    // The items that another run took over, or that the person skipped.
    private readonly HashSet<string> _letGo = new(StringComparer.OrdinalIgnoreCase);

    internal FileOperationKind Kind { get; } = kind;
    internal OperationId Id { get; } = id;
    /// <summary>The folder the operation reads, or null where its starter did not name it.</summary>
    internal string? Source { get; init; }
    /// <summary>What the operation works on, or null where its starter did not name it.</summary>
    internal OperationSubject? Subject { get; init; }
    internal virtual string? Destination => null;
    internal bool HasProgress => ProgressText is not null;
    internal bool HasEnded { get; private set; }
    internal OperationTurn? Turn { get; private set; }
    /// <summary>The drives of the last turn that named them. An operation whose drive went away has no turn until it is back.</summary>
    internal ImmutableArray<DriveUse> Drives { get; private set; } = [];
    /// <summary>The one word for the operation's status. The lanes show it, and the status line is worded from it.</summary>
    internal OperationState State { get; private set; } = OperationState.Preparing;
    /// <summary>
    /// The engine works on the operation now: it has not ended, and it has no turn or its turn runs unpaused. Stop does
    /// not change it, because the engine works until it reports Stopping.
    /// </summary>
    internal bool IsAdvancing { get; private set; } = true;
    /// <summary>What the ended operation failed, skipped or left for attention, built once when it ends. Empty while it runs.</summary>
    internal IReadOnlyList<ReportLine> ReportLines { get; private set; } = [];
    /// <summary>What an ended Delete or Move left because programs use it; null when nothing is known to be in use.</summary>
    internal ItemsInUse? InUse { get; private set; }
    /// <summary>How many of the items that failed are not this run's any more, after <see cref="LetGo"/>.</summary>
    internal int TakenOver => _letGo.Count == 0 ? 0 : FailedEntries.Count(_letGo.Contains);
    /// <summary>The operation ended in an earlier session, and only its list came back.</summary>
    internal bool IsRestored { get; init; }
    /// <summary>The run whose entries this one does again; null for a run of its own.</summary>
    internal OperationActivity? Earlier { get; init; }
    /// <summary>The entries of <see cref="Earlier"/> that this run does again.</summary>
    internal ImmutableArray<string> TakenOverEntries { get; init; } = [];
    /// <summary>How many items this run finishes for an earlier one; null for a run of its own.</summary>
    internal int? Finishes { get; init; }
    /// <summary>How many items the ended operation did and how many it could not do.</summary>
    internal virtual (long Done, long Failed) Settled => default;
    /// <summary>The amount for a progress bar: known only while the operation has not ended and something is left.</summary>
    internal OperationAmount? Overall => !HasEnded && Amount is { IsWhole: false } amount ? amount : null;
    internal double? OverallFraction => Overall?.Fraction;
    /// <summary>
    /// What the operation reached of its total, for a sum over several operations. Unlike <see cref="Overall"/> it
    /// stays known when nothing is left and after the end, where it is the engine's last count: the items that failed
    /// are not done. Null while no total is known.
    /// </summary>
    internal OperationAmount? Reached => HasEnded ? _endedAmount : Amount;
    /// <summary>
    /// What the operation did so far, also while its total is unknown, so a sum over several operations can say the
    /// part that is known. Null where nothing counts the work before the total is known.
    /// </summary>
    internal virtual (ProgressUnit Unit, UInt128 Done)? Counted => Reached is { } amount ? (amount.Unit, amount.Done) : null;
    /// <summary>The queue that the operation belongs to: Deletes for a Delete, Transfers for every other kind.</summary>
    internal OperationLane Lane => LaneOf(Kind);
    /// <summary>
    /// The run of its lane that the operation started in. <see cref="Operations"/> counts a new run each time a lane
    /// that stood still starts to work, so the operations of one run are those that worked together. 0 for an
    /// operation that came back from an earlier session.
    /// </summary>
    internal int LaneRun { get; set; }
    /// <summary>The work's word, such as "Copying".</summary>
    internal string Verb => Running;
    /// <summary>How fast the operation works now; null while it stands still, and for a kind that measures no speed.</summary>
    internal virtual OperationSpeed? Speed => null;
    /// <summary>How many items the operation could not do so far, while it runs.</summary>
    internal virtual int FailedSoFar => 0;
    /// <summary>
    /// The time that the rest takes at the present speed. Null while the amount or the speed is unknown, and where they
    /// count different things, as for a Sync, which counts items and measures bytes.
    /// </summary>
    internal TimeSpan? TimeLeft => Overall is { } amount && Speed is { PerSecond: > 0 } speed && speed.Unit == amount.Unit
        ? OperationText.TimeLeft((double)(amount.Total - amount.Done) / speed.PerSecond) : null;
    /// <summary>The operation waits for an interrupted transfer, until the person continues or dismisses that one.</summary>
    internal bool WaitsForInterrupted => Turn is { Mode: TurnMode.WaitingForTransfer, BlockingRecovery: not null };
    /// <summary>The drive or share that went away and that the operation waits for; null when it waits for none.</summary>
    internal virtual string? Unreachable => null;
    /// <summary>Windows asks the person whether the operation may work as administrator.</summary>
    internal virtual bool AwaitsPermission => false;
    /// <summary>What a waiting operation waits for, in the words of the status line.</summary>
    internal string WaitingText => Turn switch
    {
        _ when WaitsForInterrupted => Strings.Get("operations", "waiting_for_interrupted_transfer"),
        { Mode: TurnMode.WaitingForTransfer } => Strings.Get("operations", "waiting_for_transfer"),
        _ when AwaitsPermission => Strings.Get("operations", "waiting_for_permission"),
        _ when Unreachable is { } location => Strings.Format("operations", "not_answering", location),
        _ => Strings.Get("operations", "waiting_for_folder_access")
    };
    /// <summary>
    /// The status line, worded from the state, the progress and the report. It is worded once when they change, for
    /// every reader, and again on the first read after the language changed, so no reader depends on the order in
    /// which the views hear of the change.
    /// </summary>
    public string Message => _messageLanguage == Strings.Language ? _message : WordMessage();
    public string Action => HasEnded ? HasDetails ? Strings.Get("operations", "details") : Strings.Get("operations", "dismiss")
        : Strings.Get("operations", "stop");
    public bool CanAct { get; private set; } = true;

    /// <summary>Files of the same name that wait for the person: Skip, Keep both or Replace. Copy and Unpack ask them.</summary>
    internal virtual ImmutableDictionary<TransferQuestionId, TransferQuestion> Questions =>
        ImmutableDictionary<TransferQuestionId, TransferQuestion>.Empty;

    /// <summary>The sources of answered questions, and of entries this run does again, that it is finished with.</summary>
    internal virtual ImmutableList<string> Handled => ImmutableList<string>.Empty;

    /// <summary>Every question that waits for the person; 0 once the operation ended.</summary>
    internal virtual int QuestionCount => Questions.Count;

    /// <summary>How many items the operation did, with those that were already done.</summary>
    internal virtual long ItemsDone => 0;

    /// <summary>Gives every listed question the same answer in one worker call; a question already answered is skipped.</summary>
    internal virtual Task AnswerAsync(IReadOnlyList<TransferQuestionId> questions, TransferDecision decision) => Task.CompletedTask;

    internal static OperationLane LaneOf(FileOperationKind kind) =>
        kind == FileOperationKind.Delete ? OperationLane.Deletes : OperationLane.Transfers;

    protected abstract string Running { get; }
    protected abstract string? ProgressText { get; }
    /// <summary>What the operation did so far and how fast, the part of <see cref="Message"/> after its state, such as
    /// "1,240 removed · 300 items/s"; null before it did anything.</summary>
    internal string? ProgressWords => ProgressText;
    /// <summary>The ended operation's result, from its report; an operation without a report could not finish.</summary>
    protected abstract string Outcome { get; }
    /// <summary>
    /// Whether the ended operation failed, stopped or finished, read once from its report when it ends. An operation
    /// without a report failed.
    /// </summary>
    protected abstract OperationState ReadEndedState();
    protected abstract bool HasDetails { get; }
    protected abstract OperationAmount? Amount { get; }
    /// <summary>What the ended operation left and a program that uses it can have kept.</summary>
    protected virtual ImmutableArray<BlockedEntry> Blocked => [];
    /// <summary>What the ended operation could not do, for a kind whose items another run can do again.</summary>
    protected virtual IEnumerable<string> FailedEntries => [];

    protected string CouldNotFinishText => Strings.Format("operations", "could_not_finish", OperationText.Name(Kind));
    protected string StoppedText => Strings.Format("operations", "stopped", OperationText.Name(Kind));

    protected static string NeedAttentionText(long count) => Strings.Format("operations", "need_attention", count);

    /// <summary>Adds the items in use to an ended operation's status line, and the other items that it could not do.</summary>
    protected string WithFailures(string message)
    {
        var inUse = InUse?.Entries.Length ?? 0;
        if (inUse != 0)
        {
            message = OperationText.Join(message, InUse?.Users is { } users
                ? Strings.FormatCount("unlock", "in_use_by", inUse, users) : Strings.FormatCount("unlock", "in_use", inUse));
        }
        var others = Settled.Failed - inUse - TakenOver;
        return others > 0 ? OperationText.Join(message, NeedAttentionText(others)) : message;
    }

    /// <summary>Publishes what is still in use after a search for the programs or after a later run took items over.</summary>
    internal void PublishInUse(ItemsInUse? items)
    {
        // A search that found no program for items that Windows only denied leaves nothing to unlock.
        InUse = items is { Holders: not null, Entries.IsEmpty: true } ? null : items;
        PublishMessage();
        Notify(nameof(InUse));
    }

    protected HashSet<string> ReadLetGo() => new(_letGo, _letGo.Comparer);

    /// <summary>Takes entries out of what this run left: another run does them, or the person skipped them. The programs of the
    /// items that stay in use are unknown until the next search.</summary>
    internal void LetGo(IReadOnlySet<string> entries)
    {
        _letGo.UnionWith(entries);
        ItemsInUse? left = null;
        if (InUse is { } items && items.Asked.Any(entry => !entries.Contains(entry.Entry)))
            left = new([.. items.Asked.Where(entry => !entries.Contains(entry.Entry))]);
        PublishInUse(left);
    }

    /// <summary>Takes back entries that <see cref="LetGo"/> gave away: the person undid the skip, or the other run did not
    /// reach them.</summary>
    internal void TakeBack(IEnumerable<string> entries)
    {
        var back = entries.Where(_letGo.Remove).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ImmutableArray<BlockedEntry> asked = [.. InUse?.Asked ?? [], .. Blocked.Where(entry => back.Contains(entry.Entry))];
        PublishInUse(asked.IsEmpty ? null : new(asked));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal abstract Task ObserveAsync(CancellationToken token);
    internal abstract Task<TakenEntries?> DetachTakenAsync();

    /// <summary>Gives up items that a Copy, Move or Delete left, so the next session does not offer to continue them.</summary>
    internal virtual void Release(FileOperations session, IEnumerable<string> sources) { }

    internal async Task StopAsync()
    {
        if (CanAct && !HasEnded)
        {
            SetCanAct(false);
            await stop();
        }
    }

    internal void PublishTurn(OperationTurn? turn)
    {
        if (!HasEnded && Turn != turn)
        {
            Turn = turn;
            if (turn is { Drives.IsDefaultOrEmpty: false } placed)
                Drives = placed.Drives;
            PublishMessage();
            OnTurnChanged();
            Notify(nameof(Turn));
        }
    }

    protected virtual void OnTurnChanged() { }

    protected async Task ObserveAsync<TProgress, TReport>(Operation<TProgress, TReport> operation,
        Action<TProgress> publish, Action<TReport> complete, CancellationToken token) where TProgress : struct
    {
        try
        {
            var snapshot = await Task.Run(operation.ReadProgress, token);
            while (!snapshot.Ended && !token.IsCancellationRequested)
            {
                publish(snapshot.Progress);
                var observed = snapshot;
                snapshot = await Task.Run(async () =>
                {
                    await operation.WaitForProgressAsync(observed, token).ConfigureAwait(false);
                    await Task.Delay(ProgressIntervalMilliseconds, token).ConfigureAwait(false);
                    return operation.ReadProgress();
                }, token);
            }

            var report = await operation.Completion.WaitAsync(token);
            if (!token.IsCancellationRequested)
            {
                publish(snapshot.Progress);
                complete(report);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch
        {
            if (!token.IsCancellationRequested)
                End();
            throw;
        }
    }

    /// <summary>Runs when <see cref="IsAdvancing"/> changed, before the status line is worded again.</summary>
    protected virtual void OnAdvancingChanged() { }

    protected virtual void OnEnded() { }

    protected void End()
    {
        var amount = Overall;
        // The last progress is published before the end, so this is the engine's final count.
        var reached = Amount;
        HasEnded = true;
        ReportLines = OperationText.Report(this);
        ImmutableArray<BlockedEntry> blocked = [.. Blocked.Where(entry => !_letGo.Contains(entry.Entry))];
        InUse = blocked.IsEmpty ? null : new(blocked);
        var ended = ReadEndedState();
        _endedState = ended == OperationState.Finished && ReportLines.Count != 0 ? OperationState.Issues : ended;
        // An operation that finished without a report line did all there was, also where its estimate was higher.
        _endedAmount = _endedState == OperationState.Finished && reached is { } all ? all with { Done = all.Total } : reached;
        var wasQueued = Turn is not null;
        Turn = null;
        PublishMessage();
        SetCanAct(true);
        if (wasQueued)
            Notify(nameof(Turn));
        NotifyProgress(amount);
        Notify(nameof(Action));
        OnEnded();
    }

    /// <summary>
    /// Reads <see cref="State"/>, <see cref="IsAdvancing"/> and the status line again after one of their facts changed:
    /// the turn, Stop, the end, the progress or the questions. It announces each value that changed.
    /// </summary>
    protected void PublishMessage()
    {
        var advancing = !HasEnded && (Turn is null or { Mode: TurnMode.Running, IsPaused: false });
        var advancingChanged = advancing != IsAdvancing;
        if (advancingChanged)
        {
            IsAdvancing = advancing;
            OnAdvancingChanged();
        }
        var state = HasEnded ? _endedState : ReadState(Turn, CanAct, HasProgress, QuestionCount, Unreachable is not null || AwaitsPermission);
        var stateChanged = state != State;
        State = state;
        var previous = _message;
        var messageChanged = WordMessage() != previous;

        if (stateChanged)
            Notify(nameof(State));
        if (advancingChanged)
            Notify(nameof(IsAdvancing));
        if (messageChanged)
            Notify(nameof(Message));
    }

    /// <summary>The status of an operation that has not ended. This is the one order of precedence.</summary>
    /// <param name="canAct">False after Stop, until the operation ends.</param>
    /// <param name="isHeldUp">The operation has no turn until a drive or share is back, or until the person allows what Windows asks.</param>
    internal static OperationState ReadState(OperationTurn? turn, bool canAct, bool hasProgress, int questionCount,
        bool isHeldUp = false)
    {
        if (turn is { Mode: TurnMode.WaitingForTransfer })
            return OperationState.Waiting;
        if (!canAct || turn is { Mode: TurnMode.Stopping })
            return OperationState.Stopping;
        if (isHeldUp)
            return OperationState.Waiting;
        if (turn is { IsPaused: true })
            return OperationState.Paused;
        if (questionCount != 0)
            return OperationState.Question;
        return turn switch
        {
            { Mode: TurnMode.Waiting or TurnMode.Yielding or TurnMode.Yielded } => OperationState.Queued,
            { Mode: TurnMode.SetAside, StalledTransfer: not null } => OperationState.Waiting,
            { Mode: TurnMode.SetAside } => OperationState.Question,
            { Mode: TurnMode.Running } => OperationState.Running,
            _ => hasProgress ? OperationState.Running : OperationState.Preparing
        };
    }

    private string WordMessage()
    {
        _message = HasEnded ? Outcome : WordState();
        _messageLanguage = Strings.Language;
        return _message;
    }

    private string WordState()
    {
        var progress = ProgressText;
        var name = OperationText.Name(Kind);
        var state = State switch
        {
            OperationState.Waiting => WaitingText,
            OperationState.Stopping => Strings.Format("operations", "stopping", name),
            OperationState.Paused => Strings.Format("operations", "paused", name),
            OperationState.Queued => Strings.Format("operations", "queued", name),
            OperationState.Question => IsAdvancing ? Running : Strings.Get("operations", "waiting_for_answer"),
            OperationState.Running => Running,
            _ => Strings.Format("operations", "preparing", name)
        };
        return progress is null ? state : OperationText.Join(state, progress);
    }

    protected void Notify(string property) => PropertyChanged?.Invoke(this, new(property));

    protected void NotifyProgress(OperationAmount? previous)
    {
        var current = Overall;
        if (previous == current)
            return;
        Notify(nameof(Overall));
        if (previous?.Fraction != current?.Fraction)
            Notify(nameof(OverallFraction));
    }

    private void SetCanAct(bool value)
    {
        if (CanAct != value)
        {
            CanAct = value;
            PublishMessage();
            Notify(nameof(CanAct));
        }
    }
}

internal sealed class DeleteActivity(Operation<DeleteProgress, DeleteReport> operation)
    : OperationActivity(FileOperationKind.Delete, operation.Id, operation.StopAsync)
{
    private readonly OperationRate _rate = new(TimeProvider.System);

    internal DeleteProgress Progress { get; private set; }
    internal DeleteReport? Report { get; private set; }
    internal override bool AwaitsPermission => !HasEnded && Progress.AwaitsPermission;
    protected override OperationAmount? Amount => Progress.EstimatedItems is { } total
        ? OperationAmount.Read(ProgressUnit.Items, Progress.Items, total) : null;
    // A delete starts before its items are counted, and it counts what it removes from the start.
    internal override (ProgressUnit Unit, UInt128 Done)? Counted =>
        HasEnded ? base.Counted : (ProgressUnit.Items, (UInt128)Progress.Items);
    protected override string Running => Strings.Get("operations", "deleting");
    protected override string? ProgressText
    {
        get
        {
            if (Progress.Items == 0)
                return null;
            var count = Strings.Format("operations", "removed", Progress.Items);
            return Speed is { } speed ? OperationText.Join(count, OperationText.Speed(speed)) : count;
        }
    }
    internal override OperationSpeed? Speed => _rate.PerSecond is { } rate ? new(ProgressUnit.Items, rate) : null;
    protected override string Outcome
    {
        get
        {
            if (Report is not { } report)
                return CouldNotFinishText;
            var message = State == OperationState.Failed ? CouldNotFinishText
                : State == OperationState.Stopped ? OperationText.Join(StoppedText, Strings.Format("operations", "removed", report.Items))
                : Strings.FormatCount("operations", "deleted", Settled.Done);
            return WithFailures(message);
        }
    }
    // A finishing run counts the items that the earlier run could not do, not the emptied folders it removes with them.
    internal override (long Done, long Failed) Settled => Report is not { } report ? default
        : (Finishes is { } items ? Math.Max(items - report.Issues.Count, 0) : (long)report.Items, report.Issues.Count);
    protected override ImmutableArray<BlockedEntry> Blocked => Report?.Blocked ?? [];
    protected override IEnumerable<string> FailedEntries => Report?.Issues.Select(static issue => issue.Path) ?? [];
    protected override bool HasDetails => Report is { } report && (report.Failure is not null || report.Issues.Count != 0);

    internal override void Release(FileOperations session, IEnumerable<string> sources)
    {
        if (Report is { } report)
            session.Release(report, sources);
    }

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

    protected override OperationState ReadEndedState() => Report switch
    {
        null or { Failure: not null } => OperationState.Failed,
        { Stopped: true } => OperationState.Stopped,
        _ => OperationState.Finished
    };

    protected override void OnAdvancingChanged()
    {
        if (!IsAdvancing)
            _rate.Reset();
    }

    private void Publish(DeleteProgress progress)
    {
        if (Progress == progress)
            return;
        var amount = Overall;
        var itemsChanged = Progress.Items != progress.Items;
        var permissionChanged = Progress.AwaitsPermission != progress.AwaitsPermission;
        Progress = progress;
        if (permissionChanged)
            PublishMessage();
        if (itemsChanged)
        {
            if (IsAdvancing)
                _rate.Observe(progress.Items);
            PublishMessage();
        }
        NotifyProgress(amount);
        Notify(nameof(Progress));
    }

    private void Complete(DeleteReport report)
    {
        Report = report;
        End();
    }
}

internal sealed class RenameActivity(Operation<RenameProgress, RenameReport> operation)
    : OperationActivity(FileOperationKind.Rename, operation.Id, operation.StopAsync)
{
    internal RenameProgress Progress { get; private set; }
    internal RenameReport? Report { get; private set; }
    protected override OperationAmount? Amount =>
        OperationAmount.Read(ProgressUnit.Items, (UInt128)Progress.Done, (UInt128)Progress.Total);
    protected override string Running => Strings.Get("operations", "renaming");
    protected override string? ProgressText =>
        Progress.Total == 0 ? null : Strings.Format("operations", "done_of_total", Progress.Done, Progress.Total);
    protected override string Outcome
    {
        get
        {
            if (State == OperationState.Failed || Report is not { } report)
                return CouldNotFinishText;
            var renamed = report.Outcomes.Count(static result => result is RenameOutcome.Renamed);
            var message = State == OperationState.Stopped
                ? OperationText.Join(StoppedText, Strings.Format("operations", "renamed", renamed))
                : Strings.FormatCount("operations", "renamed_items", renamed);
            return NeedAttention(report) is var failed and not 0 ? OperationText.Join(message, NeedAttentionText(failed)) : message;
        }
    }
    protected override bool HasDetails => Report is { } report && (report.RecoveryFailure is not null || NeedAttention(report) != 0);

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

    /// <summary>A Rename without an outcome for any entry could not write its recovery record, so it started nothing. A
    /// failure to remove the record at the end leaves the entries renamed.</summary>
    internal static OperationState ReadEndedState(RenameReport? report) => report switch
    {
        null or { RecoveryFailure: not null, Outcomes.IsEmpty: true } => OperationState.Failed,
        { Stopped: true } => OperationState.Stopped,
        _ => OperationState.Finished
    };

    protected override OperationState ReadEndedState() => ReadEndedState(Report);

    private static int NeedAttention(RenameReport report) =>
        report.Outcomes.Count(static result => result is RenameOutcome.Failed or RenameOutcome.Duplicate);

    private void Publish(RenameProgress progress)
    {
        if (Progress == progress)
            return;
        var amount = Overall;
        Progress = progress;
        PublishMessage();
        NotifyProgress(amount);
        Notify(nameof(Progress));
    }

    private void Complete(RenameReport report)
    {
        Report = report;
        End();
    }
}

internal sealed class AttributeActivity(Operation<AttributeProgress, AttributeReport> operation)
    : OperationActivity(FileOperationKind.Attributes, operation.Id, operation.StopAsync)
{
    internal AttributeProgress Progress { get; private set; }
    internal AttributeReport? Report { get; private set; }
    protected override OperationAmount? Amount => Progress.EstimatedItems is { } total
        ? OperationAmount.Read(ProgressUnit.Items, (UInt128)Progress.Items, total) : null;
    protected override string Running => Strings.Get("operations", "changing_attributes");
    /// <summary>The count changed, and the percent once the total is known.</summary>
    protected override string? ProgressText
    {
        get
        {
            if (Progress.Items == 0)
                return null;
            var count = Strings.Format("operations", "changed", Progress.Items);
            return Overall is { } amount
                ? OperationText.Join(count, Strings.Format("status", "percent", Math.Floor(amount.Fraction * 100))) : count;
        }
    }
    protected override string Outcome
    {
        get
        {
            if (Report is not { } report)
                return CouldNotFinishText;
            var message = State == OperationState.Stopped
                ? OperationText.Join(StoppedText, Strings.Format("operations", "changed", report.Items))
                : Strings.FormatCount("operations", "changed_attributes", report.Items);
            return report.Issues.IsEmpty ? message : OperationText.Join(message, NeedAttentionText(report.Issues.Length));
        }
    }
    protected override bool HasDetails => Report is { Issues.IsEmpty: false };

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

    protected override OperationState ReadEndedState() => Report switch
    {
        null => OperationState.Failed,
        { Stopped: true } => OperationState.Stopped,
        _ => OperationState.Finished
    };

    private void Publish(AttributeProgress progress)
    {
        if (Progress == progress)
            return;
        var amount = Overall;
        Progress = progress;
        PublishMessage();
        NotifyProgress(amount);
        Notify(nameof(Progress));
    }

    private void Complete(AttributeReport report)
    {
        Report = report;
        End();
    }
}

/// <remarks>The files are counted as they are read, so no total is known before the end.</remarks>
internal sealed class ChecksumCreateActivity(Operation<ChecksumProgress, ChecksumCreateReport> operation)
    : OperationActivity(FileOperationKind.Checksums, operation.Id, operation.StopAsync)
{
    internal ChecksumProgress Progress { get; private set; }
    internal ChecksumCreateReport? Report { get; private set; }
    protected override OperationAmount? Amount => null;
    protected override string Running => Strings.Get("operations", "creating_checksums");
    protected override string? ProgressText => Progress.Files == 0 ? null
        : OperationText.Join(Strings.Format("operations", "files_read", Progress.Files), ByteSize.Format(Progress.Bytes));
    protected override string Outcome
    {
        get
        {
            if (Report is not { } report)
                return CouldNotFinishText;
            var written = report.Outputs.Count(static output => output.Write is ChecksumWrite.Written);
            var message = State == OperationState.Stopped
                ? OperationText.Join(StoppedText, Strings.Format("operations", "files_read", report.Files))
                : written == 0 ? Strings.Get("operations", "no_checksum_file_written")
                : Strings.FormatCount("operations", "created_checksums", written, Strings.FormatCount("operations", "files", report.Files));
            return NeedAttention(report) is var attention and not 0 ? OperationText.Join(message, NeedAttentionText(attention)) : message;
        }
    }
    protected override bool HasDetails => Report is { } report && NeedAttention(report) != 0;

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

    protected override OperationState ReadEndedState() => Report switch
    {
        null => OperationState.Failed,
        { Stopped: true } => OperationState.Stopped,
        _ => OperationState.Finished
    };

    private static int NeedAttention(ChecksumCreateReport report) =>
        report.Issues.Length + report.Outputs.Count(static output => output.Write is not ChecksumWrite.Written);

    private void Publish(ChecksumProgress progress)
    {
        if (Progress == progress)
            return;
        Progress = progress;
        PublishMessage();
        Notify(nameof(Progress));
    }

    private void Complete(ChecksumCreateReport report)
    {
        Report = report;
        End();
    }
}

/// <summary>A Verify checksums operation. Its outcomes arrive while it runs, so the totals grow with them.</summary>
internal sealed class ChecksumVerifyActivity(Operation<ChecksumProgress, ChecksumVerifyReport> operation)
    : OperationActivity(FileOperationKind.Checksums, operation.Id, operation.StopAsync)
{
    private readonly ChecksumTally _tally = new();

    internal ChecksumProgress Progress { get; private set; }
    internal ChecksumVerifyReport? Report { get; private set; }
    protected override OperationAmount? Amount => null;
    protected override string Running => Strings.Get("operations", "verifying_checksums");
    protected override string? ProgressText => _tally.Count == 0 ? null : _tally.ToString();
    protected override string Outcome
    {
        get
        {
            if (Report is not { } report)
                return CouldNotFinishText;
            var totals = _tally.ToString();
            return State == OperationState.Stopped ? totals.Length == 0 ? Strings.Get("operations", "verify_stopped")
                    : OperationText.Join(Strings.Get("operations", "verify_stopped"), totals)
                : _tally.Count == 0 ? Strings.Get("operations", "no_files_listed")
                : _tally.Problems == 0 ? Strings.Format("operations", "all_match", _tally.Count)
                : OperationText.Join(Strings.Format("operations", "verified", _tally.Count), totals);
        }
    }
    protected override bool HasDetails => Report is { } report && report.Matched != report.Checks.Length;

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

    protected override OperationState ReadEndedState() => Report switch
    {
        null => OperationState.Failed,
        { Stopped: true } => OperationState.Stopped,
        _ => OperationState.Finished
    };

    private void Count(IReadOnlyList<ChecksumCheck> checks)
    {
        for (var index = _tally.Count; index < checks.Count; index++)
            _tally.Add(ChecksumRow.StateOf(checks[index].Outcome));
    }

    private void Publish(ChecksumProgress progress)
    {
        if (Progress == progress)
            return;
        Count(progress.Checks);
        Progress = progress;
        PublishMessage();
        Notify(nameof(Progress));
    }

    private void Complete(ChecksumVerifyReport report)
    {
        Count(report.Checks);
        Report = report;
        End();
    }
}

internal sealed class TransferActivity(TransferRun operation, FileOperationKind kind,
    TransferDestination destination)
    : OperationActivity(kind, operation.Id, operation.StopAsync)
{
    private readonly OperationRate _rate = new(TimeProvider.System);
    private int _failed;

    internal TransferProgress Progress { get; private set; }
    internal TransferReport? Report { get; private set; }
    internal TransferFileProgress? CurrentFile => HasEnded ? null : Progress.CurrentFile;
    internal override string? Unreachable => HasEnded ? null : Progress.Unreachable;
    internal override bool AwaitsPermission => !HasEnded && Progress.AwaitsPermission;
    protected override OperationAmount? Amount => ReadAmount(Progress);
    internal override ImmutableDictionary<TransferQuestionId, TransferQuestion> Questions => HasEnded
        ? ImmutableDictionary<TransferQuestionId, TransferQuestion>.Empty : Progress.Questions;
    internal MirrorQuestion? MirrorQuestion => HasEnded ? null : Progress.MirrorQuestion;
    internal override int QuestionCount => base.QuestionCount + (MirrorQuestion is null ? 0 : 1);
    internal override long ItemsDone => Progress.Counts.Completed + Progress.Counts.AlreadyCurrent;
    internal override ImmutableList<string> Handled => Progress.Handled;

    /// <summary>The items that the transfer could not do so far, in the order it met them.</summary>
    internal ImmutableList<TransferFailure> Failures => Progress.Failures;

    /// <summary>The rule, the filter and the cost that the transfer started with; null when they are not known, as for one that
    /// was continued.</summary>
    internal TransferTerms? Terms { get; init; }

    /// <summary>The operation has not started yet, so <see cref="Operations.EditAsync"/> can change it.</summary>
    internal bool CanEdit => Terms is { Asked: not null } && CanAct && Turn is { Mode: TurnMode.Waiting };

    /// <summary>Whether <see cref="Retry"/> can do items of this run again. The engine knows it once the run has reached its
    /// destination; the value changes only on the UI thread, where <see cref="Problems"/> counts with it.</summary>
    internal bool CanRetry { get; private set; }

    protected override void OnTurnChanged() => ReadCanRetry();

    private void ReadCanRetry()
    {
        if (CanRetry == operation.CanRetry)
            return;
        CanRetry = true;
        Notify(nameof(CanRetry));
    }

    /// <summary>The run with the files that the person can still retry or skip.</summary>
    internal LeftFiles Left
    {
        get
        {
            var gone = ReadLetGo();
            return new(operation, source => !gone.Contains(source));
        }
    }

    /// <summary>The files of this run that <paramref name="retry"/> took and may not finish.</summary>
    internal LeftFiles LeftTo(TransferActivity retry) =>
        new(operation, retry.TakenOverEntries.ToHashSet(StringComparer.OrdinalIgnoreCase).Contains) { Retry = retry.Run };

    private TransferRun Run => operation;

    /// <summary>Whether administrator rights can help with a failure of this run.</summary>
    internal bool NeedsAdministrator(TransferFailure failure) => operation.NeedsAdministrator(failure);

    /// <summary>Starts a run that does items of this one again.</summary>
    /// <param name="asAdministrator">Starts the process that does them with administrator rights; null for an ordinary run.</param>
    internal TransferActivity Retry(FileOperations session, IReadOnlyCollection<TransferItem> items, ExistingFiles? existing,
        StartAsAdministrator? asAdministrator, CancellationToken token) =>
        // A retry of a Mirror only copies.
        new(session.Retry(operation, items, token, existing, asAdministrator), Kind == FileOperationKind.Mirror ? FileOperationKind.Sync : Kind, Target)
        {
            Source = Source, Subject = Subject, Finishes = items.Count, Earlier = this,
            TakenOverEntries = [.. items.Select(static item => item.Source)],
            Terms = Terms is { } terms ? new(existing ?? terms.Rule, terms.Filter, Cost: null) : null
        };

    internal override void Release(FileOperations session, IEnumerable<string> sources) => session.Release(operation, sources);

    protected override string Running => Kind switch
    {
        FileOperationKind.Copy => Strings.Get("operations", "copying"),
        FileOperationKind.Move => Strings.Get("operations", "moving"),
        FileOperationKind.Mirror when Progress.MirrorCleanup is not null => Strings.Get("operations", "cleaning_up"),
        _ => Strings.Get("operations", "synchronizing")
    };
    protected override string? ProgressText
    {
        get
        {
            if (Progress.MirrorCleanup is { } cleanup)
            {
                return OperationText.Join(Strings.Format("operations", "checked", cleanup.Processed, cleanup.Planned),
                    Strings.Format("operations", "removed", cleanup.Removed));
            }

            var count = Progress.Counts.Completed == 0 ? null : Strings.Format("operations", "completed", Progress.Counts.Completed);
            var file = CurrentFile is { BytesVerified: not null } verifying
                ? Strings.Format("operations", "verifying_file", verifying.Name) : CurrentFile?.Name;
            var work = (file, count) switch
            {
                ({ } name, { } completed) => OperationText.Join(name, completed),
                ({ } name, null) => name,
                _ => count
            };
            if (Speed is not { } speed)
                return work;
            return work is null ? OperationText.Speed(speed) : OperationText.Join(work, OperationText.Speed(speed));
        }
    }
    internal override OperationSpeed? Speed => _rate.PerSecond is { } rate ? new(ProgressUnit.Bytes, rate) : null;
    internal override int FailedSoFar => _failed;
    protected override string Outcome
    {
        get
        {
            if (Report is not { } report)
                return CouldNotFinishText;
            var message = Kind == FileOperationKind.Move && State is not (OperationState.Failed or OperationState.Stopped)
                ? Strings.FormatCount("operations", "moved", Settled.Done)
                : OperationText.Join(State == OperationState.Failed ? CouldNotFinishText
                        : State == OperationState.Stopped ? StoppedText
                        : Strings.Format("operations", "finished", OperationText.Name(Kind)),
                    Strings.Format("operations", "completed", report.Counts.Completed));
            if (report.Counts.Skipped != 0)
                message = OperationText.Join(message, Strings.Format("operations", "skipped", report.Counts.Skipped));
            if (report.Counts.LeftOut != 0)
                message = OperationText.Join(message, Strings.Format("operations", "left_out_by_filter", report.Counts.LeftOut));
            if (report.ChangedAfterComparison != 0)
            {
                message = OperationText.Join(message,
                    Strings.FormatCount("operations", "changed_after_comparison", report.ChangedAfterComparison));
            }
            if (report.LeftSourceAfterComparison != 0)
            {
                message = OperationText.Join(message,
                    Strings.FormatCount("operations", "left_source_after_comparison", report.LeftSourceAfterComparison));
            }
            if (report.Mirror is { } mirror)
            {
                if (mirror.Removed != 0)
                    message = OperationText.Join(message, Strings.Format("operations", "removed", mirror.Removed));
                if (!mirror.Refusals.IsEmpty)
                    message = OperationText.Join(message, NeedAttentionText(mirror.Refusals.Length));
            }
            return Kind == FileOperationKind.Move ? WithFailures(message) : message;
        }
    }
    internal override (long Done, long Failed) Settled
    {
        get
        {
            if (Report is not { } report)
                return default;
            var failed = report.Details.Count(static item => item.HasFailed);
            return (Finishes is { } items ? Math.Max(items - failed - report.Counts.Skipped, 0) : report.Counts.Completed, failed);
        }
    }
    protected override ImmutableArray<BlockedEntry> Blocked => Report?.Blocked ?? [];
    // An answered question has not failed.
    protected override IEnumerable<string> FailedEntries =>
        Report?.Details.Where(static item => item.HasFailed).Select(static item => item.Source) ?? [];
    protected override bool HasDetails => Report is { } report &&
        (report.PreparationFailure is not null || report.DestinationFailure is not null || report.RecoveryFailure is not null ||
         report.Mirror is not null || !report.Details.IsEmpty);

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

    internal TransferDestination Target => destination;
    internal override string Destination => destination.Path;

    internal bool Affects(string folder) => StringComparer.OrdinalIgnoreCase.Equals(folder, destination.Path) ||
        destination is TransferDestination.Typed && StringComparer.OrdinalIgnoreCase.Equals(folder, Path.GetDirectoryName(destination.Path));

    internal Task<bool> AnswerAsync(TransferQuestionId question, TransferDecision decision) =>
        Task.Run(() => operation.Answer(question, decision));

    internal override Task AnswerAsync(IReadOnlyList<TransferQuestionId> questions, TransferDecision decision) =>
        Task.Run(() =>
        {
            foreach (var question in questions)
                operation.Answer(question, decision);
        });

    internal Task<bool> AnswerAsync(MirrorDecision decision) =>
        operation is MirrorOperation mirror ? Task.Run(() => mirror.Answer(decision)) : Task.FromResult(false);

    protected override OperationState ReadEndedState() =>
        Report is not { } report || report.PreparationFailure is not null || report.DestinationFailure is not null ||
        report.RecoveryFailure is not null || report.Mirror?.Failure is not null ? OperationState.Failed
        : report.Stopped ? OperationState.Stopped
        : OperationState.Finished;

    protected override void OnAdvancingChanged()
    {
        if (!IsAdvancing)
            _rate.Reset();
    }

    protected override void OnEnded()
    {
        if (Progress.CurrentFile is not null)
            Notify(nameof(CurrentFile));
        if (!Progress.Questions.IsEmpty)
            Notify(nameof(Questions));
        if (Progress.MirrorQuestion is not null)
            Notify(nameof(MirrorQuestion));
    }

    private void Publish(TransferProgress progress)
    {
        if (Progress == progress)
            return;

        ReadCanRetry();
        var amount = Overall;
        var previous = Progress;
        Progress = progress;
        var previousRate = _rate.PerSecond;
        if (previous.BytesTransferred != progress.BytesTransferred && IsAdvancing)
            _rate.Observe(progress.BytesTransferred);
        var fileChanged = previous.CurrentFile != progress.CurrentFile;
        var questionsChanged = !ReferenceEquals(previous.Questions, progress.Questions);
        var mirrorQuestionChanged = previous.MirrorQuestion != progress.MirrorQuestion;
        if (questionsChanged || mirrorQuestionChanged || previous.MirrorCleanup != progress.MirrorCleanup ||
            previous.Counts.Completed != progress.Counts.Completed || previousRate != _rate.PerSecond ||
            previous.CurrentFile?.Name != progress.CurrentFile?.Name || previous.Unreachable != progress.Unreachable ||
            previous.AwaitsPermission != progress.AwaitsPermission ||
            (previous.CurrentFile?.BytesVerified is null) != (progress.CurrentFile?.BytesVerified is null))
            PublishMessage();
        if (fileChanged)
            Notify(nameof(CurrentFile));
        NotifyProgress(amount);
        if (questionsChanged)
            Notify(nameof(Questions));
        if (mirrorQuestionChanged)
            Notify(nameof(MirrorQuestion));
        if (!ReferenceEquals(previous.Failures, progress.Failures))
        {
            CountFailed(previous.Failures);
            Notify(nameof(Failures));
        }
        if (!ReferenceEquals(previous.Handled, progress.Handled))
            Notify(nameof(Handled));
        Notify(nameof(Progress));
    }

    /// <summary>Counts the new items of the list that failed. The others are files that a rule kept.</summary>
    private void CountFailed(ImmutableList<TransferFailure> before)
    {
        var items = Failures;
        var counted = before.Count;
        if (HasRestarted(before, items))
            (_failed, counted) = (0, 0);
        for (; counted < items.Count; counted++)
        {
            if (items[counted].Kept is null)
                _failed++;
        }
    }

    /// <summary>Whether the list is a new one, because a copy that waited for a drive starts its list again.</summary>
    internal static bool HasRestarted(ImmutableList<TransferFailure> before, ImmutableList<TransferFailure> items) =>
        !before.IsEmpty && (items.IsEmpty || !ReferenceEquals(before[0], items[0]));

    private OperationAmount? ReadAmount(TransferProgress progress)
    {
        var counts = progress.Counts;
        var settled = (UInt128)(ulong)counts.Completed + (ulong)counts.AlreadyCurrent + (ulong)counts.Skipped;
        if (Kind == FileOperationKind.Mirror)
        {
            return progress.MirrorCleanup is { } cleanup
                ? OperationAmount.Read(ProgressUnit.Items, settled + (ulong)cleanup.Processed, settled + (ulong)cleanup.Planned)
                : null;
        }

        if (progress.Estimate is not { } estimate)
            return null;
        if (Kind == FileOperationKind.Sync || estimate.Bytes == 0)
            return OperationAmount.Read(ProgressUnit.Items, settled, estimate.Items);

        var bytes = (UInt128)progress.BytesSettled + progress.BytesInFlight;
        // The read-back is as much work as the copy, so the amount is the mean of the copied and the verified bytes.
        if (progress.Verifies)
            bytes = (bytes + progress.BytesVerified) / 2u;
        return OperationAmount.Read(ProgressUnit.Bytes, bytes, estimate.Bytes);
    }

    private void Complete(TransferReport report)
    {
        ReadCanRetry();
        Report = report;
        End();
    }
}

internal static class ByteSize
{
    /// <summary>Formats a byte count in binary units, such as "3.2 GiB" or "512 B".</summary>
    internal static string Format(double bytes) => bytes switch
    {
        >= 1L << 40 => Strings.Format("operations", "size_tib", bytes / (1L << 40)),
        >= 1 << 30 => Strings.Format("operations", "size_gib", bytes / (1 << 30)),
        >= 1 << 20 => Strings.Format("operations", "size_mib", bytes / (1 << 20)),
        >= 1 << 10 => Strings.Format("operations", "size_kib", bytes / (1 << 10)),
        _ => Strings.Format("operations", "size_bytes", bytes)
    };

    /// <returns>The entries' known total size and how many sizes are unknown, as "12.4 MiB, 1 size unknown"; null when there is no entry.</returns>
    internal static string? Total(int entries, int unknownSizes, ulong bytes)
    {
        if (entries == 0)
            return null;
        if (unknownSizes == 0)
            return Format(bytes);
        return entries > unknownSizes
            ? Strings.FormatCount("search", "size_and_unknown", unknownSizes, Format(bytes))
            : Strings.FormatCount("search", "size_unknown", unknownSizes);
    }
}

internal sealed class OperationRate(TimeProvider clock)
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private (ulong Total, long Timestamp)? _sample;

    internal double? PerSecond { get; private set; }

    internal void Observe(ulong total)
    {
        var now = clock.GetTimestamp();
        if (_sample is not { } previous)
        {
            _sample = (total, now);
            return;
        }

        var elapsed = clock.GetElapsedTime(previous.Timestamp, now);
        if (elapsed < Interval)
            return;

        PerSecond = (total - previous.Total) / elapsed.TotalSeconds;
        _sample = (total, now);
    }

    internal void Reset()
    {
        _sample = null;
        PerSecond = null;
    }
}
