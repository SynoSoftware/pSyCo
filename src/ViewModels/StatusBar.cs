using System.Collections.Specialized;
using System.ComponentModel;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// What the status bar says. It says one thing in this order of need: a refusal the person must read, the operation that
/// runs or waits, the operations interrupted by the last exit, or the latest result. Beside it stand the counts of
/// operations, questions and problems, and a newer release.
/// </summary>
internal sealed class StatusBar
{
    private readonly Operations _operations;
    private readonly Problems _problems;
    private OperationActivity? _latestResult;
    private string? _notice;

    internal StatusBar(Operations operations, Problems problems)
    {
        _operations = operations;
        _problems = problems;
        Unlock = new UnlockOffer(operations);
        problems.Changed += () => Changed?.Invoke();
        operations.Items.CollectionChanged += OnItemsChanged;
        operations.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(Operations.Recovery))
                Update();
        };
        Update();
    }

    /// <summary>Raised when the bar says another thing, or a count, the button or the release changed.</summary>
    internal event Action? Changed;

    /// <summary>Raised when the operation the bar shows reported progress; nothing else changed.</summary>
    internal event Action? Advanced;

    /// <summary>Raised before <see cref="Unlock"/> goes, so the view can move the focus off its button.</summary>
    internal event Action? UnlockEnding;

    /// <summary>Raised with the number of unfinished operations and the status of the one the bar shows first, null when none is unfinished.</summary>
    internal event Action<int, string?>? WorkChanged;

    internal StatusSubject Subject { get; private set; }

    /// <summary>The operation that runs or waits, or else the latest result, whatever the bar says now.</summary>
    internal OperationActivity? Operation { get; private set; }

    /// <summary>The offer to finish the shown result when programs kept it from its items.</summary>
    internal UnlockOffer Unlock { get; }

    internal int Unfinished { get; private set; }

    /// <summary>How many operations wait for an answer about their mirror. The questions about files are problems.</summary>
    internal int Questions { get; private set; }

    internal int ProblemCount => _problems.Left.Count;

    /// <summary>A newer release; null while none is known.</summary>
    internal ReleaseVersion? NewRelease { get; private set; }

    internal string Message => Subject switch
    {
        StatusSubject.Notice => _notice!,
        StatusSubject.Work or StatusSubject.Result => Operation!.Message,
        StatusSubject.Interrupted => Strings.FormatCount("status", "interrupted", Interrupted),
        _ => string.Empty
    };

    /// <summary>What the button beside the message does; null when the bar shows no button.</summary>
    internal StatusAction? Action => Subject switch
    {
        StatusSubject.Work => StatusAction.Stop,
        StatusSubject.Notice or StatusSubject.Result => StatusAction.Close,
        _ => null
    };

    internal bool CanAct => Subject != StatusSubject.Work || Operation!.CanAct;

    private int Interrupted => _operations.Recovery?.Operations.Length ?? 0;

    /// <summary>Shows a refusal of something the person asked for. It stays until the person closes it.</summary>
    internal void ShowNotice(string message)
    {
        _notice = message;
        Update();
    }

    internal void ShowRelease(ReleaseVersion release)
    {
        NewRelease = release;
        Changed?.Invoke();
    }

    /// <summary>Stops the shown operation, or closes the shown message.</summary>
    internal void Act()
    {
        switch (Subject)
        {
            case StatusSubject.Work:
                _ = Work.ObserveAsync(Operation!.StopAsync());
                return;
            case StatusSubject.Notice:
                _notice = null;
                break;
            case StatusSubject.Result:
                _latestResult = null;
                break;
        }
        Update();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs change)
    {
        foreach (OperationActivity added in change.NewItems ?? Array.Empty<OperationActivity>())
            added.PropertyChanged += OnActivityChanged;
        foreach (OperationActivity removed in change.OldItems ?? Array.Empty<OperationActivity>())
        {
            removed.PropertyChanged -= OnActivityChanged;
            if (ReferenceEquals(_latestResult, removed))
                _latestResult = null;
        }
        Update();
    }

    private void OnActivityChanged(object? sender, PropertyChangedEventArgs change)
    {
        var activity = (OperationActivity)sender!;
        switch (change.PropertyName)
        {
            // An operation raises Action when it ends, and IsAdvancing when the engine starts, pauses or queues it.
            case nameof(OperationActivity.Action):
                if (activity.HasEnded)
                    _latestResult = activity;
                Update();
                break;
            case nameof(OperationActivity.IsAdvancing):
            case nameof(OperationActivity.InUse):
            case nameof(TransferActivity.MirrorQuestion):
                Update();
                break;
            case nameof(OperationActivity.Message) or nameof(OperationActivity.OverallFraction)
                or nameof(OperationActivity.CanAct) when ReferenceEquals(activity, Operation) && !activity.HasEnded:
                if (Subject == StatusSubject.Work)
                    Advanced?.Invoke();
                if (change.PropertyName == nameof(OperationActivity.Message))
                    PublishWork();
                break;
        }
    }

    private void Update()
    {
        OperationActivity? running = null;
        OperationActivity? waiting = null;
        Unfinished = 0;
        Questions = 0;
        foreach (var item in _operations.Items)
        {
            if (item.HasEnded)
                continue;
            Unfinished++;
            if (item.IsAdvancing)
                running ??= item;
            else
                waiting ??= item;
            if (item is TransferActivity { MirrorQuestion: not null })
                Questions++;
        }
        Operation = running ?? waiting ?? _latestResult;
        Subject = _notice is not null ? StatusSubject.Notice
            : Operation is { HasEnded: false } ? StatusSubject.Work
            : Interrupted != 0 ? StatusSubject.Interrupted
            : Operation is not null ? StatusSubject.Result
            : StatusSubject.None;

        var result = Subject == StatusSubject.Result ? Operation : null;
        if (!UnlockOffer.IsFor(result))
            UnlockEnding?.Invoke();
        Unlock.Show(result);
        Changed?.Invoke();
        PublishWork();
    }

    private void PublishWork() => WorkChanged?.Invoke(Unfinished, Operation is { HasEnded: false } work ? work.Message : null);
}
