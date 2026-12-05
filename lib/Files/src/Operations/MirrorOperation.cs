using System.Collections.Immutable;

namespace Syno.Files;

public enum MirrorDecision { KeepThem, DeleteThem, CancelMirror }

public sealed record MirrorQuestion(string Source, string Destination, MirrorTally Tally);

/// <remarks>Processed includes reviewed entries whose removal was refused.</remarks>
public readonly record struct MirrorCleanupProgress(long Planned, long Processed = 0, long Removed = 0);

public sealed record MirrorReport(MirrorTally? Reviewed, long Removed, ImmutableArray<EntryEditOutcome> Refusals,
    EntryEditOutcome? Failure = null);

/// <summary>Observes one Mirror and answers its destination-only deletion question.</summary>
public sealed class MirrorOperation : TransferRun
{
    private readonly MirrorConsent _consent;

    internal MirrorOperation(TransferAnswers answers, MirrorConsent consent,
        Func<Operation<TransferProgress, TransferReport>, CancellationToken, Task<TransferReport>> run,
        CancellationToken token, CancellationToken laneToken) : base(answers, run, token, laneToken) => _consent = consent;

    /// <remarks>Delete them approves the reviewed scope, including the protected attributes in its tally.</remarks>
    public bool Answer(MirrorDecision decision) => _consent.Answer(this, decision);
}

internal sealed class MirrorConsent
{
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource<MirrorDecision> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closed;

    internal Task<MirrorDecision> Ask(Operation<TransferProgress, TransferReport> operation, MirrorQuestion question,
        CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_closed || operation.IsStopping)
                return Task.FromResult(MirrorDecision.CancelMirror);
            Publish(operation, question);
            return _decision.Task.WaitAsync(token);
        }
    }

    internal bool Answer(Operation<TransferProgress, TransferReport> operation, MirrorDecision decision)
    {
        lock (_gate)
        {
            if (operation.IsStopping || operation.ReadProgress().Progress.MirrorQuestion is null ||
                decision is not (MirrorDecision.KeepThem or MirrorDecision.DeleteThem or MirrorDecision.CancelMirror))
                return false;
            Publish(operation, null);
            return _decision.TrySetResult(decision);
        }
    }

    internal void Close(Operation<TransferProgress, TransferReport> operation)
    {
        lock (_gate)
        {
            _closed = true;
            if (operation.ReadProgress().Progress.MirrorQuestion is not null)
                Publish(operation, null);
        }
    }

    private static void Publish(Operation<TransferProgress, TransferReport> operation, MirrorQuestion? question) =>
        operation.Update(question, static (progress, pending) => progress with { MirrorQuestion = pending });
}
