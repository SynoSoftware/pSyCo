using System.Collections.Immutable;
using Syno.Files;

namespace Syno.SyCo.ViewModels;

/// <summary>An Unpack: entries of one or more archives copied out, each into its folder. It asks about files of the same
/// name as Copy does.</summary>
/// <remarks>Each archive is read in one forward pass, so no total is known before the end.</remarks>
internal sealed class ExtractActivity(ExtractRun operation, string destination)
    : OperationActivity(FileOperationKind.Extract, operation.Id, operation.StopAsync)
{
    internal ExtractProgress Progress { get; private set; }
    /// <summary>One part for each archive, in the order they were unpacked.</summary>
    internal ImmutableArray<ExtractedArchive>? Report { get; private set; }
    internal override string Destination => destination;
    internal override ImmutableDictionary<TransferQuestionId, TransferQuestion> Questions => HasEnded
        ? ImmutableDictionary<TransferQuestionId, TransferQuestion>.Empty : Progress.Questions;
    protected override OperationAmount? Amount => null;
    protected override string Running => "Unpacking";
    protected override string? ProgressText =>
        Progress.Files == 0 && Progress.Bytes == 0 ? null : $"{Progress.Files:N0} files · {ByteSize.Format(Progress.Bytes)}";
    protected override bool HasDetails => Report is { } parts && parts.Any(static part =>
        part.Report.Failure is not null || part.Report.RecoveryFailure is not null || NeedAttention(part.Report) != 0);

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

    /// <summary>The archive could not be unpacked to its end, or its recovery record failed.</summary>
    internal static bool Failed(ExtractReport report) => report.Failure is not null || report.RecoveryFailure is not null;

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

    private void Complete(ImmutableArray<ExtractedArchive> parts)
    {
        Report = parts;
        var items = parts.SelectMany(static part => part.Report.Items).ToArray();
        var written = items.Count(static item => item.Outcome is ExtractOutcome.Written);
        var files = $"{written:N0} {(written == 1 ? "file" : "files")}";
        var failed = parts.Count(static part => Failed(part.Report));
        var message = failed == parts.Length ? $"Unpack could not finish · {files} unpacked"
            : parts.Any(static part => part.Report.Stopped) ? $"Unpack stopped · {files} unpacked"
            : $"Unpacked {files}";
        if (parts.Length > 1)
            message += failed == 0 ? $" from {parts.Length:N0} archives" : $" from {parts.Length - failed:N0} of {parts.Length:N0} archives";
        var kept = items.Count(static item => item.Outcome is ExtractOutcome.Skipped or ExtractOutcome.AlreadyCurrent);
        if (kept != 0)
            message += $" · {kept:N0} skipped";
        if (items.Count(static item => NeedsAttention(item.Outcome)) is var attention and not 0)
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

/// <summary>A Pack: the marked entries written into one new archive, or each entry into an archive of its own.</summary>
/// <remarks>The selection is read while it is written, so no total is known before the end.</remarks>
/// <param name="target">The archive, or the folder that receives the separate archives.</param>
internal sealed class PackActivity(Operation<ArchiveProgress, ImmutableArray<ArchiveCreateReport>> operation, string target)
    : OperationActivity(FileOperationKind.Pack, operation.Id, operation.StopAsync)
{
    internal ArchiveProgress Progress { get; private set; }
    /// <summary>One part for each archive, in the order they were written.</summary>
    internal ImmutableArray<ArchiveCreateReport>? Report { get; private set; }
    internal override string Destination => target;
    protected override OperationAmount? Amount => null;
    protected override string Running => "Packing";
    protected override string? ProgressText =>
        Progress.Files == 0 && Progress.Bytes == 0 ? null : $"{Progress.Files:N0} files · {ByteSize.Format(Progress.Bytes)}";
    protected override bool HasDetails => Report is { } parts &&
        parts.Any(static part => part.Result is ArchiveWrite.Failed or ArchiveWrite.NameInUse || !part.Skipped.IsEmpty);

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

    private void Complete(ImmutableArray<ArchiveCreateReport> parts)
    {
        Report = parts;
        var fileCount = parts.Sum(static part => part.Files);
        var files = $"{fileCount:N0} {(fileCount == 1 ? "file" : "files")}";
        var written = parts.Count(static part => part.Result is ArchiveWrite.Written);
        var skipped = parts.Where(static part => part.Result is ArchiveWrite.Written).Sum(static part => part.Skipped.Length);
        string message;
        if (parts is [var report])
        {
            var name = Path.GetFileName(report.Target);
            message = report.Result switch
            {
                ArchiveWrite.Written => $"Packed {files} into {name}",
                ArchiveWrite.NameInUse => $"Pack could not finish · {name} already exists",
                ArchiveWrite.Stopped => "Pack stopped · no archive was written",
                _ => "Pack could not finish · no archive was written"
            };
        }
        else
        {
            var archives = $"{written:N0} of {parts.Length:N0} archives";
            message = parts.Any(static part => part.Result is ArchiveWrite.Stopped) ? $"Pack stopped · {archives} written"
                : written == parts.Length ? $"Packed {files} into {parts.Length:N0} archives"
                : written == 0 ? "Pack could not finish · no archive was written"
                : $"Packed {files} into {archives}";
        }
        if (skipped != 0)
            message += $" · {skipped:N0} left out";
        End(message);
    }
}
