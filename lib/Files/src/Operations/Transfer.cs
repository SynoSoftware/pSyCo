using System.Collections.Immutable;
using System.Threading.Channels;

namespace Syno.Files;

public enum TransferDecision { Skip, KeepBoth, Replace }

public readonly record struct TransferQuestionId(long Value);

public sealed record TransferQuestion(TransferQuestionId QuestionId, string Source, string Destination, TransferConflict Reason,
    bool CanReplace)
{
    public FileAttributes ProtectedAttributes { get; init; }

    /// <summary>The source file as the transfer read it.</summary>
    public FileVersion SourceVersion { get; init; }

    /// <summary>The file that has the name at the destination, as the transfer read it; null when it read none.</summary>
    public FileVersion? ExistingVersion { get; init; }
}

/// <param name="Size">Null when it is not known.</param>
/// <param name="Modified">Null when it is not known.</param>
public readonly record struct FileVersion(long? Size, DateTimeOffset? Modified);

/// <summary>Why a transfer did not do an item, as far as it decides what a person can do about it.</summary>
public enum TransferFailureReason { InUse, AccessDenied, KeptNewer, KeptSameDate, Unreadable, TooLarge, NotFound, Other }

/// <summary>An item that a transfer could not do, or that it left because the file at the destination is not older.</summary>
/// <param name="Size">The file's size; null for a folder and when it is not known.</param>
public sealed record TransferFailure(TransferItem Item, long? Size)
{
    public TransferFailureReason Reason { get; } = ReasonOf(Item);

    /// <summary>The file at the destination that stayed because it is not older; null for an item that failed.</summary>
    public KeptFile? Kept => KeptBy(Item);

    /// <summary>Whether another try can end differently without a change to the item's name, size or place.</summary>
    public bool CanRetry { get; } = KeptBy(Item) is null && OutcomeOf(Item) is not (EntryEditOutcome.InvalidName or EntryEditOutcome.UnsupportedEntry or
        EntryEditOutcome.DestinationInsideSource or EntryEditOutcome.OutsideBase) && ReasonOf(OutcomeOf(Item)) != TransferFailureReason.TooLarge;

    /// <summary>What Windows refused, for <see cref="FileOperations.FindHoldersAsync"/>; null when no program can have caused
    /// the failure.</summary>
    public BlockedEntry? Blocked { get; } = OutcomeOf(Item) is { } outcome ? BlockedEntry.From(Item.Source, outcome) : null;

    /// <summary>Whether Windows denied the item, so administrator rights can help.</summary>
    internal bool IsDenied { get; } = Denied(OutcomeOf(Item));

    /// <summary>What Windows denied; null when it does not say whether it was the source or the destination.</summary>
    internal string? DeniedPath => OutcomeOf(Item) switch
    {
        EntryEditOutcome.Refused refused => refused.Path,
        EntryEditOutcome.ReplacementIncomplete { Failure: EntryEditOutcome.Refused refused } => refused.Path,
        _ => null
    };

    private static bool Denied(EntryEditOutcome? outcome)
    {
        const int accessDenied = 5;
        const int privilegeNotHeld = 1314;
        const int accessDeniedResult = unchecked((int)0x80070005);
        const int privilegeNotHeldResult = unchecked((int)0x80070522);
        return outcome switch
        {
            EntryEditOutcome.ReplacementIncomplete incomplete => Denied(incomplete.Failure),
            EntryEditOutcome.Refused refused => refused.WindowsError is accessDenied or privilegeNotHeld,
            EntryEditOutcome.CopyFailed failed => failed.HResult is accessDeniedResult or privilegeNotHeldResult,
            _ => false
        };
    }

    /// <returns>Null when the transfer did the item, when the item is a folder that only holds others that failed, or when a
    /// Stop interrupted its copy.</returns>
    internal static TransferFailure? From(TransferItem item, long? size) => item switch
    {
        TransferItem.InterruptedOutput { Failure: { } failure } partial =>
            new(new TransferItem.Edit(item.Source, failure) { Leftover = partial.Identity }, size),
        TransferItem.Edit { Outcome: EntryEditOutcome.Interrupted or
            EntryEditOutcome.ReplacementIncomplete { Failure: EntryEditOutcome.Interrupted } } => null,
        TransferItem.Copied { RemovalFailure: EntryEditOutcome.Interrupted } => null,
        { HasFailed: true } or TransferItem.Kept { Existing: not null } => new(item, size),
        _ => null
    };

    private static KeptFile? KeptBy(TransferItem item) => (item as TransferItem.Kept)?.Existing;

    private static EntryEditOutcome? OutcomeOf(TransferItem item) => item switch
    {
        TransferItem.Edit edit => edit.Outcome,
        TransferItem.Copied copied => copied.RemovalFailure,
        _ => null
    };

    public static TransferFailureReason ReasonOf(TransferItem item)
    {
        if (KeptBy(item) is { } kept)
            return kept.IsSameDate ? TransferFailureReason.KeptSameDate : TransferFailureReason.KeptNewer;
        var outcome = OutcomeOf(item);
        var reason = ReasonOf(outcome);
        // The item is there when it is the destination that Windows did not find.
        return reason == TransferFailureReason.NotFound && outcome is EntryEditOutcome.Refused { Path: var missing } &&
            !UsedFiles.IsAtOrBelow(item.Source, missing.TrimEnd(Path.DirectorySeparatorChar)) && !UsedFiles.IsAtOrBelow(missing, item.Source)
                ? TransferFailureReason.Other : reason;
    }

    public static TransferFailureReason ReasonOf(EntryEditOutcome? outcome) => outcome switch
    {
        EntryEditOutcome.ReplacementIncomplete incomplete => ReasonOf(incomplete.Failure),
        EntryEditOutcome.UnresolvedPath => TransferFailureReason.NotFound,
        EntryEditOutcome.Refused refused => ReasonOf(refused.WindowsError),
        EntryEditOutcome.CopyFailed failed => ReasonOf(failed.HResult),
        _ => TransferFailureReason.Other
    };

    /// <param name="windowsError">A Windows error code, or the HRESULT that holds one.</param>
    public static TransferFailureReason ReasonOf(int windowsError) => windowsError switch
    {
        _ when (windowsError & 0xFFFF0000) == 0x80070000 => ReasonOf(windowsError & 0xFFFF),
        _ when BlockedEntry.From(string.Empty, string.Empty, windowsError) is { } blocked =>
            blocked.IsInUse ? TransferFailureReason.InUse : TransferFailureReason.AccessDenied,
        // ERROR_CRC, ERROR_SEEK, ERROR_SECTOR_NOT_FOUND, ERROR_READ_FAULT, ERROR_IO_DEVICE and ERROR_FILE_CORRUPT.
        23 or 25 or 27 or 30 or 1117 or 1392 => TransferFailureReason.Unreadable,
        // ERROR_FILE_TOO_LARGE.
        223 => TransferFailureReason.TooLarge,
        2 or 3 => TransferFailureReason.NotFound,
        _ => TransferFailureReason.Other
    };
}

/// <summary>Observes a transfer and accepts answers to its file placement questions.</summary>
public class TransferRun : Operation<TransferProgress, TransferReport>
{
    private readonly TransferAnswers _answers;
    private readonly Lock _gate = new();
    // The entries that nobody needs from this run any more: another run took them over, or the person skipped them.
    private readonly HashSet<string> _released = new(StringComparer.OrdinalIgnoreCase);
    // The entries of the source folders that the run could not use, which its recovery record does not name.
    private readonly HashSet<string> _unrecorded = new(StringComparer.OrdinalIgnoreCase);
    private TransferReport? _ended;
    private volatile AcceptedTransfer? _accepted;

    /// <summary>What a Copy or Move runs with; null until it has reached its destination or listed the entries that it could not
    /// start. A Sync or Mirror has it once it ended with entries that a Copy can still do.</summary>
    internal AcceptedTransfer? Accepted { get => _accepted; set => _accepted = value; }

    /// <summary>Whether <see cref="FileOperations.Retry"/> can run entries of this transfer again.</summary>
    public bool CanRetry => _accepted is not null;

    /// <summary>Whether a <see cref="FileOperations.Retry"/> as administrator can help with a failure of this run.</summary>
    public bool NeedsAdministrator(TransferFailure failure) => failure is { IsDenied: true, CanRetry: true } && _accepted is { IsLedByOthers: false } accepted &&
        Administrator.CanAsk && (failure.DeniedPath is { } denied ? Administrator.Reaches(denied)
            : Administrator.Reaches(failure.Item.Source) || Administrator.Reaches(accepted.Destination));

    /// <summary>The earlier run whose recovery record says what is left of this one, which writes none; null for every other run.</summary>
    internal TransferRun? RecordOwner { get; init; }

    /// <returns>The recovery record of this run when nothing in it is needed any more; otherwise null.</returns>
    internal Guid? Release(IEnumerable<string> sources)
    {
        if (RecordOwner is { } owner)
            return owner.Release(sources);
        lock (_gate)
        {
            _released.UnionWith(sources);
            return TakeUnneededRecord();
        }
    }

    /// <inheritdoc cref="Release"/>
    internal Guid? End(TransferReport report)
    {
        lock (_gate)
        {
            _ended = report;
            return TakeUnneededRecord();
        }
    }

    internal void NoteUnrecorded(IEnumerable<string> sources)
    {
        lock (_gate)
            _unrecorded.UnionWith(sources);
    }

    /// <summary>Whether the next session offers to continue this run, and then lists the file again.</summary>
    internal bool Records(string source)
    {
        if (RecordOwner is { } owner)
            return owner.Records(source);
        lock (_gate)
            return (_ended is { } report ? report.RecoveryId is not null : HasRecoveryRecord) && !_unrecorded.Contains(source);
    }

    private Guid? TakeUnneededRecord()
    {
        if (_released.Count == 0 || _ended is not { RecoveryId: { } record } report || !report.IsCoveredBy(new EntryPaths(_released)))
            return null;
        _ended = report with { RecoveryId = null };
        return record;
    }

    internal TransferRun(TransferAnswers answers,
        Func<Operation<TransferProgress, TransferReport>, CancellationToken, Task<TransferReport>> run,
        CancellationToken token, CancellationToken laneToken) : base(run, token, laneToken) => _answers = answers;

    /// <remarks>An accepted answer is applied by the worker. Its outcome appears in the report.</remarks>
    public bool Answer(TransferQuestionId question, TransferDecision decision) => _answers.Answer(this, question, decision);
}

internal readonly record struct TransferAnswer(TransferQuestionId QuestionId, TransferDecision Decision);

/// <summary>Progress that publishes file placement questions: Copy's and copy out's.</summary>
internal interface IQuestionProgress<TSelf> where TSelf : struct
{
    ImmutableDictionary<TransferQuestionId, TransferQuestion> Questions { get; }
    TSelf WithQuestions(ImmutableDictionary<TransferQuestionId, TransferQuestion>? pending);
}

internal sealed class TransferAnswers
{
    private readonly Lock _gate = new();
    private readonly Channel<TransferAnswer> _answers =
        Channel.CreateUnbounded<TransferAnswer>(new UnboundedChannelOptions { SingleReader = true });
    private long _next;

    internal ChannelReader<TransferAnswer> Ready => _answers.Reader;

    internal TransferQuestionId Ask<TProgress, TReport>(Operation<TProgress, TReport> operation, TransferItem.Conflict conflict,
        bool canReplace, FileAttributes protectedAttributes, FileVersion source = default, FileVersion? existing = null)
        where TProgress : struct, IQuestionProgress<TProgress>
    {
        lock (_gate)
        {
            var id = new TransferQuestionId(++_next);
            var questions = operation.ReadProgress().Progress.Questions;
            var question = new TransferQuestion(id, conflict.Source, conflict.Destination, conflict.Reason, canReplace)
            {
                ProtectedAttributes = protectedAttributes,
                SourceVersion = source,
                ExistingVersion = existing
            };
            Publish(operation, questions.Add(id, question));
            return id;
        }
    }

    internal bool Answer<TProgress, TReport>(Operation<TProgress, TReport> operation, TransferQuestionId id, TransferDecision decision)
        where TProgress : struct, IQuestionProgress<TProgress>
    {
        lock (_gate)
        {
            var questions = operation.ReadProgress().Progress.Questions;
            if (operation.IsStopping || !questions.TryGetValue(id, out var question))
                return false;
            if (decision is not (TransferDecision.Skip or TransferDecision.KeepBoth) &&
                !(decision == TransferDecision.Replace && question.CanReplace))
                return false;

            Publish(operation, questions.Remove(id));
            return _answers.Writer.TryWrite(new TransferAnswer(id, decision));
        }
    }

    /// <summary>Takes back the questions of a run whose drive went away, and the answers that it did not apply.</summary>
    internal void Withdraw<TProgress, TReport>(Operation<TProgress, TReport> operation) where TProgress : struct, IQuestionProgress<TProgress>
    {
        lock (_gate)
        {
            Publish(operation, ImmutableDictionary<TransferQuestionId, TransferQuestion>.Empty);
            while (_answers.Reader.TryRead(out _))
            {
            }
        }
    }

    internal void Close<TProgress, TReport>(Operation<TProgress, TReport> operation) where TProgress : struct, IQuestionProgress<TProgress>
    {
        lock (_gate)
        {
            _answers.Writer.Complete();
            var questions = operation.ReadProgress().Progress.Questions;
            if (!questions.IsEmpty)
                Publish(operation, questions.Clear());
        }
    }

    private static void Publish<TProgress, TReport>(Operation<TProgress, TReport> operation,
        ImmutableDictionary<TransferQuestionId, TransferQuestion> questions) where TProgress : struct, IQuestionProgress<TProgress> =>
        operation.Update(questions, static (progress, pending) => progress.WithQuestions(pending.IsEmpty ? null : pending));
}
