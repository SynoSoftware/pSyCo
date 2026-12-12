using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Files;

namespace Syno.SyCo.ViewModels;

internal readonly record struct OperationAmount(ProgressUnit Unit, UInt128 Done, UInt128 Total)
{
    internal double Fraction => (double)Done / (double)Total;

    internal static OperationAmount? Read(ProgressUnit unit, UInt128 done, UInt128 total) =>
        done < total ? new(unit, done, total) : null;
}

internal abstract class OperationActivity(FileOperationKind kind, OperationId id, Func<Task> stop) : INotifyPropertyChanged
{
    private const int ProgressIntervalMilliseconds = 100;
    private string _message = string.Empty;
    private string? _messageLanguage;

    internal FileOperationKind Kind { get; } = kind;
    internal OperationId Id { get; } = id;
    /// <summary>The folder the operation reads, or null where its starter did not name it.</summary>
    internal string? Source { get; init; }
    internal virtual string? Destination => null;
    internal bool HasProgress => ProgressText is not null;
    internal bool HasEnded { get; private set; }
    internal OperationTurn? Turn { get; private set; }
    internal bool IsRunning => Turn is { Mode: TurnMode.Running, IsPaused: false };
    internal OperationAmount? Overall => HasEnded ? null : Amount;
    internal double? OverallFraction => Overall?.Fraction;
    /// <summary>
    /// The status line, worded from the turn, the progress and the report. It is worded once when they change, for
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

    /// <summary>Gives every listed question the same answer in one worker call; a question already answered is skipped.</summary>
    internal virtual Task AnswerAsync(IReadOnlyList<TransferQuestionId> questions, TransferDecision decision) => Task.CompletedTask;

    protected abstract string Running { get; }
    protected abstract string? ProgressText { get; }
    /// <summary>The ended operation's result, from its report; an operation without a report could not finish.</summary>
    protected abstract string Outcome { get; }
    protected abstract bool HasDetails { get; }
    protected abstract OperationAmount? Amount { get; }

    protected string CouldNotFinishText => Strings.Format("operations", "could_not_finish", OperationText.Name(Kind));
    protected string StoppedText => Strings.Format("operations", "stopped", OperationText.Name(Kind));

    protected static string NeedAttentionText(long count) => Strings.Format("operations", "need_attention", count);

    public event PropertyChangedEventHandler? PropertyChanged;

    internal abstract Task ObserveAsync(CancellationToken token);
    internal abstract Task<TakenEntries?> DetachTakenAsync();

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
            OnTurnChanged();
            PublishMessage();
            Notify(nameof(Turn));
        }
    }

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

    protected virtual void OnTurnChanged() { }

    protected virtual void OnEnded() { }

    protected void End()
    {
        var amount = Overall;
        HasEnded = true;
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

    /// <summary>Words the status line again after its facts changed, and announces it when its text changed.</summary>
    protected void PublishMessage()
    {
        var previous = _message;
        if (WordMessage() != previous)
            Notify(nameof(Message));
    }

    private string WordMessage()
    {
        _message = HasEnded ? Outcome : State();
        _messageLanguage = Strings.Language;
        return _message;
    }

    private string State()
    {
        var progress = ProgressText;
        var name = OperationText.Name(Kind);
        var state = Turn switch
        {
            { Mode: TurnMode.WaitingForTransfer } => Strings.Get("operations", "waiting_for_transfer"),
            { Mode: TurnMode.Stopping or TurnMode.WaitingForCleanup or TurnMode.Cleaning } => Strings.Format("operations", "stopping", name),
            { IsPaused: true } => Strings.Format("operations", "paused", name),
            { Mode: TurnMode.Waiting or TurnMode.Yielding or TurnMode.Yielded } => Strings.Format("operations", "queued", name),
            { Mode: TurnMode.SetAside, StalledTransfer: not null } => Strings.Get("operations", "waiting_for_folder_access"),
            { Mode: TurnMode.SetAside } => Strings.Get("operations", "waiting_for_answer"),
            { Mode: TurnMode.Running } => Running,
            _ when progress is not null => Running,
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
    protected override OperationAmount? Amount => Progress.EstimatedItems is { } total
        ? OperationAmount.Read(ProgressUnit.Items, Progress.Items, total) : null;
    protected override string Running => Strings.Get("operations", "deleting");
    protected override string? ProgressText
    {
        get
        {
            if (Progress.Items == 0)
                return null;
            var count = Strings.Format("operations", "removed", Progress.Items);
            return _rate.PerSecond is { } rate
                ? OperationText.Join(count, Strings.Format("operations", "items_per_second", rate)) : count;
        }
    }
    protected override string Outcome
    {
        get
        {
            if (Report is not { } report)
                return CouldNotFinishText;
            var message = report.Failure is not null ? CouldNotFinishText
                : report.Stopped ? OperationText.Join(StoppedText, Strings.Format("operations", "removed", report.Items))
                : Strings.FormatCount("operations", "deleted", (long)report.Items);
            return report.Issues.Count == 0 ? message : OperationText.Join(message, NeedAttentionText(report.Issues.Count));
        }
    }
    protected override bool HasDetails => Report is { } report && (report.Failure is not null || report.Issues.Count != 0);

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

    protected override void OnTurnChanged()
    {
        if (!IsRunning)
            _rate.Reset();
    }

    protected override void OnEnded() => _rate.Reset();

    private void Publish(DeleteProgress progress)
    {
        if (Progress == progress)
            return;
        var amount = Overall;
        var itemsChanged = Progress.Items != progress.Items;
        Progress = progress;
        if (itemsChanged)
        {
            if (Turn is null || IsRunning)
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
            if (Report is not { } report)
                return CouldNotFinishText;
            var renamed = report.Outcomes.Count(static result => result is RenameOutcome.Renamed);
            var message = report.Stopped ? OperationText.Join(StoppedText, Strings.Format("operations", "renamed", renamed))
                : Strings.FormatCount("operations", "renamed_items", renamed);
            return NeedAttention(report) is var failed and not 0 ? OperationText.Join(message, NeedAttentionText(failed)) : message;
        }
    }
    protected override bool HasDetails => Report is { } report && (report.RecoveryFailure is not null || NeedAttention(report) != 0);

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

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
            return Amount is { } amount
                ? OperationText.Join(count, Strings.Format("status", "percent", Math.Floor(amount.Fraction * 100))) : count;
        }
    }
    protected override string Outcome
    {
        get
        {
            if (Report is not { } report)
                return CouldNotFinishText;
            var message = report.Stopped ? OperationText.Join(StoppedText, Strings.Format("operations", "changed", report.Items))
                : Strings.FormatCount("operations", "changed_attributes", report.Items);
            return report.Issues.IsEmpty ? message : OperationText.Join(message, NeedAttentionText(report.Issues.Length));
        }
    }
    protected override bool HasDetails => Report is { Issues.IsEmpty: false };

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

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
            var message = report.Stopped ? OperationText.Join(StoppedText, Strings.Format("operations", "files_read", report.Files))
                : written == 0 ? Strings.Get("operations", "no_checksum_file_written")
                : Strings.FormatCount("operations", "created_checksums", written, Strings.FormatCount("operations", "files", report.Files));
            return NeedAttention(report) is var attention and not 0 ? OperationText.Join(message, NeedAttentionText(attention)) : message;
        }
    }
    protected override bool HasDetails => Report is { } report && NeedAttention(report) != 0;

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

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
            return report.Stopped ? totals.Length == 0 ? Strings.Get("operations", "verify_stopped")
                    : OperationText.Join(Strings.Get("operations", "verify_stopped"), totals)
                : _tally.Count == 0 ? Strings.Get("operations", "no_files_listed")
                : _tally.Problems == 0 ? Strings.Format("operations", "all_match", _tally.Count)
                : OperationText.Join(Strings.Format("operations", "verified", _tally.Count), totals);
        }
    }
    protected override bool HasDetails => Report is { } report && report.Matched != report.Checks.Length;

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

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

    internal TransferProgress Progress { get; private set; }
    internal TransferReport? Report { get; private set; }
    internal TransferFileProgress? CurrentFile => HasEnded ? null : Progress.CurrentFile;
    protected override OperationAmount? Amount => ReadAmount(Progress);
    internal override ImmutableDictionary<TransferQuestionId, TransferQuestion> Questions => HasEnded
        ? ImmutableDictionary<TransferQuestionId, TransferQuestion>.Empty : Progress.Questions;
    internal MirrorQuestion? MirrorQuestion => HasEnded ? null : Progress.MirrorQuestion;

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
            if (_rate.PerSecond is not { } rate)
                return work;

            var speed = Strings.Format("operations", "per_second", ByteSize.Format(rate));
            return work is null ? speed : OperationText.Join(work, speed);
        }
    }
    protected override string Outcome
    {
        get
        {
            if (Report is not { } report)
                return CouldNotFinishText;
            var message = report.PreparationFailure is not null || report.RecoveryFailure is not null || report.Mirror?.Failure is not null
                ? CouldNotFinishText
                : report.Stopped ? StoppedText : Strings.Format("operations", "finished", OperationText.Name(Kind));
            message = OperationText.Join(message, Strings.Format("operations", "completed", report.Counts.Completed));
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
            return message;
        }
    }
    protected override bool HasDetails => Report is { } report &&
        (report.PreparationFailure is not null || report.RecoveryFailure is not null || report.Mirror is not null || !report.Details.IsEmpty);

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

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

    protected override void OnTurnChanged()
    {
        if (!IsRunning)
            _rate.Reset();
    }

    protected override void OnEnded()
    {
        _rate.Reset();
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

        var amount = Overall;
        var previous = Progress;
        Progress = progress;
        var previousRate = _rate.PerSecond;
        if (previous.BytesTransferred != progress.BytesTransferred && (Turn is null || IsRunning))
            _rate.Observe(progress.BytesTransferred);
        var fileChanged = previous.CurrentFile != progress.CurrentFile;
        if (previous.MirrorCleanup != progress.MirrorCleanup ||
            previous.Counts.Completed != progress.Counts.Completed || previousRate != _rate.PerSecond ||
            previous.CurrentFile?.Name != progress.CurrentFile?.Name ||
            (previous.CurrentFile?.BytesVerified is null) != (progress.CurrentFile?.BytesVerified is null))
            PublishMessage();
        if (fileChanged)
            Notify(nameof(CurrentFile));
        NotifyProgress(amount);
        if (!ReferenceEquals(previous.Questions, progress.Questions))
            Notify(nameof(Questions));
        if (previous.MirrorQuestion != progress.MirrorQuestion)
            Notify(nameof(MirrorQuestion));
        Notify(nameof(Progress));
    }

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
        Report = report;
        End();
    }
}

internal static class ByteSize
{
    /// <summary>Formats a byte count in binary units, such as "3.2 GiB" or "512 B".</summary>
    internal static string Format(double bytes) => bytes switch
    {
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
