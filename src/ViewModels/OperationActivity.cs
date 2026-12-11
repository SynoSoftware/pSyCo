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
    public string Message { get; private set; } = $"Preparing {OperationText.Name(kind)}…";
    public string Action => HasEnded ? HasDetails ? "Details" : "Dismiss" : "Stop";
    public bool CanAct { get; private set; } = true;

    /// <summary>Files of the same name that wait for the person: Skip, Keep both or Replace. Copy and Unpack ask them.</summary>
    internal virtual ImmutableDictionary<TransferQuestionId, TransferQuestion> Questions =>
        ImmutableDictionary<TransferQuestionId, TransferQuestion>.Empty;

    /// <summary>Gives every listed question the same answer in one worker call; a question already answered is skipped.</summary>
    internal virtual Task AnswerAsync(IReadOnlyList<TransferQuestionId> questions, TransferDecision decision) => Task.CompletedTask;

    protected abstract string Running { get; }
    protected abstract string? ProgressText { get; }
    protected abstract bool HasDetails { get; }
    protected abstract OperationAmount? Amount { get; }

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
                End($"{OperationText.Name(Kind)} could not finish");
            throw;
        }
    }

    protected virtual void OnTurnChanged() { }

    protected virtual void OnEnded() { }

    protected void End(string message)
    {
        var amount = Overall;
        HasEnded = true;
        var wasQueued = Turn is not null;
        Turn = null;
        SetMessage(message);
        SetCanAct(true);
        if (wasQueued)
            Notify(nameof(Turn));
        NotifyProgress(amount);
        Notify(nameof(Action));
        OnEnded();
    }

    protected void PublishMessage()
    {
        var progress = ProgressText;
        var name = OperationText.Name(Kind);
        var state = Turn switch
        {
            { Mode: TurnMode.WaitingForTransfer } => "Waiting for transfer",
            { Mode: TurnMode.Stopping or TurnMode.WaitingForCleanup or TurnMode.Cleaning } => $"Stopping {name}",
            { IsPaused: true } => $"{name} paused",
            { Mode: TurnMode.Waiting or TurnMode.Yielding or TurnMode.Yielded } => $"{name} queued",
            { Mode: TurnMode.SetAside, StalledTransfer: not null } => "Waiting for folder access",
            { Mode: TurnMode.SetAside } => "Waiting for your answer",
            { Mode: TurnMode.Running } => Running,
            _ when progress is not null => Running,
            _ => $"Preparing {name}…"
        };
        SetMessage(progress is null ? state : $"{state} · {progress}");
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

    private void SetMessage(string value)
    {
        if (Message != value)
        {
            Message = value;
            Notify(nameof(Message));
        }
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
    protected override string Running => "Deleting";
    protected override string? ProgressText
    {
        get
        {
            if (Progress.Items == 0)
                return null;
            var count = $"{Progress.Items:N0} removed";
            return _rate.PerSecond is { } rate ? $"{count} · {rate:N0} items/s" : count;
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
        var message = report.Failure is not null ? "Delete could not finish"
            : report.Stopped ? $"Delete stopped · {report.Items:N0} removed"
            : $"Deleted {report.Items:N0} {(report.Items == 1 ? "item" : "items")}";
        if (report.Issues.Count != 0)
            message += $" · {report.Issues.Count:N0} need attention";
        End(message);
    }
}

internal sealed class RenameActivity(Operation<RenameProgress, RenameReport> operation)
    : OperationActivity(FileOperationKind.Rename, operation.Id, operation.StopAsync)
{
    internal RenameProgress Progress { get; private set; }
    internal RenameReport? Report { get; private set; }
    protected override OperationAmount? Amount =>
        OperationAmount.Read(ProgressUnit.Items, (UInt128)Progress.Done, (UInt128)Progress.Total);
    protected override string Running => "Renaming";
    protected override string? ProgressText => Progress.Total == 0 ? null : $"{Progress.Done:N0} of {Progress.Total:N0}";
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
        var renamed = report.Outcomes.Count(static result => result is RenameOutcome.Renamed);
        var message = report.Stopped ? $"Rename stopped · {renamed:N0} renamed"
            : $"Renamed {renamed:N0} {(renamed == 1 ? "item" : "items")}";
        if (NeedAttention(report) is var failed and not 0)
            message += $" · {failed:N0} need attention";
        End(message);
    }
}

internal sealed class AttributeActivity(Operation<AttributeProgress, AttributeReport> operation)
    : OperationActivity(FileOperationKind.Attributes, operation.Id, operation.StopAsync)
{
    internal AttributeProgress Progress { get; private set; }
    internal AttributeReport? Report { get; private set; }
    protected override OperationAmount? Amount => Progress.EstimatedItems is { } total
        ? OperationAmount.Read(ProgressUnit.Items, (UInt128)Progress.Items, (UInt128)total) : null;
    protected override string Running => "Changing attributes";
    protected override string? ProgressText => Progress.Items == 0 ? null : $"{Progress.Items:N0} changed";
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
        var message = report.Stopped ? $"Attributes stopped · {report.Items:N0} changed"
            : $"Changed attributes of {report.Items:N0} {(report.Items == 1 ? "item" : "items")}";
        if (!report.Issues.IsEmpty)
            message += $" · {report.Issues.Length:N0} need attention";
        End(message);
    }
}

/// <remarks>The files are counted as they are read, so no total is known before the end.</remarks>
internal sealed class ChecksumCreateActivity(Operation<ChecksumProgress, ChecksumCreateReport> operation)
    : OperationActivity(FileOperationKind.Checksums, operation.Id, operation.StopAsync)
{
    internal ChecksumProgress Progress { get; private set; }
    internal ChecksumCreateReport? Report { get; private set; }
    protected override OperationAmount? Amount => null;
    protected override string Running => "Creating checksums";
    protected override string? ProgressText =>
        Progress.Files == 0 ? null : $"{Progress.Files:N0} files read · {ByteSize.Format(Progress.Bytes)}";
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
        var written = report.Outputs.Count(static output => output.Write is ChecksumWrite.Written);
        var message = report.Stopped ? $"Checksums stopped · {report.Files:N0} files read"
            : written == 0 ? "No checksum file was written"
            : $"Created {(written == 1 ? "1 checksum file" : $"{written:N0} checksum files")} for {report.Files:N0} {(report.Files == 1 ? "file" : "files")}";
        if (NeedAttention(report) is var attention and not 0)
            message += $" · {attention:N0} need attention";
        End(message);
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
    protected override string Running => "Verifying checksums";
    protected override string? ProgressText => _tally.Count == 0 ? null : _tally.ToString();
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
        var totals = _tally.ToString();
        var message = report.Stopped ? (totals.Length == 0 ? "Verify stopped" : $"Verify stopped · {totals}")
            : _tally.Count == 0 ? "The checksum file lists no files"
            : _tally.Problems == 0 ? $"All {_tally.Count:N0} files match"
            : $"Verified {_tally.Count:N0} files · {totals}";
        End(message);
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
        FileOperationKind.Copy => "Copying",
        FileOperationKind.Move => "Moving",
        FileOperationKind.Mirror when Progress.MirrorCleanup is not null => "Cleaning up",
        _ => "Synchronizing"
    };
    protected override string? ProgressText
    {
        get
        {
            if (Progress.MirrorCleanup is { } cleanup)
                return $"{cleanup.Processed:N0} of {cleanup.Planned:N0} checked · {cleanup.Removed:N0} removed";

            var count = Progress.Counts.Completed == 0 ? null : $"{Progress.Counts.Completed:N0} completed";
            var file = CurrentFile is { BytesVerified: not null } verifying ? $"Verifying {verifying.Name}" : CurrentFile?.Name;
            var work = (file, count) switch
            {
                ({ } name, { } completed) => $"{name} · {completed}",
                ({ } name, null) => name,
                _ => count
            };
            if (_rate.PerSecond is not { } rate)
                return work;

            var speed = $"{ByteSize.Format(rate)}/s";
            return work is null ? speed : $"{work} · {speed}";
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
        var message = report.PreparationFailure is not null || report.RecoveryFailure is not null || report.Mirror?.Failure is not null
            ? $"{Kind} could not finish"
            : report.Stopped ? $"{Kind} stopped" : $"{Kind} finished";
        message += $" · {report.Counts.Completed:N0} completed";
        if (report.Counts.Skipped != 0)
            message += $" · {report.Counts.Skipped:N0} skipped";
        if (report.Counts.LeftOut != 0)
            message += $" · {report.Counts.LeftOut:N0} left out by the filter";
        if (report.ChangedAfterComparison != 0)
            message += report.ChangedAfterComparison == 1 ? " · 1 item changed after the comparison and was compared again"
                : $" · {report.ChangedAfterComparison:N0} items changed after the comparison and were compared again";
        if (report.Mirror is { } mirror)
        {
            if (mirror.Removed != 0)
                message += $" · {mirror.Removed:N0} removed";
            if (!mirror.Refusals.IsEmpty)
                message += $" · {mirror.Refusals.Length:N0} need attention";
        }
        End(message);
    }
}

internal static class ByteSize
{
    /// <summary>Formats a byte count in binary units, such as "3.2 GiB" or "512 B".</summary>
    internal static string Format(double bytes) => bytes switch
    {
        >= 1 << 30 => $"{bytes / (1 << 30):N1} GiB",
        >= 1 << 20 => $"{bytes / (1 << 20):N1} MiB",
        >= 1 << 10 => $"{bytes / (1 << 10):N1} KiB",
        _ => $"{bytes:N0} B"
    };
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
