using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>What the Copy and Move dialog asks while it is open, Run now, and the change of an operation that has not started.</summary>
internal sealed partial class Operations
{
    /// <summary>Asks the question of a Copy or Move again, with its settings. Save starts the changed operation in the place of
    /// the old one, which then leaves the list.</summary>
    internal async Task EditAsync(TransferActivity activity)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested || _confirming || confirmTransfer is not { } confirm || !activity.CanEdit ||
            activity.Terms?.Asked is not var (question, answer))
            return;

        TransferActivity changed;
        FileOperations session;
        bool wasPaused, runsNow;
        _confirming = true;
        try
        {
            var prompt = WithFacts(question with { Edited = answer }, activity);
            if (await confirm(prompt) is not { } options || token.IsCancellationRequested)
                return;
            if (prompt.ReadDestination(options.Destination) is not TransferDestination.Input.Accepted accepted)
            {
                await showFailure(Strings.Get("operations", "invalid_destination"));
                return;
            }

            session = (await RestoreSessionAsync()).Operations;
            wasPaused = activity.Turn is { IsPaused: true };
            runsNow = options.RunNow;
            // Paused, the old operation cannot start while the engine prepares the new one.
            if (!await Task.Run(() => Hold(session, activity.Id), token))
            {
                await showFailure(Strings.Get("transfer", "edit_started"));
                return;
            }
            var choice = new TransferChoice(options, accepted.Destination);
            var sources = choice.SourcesOf(prompt);
            changed = await Task.Run(() => StartTransfer(session, prompt, sources, choice, token), token);
            _ = Work.ObserveAsync(ObserveAsync(changed, session, [.. sources.Select(static source => source.Folder)], token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The recovery folder is read before the old operation is paused, so that one goes on as it was.
            if (!token.IsCancellationRequested)
                await showFailure(Strings.Get("operations", "recovery_folder_failed"));
            return;
        }
        finally
        {
            _confirming = false;
        }

        try
        {
            await ReplaceAsync(session, activity, changed, wasPaused, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        if (runsNow)
            await RunFirstAsync(changed);
    }

    /// <summary>Gives the changed operation the place of the old one, which is paused and never ran, and removes the old one.</summary>
    private async Task ReplaceAsync(FileOperations session, TransferActivity old, TransferActivity changed, bool wasPaused, CancellationToken token)
    {
        await WaitAsync(changed, () => changed.Turn is not null || changed.HasEnded, token);
        // One that ended without a turn was refused; its row says why, and the old operation goes on.
        if (changed.Turn is null)
        {
            if (!wasPaused)
                await SetPausedAsync(old.Id, paused: false);
            return;
        }
        if (!await Task.Run(() => TakePlace(session, changed.Id, old.Id), token))
        {
            await RemoveAsync(changed, token);
            await showFailure(Strings.Get("transfer", "edit_started"));
            return;
        }
        await RemoveAsync(old, token);
        if (!wasPaused)
            await SetPausedAsync(changed.Id, paused: false);
    }

    /// <summary>Pauses an operation that has not started.</summary>
    /// <returns>False when it has started or ended; it then goes on as it was.</returns>
    private static bool Hold(FileOperations session, OperationId operation)
    {
        var isPausedHere = session.SetPaused(operation, paused: true);
        if (session.ReadQueue().Turns.Any(turn => turn.Id == operation && turn is { Mode: TurnMode.Waiting, IsPaused: true }))
            return true;
        if (isPausedHere)
            session.SetPaused(operation, paused: false);
        return false;
    }

    /// <summary>Puts the changed operation before the old one and pauses it, so the two never work at the same time.</summary>
    /// <returns>False when the person resumed the old one meanwhile and it has started.</returns>
    private static bool TakePlace(FileOperations session, OperationId changed, OperationId old)
    {
        if (!Hold(session, old) && session.ReadQueue().Turns.Any(turn => turn.Id == old && turn.CanOrder))
            return false;
        // Paused first: an operation that moves ahead would otherwise make a running one behind it yield.
        session.SetPaused(changed, paused: true);
        session.MoveBefore(changed, old);
        return true;
    }

    private async Task RemoveAsync(TransferActivity activity, CancellationToken token)
    {
        await activity.StopAsync();
        await WaitAsync(activity, () => activity.HasEnded, token);
        Clear(activity);
    }

    /// <summary>Puts a new operation before the others in its queue as soon as it has a place there.</summary>
    private async Task RunFirstAsync(OperationActivity activity)
    {
        var token = _closing.Token;
        try
        {
            await WaitAsync(activity, () => activity.Turn is not null || activity.HasEnded, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        if (activity.Turn is not { } own)
            return;
        await RequestQueueAsync(session =>
        {
            var first = session.ReadQueue().Turns.FirstOrDefault(turn => turn.Lane == own.Lane && turn.CanOrder);
            return Task.FromResult(session.MoveBefore(own.Id, first.Id));
        });
    }

    private static async Task WaitAsync(OperationActivity activity, Func<bool> isReached, CancellationToken token)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        activity.PropertyChanged += OnChanged;
        try
        {
            Look();
            await reached.Task.WaitAsync(token);
        }
        finally
        {
            activity.PropertyChanged -= OnChanged;
        }

        void OnChanged(object? sender, PropertyChangedEventArgs change) => Look();

        void Look()
        {
            if (isReached())
                reached.TrySetResult();
        }
    }

    /// <summary>Gives the question what its dialog asks while it is open.</summary>
    /// <param name="edited">The operation that the person edits; null for a new one.</param>
    private TransferPrompt WithFacts(TransferPrompt prompt, TransferActivity? edited = null) => prompt with
    {
        ReadFacts = (selection, token) => ReadFactsAsync(selection, prompt.Kind, edited, token),
        HasOthers = _active.Values.Any(activity => activity != edited &&
            (activity is TransferActivity || activity.Turn is { Lane: OperationLane.Transfers }))
    };

    private async Task<TransferAnswer> ReadFactsAsync(TransferSelection selection, FileOperationKind kind, TransferActivity? edited,
        CancellationToken token)
    {
        var session = (await RestoreSessionAsync().WaitAsync(token)).Operations;
        var facts = await Task.Run(() => session.ReadTransferFactsAsync(selection, kind, token, edited?.Id), token);
        return new(facts, facts.WaitsFor is { } id && _active.TryGetValue(id, out var other) ? OperationText.Title(other) : null);
    }
}
