using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Files;
using Syno.Index;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>A program that uses the items, or below it one of the items it uses.</summary>
public sealed class UnlockRow : INotifyPropertyChanged
{
    private readonly UnlockPlan? _plan;
    private bool _isChecked;
    private ReleaseWay? _way;
    private UnlockStep _step;
    private ReleaseOutcome? _refusal;

    internal UnlockRow(Holder holder, UnlockPlan plan)
    {
        Holder = holder;
        _plan = plan;
        Key = holder.Process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Name = holder.Name;
        NameTip = Strings.Format("unlock", "program_tip", holder.Path ?? holder.Name, holder.Process.Id);
        FileType = holder.Path is { } path ? FileType.OfProgram(path) : FileType.Of(".exe", isFolder: false, isLink: false);
        // Word keeps a hidden "~$" file beside each open document, and the person knows only the document.
        Children = [.. holder.Holds.OrderBy(static hold => Path.GetFileName(hold.Path).StartsWith("~$", StringComparison.Ordinal))
            .Select(hold => new UnlockRow(Key, hold, plan))];
        Item = Children[0].Name;
        More = Children.Count == 1 ? string.Empty : Strings.Format("unlock", "more_items", Children.Count - 1);
        ItemTip = Children.Count == 1 ? Children[0].NameTip : Strings.Get("unlock", "more_items_tip");
        Ways = holder.Kind switch
        {
            HolderKind.Own or HolderKind.Windows => [],
            HolderKind.Service => [ReleaseWay.Stop],
            _ => [.. new[] { ReleaseWay.Unlock, ReleaseWay.Close, ReleaseWay.End }.Where(way => way switch
            {
                ReleaseWay.Unlock => holder.CanUnlock,
                ReleaseWay.Close => holder.CanClose,
                _ => holder.CanEnd
            })]
        };
        // What can lose work or stops a service waits for the person to check it.
        (_way, _isChecked) = Ways.IsEmpty ? ((ReleaseWay?)null, false)
            : holder.CanUnlock && !MayWrite ? (ReleaseWay.Unlock, true)
            : holder.CanClose ? (ReleaseWay.Close, true)
            : (Ways[0], false);
    }

    private UnlockRow(string program, Hold hold, UnlockPlan plan)
    {
        Key = program + "|" + hold.Path;
        Name = Path.GetFileName(hold.Path);
        NameTip = hold.Path;
        FileType = FileType.Of(Name, hold.IsFolder, isLink: false);
        Item = plan.FolderOf(hold.Path);
        ItemTip = hold.Path;
    }

    /// <summary>The program; null for a row of one item.</summary>
    internal Holder? Holder { get; }
    internal string Key { get; }
    internal IReadOnlyList<UnlockRow> Children { get; } = [];
    internal bool IsExpanded { get; set; }

    /// <summary>The ways to free the program's items; empty when pSyCo cannot free them.</summary>
    internal ImmutableArray<ReleaseWay> Ways { get; } = [];

    public string Name { get; }
    public string NameTip { get; }
    public FileType FileType { get; }

    /// <summary>The program's first item, or the folder of a row's one item.</summary>
    public string Item { get; }

    /// <summary>How many more items the program uses, such as "+1"; empty for none.</summary>
    public string More { get; } = string.Empty;
    public string ItemTip { get; }
    public bool CanChoose => !Ways.IsEmpty;
    public bool HasChoices => Ways.Length > 1;

    /// <summary>Whether a choice still counts: once the act runs, it would come too late.</summary>
    public bool CanChange => _plan is { IsRunning: false };

    public bool IsChecked
    {
        get => _isChecked;
        set => Choose(value, _way);
    }

    /// <summary>Says whether the program is chosen, for a person who hears the list.</summary>
    internal string ChoiceText => IsChecked ? Strings.Format("unlock", "chosen", Name) : Strings.Format("unlock", "not_chosen", Name);

    internal ReleaseWay? Way
    {
        get => _way;
        set => Choose(isChecked: true, value);
    }

    internal UnlockStep Step => _step;

    /// <summary>Whether the person closed the question of a program that was asked to close.</summary>
    internal bool KeptOpen => _step == UnlockStep.Refused && _way == ReleaseWay.Close;

    public bool IsWarning => Holder is not null && (_step == UnlockStep.Refused || _way switch
    {
        null or ReleaseWay.Stop or ReleaseWay.End => true,
        ReleaseWay.Unlock => MayWrite,
        _ => false
    });

    public string Happens => Holder is null ? string.Empty : (_step, _way) switch
    {
        (UnlockStep.Releasing, ReleaseWay.Close) => Strings.Get("unlock", "closing"),
        (UnlockStep.Releasing, ReleaseWay.Unlock) => Strings.Get("unlock", "unlocking"),
        (UnlockStep.Releasing, ReleaseWay.Stop) => Strings.Get("unlock", "stopping"),
        (UnlockStep.Releasing, _) => Strings.Get("unlock", "ending"),
        (UnlockStep.Refused, ReleaseWay.Close) => Strings.Get("unlock", "still_open"),
        (UnlockStep.Refused, _) => Strings.Get("unlock", "still_used"),
        (_, ReleaseWay.Close) => Strings.Get("unlock", "closes"),
        (_, ReleaseWay.Unlock) when MayWrite => Strings.Get("unlock", "keeps_running_writes"),
        (_, ReleaseWay.Unlock) => Strings.Get("unlock", "keeps_running"),
        (_, ReleaseWay.Stop) => Strings.Get("unlock", "must_stop"),
        (_, ReleaseWay.End) when Holder.Kind == HolderKind.Shell => Strings.Get("unlock", "restarts"),
        (_, ReleaseWay.End) => Strings.Get("unlock", "ends"),
        _ when Holder.Kind == HolderKind.Own => Strings.Get("unlock", "own_use"),
        _ => IsMounted ? Strings.Get("unlock", "eject_first") : Strings.Get("unlock", "windows_uses")
    };

    /// <summary>What the few words leave out; null when they say it all.</summary>
    public string? HappensTip => Holder is null ? null : (_step, _way) switch
    {
        (UnlockStep.Refused, _) when _refusal is ReleaseOutcome.Failed failed => OperationText.WindowsMessage(failed.WindowsError),
        (UnlockStep.Refused, ReleaseWay.Close) => Strings.Get("unlock", "still_open_tip"),
        (UnlockStep.Refused, _) => Strings.Get("unlock", "refused_tip"),
        (_, ReleaseWay.Stop) => Strings.Get("unlock", "must_stop_tip"),
        (_, null) when IsMounted => Strings.Get("unlock", "eject_first_tip"),
        _ => null
    };

    private bool MayWrite => Holder!.Holds.Any(static hold => hold.MayWrite);
    private bool IsMounted => Holder!.Holds.Any(static hold => hold.Use == HoldUse.Mounted);

    public event PropertyChangedEventHandler? PropertyChanged;

    // The table and UI Automation read a row's name from it.
    public override string ToString() => Name;

    /// <summary>The words of a way in the row's menu.</summary>
    internal string WordWay(ReleaseWay way) => way switch
    {
        ReleaseWay.Unlock => Strings.Get("unlock", "menu_unlock"),
        ReleaseWay.Close => Strings.Get("unlock", "menu_close"),
        ReleaseWay.End when Holder?.Kind == HolderKind.Shell => Strings.Get("unlock", "menu_restart"),
        _ => Strings.Get("unlock", "menu_end")
    };

    internal void Show(UnlockStep step, ReleaseOutcome? refusal = null)
    {
        _step = step;
        _refusal = refusal;
        PropertyChanged?.Invoke(this, new(nameof(Happens)));
        PropertyChanged?.Invoke(this, new(nameof(HappensTip)));
        PropertyChanged?.Invoke(this, new(nameof(IsWarning)));
    }

    /// <summary>Called by the plan when the act starts or ends.</summary>
    internal void NotifyCanChange() => PropertyChanged?.Invoke(this, new(nameof(CanChange)));

    private void Choose(bool isChecked, ReleaseWay? way)
    {
        if (!CanChange || !CanChoose || _isChecked == isChecked && _way == way)
            return;
        _isChecked = isChecked;
        _way = way;
        Show(UnlockStep.Waiting);
        PropertyChanged?.Invoke(this, new(nameof(IsChecked)));
        _plan!.NotifyChoice();
    }
}

/// <summary>What the Unlock dialog shows and does: the programs that use the items, the person's choice for each, and the act.</summary>
internal sealed class UnlockPlan : INotifyPropertyChanged
{
    private static readonly string[] ChoiceFacts = [nameof(CanAct), nameof(ActTip), nameof(NeedsAdministrator), nameof(Stays)];
    // The list goes before its rows do, so the view can move the focus out of it first.
    private static readonly string[] AllFacts =
        [nameof(ShowsList), nameof(Rows), nameof(Line), nameof(Missing), nameof(HasAct), .. ChoiceFacts];

    private readonly long _total;
    private readonly bool _othersDone;
    private readonly string? _folder;
    private readonly Func<ImmutableArray<BlockedEntry>, Task<bool>>? _finish;
    private readonly HashSet<Holder> _released = new(ReferenceEqualityComparer.Instance);
    // Not disposed: an act that ends after the dialog closes still reads its token.
    private readonly CancellationTokenSource _stopping = new();
    private Task _running = Task.CompletedTask;
    private ItemsInUse _items;
    // How many items the act frees with the choices as they are now.
    private int _freed;

    /// <summary>A plan for selected items. It deletes and moves nothing.</summary>
    internal UnlockPlan(ItemsInUse items, string folder)
    {
        Purpose = UnlockPurpose.Unlock;
        _items = items;
        _folder = folder;
        _total = items.Asked.Length;
    }

    /// <summary>A plan for what an ended Delete or Move left.</summary>
    /// <param name="finish">Deletes or moves the items that became free. False when that could not start.</param>
    internal UnlockPlan(OperationActivity activity, ItemsInUse items, Func<ImmutableArray<BlockedEntry>, Task<bool>> finish)
    {
        Purpose = activity.Kind == FileOperationKind.Move ? UnlockPurpose.Move : UnlockPurpose.Delete;
        var (done, failed) = activity.Settled;
        _total = done + failed;
        _othersDone = done != 0 && failed - activity.TakenOver == items.Entries.Length;
        _items = items;
        _folder = activity.Source;
        _finish = finish;
        Rows = ReadRows();
        _freed = CountFreed();
    }

    internal UnlockPurpose Purpose { get; }

    /// <summary>The programs that still use items; the item rows are below them.</summary>
    public IReadOnlyList<UnlockRow> Rows { get; private set; } = [];
    public bool ShowsList => IsSearching || Rows.Count != 0;
    private bool IsSearching => _items.Holders is null;
    internal bool IsRunning { get; private set; }

    /// <summary>Whether the plan changed a program, so an earlier search no longer tells who uses the items.</summary>
    internal bool HasReleased => _released.Count != 0;

    /// <summary>The items that were freed, and that a later run took over when there is one.</summary>
    internal ImmutableArray<BlockedEntry> Done { get; private set; } = [];

    /// <summary>Whether the act has something to do; otherwise the dialog only tells that nothing uses the items.</summary>
    internal bool HasAct => Purpose != UnlockPurpose.Unlock || IsSearching || Rows.Count != 0;
    internal bool CanAct => !IsRunning && _freed != 0;
    internal bool NeedsAdministrator => Chosen.Any(static row => row.Holder!.NeedsAdministrator);

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised when every chosen program let go, so nothing is left to ask.</summary>
    internal event Action? Finished;

    private IEnumerable<UnlockRow> Chosen => Rows.Where(static row => row.IsChecked);
    private int InUse => _items.Entries.Length - Done.Length;

    // A program that is not released never holds an item that is done, so what is not held is freed.
    private int CountFreed()
    {
        if (IsSearching)
            return 0;
        var chosen = Chosen.Select(static row => row.Holder!).ToHashSet<Holder>(ReferenceEqualityComparer.Instance);
        return InUse - _items.CountHeld(holder => _released.Contains(holder) || chosen.Contains(holder));
    }

    internal string Title => Purpose switch
    {
        UnlockPurpose.Delete => Strings.Get("unlock", "title_delete"),
        UnlockPurpose.Move => Strings.Get("unlock", "title_move"),
        _ => Strings.Caption(CommandId.Unlock)
    };

    /// <summary>One line that says how many of the items are in use.</summary>
    public string Line => Purpose == UnlockPurpose.Unlock
        ? _items.Asked is [var asked] ? LineFor(Path.GetFileName(asked.Path)) : LineForMany()
        : InUse == _total
            ? _items.Entries is [var only] ? Strings.Format("unlock", "still_name", Path.GetFileName(only.Path))
                : Strings.Format("unlock", "still_all", InUse)
        : !_othersDone ? Strings.FormatCount("unlock", "still_some", InUse, _total)
        : Purpose == UnlockPurpose.Delete ? Strings.FormatCount("unlock", "still_delete", InUse, _total)
        : Strings.FormatCount("unlock", "still_move", InUse, _total);

    private string LineFor(string name) => _items.Holders switch
    {
        null => Strings.Format("unlock", "searching_name", name),
        _ when InUse != 0 => Strings.Format("unlock", "used_name", name),
        { IsComplete: true } => Strings.Format("unlock", "free_name", name),
        _ => Strings.Format("unlock", "none_found_name", name)
    };

    private string LineForMany() => _items.Holders switch
    {
        null => Strings.Get("unlock", "searching_items"),
        _ when InUse != 0 => Strings.FormatCount("unlock", "used_items", InUse, _total),
        { IsComplete: true } => Strings.Get("unlock", "free_items"),
        _ => Strings.Get("unlock", "none_found_items")
    };

    /// <summary>What the search could not look into; empty when nothing the person can act on is missing.</summary>
    public string Missing => _items.Holders switch
    {
        { IndexFailure: IndexFailureKind.UnknownRequest or IndexFailureKind.Incompatible } => Strings.Get("unlock", "missing_version"),
        { IndexFailure: not null } => Strings.Get("unlock", "missing_service"),
        { IsLate: true } => Strings.Get("unlock", "missing_late"),
        // Windows always protects a few programs, which matters only when no other program explains the use.
        { Holders.IsEmpty: true, Unseen: > 0 and var unseen } => Strings.FormatCount("unlock", "missing_protected", unseen),
        _ => string.Empty
    };

    /// <summary>How many items stay as they are with the present choices; empty for none.</summary>
    internal string Stays => IsSearching || InUse - _freed is not (> 0 and var stays) ? string.Empty
        : Purpose == UnlockPurpose.Unlock ? Strings.FormatCount("unlock", "stay_in_use", stays)
        : Strings.FormatCount("unlock", "stay", stays);

    internal string Act => Purpose switch
    {
        UnlockPurpose.Delete => Strings.Caption(CommandId.Delete),
        UnlockPurpose.Move => Strings.Caption(CommandId.Move),
        _ => Strings.Caption(CommandId.Unlock)
    };

    internal string ActTip
    {
        get
        {
            var freed = _freed;
            if (freed == 0)
                return Strings.Get("unlock", "check_tip");
            var kept = Chosen.FirstOrDefault(static row => row.KeptOpen)?.Name;
            var tip = Rows.Count == 0 ? RetryTip(Purpose == UnlockPurpose.Move, freed) : (Purpose, kept) switch
            {
                (UnlockPurpose.Delete, null) => Strings.FormatCount("unlock", "act_delete", freed),
                (UnlockPurpose.Move, null) => Strings.FormatCount("unlock", "act_move", freed),
                (_, null) => Strings.FormatCount("unlock", "act_unlock", freed),
                (UnlockPurpose.Delete, _) => Strings.FormatCount("unlock", "again_delete", freed, kept),
                (UnlockPurpose.Move, _) => Strings.FormatCount("unlock", "again_move", freed, kept),
                _ => Strings.FormatCount("unlock", "again_unlock", freed, kept)
            };
            return NeedsAdministrator ? Strings.Format("unlock", "with_permission", tip) : tip;
        }
    }

    /// <summary>The tooltip of an act that has no program to free the items from.</summary>
    internal static string RetryTip(bool moves, int items) =>
        moves ? Strings.FormatCount("unlock", "retry_move", items) : Strings.FormatCount("unlock", "retry_delete", items);

    /// <summary>Shows what the search found.</summary>
    internal void Show(ItemsInUse items)
    {
        _items = items;
        Rows = ReadRows();
        Publish(AllFacts);
    }

    /// <summary>Carries out the choices, then deletes or moves the items that became free.</summary>
    internal void Start()
    {
        if (CanAct)
            _running = RunAsync(_stopping.Token);
    }

    /// <summary>Stops an act that runs, and waits until it has ended.</summary>
    internal async Task StopAsync()
    {
        await _stopping.CancelAsync();
        await _running;
    }

    private async Task RunAsync(CancellationToken token)
    {
        var isFinished = false;
        SetRunning(true, ChoiceFacts);
        try
        {
            foreach (var step in Steps([.. Chosen]))
            {
                foreach (var row in step)
                    row.Show(UnlockStep.Releasing);
                ImmutableArray<ReleaseOrder> orders = [.. step.Select(static row => ReleaseOrder.For(row.Holder!, row.Way!.Value))];
                var outcomes = step[0].Holder!.NeedsAdministrator
                    ? await AdministratorRelease.RunAsync(orders, token)
                    : [await HolderRelease.ReleaseAsync(orders[0], token)];
                foreach (var (row, outcome) in step.Zip(outcomes))
                {
                    if (outcome is ReleaseOutcome.Released)
                        _released.Add(row.Holder!);
                    else
                        row.Show(UnlockStep.Refused, outcome);
                }
                if (outcomes.Any(static outcome => outcome is ReleaseOutcome.Declined))
                    break;
            }

            var free = await Task.Run(() => _items.FreedBy(_released.Contains).Except(Done).ToImmutableArray(), token);
            if (!free.IsEmpty && (_finish is null || await _finish(free)))
                Done = Done.AddRange(free);
            isFinished = Rows.All(static row => row.Step != UnlockStep.Refused);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            foreach (var row in Rows)
            {
                if (row.Step == UnlockStep.Releasing)
                    row.Show(UnlockStep.Waiting);
            }
            Rows = [.. Rows.Where(row => !_released.Contains(row.Holder!))];
            SetRunning(false, AllFacts);
        }
        if (isFinished)
            Finished?.Invoke();
    }

    private void SetRunning(bool isRunning, string[] changed)
    {
        IsRunning = isRunning;
        foreach (var row in Rows)
            row.NotifyCanChange();
        Publish(changed);
    }

    private void Publish(string[] changed)
    {
        _freed = CountFreed();
        foreach (var name in changed)
            PropertyChanged?.Invoke(this, new(name));
    }

    /// <summary>The rows to release together, in order. A program that asks the person comes first, so Cancel in its question
    /// leaves the others as they are; the programs of an administrator go together, so Windows asks once.</summary>
    private static IEnumerable<UnlockRow[]> Steps(UnlockRow[] chosen)
    {
        var own = chosen.Where(static row => !row.Holder!.NeedsAdministrator).OrderBy(static row => row.Way).ToArray();
        foreach (var row in own.Where(static row => row.Way == ReleaseWay.Close))
            yield return [row];
        if (chosen.Where(static row => row.Holder!.NeedsAdministrator).OrderBy(static row => row.Way).ToArray() is { Length: > 0 } together)
            yield return together;
        foreach (var row in own.Where(static row => row.Way != ReleaseWay.Close))
            yield return [row];
    }

    private UnlockRow[] ReadRows() => _items.Holders is not { } report ? []
        : [.. report.Holders.Select(holder => new UnlockRow(holder, this))];

    /// <summary>Called by a row whose choice changed.</summary>
    internal void NotifyChoice() => Publish(ChoiceFacts);

    /// <summary>The item's folder, named from the folder that the person worked in.</summary>
    internal string FolderOf(string path)
    {
        var folder = Path.GetDirectoryName(path) ?? path;
        if (_folder is null)
            return folder;
        var relative = Path.GetRelativePath(_folder, folder);
        return relative == "." ? Path.GetFileName(folder) is { Length: > 0 } name ? name : folder
            : relative == ".." || relative.StartsWith(@"..\", StringComparison.Ordinal) ? folder : relative;
    }
}
