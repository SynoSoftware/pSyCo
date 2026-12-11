using System.Collections.Immutable;
using Syno.Files;

namespace Syno.SyCo.ViewModels;

/// <summary>An Unpack: entries of one archive copied out into a folder. It asks about files of the same name as Copy does.</summary>
/// <remarks>The archive is read in one forward pass, so no total is known before the end.</remarks>
internal sealed class ExtractActivity(ExtractRun operation, string destination)
    : OperationActivity(FileOperationKind.Extract, operation.Id, operation.StopAsync)
{
    internal ExtractProgress Progress { get; private set; }
    internal ExtractReport? Report { get; private set; }
    internal override string Destination => destination;
    internal override ImmutableDictionary<TransferQuestionId, TransferQuestion> Questions => HasEnded
        ? ImmutableDictionary<TransferQuestionId, TransferQuestion>.Empty : Progress.Questions;
    protected override OperationAmount? Amount => null;
    protected override string Running => "Unpacking";
    protected override string? ProgressText =>
        Progress.Files == 0 && Progress.Bytes == 0 ? null : $"{Progress.Files:N0} files · {ByteSize.Format(Progress.Bytes)}";
    protected override bool HasDetails => Report is { } report &&
        (report.Failure is not null || report.RecoveryFailure is not null || NeedAttention(report) != 0);

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

    internal override Task AnswerAsync(IReadOnlyList<TransferQuestionId> questions, TransferDecision decision) =>
        Task.Run(() =>
        {
            foreach (var question in questions)
                operation.Answer(question, decision);
        });

    /// <summary>The items the report lists: those that were not written and did not stay by the policy's choice.</summary>
    internal static bool NeedsAttention(ExtractOutcome outcome) =>
        outcome is not (ExtractOutcome.Written or ExtractOutcome.AlreadyCurrent or ExtractOutcome.Skipped);

    private static int NeedAttention(ExtractReport report) => report.Items.Count(static item => NeedsAttention(item.Outcome));

    protected override void OnEnded()
    {
        if (!Progress.Questions.IsEmpty)
            Notify(nameof(Questions));
    }

    private void Publish(ExtractProgress progress)
    {
        if (Progress == progress)
            return;
        var previous = Progress;
        Progress = progress;
        PublishMessage();
        if (!ReferenceEquals(previous.Questions, progress.Questions))
            Notify(nameof(Questions));
        Notify(nameof(Progress));
    }

    private void Complete(ExtractReport report)
    {
        Report = report;
        var written = report.Items.Count(static item => item.Outcome is ExtractOutcome.Written);
        var files = $"{written:N0} {(written == 1 ? "file" : "files")}";
        var message = report.Failure is not null || report.RecoveryFailure is not null ? $"Unpack could not finish · {files} unpacked"
            : report.Stopped ? $"Unpack stopped · {files} unpacked"
            : $"Unpacked {files}";
        var kept = report.Items.Count(static item => item.Outcome is ExtractOutcome.Skipped or ExtractOutcome.AlreadyCurrent);
        if (kept != 0)
            message += $" · {kept:N0} skipped";
        if (NeedAttention(report) is var attention and not 0)
            message += $" · {attention:N0} need attention";
        End(message);
    }
}

/// <summary>A Test: every file of one archive read and checked against what the archive stores. Nothing is written.</summary>
/// <remarks>The archive is read in one forward pass, so no total is known before the end.</remarks>
internal sealed class ArchiveTestActivity(Operation<ArchiveProgress, ArchiveTestReport> operation)
    : OperationActivity(FileOperationKind.Test, operation.Id, operation.StopAsync)
{
    internal ArchiveProgress Progress { get; private set; }
    internal ArchiveTestReport? Report { get; private set; }
    protected override OperationAmount? Amount => null;
    protected override string Running => "Testing";
    protected override string? ProgressText =>
        Progress.Files == 0 && Progress.Bytes == 0 ? null : $"{Progress.Files:N0} files · {ByteSize.Format(Progress.Bytes)}";
    protected override bool HasDetails => Report is { } report && (report.Failure is not null || !report.Problems.IsEmpty);

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

    private void Publish(ArchiveProgress progress)
    {
        if (Progress == progress)
            return;
        Progress = progress;
        PublishMessage();
        Notify(nameof(Progress));
    }

    private void Complete(ArchiveTestReport report)
    {
        Report = report;
        var files = $"{report.Files:N0} {(report.Files == 1 ? "file" : "files")}";
        var message = report.Failure is not null ? $"Test could not finish · {files} read"
            : report.Stopped ? $"Test stopped · {files} read"
            : report.Problems.IsEmpty ? $"No damage found in {files}"
            : $"Tested {files}";
        if (!report.Problems.IsEmpty)
            message += $" · {report.Problems.Length:N0} damaged";
        // TAR stores no checksums, so a file there is only known to read to its end.
        if (report.Unchecked != 0)
            message += $" · {report.Unchecked:N0} without a checksum to compare";
        End(message);
    }
}

/// <summary>A Pack: the marked entries written into one new archive.</summary>
/// <remarks>The selection is read while it is written, so no total is known before the end.</remarks>
internal sealed class PackActivity(Operation<ArchiveProgress, ArchiveCreateReport> operation, string target)
    : OperationActivity(FileOperationKind.Pack, operation.Id, operation.StopAsync)
{
    internal ArchiveProgress Progress { get; private set; }
    internal ArchiveCreateReport? Report { get; private set; }
    internal override string Destination => target;
    protected override OperationAmount? Amount => null;
    protected override string Running => "Packing";
    protected override string? ProgressText =>
        Progress.Files == 0 && Progress.Bytes == 0 ? null : $"{Progress.Files:N0} files · {ByteSize.Format(Progress.Bytes)}";
    protected override bool HasDetails => Report is { } report &&
        (report.Result is ArchiveWrite.Failed or ArchiveWrite.NameInUse || !report.Skipped.IsEmpty);

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

    private void Publish(ArchiveProgress progress)
    {
        if (Progress == progress)
            return;
        Progress = progress;
        PublishMessage();
        Notify(nameof(Progress));
    }

    private void Complete(ArchiveCreateReport report)
    {
        Report = report;
        var name = Path.GetFileName(target);
        var files = $"{report.Files:N0} {(report.Files == 1 ? "file" : "files")}";
        var message = report.Result switch
        {
            ArchiveWrite.Written => $"Packed {files} into {name}",
            ArchiveWrite.NameInUse => $"Pack could not finish · {name} already exists",
            ArchiveWrite.Stopped => "Pack stopped · no archive was written",
            _ => "Pack could not finish · no archive was written"
        };
        if (report.Result is ArchiveWrite.Written && !report.Skipped.IsEmpty)
            message += $" · {report.Skipped.Length:N0} left out";
        End(message);
    }
}
