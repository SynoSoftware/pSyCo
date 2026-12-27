using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>What the Copy and Move dialog asks while it is open, Run now, and the change of an operation that has not started.</summary>
internal sealed partial class Operations
{
    /// <summary>Raised before an operation that Edit changed leaves the list, with the one that has its place.</summary>
    internal event Action<OperationActivity, OperationActivity>? Replacing;

    /// <summary>Asks the question of a Copy or Move again, with its settings. Save starts the changed operation in the place of
    /// the old one, which then leaves the list.</summary>
    internal async Task EditAsync(TransferActivity activity)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested || _confirming || confirmTransfer is not { } confirm || !activity.CanEdit ||
            activity.Terms?.Asked is not var (question, answer))
            return;

        TransferActivity? changed;
        bool runsNow;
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

            var session = (await RestoreSessionAsync()).Operations;
            runsNow = options.RunNow;
            var choice = new TransferChoice(options, accepted.Destination);
            var sources = choice.SourcesOf(prompt);
            changed = await Task.Run(() => StartTransfer(session, prompt, sources, choice, activity.Id, token), token);
            if (changed is null)
            {
                await showFailure(Strings.Get("transfer", "edit_started"));
                return;
            }
            _ = Work.ObserveAsync(ObserveAsync(changed, session, [.. sources.Select(static source => source.Folder)], token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The recovery folder is read before the old operation is held, so that one goes on as it was.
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
            // The engine ends the old operation once the new one has its place, or has done its work without one. It lets the
            // old one go on when the new one ended before that; the row of the new one then says why.
            await WaitAsync(() => activity.HasEnded || changed is { HasEnded: true } and not { CanRetry: true, Report.PreparationFailure: null },
                token, activity, changed);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        if (activity.HasEnded)
        {
            Replacing?.Invoke(activity, changed);
            Clear(activity);
        }
        if (runsNow)
            await RunFirstAsync(changed);
    }

    /// <summary>Puts an operation before the others in its queue as soon as it has a place there, and resumes it.</summary>
    private async Task RunFirstAsync(OperationActivity activity)
    {
        var token = _closing.Token;
        try
        {
            await WaitAsync(() => activity.Turn is not null || activity.HasEnded, token, activity);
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
            var isResumed = session.SetPaused(own.Id, paused: false);
            return Task.FromResult(session.MoveBefore(own.Id, first.Id) || isResumed);
        });
    }

    private static async Task WaitAsync(Func<bool> isReached, CancellationToken token, params OperationActivity[] activities)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var activity in activities)
            activity.PropertyChanged += OnChanged;
        try
        {
            Look();
            await reached.Task.WaitAsync(token);
        }
        finally
        {
            foreach (var activity in activities)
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
        return new(facts, facts.WaitsFor is not { } id ? null
            : _active.TryGetValue(id, out var other) ? OperationText.Title(other) : Strings.Get("transfer", "another_operation"));
    }
}
