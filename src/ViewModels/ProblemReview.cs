using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The person's work on the problems: what Find leaves, which reason is open, what is chosen, and the answers. The buttons act
/// only on problems that the page shows. It follows the problems only while its page is the visible one.
/// </summary>
public sealed class ProblemReview : INotifyPropertyChanged
{
    private readonly Problems _problems;
    private readonly Operations _operations;
    private readonly MainViewModel _shell;
    private readonly Func<int, string?, Task<bool>> _confirmReplace;
    private ProblemsSnapshot _shown = ProblemsSnapshot.Empty;
    private string _shownFind = string.Empty;
    private IReadOnlyList<Problem> _selection = [];
    // Null until the person opens or closes a folder; until then the page opens what fits.
    private HashSet<string>? _openFolders;
    private HashSet<(string, OperationId?)> _chosenFolders = [];
    private ProblemReason? _chosenReason;
    private HashSet<ProblemKey>? _narrowed;
    private ImmutableArray<Problem> _chosenInFolders = [];
    private bool _isAttached;
    private bool _isBuilding;
    private bool _isStale;
    private bool _isSearching;
    private bool _hasAnswered;

    /// <param name="shell">The window's model, whose visible page decides whether the review follows the problems.</param>
    /// <param name="confirmReplace">Asks before several files are overwritten: how many, and their folder when it is one.</param>
    internal ProblemReview(Problems problems, Operations operations, MainViewModel shell, Func<int, string?, Task<bool>> confirmReplace)
    {
        _problems = problems;
        _operations = operations;
        _shell = shell;
        _confirmReplace = confirmReplace;
        Lines = [.. Enum.GetValues<ProblemReason>().Select(reason => new ReasonLine(this, reason))];
        TakeBack = new(null, () => Undo(_problems.LastSkipped));
        Retry = InFolders(ProblemAnswer.Retry);
        KeepBoth = InFolders(ProblemAnswer.KeepBoth);
        Replace = InFolders(ProblemAnswer.Replace);
        Skip = InFolders(ProblemAnswer.Skip);
        shell.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MainViewModel.VisiblePage))
                FollowVisiblePage();
        };
        FollowVisiblePage();

        ProblemCommand InFolders(ProblemAnswer answer) => new(answer, () => Answer(answer, _chosenInFolders));
    }

    /// <summary>One line for each reason, in the order of <see cref="ProblemReason"/>. A line without problems is not shown.</summary>
    internal ImmutableArray<ReasonLine> Lines { get; }

    /// <summary>Undo of the last Skip.</summary>
    public ProblemCommand TakeBack { get; }
    public ProblemCommand Retry { get; }
    public ProblemCommand KeepBoth { get; }
    public ProblemCommand Replace { get; }
    public ProblemCommand Skip { get; }

    /// <summary>How many problems are left. Without one, it says what else kept files from being done.</summary>
    public string LeftText => HasProblems ? Strings.FormatCount("problems", "left", _problems.Left.Count)
        : _problems.Unfinished is { } unfinished ? unfinished.Message
        : _problems.HasUnanswered ? SkippedText : Strings.Get("problems", "none_left");
    public string SettledText => Strings.Format("problems", "settled", _problems.Settled.Count, _problems.Settled.Count + _problems.Left.Count);
    public string SkippedText => Strings.Format("operations", "skipped", _problems.Settled.Count(static settled => settled.IsSkipped));
    public string DoneText => WordTotals(_problems.ReadTotals());

    /// <summary>The one folder that <see cref="DoneText"/> names; null when it counts several or names none.</summary>
    public string? DoneFolder => _problems.ReadTotals().Destinations is [var only] ? only : null;
    public double Fraction => _problems.Settled.Count + _problems.Left.Count is var all and not 0 ? (double)_problems.Settled.Count / all : 0;
    public bool HasProblems => _problems.Left.Count != 0;

    /// <summary>Whether every file is done or was skipped by the person.</summary>
    public bool IsDone => !HasProblems && _problems.Unfinished is null && !_problems.HasUnanswered;

    /// <summary>Whether the page has something to show: a problem, or a reason whose files are all settled.</summary>
    public bool HasLines => HasProblems || _problems.Settled.Count != 0;

    /// <summary>Says that Find leaves nothing; empty while it leaves something.</summary>
    public string NothingFoundText => HasProblems && _shownFind.Length != 0 && _shown.Found.IsEmpty
        ? Strings.Format("problems", "nothing_found", _shownFind) : string.Empty;

    /// <summary>How many files the buttons of the folder grid would answer.</summary>
    public string ChosenText => _chosenInFolders.IsEmpty ? Strings.Get("problems", "none_chosen")
        : Strings.Format("problems", "chosen", _chosenInFolders.Length);

    /// <summary>The line under the list, about the chosen problems.</summary>
    internal ProblemFacts Facts { get; private set; } = ProblemFacts.None;

    /// <summary>The reason whose files the page lists; null while every line is closed.</summary>
    internal ReasonLine? Open { get; private set; }

    internal ImmutableArray<ProblemFolder> Folders { get; private set; } = [];

    /// <summary>Puts files of the open line in the order in which the page lists them.</summary>
    internal Func<IEnumerable<Problem>, IEnumerable<Problem>> InShownOrder { private get; set; } = static files => files;

    /// <summary>How many lines the folder grid has room for.</summary>
    internal int FolderRoom { get; set; } = 12;

    internal bool ShowsFolders
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            Rebuild();
        }
    }

    public string Find
    {
        get;
        set
        {
            var text = value.Trim();
            if (field == text)
                return;
            field = text;
            Notify();
            Rebuild();
        }
    } = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised when the open line, its files or its selection changed other than by the person's selection.</summary>
    internal event Action<IReadOnlyList<Problem>>? FilesChanged;

    /// <summary>Raised when the folder grid's lines changed. The argument tells whether the choice changed too, other than by
    /// the person's selection.</summary>
    internal event Action<bool>? FoldersChanged;

    /// <summary>Raised when the last file of a reason is settled, with the next reason that has problems.</summary>
    internal event Action<ReasonLine, ReasonLine?>? LineSettled;

    /// <summary>Raised when the person's answers settled the last problem.</summary>
    internal event Action? Finished;

    internal void Toggle(ReasonLine line)
    {
        Open = ReferenceEquals(Open, line) || line.Files.IsEmpty ? null : line;
        _selection = [];
        ShowOpen();
    }

    /// <summary>The files that the person selected in the open line. The line's buttons then act on them alone.</summary>
    internal void Select(IReadOnlyList<object> items)
    {
        if (Open is null)
            return;
        // A retry that failed again gives the file a new problem under the same key, and the table can still name the old one.
        var keys = items.OfType<Problem>().Select(static problem => problem.Key).ToHashSet();
        var files = Open.Files.Where(problem => keys.Contains(problem.Key)).ToArray();
        if (files.SequenceEqual(_selection))
            return;
        _selection = files;
        Open.Refresh();
        ReadFacts();
    }

    /// <summary>The lines that the person selected in the folder grid. Their problems are chosen.</summary>
    internal void Select(IReadOnlyList<ProblemFolder> rows)
    {
        var keys = rows.Select(static row => row.Key).ToHashSet();
        if (keys.SetEquals(_chosenFolders))
            return;
        // A selection that only lost rows keeps the narrower choice: the table drops a row whose files are settled or whose
        // folder closed, and the next answer must not reach more files because of it.
        if (keys.Count == 0 || !keys.IsSubsetOf(_chosenFolders))
        {
            _chosenReason = null;
            _narrowed = null;
        }
        _chosenFolders = keys;
        ReadChosenFolders();
    }

    /// <summary>Narrows the selected lines of the folder grid to one reason; null chooses them whole.</summary>
    internal void ChooseReason(ProblemReason? reason)
    {
        if (_chosenReason == reason && _narrowed is null)
            return;
        _chosenReason = reason;
        _narrowed = null;
        ReadChosenFolders();
    }

    /// <summary>Chooses only the problems of one part of <see cref="Facts"/>.</summary>
    internal void Narrow(ProblemPart part)
    {
        if (ShowsFolders)
        {
            var choosesAll = _chosenFolders.Count == 0;
            if (choosesAll)
                _chosenFolders = [.. Folders.Select(static folder => folder.Key)];
            _narrowed = [.. part.Problems.Select(static problem => problem.Key)];
            ReadChosenFolders();
            // The person's own rows stay selected: the table can't tell a selection of only some of them from a new choice.
            if (choosesAll)
                FoldersChanged?.Invoke(true);
            return;
        }
        if (part.Problems is not [var first, ..])
            return;
        Open = Lines[(int)first.Reason];
        _selection = part.Problems.Length == Open.Files.Length ? [] : part.Problems;
        ShowOpen();
    }

    internal void SetExpanded(ProblemFolder folder, bool isExpanded)
    {
        if (Find.Length == 0)
            _openFolders ??= OpenPaths(Folders);
        folder.IsExpanded = isExpanded;
        if (Find.Length != 0 || _openFolders is null)
            return;
        if (isExpanded)
            _openFolders.Add(folder.Path);
        else
            _openFolders.Remove(folder.Path);
    }

    internal bool IsChosen(ProblemFolder folder) => _chosenFolders.Contains(folder.Key);

    /// <summary>The problems that an answer on the line acts on: the selected ones, or all that the line shows.</summary>
    internal IReadOnlyList<Problem> ChosenIn(ReasonLine line) =>
        ReferenceEquals(line, Open) && _selection.Count != 0 ? _selection : line.Files;

    internal void Answer(ProblemAnswer answer, IReadOnlyList<Problem> chosen) => _ = Work.ObserveAsync(AnswerAsync(answer, chosen));

    internal void Undo(IReadOnlyList<Problem> skipped)
    {
        Find = string.Empty;
        _ = Work.ObserveAsync(_problems.UndoAsync(skipped));
    }

    /// <summary>Words everything again after the language changed.</summary>
    internal void RefreshText()
    {
        foreach (var problem in _shown.Found)
            problem.RefreshText();
        foreach (var line in Lines)
            line.Refresh();
        ReadChosenFolders();
        NotifyTotals();
    }

    private async Task AnswerAsync(ProblemAnswer answer, IReadOnlyList<Problem> chosen)
    {
        var taken = chosen.Where(problem => problem.Takes(answer)).ToArray();
        if (answer == ProblemAnswer.Replace && taken.Length > 1)
        {
            var folders = taken.Select(static problem => problem.Owner.Destination).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (!await _confirmReplace(taken.Length, folders is [{ } only] ? only : null))
                return;
        }
        _hasAnswered |= taken.Length != 0;
        await _problems.AnswerAsync(answer, taken);
    }

    private void FollowVisiblePage()
    {
        var isVisible = _shell.VisiblePage == PageId.Problems;
        if (isVisible == _isAttached)
            return;
        _isAttached = isVisible;
        if (isVisible)
        {
            _hasAnswered = false;
            _problems.Changed += Rebuild;
            _problems.Progressed += NotifyDone;
            Rebuild();
        }
        else
        {
            _problems.Changed -= Rebuild;
            _problems.Progressed -= NotifyDone;
        }
    }

    private void Rebuild()
    {
        _isStale = true;
        if (!_isBuilding && _isAttached)
            _ = Work.ObserveAsync(RebuildAsync());
    }

    // One build at a time. What changes meanwhile is in the next one, so a fast copy never queues builds.
    private async Task RebuildAsync()
    {
        _isBuilding = true;
        try
        {
            while (_isStale && _isAttached)
            {
                _isStale = false;
                var find = Find;
                var showsFolders = ShowsFolders;
                Problem[] left = [.. _problems.Left];
                Settled[] settled = [.. _problems.Settled];
                var (snapshot, folders) = await Task.Run(() =>
                {
                    var built = ProblemsSnapshot.Build(left, settled, find);
                    return (built, showsFolders ? ProblemFolder.Build(built.Found) : []);
                });
                // The person has typed on, so these are not the files that Find asks for.
                if (_isAttached && find == Find && showsFolders == ShowsFolders)
                    Publish(snapshot, folders);
            }
        }
        finally
        {
            _isBuilding = false;
        }
    }

    private void Publish(ProblemsSnapshot snapshot, ImmutableArray<ProblemFolder> folders)
    {
        var isNewFind = Find != _shownFind;
        // Everything that was found is settled, so the other problems come back.
        if (!isNewFind && Find.Length != 0 && snapshot.Found.IsEmpty && !_shown.Found.IsEmpty && snapshot.Left != 0)
        {
            Find = string.Empty;
            return;
        }

        var wasOpen = Open;
        var before = Open?.Files ?? [];
        var hadSelection = _selection;
        _shown = snapshot;
        _shownFind = Find;
        List<ReasonLine> settled = [];
        foreach (var line in Lines)
        {
            if (!line.Files.IsEmpty && snapshot.Groups[(int)line.Reason].Files.IsEmpty)
                settled.Add(line);
            line.Take(snapshot.Groups[(int)line.Reason]);
        }
        if (Open is { Files.IsEmpty: true })
            Open = null;
        if (isNewFind && Find.Length != 0 && Lines.Where(static line => !line.Files.IsEmpty).ToArray() is [var only])
            Open = only;

        // Before the lines change, so the focus is still where the person left it.
        foreach (var line in settled)
            LineSettled?.Invoke(line, Lines.Skip((int)line.Reason + 1).Concat(Lines).FirstOrDefault(static next => !next.Files.IsEmpty));

        _selection = Open is { } open && ReferenceEquals(open, wasOpen) ? Survivors(open.Files, before, isNewFind) : [];
        if (!ReferenceEquals(Open, wasOpen) || !before.SequenceEqual(Open?.Files ?? []) || !hadSelection.SequenceEqual(_selection))
            ShowOpen();
        else
            RefreshLines();

        if (ShowsFolders)
            TakeFolders(folders, isNewFind);
        ReadChosenFolders();
        NotifyTotals();
        _ = Work.ObserveAsync(FindProgramsAsync());
        if (snapshot.Left == 0 && _hasAnswered)
        {
            _hasAnswered = false;
            if (IsDone)
                Finished?.Invoke();
        }
    }

    /// <summary>The selected files that are still listed. When an answer took them all, the file that took their place is
    /// selected, because without a selection the next press of the same button would take the whole reason.</summary>
    private IReadOnlyList<Problem> Survivors(ImmutableArray<Problem> files, ImmutableArray<Problem> before, bool isNewFind)
    {
        if (_selection.Count == 0)
            return [];
        var keys = _selection.Select(static problem => problem.Key).ToHashSet();
        var left = files.Where(problem => keys.Contains(problem.Key)).ToArray();
        if (left.Length != 0 || isNewFind)
            return left;
        var place = InShownOrder(before).TakeWhile(problem => !keys.Contains(problem.Key)).Count();
        return [InShownOrder(files).ElementAt(Math.Min(place, files.Length - 1))];
    }

    private void TakeFolders(ImmutableArray<ProblemFolder> folders, bool isNewFind)
    {
        // Find opens the folders of what it finds, and the person's own folders come back after it.
        var open = Find.Length == 0 && _openFolders is { } own ? own
            : Find.Length != 0 && !isNewFind && !Folders.IsEmpty ? OpenPaths(Folders)
            : ProblemFolder.OpenWhatFits(folders, FolderRoom);
        Expand(folders);
        Folders = folders;
        if (isNewFind)
        {
            _chosenFolders = Find.Length == 0 ? [] : [.. folders.Select(static folder => folder.Key)];
            _chosenReason = null;
            _narrowed = null;
        }
        FoldersChanged?.Invoke(isNewFind);

        void Expand(ImmutableArray<ProblemFolder> rows)
        {
            foreach (var row in rows)
            {
                row.IsExpanded = row.File is null && open.Contains(row.Path);
                Expand(row.Children);
            }
        }
    }

    private static HashSet<string> OpenPaths(ImmutableArray<ProblemFolder> rows)
    {
        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Read(rows);
        return open;

        void Read(ImmutableArray<ProblemFolder> lines)
        {
            foreach (var line in lines.Where(static line => line.IsExpanded))
            {
                open.Add(line.Path);
                Read(line.Children);
            }
        }
    }

    private void ReadChosenFolders()
    {
        var chosen = new Dictionary<ProblemKey, Problem>();
        if (ShowsFolders && _chosenFolders.Count != 0)
            Read(Folders);
        _chosenInFolders = [.. chosen.Values];
        foreach (var command in new[] { Retry, KeepBoth, Replace, Skip })
            command.Show(_chosenInFolders);
        Notify(nameof(ChosenText));
        ReadFacts();

        void Read(ImmutableArray<ProblemFolder> rows)
        {
            foreach (var row in rows)
            {
                var isChosen = _chosenFolders.Contains(row.Key);
                row.ChosenReason = isChosen ? _chosenReason : null;
                if (isChosen)
                {
                    foreach (var problem in row.Problems)
                    {
                        if ((_chosenReason is null || problem.Reason == _chosenReason) && _narrowed?.Contains(problem.Key) != false)
                            chosen.TryAdd(problem.Key, problem);
                    }
                }
                Read(row.Children);
            }
        }
    }

    private void ShowOpen()
    {
        FilesChanged?.Invoke(_selection);
        RefreshLines();
        ReadFacts();
    }

    private void RefreshLines()
    {
        foreach (var line in Lines)
            line.Refresh();
        TakeBack.Show(_problems.LastSkipped);
    }

    private void ReadFacts()
    {
        IReadOnlyList<Problem> chosen = ShowsFolders ? _chosenInFolders.IsEmpty ? _shown.Found : _chosenInFolders
            : Open is { } line ? ChosenIn(line) : _shown.Found;
        Facts = ProblemFacts.Read(chosen);
        Notify(nameof(Facts));
    }

    /// <summary>Names the programs that use the files, in one search at a time for all files that no search has asked about.</summary>
    private async Task FindProgramsAsync()
    {
        if (_isSearching)
            return;
        _isSearching = true;
        try
        {
            while (_isAttached)
            {
                var asked = _problems.Left.Where(static problem => problem is { Programs: null, Failure.Blocked: not null, Reason: ProblemReason.InUse })
                    .ToArray();
                if (asked.Length == 0 ||
                    await _operations.FindProgramsAsync([.. asked.Select(static problem => problem.Failure!.Blocked!.Value)]) is not { } programs)
                    return;
                for (var index = 0; index < asked.Length; index++)
                    asked[index].Programs = programs[index];
                ReadFacts();
            }
        }
        finally
        {
            _isSearching = false;
        }
    }

    private static string WordTotals(ProblemTotals totals)
    {
        if (totals.Destinations.IsEmpty)
            return string.Empty;
        var place = totals.Destinations is [var only] ? only : Strings.FormatCount("operations", "folders", totals.Destinations.Length);
        return (totals.Total, totals.IsMove) switch
        {
            ({ } total, false) => Strings.Format("problems", "copied_of_total", totals.Done, total, place),
            ({ } total, true) => Strings.Format("problems", "moved_of_total", totals.Done, total, place),
            (null, false) => Strings.Format("problems", "copied_to", totals.Done, place),
            (null, true) => Strings.Format("problems", "moved_to", totals.Done, place)
        };
    }

    private void NotifyTotals()
    {
        Notify(nameof(LeftText));
        Notify(nameof(SettledText));
        Notify(nameof(SkippedText));
        Notify(nameof(Fraction));
        Notify(nameof(HasProblems));
        Notify(nameof(IsDone));
        Notify(nameof(HasLines));
        Notify(nameof(NothingFoundText));
        NotifyDone();
    }

    private void NotifyDone()
    {
        Notify(nameof(DoneFolder));
        Notify(nameof(DoneText));
    }

    private void Notify([CallerMemberName] string property = "") => PropertyChanged?.Invoke(this, new(property));
}

/// <summary>A reason on the page: how many files it has, what became of them, and its answers.</summary>
public sealed class ReasonLine : INotifyPropertyChanged
{
    private readonly ProblemReview _review;
    private ReasonGroup _group;

    internal ReasonLine(ProblemReview review, ProblemReason reason)
    {
        _review = review;
        Reason = reason;
        _group = new(reason, [], 0, []);
        Retry = With(ProblemAnswer.Retry);
        KeepBoth = With(ProblemAnswer.KeepBoth);
        Replace = With(ProblemAnswer.Replace);
        Skip = With(ProblemAnswer.Skip);
        TakeBack = new(null, () => review.Undo(_group.Skipped));

        ProblemCommand With(ProblemAnswer answer) => new(answer, () => review.Answer(answer, review.ChosenIn(this)));
    }

    public ProblemReason Reason { get; }
    internal ImmutableArray<Problem> Files => _group.Files;

    public ProblemCommand Retry { get; }
    public ProblemCommand KeepBoth { get; }
    public ProblemCommand Replace { get; }
    public ProblemCommand Skip { get; }

    /// <summary>Undo of every skip of this reason.</summary>
    public ProblemCommand TakeBack { get; }

    public bool IsShown => !Files.IsEmpty || _group.Done != 0 || !_group.Skipped.IsEmpty;
    public bool IsSettled => Files.IsEmpty;
    public bool IsOpen => ReferenceEquals(_review.Open, this);
    public bool HasQuestions => Reason == ProblemReason.Exists;
    public bool CanRetry => !IsSettled && Reason is not (ProblemReason.Exists or ProblemReason.TooLarge);
    public bool CanAnswer => !IsSettled && HasQuestions;
    public bool CanTakeBack => IsSettled && !_group.Skipped.IsEmpty;

    public string Title => Reason switch
    {
        ProblemReason.InUse => Strings.Get("problems", "reason_in_use"),
        ProblemReason.AccessDenied => Strings.Get("problems", "reason_access_denied"),
        ProblemReason.Exists => Strings.Get("problems", "reason_exists"),
        ProblemReason.Unreadable => Strings.Get("problems", "reason_unreadable"),
        ProblemReason.TooLarge => Strings.Get("problems", "reason_too_large"),
        ProblemReason.NotFound => Strings.Get("problems", "reason_not_found"),
        _ => Strings.Get("problems", "other_problems")
    };

    /// <summary>The second text line: what became of the files, what is chosen, or how many there are.</summary>
    public string Fact
    {
        get
        {
            string? text = null;
            if (Files.IsEmpty)
            {
                if (_group.Done != 0)
                    text = Strings.Format("problems", "done", _group.Done);
                if (!_group.Skipped.IsEmpty)
                    text = Append(text, Strings.Format("operations", "skipped", _group.Skipped.Length));
                return text ?? string.Empty;
            }
            var chosen = _review.ChosenIn(this).Count;
            text = chosen < Files.Length ? Strings.Format("problems", "selected_of", chosen, Files.Length)
                : Strings.FormatCount("operations", "files", Files.Length);
            var running = Files.Count(static problem => problem.Pressed is not null);
            if (running != 0)
                return Append(text, Strings.Format("problems", "running", running));
            var again = Files.Count(static problem => problem.HasFailedAgain);
            return again == 0 ? text : Append(text, Strings.Format("problems", "failed_again_count", again));

            static string Append(string? text, string part) => text is null ? part : OperationText.Join(text, part);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Take(ReasonGroup group) => _group = group;

    internal void Refresh()
    {
        var chosen = _review.ChosenIn(this);
        Retry.Show(chosen);
        KeepBoth.Show(chosen);
        Replace.Show(chosen);
        Skip.Show(chosen);
        TakeBack.Show(_group.Skipped);
        // Every bound value of the line follows from the same few facts.
        PropertyChanged?.Invoke(this, new(string.Empty));
    }
}

/// <summary>A button that answers problems, or that takes a skip back. Its tooltip says how many files it takes.</summary>
public sealed class ProblemCommand : INotifyPropertyChanged
{
    private readonly ProblemAnswer? _answer;
    private int _count;

    /// <param name="answer">Null for Undo.</param>
    internal ProblemCommand(ProblemAnswer? answer, Action run)
    {
        _answer = answer;
        Command = new(run, () => _count != 0);
    }

    public OperationCommand Command { get; }

    public string ToolTip => _answer switch
    {
        ProblemAnswer.Retry => Strings.FormatCount("problems", "retry_tip", _count),
        ProblemAnswer.KeepBoth => Strings.FormatCount("problems", "keep_both_tip", _count),
        ProblemAnswer.Replace => Strings.FormatCount("problems", "replace_tip", _count),
        ProblemAnswer.Skip => Strings.FormatCount("problems", "skip_tip", _count),
        _ => Strings.FormatCount("problems", "undo_tip", _count)
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Show(IReadOnlyCollection<Problem> chosen)
    {
        var count = chosen.Count(problem => _answer is { } answer ? problem.Takes(answer) : Problems.CanUndo(problem));
        var couldRun = _count != 0;
        _count = count;
        PropertyChanged?.Invoke(this, new(nameof(ToolTip)));
        if (couldRun != (count != 0))
            Command.Refresh();
    }
}
