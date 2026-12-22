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
    internal override long ItemsDone => Progress.Files;
    internal override ImmutableList<string> Handled => Progress.Handled;
    protected override OperationAmount? Amount => null;
    protected override string Running => Strings.Get("operations", "unpacking");
    protected override string? ProgressText =>
        Progress.Files == 0 && Progress.Bytes == 0 ? null : OperationText.ArchiveProgress(Progress.Files, Progress.Bytes);
    protected override bool HasDetails => Report is { } parts && parts.Any(static part =>
        part.Report.Failure is not null || part.Report.RecoveryFailure is not null || NeedAttention(part.Report) != 0);
    protected override string Outcome
    {
        get
        {
            if (Report is not { } parts)
                return CouldNotFinishText;
            var items = parts.SelectMany(static part => part.Report.Items).ToArray();
            var files = Strings.FormatCount("operations", "files", items.Count(static item => item.Outcome is ExtractOutcome.Written));
            var failed = parts.Count(static part => Failed(part.Report));
            var message = State == OperationState.Failed ? OperationText.Join(CouldNotFinishText, Strings.Format("operations", "unpacked", files))
                : State == OperationState.Stopped ? OperationText.Join(StoppedText, Strings.Format("operations", "unpacked", files))
                : Strings.Format("operations", "unpacked_files", files);
            if (parts.Length > 1)
            {
                message = failed == 0 ? Strings.Format("operations", "from_archives", message, parts.Length)
                    : Strings.Format("operations", "from_some_archives", message, parts.Length - failed, parts.Length);
            }
            var kept = items.Count(static item => item.Outcome is ExtractOutcome.Skipped or ExtractOutcome.AlreadyCurrent);
            if (kept != 0)
                message = OperationText.Join(message, Strings.Format("operations", "skipped", kept));
            if (parts.Sum(static part => part.Report.LeftOut) is var leftOut and not 0)
                message = OperationText.Join(message, Strings.Format("operations", "left_out_by_mask", leftOut));
            if (items.Count(static item => NeedsAttention(item.Outcome)) is var attention and not 0)
                message = OperationText.Join(message, NeedAttentionText(attention));
            return message;
        }
    }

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

    /// <summary>
    /// Whether the Unpack failed, stopped or finished. Of several archives, one that failed is an issue of the
    /// operation; it failed when every archive failed.
    /// </summary>
    internal static OperationState ReadEndedState(ImmutableArray<ExtractedArchive>? parts) =>
        parts is not { } archives || archives.All(static part => Failed(part.Report)) ? OperationState.Failed
        : archives.Any(static part => part.Report.Stopped) ? OperationState.Stopped
        : OperationState.Finished;

    protected override OperationState ReadEndedState() => ReadEndedState(Report);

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
        if (!ReferenceEquals(previous.Handled, progress.Handled))
            Notify(nameof(Handled));
        Notify(nameof(Progress));
    }

    private void Complete(ImmutableArray<ExtractedArchive> parts)
    {
        Report = parts;
        End();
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
    protected override string Running => Strings.Get("operations", "testing");
    protected override string? ProgressText =>
        Progress.Files == 0 && Progress.Bytes == 0 ? null : OperationText.ArchiveProgress(Progress.Files, Progress.Bytes);
    protected override bool HasDetails => Report is { } report && (report.Failure is not null || !report.Problems.IsEmpty);
    protected override string Outcome
    {
        get
        {
            if (Report is not { } report)
                return CouldNotFinishText;
            var files = Strings.FormatCount("operations", "files", report.Files);
            var message = State == OperationState.Failed ? OperationText.Join(CouldNotFinishText, Strings.Format("operations", "read", files))
                : State == OperationState.Stopped ? OperationText.Join(StoppedText, Strings.Format("operations", "read", files))
                : report.Problems.IsEmpty ? Strings.Format("operations", "no_damage", files)
                : Strings.Format("operations", "tested", files);
            if (!report.Problems.IsEmpty)
                message = OperationText.Join(message, Strings.Format("operations", "damaged", report.Problems.Length));
            // TAR stores no checksums, so a file there is only known to read to its end.
            if (report.Unchecked != 0)
                message = OperationText.Join(message, Strings.Format("operations", "without_checksum", report.Unchecked));
            return message;
        }
    }

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

    protected override OperationState ReadEndedState() => Report switch
    {
        null or { Failure: not null } => OperationState.Failed,
        { Stopped: true } => OperationState.Stopped,
        _ => OperationState.Finished
    };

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
        End();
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
    protected override string Running => Strings.Get("operations", "packing");
    protected override string? ProgressText =>
        Progress.Files == 0 && Progress.Bytes == 0 ? null : OperationText.ArchiveProgress(Progress.Files, Progress.Bytes);
    protected override bool HasDetails => Report is { } parts &&
        parts.Any(static part => part.Result is ArchiveWrite.Failed or ArchiveWrite.NameInUse || !part.Skipped.IsEmpty);
    protected override string Outcome
    {
        get
        {
            if (Report is not { } parts)
                return CouldNotFinishText;
            var files = Strings.FormatCount("operations", "files", parts.Sum(static part => part.Files));
            var written = parts.Count(static part => part.Result is ArchiveWrite.Written);
            var skipped = parts.Where(static part => part.Result is ArchiveWrite.Written).Sum(static part => part.Skipped.Length);
            var nothingWritten = OperationText.Join(CouldNotFinishText, Strings.Get("operations", "no_archive_written"));
            string message;
            if (parts is [var report])
            {
                message = State switch
                {
                    OperationState.Stopped => OperationText.Join(StoppedText, Strings.Get("operations", "no_archive_written")),
                    OperationState.Failed when report.Result is ArchiveWrite.NameInUse => OperationText.Join(CouldNotFinishText,
                        Strings.Format("operations", "already_exists", Path.GetFileName(report.Target))),
                    OperationState.Failed => nothingWritten,
                    _ => Strings.Format("operations", "packed_into", files, Path.GetFileName(report.Target))
                };
            }
            else
            {
                var archives = Strings.Format("operations", "archives_of", written, parts.Length);
                message = State == OperationState.Stopped ? OperationText.Join(StoppedText, Strings.Format("operations", "written", archives))
                    : State == OperationState.Failed ? nothingWritten
                    : written == parts.Length ? Strings.Format("operations", "packed_into_archives", files, parts.Length)
                    : Strings.Format("operations", "packed_into", files, archives);
            }
            return skipped == 0 ? message : OperationText.Join(message, Strings.Format("operations", "left_out", skipped));
        }
    }

    internal override Task ObserveAsync(CancellationToken token) => ObserveAsync(operation, Publish, Complete, token);
    internal override Task<TakenEntries?> DetachTakenAsync() => operation.DetachTakenAsync();

    /// <summary>
    /// Whether the Pack failed, stopped or finished. A stopped archive makes the operation stopped; it failed when no
    /// archive was written.
    /// </summary>
    internal static OperationState ReadEndedState(ImmutableArray<ArchiveCreateReport>? parts) =>
        parts is not { } archives ? OperationState.Failed
        : archives.Any(static part => part.Result is ArchiveWrite.Stopped) ? OperationState.Stopped
        : archives.All(static part => part.Result is not ArchiveWrite.Written) ? OperationState.Failed
        : OperationState.Finished;

    protected override OperationState ReadEndedState() => ReadEndedState(Report);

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
        End();
    }
}
