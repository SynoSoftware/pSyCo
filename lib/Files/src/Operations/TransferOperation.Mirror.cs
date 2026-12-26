using System.Collections.Immutable;

namespace Syno.Files;

internal sealed partial class TransferOperation
{
    private async Task<TransferReport> RunMirrorAsync(PreparedTransfer transfer, MirrorOutputs outputs, MirrorConsent consent,
        OperationWork work, CancellationToken token)
    {
        using var copyStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var close = token.Register(() => consent.Close(transfer.Progress));
        var comparison = MirrorReview.ReadAlongsideCopyAsync(outputs.Source, outputs.Destination, work, token);
        var copy = Task.Run(() => RunPreparedAsync(transfer, work, copyStop.Token, comparison));
        MirrorTally? tally = null;
        try
        {
            var review = await comparison.ConfigureAwait(false);
            using var ready = review as MirrorReviewOutcome.Available;
            if (ready is null)
            {
                var copied = await copy.ConfigureAwait(false);
                return review switch
                {
                    MirrorReviewOutcome.Unavailable rejected => WithReview(copied, failure: rejected.Reason),
                    _ => WithReview(copied with { Stopped = true })
                };
            }

            tally = ready.Tally;
            if (ready.Tally is { Files: 0, Folders: 0 })
                return WithReview(await copy.ConfigureAwait(false));

            Task<MirrorDecision>? answer = null;
            if (!copy.IsCompleted || (await copy.ConfigureAwait(false)).CompletedAll && outputs.Failure is null)
            {
                answer = consent.Ask(transfer.Progress, new(ready.Source.Path, ready.Destination.Path, ready.Tally), token);
                if (await Task.WhenAny(copy, answer).ConfigureAwait(false) == answer &&
                    await answer.ConfigureAwait(false) == MirrorDecision.CancelMirror)
                    await copyStop.CancelAsync().ConfigureAwait(false);
            }

            var report = await copy.ConfigureAwait(false);
            if (report.Stopped || token.IsCancellationRequested)
                return WithReview(report with { Stopped = true });
            if (answer is { IsCompletedSuccessfully: true } && answer.Result != MirrorDecision.DeleteThem)
                return WithReview(report with { Stopped = answer.Result == MirrorDecision.CancelMirror });

            if (!report.CompletedAll || outputs.Failure is not null)
                return WithReview(report, outputs.Failure ?? new EntryEditOutcome.UnresolvedPath(ready.Destination.Path));
            if (answer is null)
                return WithReview(report);

            if (!answer.IsCompleted && !work.Queue.WaitForAnswer(work.Turn))
                return WithReview(report with { Stopped = true });
            var decision = await answer.ConfigureAwait(false);
            if (decision != MirrorDecision.DeleteThem)
                return WithReview(report with { Stopped = decision == MirrorDecision.CancelMirror });
            work.Queue.ResumeAnswered(work.Turn);
            return await RemoveMirrorExtrasAsync(transfer, ready, outputs, report, work, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return WithReview((await copy.ConfigureAwait(false)) with { Stopped = true });
        }
        finally
        {
            if (!copy.IsCompleted)
                await copyStop.CancelAsync().ConfigureAwait(false);
            await copy.ConfigureAwait(false);
        }

        TransferReport WithReview(TransferReport report, EntryEditOutcome? failure = null) =>
            report with { Mirror = new(tally, 0, [], failure) };
    }

    private static async Task<TransferReport> RemoveMirrorExtrasAsync(PreparedTransfer transfer,
        MirrorReviewOutcome.Available review, MirrorOutputs outputs, TransferReport report, OperationWork work, CancellationToken token)
    {
        using var stall = new TransferStallWatch(work, TimeProvider.System);
        using var cleanup = new MirrorCleanup(review, outputs, transfer.Recovery, stall.Progressed);
        var refusals = ImmutableArray.CreateBuilder<EntryEditOutcome>();
        var verified = false;
        var progress = new MirrorCleanupProgress(review.Tally.Files + review.Tally.Folders);
        PublishCleanup();
        try
        {
            while (await work.Queue.EnterWorkAsync(work.Turn, token).ConfigureAwait(false))
            {
                try
                {
                    using var watching = stall.Begin(new(review.Source.Path, review.Destination.Path));
                    if (!outputs.Complete)
                    {
                        outputs.Finish(report);
                        if (!outputs.Complete)
                            return Finish(outputs.Failure ?? new EntryEditOutcome.UnresolvedPath(review.Destination.Path));
                    }
                    if (!verified)
                    {
                        if (!cleanup.VerifyNext(token))
                        {
                            if (cleanup.VerificationFailure is { } refusal)
                                return Finish(refusal);
                            verified = true;
                        }
                        continue;
                    }

                    switch (cleanup.RemoveNext(token))
                    {
                        case MirrorCleanupStep.Entries { Outcomes: [EntryEditOutcome.RecoveryFailed failure] }:
                            return Finish(failure);
                        case MirrorCleanupStep.Entries { Outcomes: var outcomes }:
                            refusals.AddRange(outcomes.Where(static outcome => outcome is not EntryEditOutcome.Applied));
                            progress = progress with
                            {
                                Removed = progress.Removed + outcomes.Count(static outcome => outcome is EntryEditOutcome.Applied),
                                Processed = progress.Processed + outcomes.Length
                            };
                            PublishCleanup();
                            break;
                        case MirrorCleanupStep.RootUnavailable blocked:
                            return Finish(blocked.Outcome);
                        case MirrorCleanupStep.Complete:
                            return Finish();
                    }
                }
                finally
                {
                    work.Queue.LeaveWork(work.Turn);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            return Finish(new EntryEditOutcome.UnresolvedPath(review.Destination.Path));
        }
        return Finish(stopped: true);

        void PublishCleanup() =>
            transfer.Progress.Update(progress, static (state, cleanup) => state with { MirrorCleanup = cleanup });

        TransferReport Finish(EntryEditOutcome? failure = null, bool stopped = false) =>
            report with { Stopped = stopped, Mirror = new(review.Tally, progress.Removed, refusals.ToImmutable(), failure) };
    }
}
