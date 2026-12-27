using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The person's work on the files that were not done: what Find leaves, which reasons and folders are open, what is
/// chosen, and the answers. The buttons act only on files that the person chose. It builds the lists only while a Not
/// done tab of the File operations page shows.
/// </summary>
public sealed class ProblemReview : INotifyPropertyChanged
{
    private readonly Problems _problems;
    private readonly Operations _operations;
    private readonly OperationLanes _lanes;
    private readonly Func<int, string?, Task<bool>> _confirmReplace;
    private ProblemsSnapshot _shown = ProblemsSnapshot.Empty;
    private string _shownFind = string.Empty;
    // The rows that the person selected on the reason tab: reasons, taken with all their files, and single files.
    private HashSet<ProblemReason> _chosenReasons = [];
    private IReadOnlyList<Problem> _chosenFiles = [];
    // The reasons that the person opened. Find opens every reason that it shows, and these come back after it.
    private readonly HashSet<ProblemReason> _openReasons = [];
    // Null until the person opens or closes a folder; until then the page opens what fits.
    private HashSet<string>? _openFolders;
    private HashSet<(string Path, ProblemKey? File)> _chosenFolders = [];
    private ProblemReason? _chosenReason;
    private HashSet<ProblemKey>? _narrowed;
    private ImmutableArray<Problem> _chosen = [];
    private bool _isWatching;
    private bool _isAttached;
    private bool _isBuilding;
    private bool _isStale;
    private bool _isSearching;
    private bool _isRead;
    private bool _wantsQuestion;
    // The operation whose files the person asked for; null once they are selected.
    private OperationActivity? _wanted;

    /// <param name="lanes">The page's model: it tells whether the page is the visible one and a Not done tab is open.</param>
    /// <param name="confirmReplace">Asks before several files are overwritten: how many, and their folder when it is one.</param>
    internal ProblemReview(Problems problems, Operations operations, OperationLanes lanes, Func<int, string?, Task<bool>> confirmReplace)
    {
        _problems = problems;
        _operations = operations;
        _lanes = lanes;
        _confirmReplace = confirmReplace;
        Lines = [.. Enum.GetValues<ProblemReason>().Select(static reason => new ReasonLine(reason))];
        TakeBack = new(null, () => Undo(_problems.NextUndo));
        Retry = OfChosen(ProblemAnswer.Retry);
        KeepBoth = OfChosen(ProblemAnswer.KeepBoth);
        Replace = OfChosen(ProblemAnswer.Replace);
        Skip = OfChosen(ProblemAnswer.Skip);
        Unlock = new UnlockOffer(operations);
        lanes.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(OperationLanes.IsAttached) or nameof(OperationLanes.ShowsNotDone))
                FollowPage();
        };
        FollowPage();

        ProblemCommand OfChosen(ProblemAnswer answer) => new(answer, () => Answer(answer, _chosen));
    }

    /// <summary>One line for each reason, in the order of <see cref="ProblemReason"/>.</summary>
    internal ImmutableArray<ReasonLine> Lines { get; }

    /// <summary>The reasons that have files, which are the rows of the reason tab. A reason's files are its child rows.</summary>
    internal IReadOnlyList<ReasonLine> Rows { get; private set; } = [];

    /// <summary>Undo of the last Skip; pressed again, of the Skip before it.</summary>
    public ProblemCommand TakeBack { get; }
    public ProblemCommand Retry { get; }
    public ProblemCommand KeepBoth { get; }
    public ProblemCommand Replace { get; }
    public ProblemCommand Skip { get; }

    /// <summary>Unlock, while the chosen files hold all that one Delete or Move left in use.</summary>
    public UnlockOffer Unlock { get; }

    /// <summary>How many files were not done, for the tab's name; empty without one.</summary>
    public string CountText => HasProblems ? _problems.Left.Count.ToString("N0", CultureInfo.CurrentCulture) : string.Empty;
    public bool HasProblems => _problems.Left.Count != 0;

    /// <summary>How many files the answers settled and how many were skipped; empty before the first answer.</summary>
    public string SettledText
    {
        get
        {
            var settled = _problems.Settled.Count;
            if (settled == 0)
                return string.Empty;
            var text = Strings.Format("problems", "settled", settled, settled + _problems.Left.Count);
            var skipped = _problems.Settled.Count(static one => one.IsSkipped);
            return skipped == 0 ? text : OperationText.Join(text, Strings.Format("operations", "skipped", skipped));
        }
    }

    /// <summary>What a table says while it has no row: that Find leaves nothing, or that no file is left.</summary>
    public string EmptyText => HasProblems && _shownFind.Length != 0 && _shown.Found.IsEmpty
        ? Strings.Format("problems", "nothing_found", _shownFind) : Strings.Get("problems", "no_files");

    /// <summary>How many files the buttons would answer.</summary>
    public string ChosenText => _chosen.IsEmpty ? Strings.Get("problems", "none_chosen")
        : Strings.Format("problems", "chosen", _chosen.Length);

    /// <summary>Whether the files come from more than one operation, so each row names its operation.</summary>
    public bool ShowsOperations { get; private set; }

    /// <summary>The line under the list, about the chosen files, or about all of them while none is chosen.</summary>
    internal ProblemFacts Facts { get; private set; } = ProblemFacts.None;

    internal ImmutableArray<ProblemFolder> Folders { get; private set; } = [];

    /// <summary>Puts files of one reason in the order in which the page lists them.</summary>
    internal Func<IEnumerable<Problem>, IEnumerable<Problem>> InShownOrder { private get; set; } = static files => files;

    /// <summary>How many lines the folder grid has room for.</summary>
    internal int FolderRoom { get; set; } = 12;

    /// <summary>Whether the files are grouped by folder; otherwise by reason.</summary>
    internal bool ShowsFolders
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            // At once, so no button acts on what was chosen on the tab that is no longer shown.
            ReadChosen();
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

    /// <summary>Raised when the rows of the reason tab changed: a reason came or went, files came or went, or a reason opened
    /// or closed other than by the person. The argument is the rows to select, none for an empty list, or null when the
    /// selection stays.</summary>
    internal event Action<IReadOnlyList<ProblemRow>?>? ReasonsChanged;

    /// <summary>Raised when the folder grid's lines changed. The argument tells whether the choice changed too, other than by
    /// the person's selection.</summary>
    internal event Action<bool>? FoldersChanged;

    /// <summary>The rows that the person selected on the reason tab. A reason is taken with all its files.</summary>
    internal void Select(IReadOnlyList<object> items)
    {
        var reasons = items.OfType<ReasonLine>().Select(static line => line.Reason).ToHashSet();
        // A retry that failed again gives the file a new problem under the same key, and the table can still name the old one.
        var keys = items.OfType<Problem>().Select(static problem => problem.Key).ToHashSet();
        Problem[] files = keys.Count == 0 ? [] : [.. _shown.Found.Where(problem => keys.Contains(problem.Key))];
        if (reasons.SetEquals(_chosenReasons) && files.SequenceEqual(_chosenFiles))
            return;
        _chosenReasons = reasons;
        _chosenFiles = files;
        ReadChosen();
    }

    /// <summary>The lines that the person selected in the folder grid. Their files are chosen.</summary>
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
        ReadChosen();
    }

    /// <summary>Narrows the selected lines of the folder grid to one reason; null chooses them whole.</summary>
    internal void ChooseReason(ProblemReason? reason)
    {
        if (_chosenReason == reason && _narrowed is null)
            return;
        _chosenReason = reason;
        _narrowed = null;
        ReadChosen();
    }

    /// <summary>Chooses only the files of one part of <see cref="Facts"/>.</summary>
    internal void Narrow(ProblemPart part)
    {
        if (ShowsFolders)
        {
            var choosesAll = _chosenFolders.Count == 0;
            if (choosesAll)
                _chosenFolders = [.. Folders.Select(static folder => folder.Key)];
            _narrowed = [.. part.Problems.Select(static problem => problem.Key)];
            ReadChosen();
            // The person's own rows stay selected: the table can't tell a selection of only some of them from a new choice.
            if (choosesAll)
                FoldersChanged?.Invoke(true);
            return;
        }

        if (part.Problems.IsEmpty)
            return;
        var rows = SelectRows(part.Problems, asFiles: false);
        ReadChosen();
        ReasonsChanged?.Invoke(rows);
    }

    /// <summary>Selects files on the reason tab. A reason whose files are all among them is selected as one row; of another
    /// reason, the files themselves.</summary>
    /// <param name="asFiles">Selects the files of every reason, so a file that comes to the reason later is not chosen with them.</param>
    private List<ProblemRow> SelectRows(IEnumerable<Problem> chosen, bool asFiles)
    {
        List<ProblemRow> rows = [];
        List<Problem> files = [];
        HashSet<ProblemReason> reasons = [];
        foreach (var group in chosen.GroupBy(static problem => problem.Reason))
        {
            var line = Lines[(int)group.Key];
            var own = group.ToArray();
            if (!asFiles && own.Length == line.Files.Length)
            {
                reasons.Add(line.Reason);
                rows.Add(line);
                continue;
            }
            SetExpanded(line, isExpanded: true);
            files.AddRange(own);
            rows.AddRange(own);
        }
        _chosenReasons = reasons;
        _chosenFiles = files;
        return rows;
    }

    internal void SetExpanded(ReasonLine line, bool isExpanded)
    {
        line.IsExpanded = isExpanded;
        if (Find.Length != 0)
            return;
        if (isExpanded)
            _openReasons.Add(line.Reason);
        else
            _openReasons.Remove(line.Reason);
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

    /// <summary>Selects the first file that waits for an answer, when the files are read. Find is emptied, so the file
    /// is listed.</summary>
    internal void ChooseFirstQuestion()
    {
        _wantsQuestion = true;
        Find = string.Empty;
        Rebuild();
    }

    /// <summary>Selects the files that an operation did not do and opens their reasons, when the files are read. Find is
    /// emptied, so every one of them is listed.</summary>
    internal void ChooseFilesOf(OperationActivity operation)
    {
        _wanted = operation;
        Find = string.Empty;
        Rebuild();
    }

    /// <summary>Words everything again after the language changed.</summary>
    internal void RefreshText()
    {
        Unlock.RefreshText();
        foreach (var problem in _shown.Found)
            problem.RefreshText();
        foreach (var line in Lines)
            line.Refresh();
        ReadChosen();
        NotifyTotals();
    }

    private void Answer(ProblemAnswer answer, IReadOnlyList<Problem> chosen) => _ = Work.ObserveAsync(AnswerAsync(answer, chosen));

    private void Undo(IReadOnlyList<Problem> skipped)
    {
        Find = string.Empty;
        _ = Work.ObserveAsync(_problems.UndoAsync(skipped));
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
        if (taken.Length != 0)
            ForgetGroups();
        await _problems.AnswerAsync(answer, taken);
    }

    // A reason or a folder was answered with all its files. Nothing stays selected then: a file that comes to the
    // reason or the folder afterwards is one that the person did not see, and the next press must not take it.
    private void ForgetGroups()
    {
        if (ShowsFolders)
        {
            if (_chosenFolders.All(static key => key.File is not null))
                return;
            _chosenFolders = [];
            _chosenReason = null;
            _narrowed = null;
            ReadChosen();
            FoldersChanged?.Invoke(true);
            return;
        }
        if (_chosenReasons.Count == 0)
            return;
        _chosenReasons = [];
        _chosenFiles = [];
        ReadChosen();
        ReasonsChanged?.Invoke([]);
    }

    // The tab's count follows the problems while the page shows. The lists follow them only while a Not done tab is open.
    private void FollowPage()
    {
        if (_lanes.IsAttached != _isWatching)
        {
            _isWatching = _lanes.IsAttached;
            if (_isWatching)
                _problems.Changed += OnProblemsChanged;
            else
                _problems.Changed -= OnProblemsChanged;
            NotifyTotals();
        }
        var isAttached = _isWatching && _lanes.ShowsNotDone;
        if (isAttached == _isAttached)
            return;
        _isAttached = isAttached;
        if (isAttached)
            Rebuild();
    }

    private void OnProblemsChanged()
    {
        if (_isAttached)
            Rebuild();
        else
            NotifyTotals();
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
                var (snapshot, folders, severalOperations) = await Task.Run(() =>
                {
                    var built = ProblemsSnapshot.Build(left, find);
                    return (built, showsFolders ? ProblemFolder.Build(built.Found) : [],
                        built.Found.Select(static problem => problem.Key.Origin).Distinct().Skip(1).Any());
                });
                // The person has typed on, so these are not the files that Find asks for.
                if (_isAttached && find == Find && showsFolders == ShowsFolders)
                    Publish(snapshot, folders, severalOperations);
            }
        }
        finally
        {
            _isBuilding = false;
        }
    }

    private void Publish(ProblemsSnapshot snapshot, ImmutableArray<ProblemFolder> folders, bool severalOperations)
    {
        var isNewFind = Find != _shownFind;
        // Everything that was found is settled, so the other problems come back.
        if (!isNewFind && Find.Length != 0 && snapshot.Found.IsEmpty && !_shown.Found.IsEmpty && snapshot.Left != 0)
        {
            Find = string.Empty;
            return;
        }

        var before = _shown;
        _shown = snapshot;
        _shownFind = Find;
        var changed = false;
        foreach (var line in Lines)
        {
            var files = snapshot.Groups[(int)line.Reason].Files;
            changed |= !files.SequenceEqual(line.Files);
            line.Take(files);
            // Find opens the reasons of what it finds, and the person's own reasons come back after it.
            if (isNewFind)
            {
                var isExpanded = Find.Length != 0 || _openReasons.Contains(line.Reason);
                changed |= isExpanded != line.IsExpanded;
                line.IsExpanded = isExpanded;
            }
        }

        // The person asked for the first question that has no answer yet: its reason opens, and the file is the one
        // selected row.
        var asked = _wantsQuestion
            ? Lines.SelectMany(line => InShownOrder(line.Files)).FirstOrDefault(static file => file is { Question: not null, Pressed: null })
            : null;
        _wantsQuestion = false;
        if (asked is not null)
        {
            SetExpanded(Lines[(int)asked.Reason], isExpanded: true);
            _chosenReasons = [];
            _chosenFiles = [asked];
            changed = true;
        }

        List<ProblemRow>? wanted = null;
        if (_wanted is { } operation && !ShowsFolders)
        {
            wanted = SelectRows(snapshot.Found.Where(file => ReferenceEquals(file.Owner, operation) || ReferenceEquals(file.Origin, operation)),
                asFiles: true);
            changed = true;
        }
        _wanted = null;

        var hadFiles = _chosenFiles;
        var hadReasons = _chosenReasons.Count != 0;
        _chosenReasons.RemoveWhere(reason => Lines[(int)reason].Files.IsEmpty);
        // The folder tab answers by folder, so there no file of this tab takes the place of one that left.
        _chosenFiles = Survivors(before, isNewFind || hadReasons || ShowsFolders);
        // The table keeps a row's selection by its key, and drops the rows that left. It only has to learn of the file
        // that took the place of answered ones. A selection that only lost files is not announced, because the table
        // scrolls to an announced selection, and that would move the list under a person who reads on while a copy works.
        var hadKeys = hadFiles.Select(static file => file.Key).ToHashSet();
        var replaced = _chosenFiles.Any(file => !hadKeys.Contains(file.Key));
        // The first list is announced also when it is empty, so the table stops saying that it loads.
        if (changed || replaced || !_isRead)
        {
            _isRead = true;
            Rows = [.. Lines.Where(static line => !line.Files.IsEmpty)];
            ReasonsChanged?.Invoke(wanted ?? (replaced || asked is not null ? [.. _chosenFiles] : null));
        }
        foreach (var line in Lines)
            line.Refresh();
        TakeBack.Show(_problems.NextUndo);

        if (ShowsFolders)
            TakeFolders(folders, isNewFind);
        ReadChosen();
        if (severalOperations != ShowsOperations)
        {
            ShowsOperations = severalOperations;
            Notify(nameof(ShowsOperations));
        }
        NotifyTotals();
        _ = Work.ObserveAsync(FindProgramsAsync());
    }

    /// <summary>The selected files that are still listed. When an answer took them all and no reason was selected, the file
    /// that took their place is selected, so the person answers one file after the other. With a reason selected nothing takes
    /// the place, because the next press of the same button would then take a file that the person did not select.</summary>
    /// <param name="takesNoPlace">A new Find or a selected reason: no file takes the place of the ones that left.</param>
    private IReadOnlyList<Problem> Survivors(ProblemsSnapshot before, bool takesNoPlace)
    {
        if (_chosenFiles.Count == 0)
            return [];
        var keys = _chosenFiles.Select(static problem => problem.Key).ToHashSet();
        Problem[] left = [.. _shown.Found.Where(problem => keys.Contains(problem.Key))];
        if (left.Length != 0 || takesNoPlace)
            return left;
        var reason = (int)_chosenFiles[0].Reason;
        var files = _shown.Groups[reason].Files;
        if (files.IsEmpty)
            return [];
        var place = InShownOrder(before.Groups[reason].Files).TakeWhile(problem => !keys.Contains(problem.Key)).Count();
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

    /// <summary>Reads the files that the open tab's selection chooses. The buttons and the facts follow them.</summary>
    private void ReadChosen()
    {
        var chosen = new Dictionary<ProblemKey, Problem>();
        if (ShowsFolders)
        {
            if (_chosenFolders.Count != 0)
                Read(Folders);
        }
        else
        {
            foreach (var reason in _chosenReasons)
            {
                foreach (var problem in Lines[(int)reason].Files)
                    chosen.TryAdd(problem.Key, problem);
            }
            foreach (var problem in _chosenFiles)
                chosen.TryAdd(problem.Key, problem);
        }
        _chosen = [.. chosen.Values];
        foreach (var command in new[] { Retry, KeepBoth, Replace, Skip })
            command.Show(_chosen);
        Unlock.Show(FindLocked(chosen));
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

    /// <returns>The one ended Delete or Move whose files in use are all chosen; null for none and for several.</returns>
    private static OperationActivity? FindLocked(Dictionary<ProblemKey, Problem> chosen)
    {
        var locked = chosen.Values.Where(static problem => problem.IsEntry && UnlockOffer.IsFor(problem.Owner))
            .GroupBy(static problem => problem.Owner).Take(2).ToArray();
        return locked is [var files] && files.Key.InUse!.Entries.All(entry =>
            chosen.ContainsKey(new(entry.Entry, files.First().Key.Origin))) ? files.Key : null;
    }

    private void ReadFacts()
    {
        Facts = ProblemFacts.Read(_chosen.IsEmpty ? _shown.Found : _chosen);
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
                var asked = _problems.Left.Where(static problem => problem is { Programs: null, Blocked: not null, Reason: ProblemReason.InUse })
                    .ToArray();
                if (asked.Length == 0 ||
                    await _operations.FindProgramsAsync([.. asked.Select(static problem => problem.Blocked!.Value)]) is not { } programs)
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

    private void NotifyTotals()
    {
        Notify(nameof(CountText));
        Notify(nameof(HasProblems));
        Notify(nameof(SettledText));
        Notify(nameof(EmptyText));
    }

    private void Notify([CallerMemberName] string property = "") => PropertyChanged?.Invoke(this, new(property));
}

/// <summary>A reason on the reason tab: a row with how many files it has and what became of them. Its files are its child
/// rows.</summary>
public sealed class ReasonLine : ProblemRow
{
    private readonly object _key;
    // The table's worker reads both, so the UI thread replaces each whole.
    private volatile Problem[] _files = [];
    private volatile bool _isExpanded;

    internal ReasonLine(ProblemReason reason)
    {
        Reason = reason;
        _key = reason;
    }

    public ProblemReason Reason { get; }
    internal ImmutableArray<Problem> Files => ImmutableCollectionsMarshal.AsImmutableArray(_files);

    internal override object RowKey => _key;
    internal override IEnumerable<ProblemRow> Children => _files;
    internal override bool IsExpanded { get => _isExpanded; set => _isExpanded = value; }

    public override string Name => Reason switch
    {
        ProblemReason.InUse => Strings.Get("problems", "reason_in_use"),
        ProblemReason.AccessDenied => Strings.Get("problems", "reason_access_denied"),
        ProblemReason.Exists => Strings.Get("problems", "reason_exists"),
        ProblemReason.KeptNewer => Strings.Get("problems", "reason_kept_newer"),
        ProblemReason.KeptSameDate => Strings.Get("problems", "reason_kept_same_date"),
        ProblemReason.Unreadable => Strings.Get("problems", "reason_unreadable"),
        ProblemReason.TooLarge => Strings.Get("problems", "reason_too_large"),
        ProblemReason.NotFound => Strings.Get("problems", "reason_not_found"),
        ProblemReason.Damaged => Strings.Get("problems", "reason_damaged"),
        _ => Strings.Get("problems", "other_problems")
    };

    // A file that Windows could not read may be read on the next try. A file that fails again points at the drive.
    public override string? ToolTip => Reason == ProblemReason.Unreadable ? Strings.Get("problems", "unreadable_tip") : null;

    /// <summary>How many files the reason has. It stands in the Folder column, which a reason has no use for.</summary>
    public override string Place => Strings.FormatCount("operations", "files", _files.Length);

    /// <summary>What became of the files: how many an answer is working on, or how many failed again.</summary>
    public override string Detail
    {
        get
        {
            var files = _files;
            var running = files.Count(static problem => problem.Pressed is not null);
            if (running != 0)
                return Strings.Format("problems", "running", running);
            var again = files.Count(static problem => problem.HasFailedAgain);
            return again == 0 ? string.Empty : Strings.Format("problems", "failed_again_count", again);
        }
    }

    public override bool HasWarning => _files.Any(static problem => problem.HasFailedAgain) && !_files.Any(static problem => problem.Pressed is not null);

    /// <summary>The size of the files, with how many sizes are unknown.</summary>
    public override string SizeText
    {
        get
        {
            var files = _files;
            return ByteSize.Total(files.Length, files.Count(static problem => problem.Size is null),
                (ulong)files.Sum(static problem => problem.Size ?? 0)) ?? string.Empty;
        }
    }

    internal override long? SizeValue => null;

    public override string Glyph => Reason switch
    {
        ProblemReason.InUse => Segoe.Lock,
        ProblemReason.AccessDenied => Segoe.Shield,
        ProblemReason.Exists => Segoe.Files,
        ProblemReason.KeptNewer => Segoe.CalendarClock,
        ProblemReason.KeptSameDate => Segoe.File,
        ProblemReason.Unreadable => Segoe.HardDrive,
        ProblemReason.TooLarge => Segoe.Maximize,
        ProblemReason.NotFound => Segoe.FileSearch,
        ProblemReason.Damaged => Segoe.CircleX,
        _ => Segoe.CircleQuestionMark
    };

    internal void Take(ImmutableArray<Problem> files) => _files = ImmutableCollectionsMarshal.AsArray(files) ?? [];

    /// <summary>Announces every value of the row: all of them follow from the files.</summary>
    internal void Refresh() => Notify(string.Empty);
}

/// <summary>A button that answers problems, or that takes a skip back. Its tooltip says how many files it takes, or why it takes
/// none.</summary>
public sealed class ProblemCommand : INotifyPropertyChanged
{
    private readonly ProblemAnswer? _answer;
    private int _count;
    private bool _isChosen;
    private bool _isInProgress;
    private bool _asksPermission;

    /// <param name="answer">Null for Undo.</param>
    internal ProblemCommand(ProblemAnswer? answer, Action run)
    {
        _answer = answer;
        Command = new(run, () => _count != 0);
    }

    public OperationCommand Command { get; }

    public string ToolTip => _answer switch
    {
        null when _count == 0 => Strings.Get("problems", "undo_off_tip"),
        not null when !_isChosen => Strings.Get("problems", "none_chosen_tip"),
        ProblemAnswer.Retry when _count == 0 => Strings.Get("problems", "retry_off_tip"),
        ProblemAnswer.KeepBoth or ProblemAnswer.Replace when _count == 0 => Strings.Get("problems", "existing_off_tip"),
        ProblemAnswer.Skip when _count == 0 => _isInProgress ? Strings.Get("problems", "skip_off_tip") : Strings.Get("problems", "skip_none_tip"),
        ProblemAnswer.Retry when _asksPermission => Strings.FormatCount("problems", "retry_permission_tip", _count),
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
        _isChosen = chosen.Count != 0;
        _asksPermission = _answer == ProblemAnswer.Retry && chosen.Any(static problem => problem.Takes(ProblemAnswer.Retry) && problem.NeedsPermission);
        _isInProgress = count == 0 && chosen.Any(static problem => problem.Pressed is not null);
        PropertyChanged?.Invoke(this, new(nameof(ToolTip)));
        if (couldRun != (count != 0))
            Command.Refresh();
    }
}
