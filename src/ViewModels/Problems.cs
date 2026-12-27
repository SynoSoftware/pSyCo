using System.Collections.Immutable;
using System.Collections.Specialized;
using System.ComponentModel;
using Syno.Files;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// Every file that the window's operations did not do, and the person's answers to them. It follows the operations as long
/// as the window lives, so the status bar and the Not done tabs agree. The UI thread owns it.
/// </summary>
internal sealed class Problems
{
    private readonly Operations _operations;
    private readonly Dictionary<ProblemKey, Problem> _left = [];
    private readonly Dictionary<ProblemKey, Settled> _settled = [];
    // What each Skip gave up and Undo can bring back, the last Skip at the end.
    private readonly List<Problem[]> _skips = [];
    private readonly Dictionary<OperationActivity, Run> _runs = [];
    // How many problems of _left each operation has, and how many of them Retry takes. A copy publishes problems ten times a
    // second, and a page that counted them all then would keep the UI thread busy.
    private readonly Dictionary<OperationActivity, (int All, int Retryable, int Denied)> _counts = [];
    private long _order;

    internal Problems(Operations operations)
    {
        _operations = operations;
        operations.Items.CollectionChanged += OnItemsChanged;
    }

    /// <summary>The problems that wait for an answer or for the result of one.</summary>
    internal IReadOnlyCollection<Problem> Left => _left.Values;

    /// <summary>The problems that went away since the first of them came. A file that fails again leaves it.</summary>
    internal IReadOnlyCollection<Settled> Settled => _settled.Values;

    /// <summary>What the next <see cref="UndoAsync"/> brings back: what the last Skip gave up, then what the Skip before it
    /// gave up, back to the first Skip; and after that, the files that were left out because their operation ended before
    /// the answer.</summary>
    internal IReadOnlyList<Problem> NextUndo => _skips.Count != 0 ? _skips[^1]
        : [.. _settled.Values.Where(static settled => settled.IsSkipped && CanUndo(settled.Problem)).Select(static settled => settled.Problem)];

    /// <summary>Raised when problems came, went or changed their state.</summary>
    internal event Action? Changed;

    /// <summary>Raised once for an operation that the person started, when only its problems are left: it ended, or it did all
    /// it can without an answer.</summary>
    internal event Action? Remained;

    /// <summary>Carries out one answer for the problems it fits; the others stay as they are.</summary>
    internal async Task AnswerAsync(ProblemAnswer answer, IEnumerable<Problem> problems)
    {
        var taken = problems.Where(problem => IsLeft(problem) && problem.Takes(answer)).ToArray();
        if (taken.Length == 0)
            return;
        foreach (var problem in taken)
        {
            Press(problem, answer);
            if (answer == ProblemAnswer.Skip)
                Settle(problem, isSkipped: true);
        }
        if (answer == ProblemAnswer.Skip)
            Remember([.. taken.Where(CanUndo)]);
        Changed?.Invoke();
        await Task.WhenAll(taken.GroupBy(static problem => problem.Owner).Select(group => AnswerAsync(group.Key, answer, [.. group])));
    }

    /// <summary>The problems of an operation, with those that a retry of it met last.</summary>
    internal IEnumerable<Problem> Of(IReadOnlySet<OperationActivity> operations) =>
        _left.Values.Where(problem => operations.Contains(problem.Owner) || operations.Contains(problem.Origin));

    /// <summary>Whether the operation, or a retry of it, has problems left, whether Retry takes one of them, and whether Windows then
    /// asks for permission.</summary>
    internal (bool Any, bool CanRetry, bool AsksPermission) Has(OperationActivity operation) =>
        _counts.TryGetValue(operation, out var count) ? (count.All != 0, count.Retryable != 0, count.Denied != 0) : default;

    /// <summary>Whether a skip of the problem can be taken back.</summary>
    internal static bool CanUndo(Problem problem) => problem.Owner is TransferActivity { CanRetry: true } ||
        problem.Question is null && problem.CanSkip;

    /// <summary>Brings skipped problems back. A new run asks a skipped question again, because the first run has already left
    /// the file out.</summary>
    internal async Task UndoAsync(IEnumerable<Problem> skipped)
    {
        var back = skipped.Where(problem => CanUndo(problem) && _settled.TryGetValue(problem.Key, out var settled) &&
            settled.IsSkipped && ReferenceEquals(settled.Problem, problem)).ToArray();
        foreach (var problem in back)
        {
            _settled.Remove(problem.Key);
            Put(problem);
            Press(problem, problem.Question is null ? null : ProblemAnswer.Retry);
        }
        ForgetSkips(back.ToHashSet().Contains);
        Changed?.Invoke();
        foreach (var group in back.Where(static problem => problem.IsEntry).GroupBy(static problem => problem.Owner))
            _operations.TakeBack(group.Key, [.. group.Select(static problem => problem.Key.Source)]);
        await Task.WhenAll(back.Where(static problem => problem.Question is not null).GroupBy(static problem => problem.Owner)
            .Select(group => RetryAsync((TransferActivity)group.Key, [.. group])));
    }

    private async Task AnswerAsync(OperationActivity owner, ProblemAnswer answer, Problem[] problems)
    {
        var questions = problems.Where(static problem => problem.Question is not null)
            .Select(static problem => problem.Question!.QuestionId).ToArray();
        if (questions.Length != 0)
        {
            await owner.AnswerAsync(questions, answer switch
            {
                ProblemAnswer.Replace => TransferDecision.Replace,
                ProblemAnswer.KeepBoth => TransferDecision.KeepBoth,
                _ => TransferDecision.Skip
            });
        }

        var failures = problems.Where(static problem => problem.IsEntry).ToArray();
        if (failures.Length == 0)
            return;
        if (answer == ProblemAnswer.Skip)
            _operations.GiveUp(owner, failures.Select(static problem => problem.Key.Source).ToHashSet(StringComparer.OrdinalIgnoreCase));
        else if (owner is DeleteActivity delete)
        {
            foreach (var (group, asAdministrator) in ByRights(failures))
            {
                if (!await _operations.RetryAsync(delete, [.. group.Select(static problem => problem.Blocked!.Value)], asAdministrator))
                    Release(group);
            }
        }
        else if (owner is TransferActivity transfer)
        {
            await RetryAsync(transfer, failures, answer switch
            {
                ProblemAnswer.Replace => ExistingFiles.UpdateChanged,
                ProblemAnswer.KeepBoth => ExistingFiles.KeepBoth,
                _ => null
            });
        }
    }

    private async Task RetryAsync(TransferActivity owner, Problem[] problems, ExistingFiles? existing = null)
    {
        foreach (var (group, asAdministrator) in ByRights(problems))
        {
            TransferItem[] items = [.. group.Select(static problem => problem.Failure?.Item ??
                new TransferItem.Conflict(problem.Question!.Source, problem.Question.Destination, problem.Question.Reason))];
            if (!await _operations.RetryAsync(owner, items, existing, asAdministrator))
                Release(group);
        }
    }

    /// <summary>The files that Windows denied run as administrator in a run of their own, so it asks once for each operation.</summary>
    private static IEnumerable<(Problem[] Group, bool AsAdministrator)> ByRights(Problem[] problems) =>
        problems.GroupBy(static problem => problem.NeedsPermission).OrderByDescending(static group => group.Key)
            .Select(static group => (group.ToArray(), group.Key)).ToArray();

    /// <summary>Lets the person answer again, because the run that carries the answer out could not start.</summary>
    private void Release(Problem[] problems)
    {
        foreach (var problem in problems.Where(IsLeft))
        {
            if (problem.Question is not null)
                Settle(problem, isSkipped: true);
            Press(problem, null);
        }
        Changed?.Invoke();
    }

    private bool IsLeft(Problem problem) => _left.TryGetValue(problem.Key, out var left) && ReferenceEquals(left, problem);

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs change)
    {
        foreach (OperationActivity added in change.NewItems ?? Array.Empty<OperationActivity>())
            Follow(added);
        foreach (OperationActivity removed in change.OldItems ?? Array.Empty<OperationActivity>())
            Forget(removed);
    }

    private void Follow(OperationActivity activity)
    {
        var run = new Run(activity, activity.Earlier is { } earlier && _runs.TryGetValue(earlier, out var before) ? before.First : null);
        _runs.Add(activity, run);
        activity.PropertyChanged += OnActivityChanged;
        foreach (var entry in activity.TakenOverEntries)
        {
            if (!_left.TryGetValue(new(entry, run.First.Activity.Id), out var problem))
                continue;
            // Unlock starts such a run too, and then nobody has pressed Retry.
            if (problem.Pressed is null)
                Press(problem, ProblemAnswer.Retry);
            run.TakenOver.Add(problem);
        }
        Read(run);
        Changed?.Invoke();
    }

    // Clear took the operation and its report away, and its problems go with them.
    private void Forget(OperationActivity activity)
    {
        activity.PropertyChanged -= OnActivityChanged;
        // A retry that still works can give a file back, and a later retry of it must find the run the person started.
        if (_runs[activity] is { First.HasProblems: true } run)
            run.IsCleared = true;
        else
            _runs.Remove(activity);
        foreach (var problem in _left.Values.Where(problem => ReferenceEquals(problem.Owner, activity) && problem.Pressed is null).ToArray())
            Take(problem.Key);
        foreach (var key in _settled.Keys.Where(key => key.Origin == activity.Id).ToArray())
            _settled.Remove(key);
        ForgetSkips(problem => !_settled.ContainsKey(problem.Key));
        Changed?.Invoke();
    }

    private void OnActivityChanged(object? sender, PropertyChangedEventArgs change)
    {
        var activity = (OperationActivity)sender!;
        if (!_runs.TryGetValue(activity, out var run))
            return;
        switch (change.PropertyName)
        {
            case nameof(TransferActivity.Failures):
            case nameof(OperationActivity.Handled):
            case nameof(OperationActivity.Questions):
                if (Read(run))
                    Changed?.Invoke();
                AnnounceRemaining(run);
                break;
            case nameof(OperationActivity.Turn):
                AnnounceRemaining(run);
                break;
            case nameof(TransferActivity.CanRetry):
                _counts.Clear();
                foreach (var problem in _left.Values)
                    Count(problem, 1);
                Changed?.Invoke();
                break;
            // The programs that use what is left were found, so Unlock can free it.
            case nameof(OperationActivity.InUse):
                Changed?.Invoke();
                break;
            // An operation announces its action when it ends.
            case nameof(OperationActivity.Action) when activity.HasEnded:
                End(run);
                break;
        }
    }

    /// <summary>Reads the failures, the finished files and the questions that came since the last read.</summary>
    private bool Read(Run run)
    {
        var hasChanged = false;
        if (run.Activity is TransferActivity { Failures: var failures } transfer)
        {
            if (TransferActivity.HasRestarted(run.Failures, failures))
            {
                // What failed before, the copy meets once more, and lists it again only when it still fails.
                foreach (var key in _left.Values.Where(problem => ReferenceEquals(problem.Owner, transfer) && problem is { Failure: not null, Pressed: null })
                    .Select(static problem => problem.Key).ToArray())
                    Take(key);
                run.FailuresRead = 0;
                hasChanged = true;
            }
            run.Failures = failures;
            for (; run.FailuresRead < failures.Count; run.FailuresRead++)
            {
                var failure = failures[run.FailuresRead];
                Add(run, new(transfer, run.First.Activity, failure) { Order = OrderOf(new(failure.Item.Source, run.First.Activity.Id)) });
                hasChanged = true;
            }
        }

        var handled = run.Activity.Handled;
        for (; run.HandledRead < handled.Count; run.HandledRead++)
        {
            // After an Undo another run asks again, and then this run's news of the Skip settles nothing.
            if (_left.TryGetValue(new(handled[run.HandledRead], run.First.Activity.Id), out var problem) && (run.TakenOver.Contains(problem) ||
                ReferenceEquals(problem.Owner, run.Activity) && problem.Pressed is ProblemAnswer.Replace or ProblemAnswer.KeepBoth))
            {
                Settle(problem, isSkipped: false);
                hasChanged = true;
            }
        }

        var questions = run.Activity.Questions;
        if (ReferenceEquals(questions, run.Questions))
            return hasChanged;
        foreach (var (id, question) in questions)
        {
            if (run.Questions.ContainsKey(id))
                continue;
            var problem = new Problem(run.Activity, run.First.Activity, question)
            {
                Order = OrderOf(new(question.Source, run.First.Activity.Id))
            };
            run.Asked.Add(problem);
            Add(run, problem);
            hasChanged = true;
        }
        run.Questions = questions;
        return hasChanged;
    }

    /// <summary>Adds what the ended run reports and did not list while it ran.</summary>
    private void ReadReport(Run run)
    {
        var activity = run.Activity;
        for (var index = 0; index < activity.ReportLines.Count; index++)
        {
            var line = activity.ReportLines[index];
            if (line.IsListed)
                continue;
            var key = new ProblemKey(line.FullPath, run.First.Activity.Id, Problem.KeyLine(activity, line, index + 1));
            Add(run, new(activity, run.First.Activity, line, index + 1) { Order = OrderOf(key) });
        }
        if (activity is not DeleteActivity { Report: { } report })
            return;
        var finished = report.Finished.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var done in run.TakenOver.Where(problem => IsLeft(problem) && finished.Contains(problem.Key.Source)).ToArray())
            Settle(done, isSkipped: false);
    }

    private void Add(Run run, Problem problem)
    {
        // Once every earlier problem is settled, the problems of another operation start a new count.
        if (_left.Count == 0 && !run.First.HasProblems)
        {
            _settled.Clear();
            _skips.Clear();
            foreach (var other in _runs.Values.ToArray())
            {
                other.HasProblems = false;
                if (other.IsCleared)
                    _runs.Remove(other.Activity);
            }
        }
        run.First.HasProblems = true;
        problem.HasFailedAgain = problem is { Question: null, Failure: null or { Kept: null } } &&
            Known(problem.Key) is { Question: null } before && !ReferenceEquals(before.Owner, problem.Owner);
        _settled.Remove(problem.Key);
        Put(problem);
    }

    private void Put(Problem problem)
    {
        Take(problem.Key);
        _left.Add(problem.Key, problem);
        Count(problem, 1);
    }

    private void Take(ProblemKey key)
    {
        if (_left.Remove(key, out var problem))
            Count(problem, -1);
    }

    private void Press(Problem problem, ProblemAnswer? answer)
    {
        var isLeft = IsLeft(problem);
        if (isLeft)
            Count(problem, -1);
        problem.Pressed = answer;
        if (isLeft)
            Count(problem, 1);
    }

    private void Count(Problem problem, int step)
    {
        Add(problem.Owner);
        if (!ReferenceEquals(problem.Owner, problem.Origin))
            Add(problem.Origin);

        void Add(OperationActivity operation)
        {
            var count = _counts.GetValueOrDefault(operation);
            var takes = problem.Takes(ProblemAnswer.Retry);
            count = (count.All + step, takes ? count.Retryable + step : count.Retryable, takes && problem.NeedsPermission ? count.Denied + step : count.Denied);
            if (count.All == 0)
                _counts.Remove(operation);
            else
                _counts[operation] = count;
        }
    }

    private long OrderOf(ProblemKey key) => Known(key)?.Order ?? ++_order;

    private Problem? Known(ProblemKey key) => _left.TryGetValue(key, out var left) ? left
        : _settled.TryGetValue(key, out var settled) ? settled.Problem : null;

    private void Settle(Problem problem, bool isSkipped)
    {
        Take(problem.Key);
        _settled[problem.Key] = new(problem, isSkipped);
    }

    private void Remember(Problem[] skipped)
    {
        if (skipped.Length != 0)
            _skips.Add(skipped);
    }

    // Takes out of the skips the problems that no Undo brings back any more, and the skips that then hold none.
    private void ForgetSkips(Func<Problem, bool> isGone)
    {
        for (var index = _skips.Count - 1; index >= 0; index--)
        {
            var kept = _skips[index].Where(problem => !isGone(problem)).ToArray();
            if (kept.Length == 0)
                _skips.RemoveAt(index);
            else
                _skips[index] = kept;
        }
    }

    private void End(Run run)
    {
        Read(run);
        ReadReport(run);
        // What is left now, the run did not reach: it ended early, or the file or its folder can't be opened any more.
        var givenBack = run.TakenOver.Where(IsLeft).ToArray();
        foreach (var group in givenBack.GroupBy(static problem => problem.Owner))
            _operations.TakeBack(group.Key, [.. group.Select(static problem => problem.Key.Source)]);
        foreach (var problem in givenBack.Concat(run.Asked.Where(asked => IsLeft(asked) &&
            asked.Pressed != ProblemAnswer.Retry)).ToArray())
        {
            // No run takes an answer to this question any more, so its file counts as skipped, and Undo asks again.
            if (problem.Question is not null)
                Settle(problem, isSkipped: true);
            else
                problem.HasFailedAgain |= run.Activity.State != OperationState.Stopped;
            Press(problem, null);
        }
        run.TakenOver.Clear();
        run.Asked.Clear();
        Changed?.Invoke();
        AnnounceRemaining(run);
    }

    /// <summary>Whether a problem waits for the person. A file that a rule of the person kept is listed, but it needs no answer,
    /// and neither does a file that an answer is working on.</summary>
    internal bool HasUnanswered => _left.Values.Any(NeedsAnswer);

    private static bool NeedsAnswer(Problem problem) => problem is { Pressed: null, Failure: not { Kept: not null } };

    private void AnnounceRemaining(Run run)
    {
        if (run.Activity is not (TransferActivity or ExtractActivity) || run.HasAnnounced || run.Activity.IsRestored || !ReferenceEquals(run, run.First) ||
            !(run.Activity.HasEnded || run.Activity.Turn is { Mode: TurnMode.SetAside, StalledTransfer: null }) ||
            !_left.Values.Any(problem => ReferenceEquals(problem.Owner, run.Activity) && NeedsAnswer(problem)))
            return;
        run.HasAnnounced = true;
        Remained?.Invoke();
    }

    /// <summary>What was read of one operation.</summary>
    /// <param name="first">The run the person started, when this one does its entries again.</param>
    private sealed class Run(OperationActivity activity, Run? first)
    {
        internal OperationActivity Activity { get; } = activity;
        internal Run First => first ?? this;
        internal ImmutableList<TransferFailure> Failures { get; set; } = [];
        internal int FailuresRead { get; set; }
        internal int HandledRead { get; set; }
        internal ImmutableDictionary<TransferQuestionId, TransferQuestion> Questions { get; set; } =
            ImmutableDictionary<TransferQuestionId, TransferQuestion>.Empty;
        internal List<Problem> Asked { get; } = [];
        internal HashSet<Problem> TakenOver { get; } = [];

        /// <summary>Whether Clear took the operation away while problems of its count remain.</summary>
        internal bool IsCleared { get; set; }

        /// <summary>Whether the count of problems includes this run's. Only a <see cref="First"/> run says so.</summary>
        internal bool HasProblems { get; set; }

        /// <summary>Whether <see cref="Remained"/> was raised for the run.</summary>
        internal bool HasAnnounced { get; set; }
    }
}

/// <summary>A problem that went away: the person skipped the file, or it was done after all.</summary>
internal readonly record struct Settled(Problem Problem, bool IsSkipped);
