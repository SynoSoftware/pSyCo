using System.Collections.Specialized;
using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// What the status bar says. It says one thing in this order of need: a refusal the person must read, the operations
/// that work, the operations interrupted by the last exit, or the latest result. Beside it stand the counts of
/// operations, questions and files that were not done, and a newer release. On the File operations page it says only
/// a refusal, because that page shows all of the operations.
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

    /// <summary>Raised when <see cref="Transfer"/> or <see cref="Delete"/> reported progress; nothing else changed.</summary>
    internal event Action? Advanced;

    /// <summary>Raised before <see cref="Unlock"/> goes, so the view can move the focus off its button.</summary>
    internal event Action? UnlockEnding;

    /// <summary>Raised with the number of unfinished operations and the status of the one the bar shows first, null when none is unfinished.</summary>
    internal event Action<int, string?>? WorkChanged;

    internal StatusSubject Subject { get; private set; }

    /// <summary>
    /// Whether the bar shows the operations and their counts. The File operations page shows all of it itself, so the
    /// window turns this off while that page is the visible one.
    /// </summary>
    internal bool ShowsOperations
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            Update();
        }
    } = true;

    /// <summary>
    /// The unfinished transfer that the bar shows while <see cref="Subject"/> is Work: the one that works, or else the
    /// first that waits. Null while the queue of transfers has none.
    /// </summary>
    internal OperationActivity? Transfer { get; private set; }

    /// <summary>The same for the queue of deletes.</summary>
    internal OperationActivity? Delete { get; private set; }

    /// <summary>The operation that runs or waits, or else the latest result, whatever the bar says now.</summary>
    internal OperationActivity? Operation { get; private set; }

    /// <summary>The offer to finish the shown result when programs kept it from its items.</summary>
    internal UnlockOffer Unlock { get; }

    internal int Unfinished { get; private set; }

    /// <summary>How many questions wait for an answer: about a mirror, and about files whose name is taken.</summary>
    internal int Questions { get; private set; }

    /// <summary>Whether a Mirror question waits. It is answered on the Transfers tab, the questions about files on a Not
    /// done tab.</summary>
    internal bool HasMirrorQuestions { get; private set; }

    internal int ProblemCount => _problems.Left.Count;

    /// <summary>A newer release; null while none is known.</summary>
    internal ReleaseVersion? NewRelease { get; private set; }

    /// <summary>The one message of a refusal, of the interrupted operations or of the latest result.</summary>
    internal string Message => Subject switch
    {
        StatusSubject.Notice => _notice!,
        StatusSubject.Result => Operation!.Message,
        StatusSubject.Interrupted => Strings.FormatCount("status", "interrupted", Interrupted),
        _ => string.Empty
    };

    /// <summary>Whether the message has Close beside it.</summary>
    internal bool CanClose => Subject is StatusSubject.Notice or StatusSubject.Result;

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

    /// <summary>Stops an operation that the bar shows.</summary>
    internal static void Stop(OperationActivity shown) => _ = Work.ObserveAsync(shown.StopAsync());

    /// <summary>Closes the shown message.</summary>
    internal void Close()
    {
        switch (Subject)
        {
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
                if (activity is { HasEnded: true, IsRestored: false })
                    _latestResult = activity;
                Update();
                break;
            case nameof(OperationActivity.IsAdvancing):
            case nameof(OperationActivity.InUse):
            case nameof(TransferActivity.MirrorQuestion):
            case nameof(OperationActivity.Questions):
                Update();
                break;
            case nameof(OperationActivity.Message) or nameof(OperationActivity.OverallFraction)
                or nameof(OperationActivity.CanAct) when !activity.HasEnded:
                if (Subject == StatusSubject.Work && (ReferenceEquals(activity, Transfer) || ReferenceEquals(activity, Delete)))
                    Advanced?.Invoke();
                if (change.PropertyName == nameof(OperationActivity.Message) && ReferenceEquals(activity, Operation))
                    PublishWork();
                break;
        }
    }

    private void Update()
    {
        // One for each queue: transfers, then deletes.
        var running = new OperationActivity?[2];
        var waiting = new OperationActivity?[2];
        Unfinished = 0;
        Questions = 0;
        HasMirrorQuestions = false;
        foreach (var item in _operations.Items)
        {
            if (item.HasEnded)
                continue;
            Unfinished++;
            var queue = item.Kind == FileOperationKind.Delete ? 1 : 0;
            if (item.IsAdvancing)
                running[queue] ??= item;
            else
                waiting[queue] ??= item;
            // A transfer counts its Mirror question among its questions.
            Questions += item.QuestionCount;
            HasMirrorQuestions |= item is TransferActivity { MirrorQuestion: not null };
        }
        Transfer = running[0] ?? waiting[0];
        Delete = running[1] ?? waiting[1];
        Operation = running[0] ?? running[1] ?? waiting[0] ?? waiting[1] ?? _latestResult;
        Subject = _notice is not null ? StatusSubject.Notice
            : !ShowsOperations ? StatusSubject.None
            : Transfer is not null || Delete is not null ? StatusSubject.Work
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
