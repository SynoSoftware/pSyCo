using System.Collections.Immutable;
using System.ComponentModel;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>The folder tabs of one side, in their order, and the one of them that the side shows.</summary>
internal sealed record PanelTabs(ImmutableArray<Tab> All, Tab Active);

/// <summary>A closed tab as Reopen closed tab restores it: its side, its place there and what the view state keeps of it.</summary>
internal sealed record ClosedTab(Side Side, int Index, SavedTab Tab);

public sealed class Commander : INotifyPropertyChanged
{
    private readonly Engine _engine;
    private ReadCancellation? _comparison;
    private Operations? _operations;
    private PanelTabs _left;
    private PanelTabs _right;
    // The tabs that Reopen closed tab brings back, the last closed at the end, kept while the process runs.
    private readonly List<ClosedTab> _closed = [];
    private const int ClosedTabLimit = 10;

    public Commander(ViewState state, Engine engine)
    {
        _engine = engine;
        ActiveSide = state.ActiveSide;
        ShowHiddenFiles = state.ShowHiddenFiles;
        Arrangement = state.Arrangement;
        Favorites = state.Favorites;
        _left = Restored(state.Left);
        _right = Restored(state.Right);
        FolderTree = new SeparateTree(engine.Folders, () => ShowHiddenFiles);
    }

    /// <summary>
    /// The view state with what Commander keeps of it: the active side, both sides' tabs and history, the hidden-files
    /// choice, the arrangement and the favorites. The caller keeps the window's own fields.
    /// </summary>
    internal ViewState Save(ViewState state) => state with
    {
        ActiveSide = ActiveSide,
        Left = Saved(Side.Left),
        Right = Saved(Side.Right),
        ShowHiddenFiles = ShowHiddenFiles,
        Arrangement = Arrangement,
        Favorites = Favorites
    };

    public Side ActiveSide { get; private set; }

    /// <summary>The tab that the left side shows.</summary>
    public Tab Left => _left.Active;

    /// <summary>The tab that the right side shows.</summary>
    public Tab Right => _right.Active;
    internal Tab ActiveTab => Tab(ActiveSide);

    /// <summary>The tab shown on the side that is not active.</summary>
    internal Tab OtherTab => Tab(Opposite(ActiveSide));

    /// <summary>The folder that Copy, Move, Unpack, Pack and Synchronize offer: the other panel's, or the folder that holds
    /// the archive it shows, because nothing can be written into an archive.</summary>
    internal string DefaultDestination =>
        OtherTab.Archive is { } archive ? Path.GetDirectoryName(archive.DiskPath) ?? string.Empty : OtherTab.Path;

    /// <summary>The active panel's folder; null when it shows an archive or no folder, because an archive's inner path is
    /// no folder on disk.</summary>
    internal Syno.Files.FolderReference? ActiveDiskFolder =>
        ActiveTab is { HasFolder: true, Archive: null } tab ? new Syno.Files.FolderReference(tab.Path) : null;
    internal bool ShowHiddenFiles { get; private set; }
    internal ImmutableArray<FavoriteNode> Favorites { get; private set; }

    /// <summary>Shows the favorites to edit, given the active panel's folder for a new one; null when the person cancels.</summary>
    internal Func<ImmutableArray<FavoriteNode>, string?, Task<ImmutableArray<FavoriteNode>?>>? RequestFavorites { get; set; }

    /// <summary>Whether the Commander page shows. Only then is the tab each side shows active.</summary>
    internal bool IsShown { get; private set; } = true;

    /// <summary>
    /// What replaces the panel of the side that is not active: Quick View, as Total Commander's Ctrl+Q, the folder tree,
    /// as its Ctrl+Shift+F8, or nothing. The covered side follows the active side, so Swap or a switch of sides never
    /// covers the active panel.
    /// </summary>
    internal PanelCover Cover { get; private set; }

    /// <summary>The side whose panel <see cref="Cover"/> replaces; null while nothing covers a side.</summary>
    internal Side? CoveredSide => Cover == PanelCover.None ? null : Opposite(ActiveSide);

    /// <summary>The inspector that Quick View shows. Only <see cref="ApplyActivity"/> sets the tab it follows.</summary>
    internal Inspector QuickView { get; } = new(listsMarkedNames: true);

    /// <summary>The folder tree that covers a side. Only <see cref="ApplyActivity"/> sets the tab it follows.</summary>
    internal SeparateTree FolderTree { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>A side's tabs, their order or the tab it shows changed, or Swap exchanged the sides' tabs.</summary>
    internal event EventHandler? TabsChanged;

    /// <summary>A new tab exists. It is raised before <see cref="TabsChanged"/> shows it in its side.</summary>
    internal event EventHandler<Tab>? TabOpened;

    public Tab Tab(Side side) => side == Side.Left ? Left : Right;
    internal PanelTabs Tabs(Side side) => side == Side.Left ? _left : _right;
    internal Side SideOf(Tab tab) => _left.All.Contains(tab) ? Side.Left : Side.Right;
    private IEnumerable<Tab> AllTabs => _left.All.Concat(_right.All);

    internal void ObserveOperations(Operations operations)
    {
        _operations = operations;
        foreach (var tab in AllTabs)
            tab.ObserveOperations(operations);
        FolderTree.ObserveOperations(operations);
    }

    public void Activate(Side side)
    {
        if (ActiveSide == side)
            return;

        ActiveSide = side;
        ApplyActivity();
        PropertyChanged?.Invoke(this, new(nameof(ActiveSide)));
    }

    public void SwitchSide() => Activate(Opposite(ActiveSide));

    /// <summary>Exchanges the sides' complete tab lists; the active side follows its tab.</summary>
    internal void SwapPanels()
    {
        (_left, _right) = (_right, _left);
        for (var index = 0; index < _closed.Count; index++)
            _closed[index] = _closed[index] with { Side = Opposite(_closed[index].Side) };
        ActiveSide = Opposite(ActiveSide);
        ApplyActivity();
        TabsChanged?.Invoke(this, EventArgs.Empty);
        PropertyChanged?.Invoke(this, new(nameof(ActiveSide)));
    }

    internal void SetShown(bool shown)
    {
        if (!shown)
            CancelComparison();
        if (IsShown == shown)
            return;
        IsShown = shown;
        ApplyActivity();
    }

    internal void ToggleQuickView() => SetCover(ActiveSide, Cover == PanelCover.QuickView ? PanelCover.None : PanelCover.QuickView);

    internal void ToggleSeparateTree() =>
        SetCover(ActiveSide, Cover == PanelCover.FolderTree ? PanelCover.None : PanelCover.FolderTree);

    /// <summary>
    /// Total Commander's Ctrl+F8: the active panel's place shows the folder tree, which leads the other panel, now
    /// active. The command again shows the panel there and makes it active again.
    /// </summary>
    internal void ToggleTreeInPanel() =>
        SetCover(Opposite(ActiveSide), Cover == PanelCover.FolderTree ? PanelCover.None : PanelCover.FolderTree);

    internal void CloseCover() => SetCover(ActiveSide, PanelCover.None);

    /// <summary>Changes the active side and the cover in one step, so no panel is active or covered in between.</summary>
    private void SetCover(Side active, PanelCover cover)
    {
        var sideChanged = ActiveSide != active;
        var coverChanged = Cover != cover;
        if (!sideChanged && !coverChanged)
            return;
        ActiveSide = active;
        Cover = cover;
        if (coverChanged && cover != PanelCover.None)
            CancelComparison();
        ApplyActivity();
        if (coverChanged)
            PropertyChanged?.Invoke(this, new(nameof(Cover)));
        if (sideChanged)
            PropertyChanged?.Invoke(this, new(nameof(ActiveSide)));
    }

    /// <summary>
    /// The one rule for the shown tabs and the covers: a tab is active while the page shows and no cover replaces its
    /// side, and the cover that shows follows the active tab while the page shows. A tab that a side does not show is
    /// made inactive where it stops showing.
    /// </summary>
    private void ApplyActivity()
    {
        Left.SetActive(IsShown && CoveredSide != Side.Left);
        Right.SetActive(IsShown && CoveredSide != Side.Right);
        var followed = IsShown ? ActiveTab : null;
        QuickView.Follow(Cover == PanelCover.QuickView ? followed : null);
        FolderTree.Follow(Cover == PanelCover.FolderTree ? followed : null);
    }

    private static Side Opposite(Side side) => side == Side.Left ? Side.Right : Side.Left;

    /// <summary>
    /// Opens a tab after the side's last tab, with the sort and columns of the tab the side shows, as Total
    /// Commander does. A tab that is not activated reads its folder when it first shows.
    /// </summary>
    internal Tab OpenTab(Side side, string folder, bool activate)
    {
        var source = Tabs(side).Active;
        return AddTab(side, NewTab(folder, source.Recent, source.SavedSort, source.Columns), Tabs(side).All.Length, activate);
    }

    private Tab AddTab(Side side, Tab tab, int index, bool activate)
    {
        Adopt(tab);
        var tabs = Tabs(side);
        SetTabs(side, new(tabs.All.Insert(Math.Clamp(index, 0, tabs.All.Length), tab), activate ? tab : tabs.Active));
        return tab;
    }

    /// <summary>Makes a new tab known before a side holds it; it stays inactive, and reads nothing, until it shows.</summary>
    private void Adopt(Tab tab)
    {
        tab.SetActive(false);
        if (_operations is { } operations)
            tab.ObserveOperations(operations);
        TabOpened?.Invoke(this, tab);
    }

    internal bool CanMoveTabToOtherSide(Tab tab) => Tabs(SideOf(tab)).All.Length > 1;

    /// <summary>
    /// Moves the tab itself, with its folder, rows, marks, history, sort, columns, name and lock, to the other side, at
    /// the place given or after the last tab, as Total Commander's drag of a tab to the other panel does. It shows there,
    /// and the active side follows it, so the person keeps working in the folder that moved. A side always keeps one
    /// tab, so a side's last tab does not move; Copy tab to other panel takes its folder over.
    /// </summary>
    internal void MoveTabToOtherSide(Tab tab, int? index = null)
    {
        var from = SideOf(tab);
        var tabs = Tabs(from);
        var position = tabs.All.IndexOf(tab);
        if (position < 0 || !CanMoveTabToOtherSide(tab))
            return;
        var remaining = tabs.All.RemoveAt(position);
        Assign(from, new(remaining, ReferenceEquals(tab, tabs.Active) ? remaining[Math.Min(position, remaining.Length - 1)] : tabs.Active));
        var to = Opposite(from);
        var target = Tabs(to);
        // The active side follows the tab before SetTabs applies the activity, so a cover is already on the side the
        // tab left. Applied in the other order, the moved tab would be covered for a moment, which stops its work.
        var followed = ActiveSide != to;
        ActiveSide = to;
        // The side the tab left shows its next tab; SetTabs makes both sides' shown tabs active.
        SetTabs(to, new(target.All.Insert(Math.Clamp(index ?? target.All.Length, 0, target.All.Length), tab), tab));
        if (followed)
            PropertyChanged?.Invoke(this, new(nameof(ActiveSide)));
    }

    /// <summary>
    /// Opens a copy of the tab in the other side, at the place given or after the last tab, as Total Commander's "Copy tab
    /// to other panel": its folder, sort, columns, name, lock and filter by mask. The copy shows there, and the active side
    /// stays with the tab that was copied.
    /// </summary>
    internal void CopyTabToOtherSide(Tab tab, int? index = null)
    {
        var to = Opposite(SideOf(tab));
        var copy = NewTab(tab.Path, tab.Recent, tab.SavedSort, tab.Columns);
        copy.SetName(tab.Name);
        copy.SetLock(tab.Lock, tab.LockedFolder);
        copy.SetMaskFilter(tab.MaskFilter);
        AddTab(to, copy, index ?? Tabs(to).All.Length, activate: true);
    }

    /// <summary>A locked tab's move to another folder opens a tab in its side that shows, as in Total Commander.</summary>
    private Tab OpenForLockedTab(Tab locked, string folder)
    {
        var tab = OpenTab(SideOf(locked), folder, activate: true);
        // The new tab starts at the folder, so it reports no step of its own for the other panel to follow.
        OnStepped(tab, FolderStep.Between(locked.Path, folder));
        return tab;
    }

    internal bool CanReopenTab => _closed.Count > 0;

    /// <summary>Opens the last closed tab again at its place in its side, with its folder, sort, columns, name and lock, and shows it.</summary>
    internal void ReopenClosedTab()
    {
        if (_closed.Count == 0)
            return;
        var (side, index, saved) = _closed[^1];
        _closed.RemoveAt(_closed.Count - 1);
        AddTab(side, Restore(saved, Tabs(side).Active.Recent), index, activate: true);
        Activate(side);
    }

    /// <summary>Moves a tab to another place among its side's tabs, as a drag in the tab strip asks.</summary>
    internal void MoveTab(Tab tab, int index)
    {
        var side = SideOf(tab);
        var tabs = Tabs(side);
        var from = tabs.All.IndexOf(tab);
        index = Math.Clamp(index, 0, tabs.All.Length - 1);
        if (from >= 0 && from != index)
            SetTabs(side, tabs with { All = tabs.All.RemoveAt(from).Insert(index, tab) });
    }

    /// <summary>Gives the tab this lock, or removes it when the tab has it, as the checked items of Total Commander's tab menu do.</summary>
    internal void ToggleLock(Tab tab, TabLock kind)
    {
        tab.SetLock(tab.Lock == kind ? TabLock.None : kind);
        // Close and Close other tabs follow the lock.
        TabsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Gives the tab a name; an empty name shows the folder's name again.</summary>
    internal void RenameTab(Tab tab, string name)
    {
        var trimmed = name.Trim();
        tab.SetName(trimmed.Length == 0 ? null : trimmed[..Math.Min(trimmed.Length, ViewState.TabNameLimit)]);
    }

    internal bool CanCloseTab(Tab tab) => !tab.IsLocked && Tabs(SideOf(tab)).All.Length > 1;

    internal bool CanCloseOtherTabs(Tab tab) =>
        Tabs(SideOf(tab)).All.Any(other => !ReferenceEquals(other, tab) && !other.IsLocked);

    /// <summary>
    /// Opens the folder under the active tab's cursor in a new tab behind it, as Total Commander's Ctrl+Up does. On a
    /// file, the new tab shows the tab's own folder.
    /// </summary>
    internal void OpenInNewTab()
    {
        if (FolderUnderCursor() is { } folder)
            OpenTab(ActiveSide, folder, activate: false);
    }

    /// <summary>
    /// Opens the folder under the active tab's cursor in a new tab of the other side, which shows it, as Total Commander's
    /// Ctrl+Shift+Up does. The active side stays, and a cover on the other side closes, so the folder is seen.
    /// </summary>
    internal void OpenInNewTabOfOtherPanel()
    {
        if (FolderUnderCursor() is not { } folder)
            return;
        var side = Opposite(ActiveSide);
        if (side == CoveredSide)
            CloseCover();
        OpenTab(side, folder, activate: true);
    }

    /// <summary>The folder under the active tab's cursor, or the tab's own folder on a file or `..`; null before it has read one.</summary>
    private string? FolderUnderCursor()
    {
        var source = ActiveTab;
        if (!source.HasFolder)
            return null;
        return source.Current is { } row && source.ChildPath(row) is { } child ? child : source.Path;
    }

    internal bool CanShowTab(int index) => index < Tabs(ActiveSide).All.Length;

    /// <summary>Shows the active side's tab at this index, as Total Commander's "Activate tab" 1 to 10 does; beyond the last tab nothing changes.</summary>
    internal void ShowTab(int index)
    {
        if (CanShowTab(index))
            ShowTab(Tabs(ActiveSide).All[index]);
    }

    internal void ShowTab(Tab tab)
    {
        var side = SideOf(tab);
        var tabs = Tabs(side);
        if (tabs.All.Contains(tab) && !ReferenceEquals(tab, tabs.Active))
            SetTabs(side, tabs with { Active = tab });
    }

    /// <summary>Shows the next tab of the active side, or the previous one for a negative step, wrapping around.</summary>
    internal void ShowNextTab(int step)
    {
        var tabs = Tabs(ActiveSide);
        var count = tabs.All.Length;
        var index = ((tabs.All.IndexOf(tabs.Active) + step) % count + count) % count;
        ShowTab(tabs.All[index]);
    }

    /// <summary>
    /// Closes a tab; a locked tab and the last tab of a side stay open. A closed active tab gives way to the tab after
    /// it, or to the one before it when it was the last. The closed tab's reads and deliveries end; the operations it
    /// started go on.
    /// </summary>
    internal void CloseTab(Tab tab)
    {
        var side = SideOf(tab);
        var tabs = Tabs(side);
        var index = tabs.All.IndexOf(tab);
        if (index < 0 || !CanCloseTab(tab))
            return;
        var remaining = tabs.All.RemoveAt(index);
        var shown = ReferenceEquals(tab, tabs.Active) ? remaining[Math.Min(index, remaining.Length - 1)] : tabs.Active;
        // Remembered first, because the commands ask whether a closed tab can reopen when SetTabs reports the change.
        Remember(side, index, tab);
        SetTabs(side, new(remaining, shown));
        tab.Close();
    }

    /// <summary>Closes the side's other tabs except the locked ones, as Total Commander does, and shows this tab.</summary>
    internal void CloseOtherTabs(Tab tab)
    {
        var side = SideOf(tab);
        var tabs = Tabs(side);
        if (!tabs.All.Contains(tab))
            return;
        var kept = tabs.All.Where(other => ReferenceEquals(other, tab) || other.IsLocked).ToImmutableArray();
        if (kept.Length < tabs.All.Length)
            Keep(side, new(kept, tab));
    }

    internal bool HasDuplicateTabs(Side side) => !DuplicateTabs(Tabs(side)).IsEmpty;

    /// <summary>
    /// Closes each tab of the side that shows the same folder as another, as Total Commander's "Close duplicate tabs"
    /// does. Of each group the shown tab stays, or else the first locked tab, or else the first tab; locked tabs never
    /// close. A tab showing results or an archive counts by its folder. The shown tab and the active side stay.
    /// </summary>
    internal void CloseDuplicateTabs(Side side)
    {
        var tabs = Tabs(side);
        var closing = DuplicateTabs(tabs);
        if (!closing.IsEmpty)
            Keep(side, tabs with { All = tabs.All.RemoveRange(closing) });
    }

    private static ImmutableArray<Tab> DuplicateTabs(PanelTabs tabs) =>
    [
        .. tabs.All
            .GroupBy(tab => Path.TrimEndingDirectorySeparator(tab.Path), StringComparer.OrdinalIgnoreCase)
            .SelectMany(group =>
            {
                var kept = group.FirstOrDefault(tab => ReferenceEquals(tab, tabs.Active)) ??
                    group.FirstOrDefault(tab => tab.IsLocked) ?? group.First();
                return group.Where(tab => !ReferenceEquals(tab, kept) && !tab.IsLocked);
            }),
    ];

    /// <summary>
    /// Leaves the side with the tabs kept, showing the tab given. Each other tab goes to Reopen closed tab, where only the
    /// last ten stay, and closes.
    /// </summary>
    private void Keep(Side side, PanelTabs kept)
    {
        var before = Tabs(side).All;
        var closing = before.RemoveRange(kept.All);
        // Remembered first, as in CloseTab.
        foreach (var tab in closing)
            Remember(side, before.IndexOf(tab), tab);
        SetTabs(side, kept);
        foreach (var tab in closing)
            tab.Close();
    }

    private void Remember(Side side, int index, Tab tab)
    {
        if (_closed.Count == ClosedTabLimit)
            _closed.RemoveAt(0);
        _closed.Add(new ClosedTab(side, index, Saved(tab)));
    }

    /// <summary>Ends the reads and deliveries of every tab, Quick View and the folder tree, at Exit.</summary>
    internal void Close()
    {
        // Before the tabs close, because a closed tab ignores a change of its activity.
        SetShown(false);
        foreach (var tab in AllTabs)
            tab.Close();
    }

    private static SavedTab Saved(Tab tab) => new(tab.SavedFolder, tab.SavedSort, tab.Columns, tab.Name, tab.Lock, tab.MaskFilter);

    private Tab Restore(SavedTab saved, ImmutableArray<string> recent)
    {
        var tab = NewTab(saved.Folder, recent, saved.Sort, saved.Columns);
        tab.SetName(saved.Name);
        tab.SetLock(saved.Lock);
        tab.SetMaskFilter(saved.MaskFilter);
        return tab;
    }

    /// <summary>Both sides' tabs as Save tabs to file writes them.</summary>
    internal TabSet CaptureTabs() => new(Capture(Side.Left), Capture(Side.Right));

    private SideTabs Capture(Side side) =>
        new([.. Tabs(side).All.Select(tab => Saved(tab))], Tabs(side).All.IndexOf(Tabs(side).Active));

    private SavedSide Saved(Side side) => new(Capture(side), Tabs(side).Active.Recent);

    /// <summary>
    /// Replaces each side's tabs with that side's tabs from a tab file, as Total Commander's "Load tabs from file, replace
    /// tabs" does; a side the set holds no tab for keeps its tabs. A tab whose folder no longer exists still opens and
    /// shows why when it first shows. The replaced tabs, locked ones too, go to Reopen closed tab, and the active side
    /// stays.
    /// </summary>
    internal void ReplaceTabs(TabSet set)
    {
        ReplaceTabs(Side.Left, set.Left);
        ReplaceTabs(Side.Right, set.Right);
    }

    private void ReplaceTabs(Side side, SideTabs? saved)
    {
        if (saved is not { Tabs.IsEmpty: false })
            return;
        var tabs = Opened(side, saved.Tabs);
        Keep(side, new(tabs, tabs[Math.Clamp(saved.ActiveIndex, 0, tabs.Length - 1)]));
    }

    /// <summary>
    /// Adds each side's tabs from a tab file after that side's tabs, as Total Commander's "Load tabs from file, keep
    /// current" does. The shown tabs and the active side stay. A side then holds no more tabs than a tab file keeps of one
    /// side, so the next Save tabs to file keeps them all; tabs beyond that are left out.
    /// </summary>
    /// <returns>The tabs left out because their side was full.</returns>
    internal int AddTabs(TabSet set) => AddTabs(Side.Left, set.Left) + AddTabs(Side.Right, set.Right);

    private int AddTabs(Side side, SideTabs? saved)
    {
        if (saved is null)
            return 0;
        var tabs = Tabs(side);
        var room = Math.Max(0, ViewState.InactiveTabLimit - tabs.All.Length);
        var added = Opened(side, saved.Tabs.Take(room));
        if (!added.IsEmpty)
            SetTabs(side, tabs with { All = tabs.All.AddRange(added) });
        return saved.Tabs.Length - added.Length;
    }

    /// <summary>New tabs for a side from saved tabs, with the history of the tab the side shows.</summary>
    private ImmutableArray<Tab> Opened(Side side, IEnumerable<SavedTab> saved)
    {
        var recent = Tabs(side).Active.Recent;
        var tabs = saved.Select(tab => Restore(tab, recent)).ToImmutableArray();
        foreach (var tab in tabs)
            Adopt(tab);
        return tabs;
    }

    private Tab NewTab(string folder, ImmutableArray<string> recent, EntrySort? sort, PanelColumns? columns)
    {
        var tab = new Tab(_engine, folder, recent, () => ShowHiddenFiles) { Sort = sort, Columns = columns, OpenBeside = OpenForLockedTab };
        tab.Stepped += OnStepped;
        return tab;
    }

    /// <summary>
    /// A side's tabs from the view state. The tabs but the one the side shows stay inactive, and read nothing, until they
    /// first show. A side with no saved tab gets one tab at an empty folder.
    /// </summary>
    private PanelTabs Restored(SavedSide saved)
    {
        if (saved.Tabs.Tabs.IsEmpty)
        {
            var empty = NewTab(string.Empty, saved.Recent, null, null);
            return new([empty], empty);
        }
        var tabs = saved.Tabs.Tabs.Select(tab => Restore(tab, saved.Recent)).ToImmutableArray();
        var shown = tabs[Math.Clamp(saved.Tabs.ActiveIndex, 0, tabs.Length - 1)];
        foreach (var tab in tabs.Where(tab => !ReferenceEquals(tab, shown)))
            tab.SetActive(false);
        return new(tabs, shown);
    }

    /// <summary>The one place a side's tabs change, so the tab it stops showing always becomes inactive.</summary>
    private void SetTabs(Side side, PanelTabs tabs)
    {
        var shown = Tabs(side).Active;
        Assign(side, tabs);
        if (!ReferenceEquals(shown, tabs.Active))
        {
            CancelComparison();
            shown.Hide();
            ApplyActivity();
        }
        TabsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Sets a side's tabs without the rule of <see cref="SetTabs"/>; only a move to the other side uses it, for the side
    /// whose shown tab stays shown on the other side.
    /// </summary>
    private void Assign(Side side, PanelTabs tabs)
    {
        if (side == Side.Left)
            _left = tabs;
        else
            _right = tabs;
    }

    internal Task<CompareTargets> CaptureCompareTargetsAsync(CancellationToken cancellationToken = default)
    {
        var active = ActiveTab;
        return active.CaptureSelection() is { } selection
            ? Engine.ResolveCompareTargetsAsync(selection, OtherTab.CaptureSelection(), cancellationToken)
            : Task.FromResult<CompareTargets>(new CompareTargets.None());
    }

    /// <summary>
    /// Shows in the panel at <paramref name="side"/> the folder under the active panel's cursor, the content of the
    /// archive under it, or the folder that holds the file under it with the file focused, as Total Commander's
    /// Ctrl+Left and Ctrl+Right do. Inside an archive, a folder of the archive opens the same way. The active panel
    /// stays active.
    /// </summary>
    internal Task ShowInPanelAsync(Side side)
    {
        // The person asks to see a folder in the covered panel, so the panel returns.
        if (side == CoveredSide)
            CloseCover();
        var source = ActiveTab;
        var target = Tab(side);
        if (!source.HasFolder)
            return Task.CompletedTask;
        if (source.Current is not { } row)
            return ReferenceEquals(source, target) ? Task.CompletedTask : target.NavigateAsync(source.Path);
        if (source.ChildPath(row) is { } folder)
            return target.NavigateAsync(folder);
        var entry = Path.Join(row.Folder, row.Name);
        // An archive inside an archive does not open as a folder yet, so it shows as a file.
        if (source.Archive is null && ArchiveNames.Opens(row.Name))
            return target.OpenArchiveAsync(entry);
        return ReferenceEquals(source, target) ? Task.CompletedTask : target.ShowEntryAsync(entry);
    }

    /// <summary>Marks the differences, as <see cref="MarkDifferencesAsync"/> does, and hides the equal entries in both panels.</summary>
    internal Task HideEqualEntriesAsync() => MarkDifferencesAsync(hideEqual: true);

    internal async Task MarkDifferencesAsync(bool hideEqual = false)
    {
        var left = Left;
        var right = Right;
        if (left.CaptureComparison() is not { } first || right.CaptureComparison() is not { } second)
            return;

        await using var request = new ReadCancellation();
        CancelComparison();
        _comparison = request;
        try
        {
            var marks = await Engine.CompareAsync(first, second, request.Token);
            if (_comparison != request || !left.Matches(first) || !right.Matches(second))
                return;

            left.RequestMarks(marks.Left);
            if (hideEqual)
                left.HideEqual(marks.LeftSame);
            if (_comparison == request && right.Matches(second))
            {
                right.RequestMarks(marks.Right);
                if (hideEqual)
                    right.HideEqual(marks.RightSame);
            }
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        finally
        {
            if (_comparison == request)
                _comparison = null;
        }
    }

    internal void CancelComparison()
    {
        var previous = _comparison;
        _comparison = null;
        previous?.Cancel();
    }

    internal void ToggleHiddenFiles()
    {
        ShowHiddenFiles = !ShowHiddenFiles;
        foreach (var tab in AllTabs)
            tab.PublishVisibility();
        PropertyChanged?.Invoke(this, new(nameof(ShowHiddenFiles)));
    }

    /// <summary>Where the two panels stand; the view state keeps it.</summary>
    internal PanelArrangement Arrangement { get; private set; }

    internal void ToggleArrangement()
    {
        Arrangement = Arrangement == PanelArrangement.SideBySide ? PanelArrangement.Stacked : PanelArrangement.SideBySide;
        PropertyChanged?.Invoke(this, new(nameof(Arrangement)));
    }

    /// <summary>
    /// Total Commander's synchronous folder changing: while it is on, entering a folder or going up in the active panel does
    /// the same in the other panel. It is a mode for the work at hand, so a restart ends it.
    /// </summary>
    internal bool FollowsFolderChanges { get; private set; }

    // Where the other panel goes while both panels follow folder changes: the folder it would show if every folder the
    // active panel entered existed there too. Null until a step is followed after the mode, the panels or the relation of
    // their folders changed.
    private FollowedFolder? _followed;
    // Counts the follows, so a read that a later follow replaced reports nothing.
    private int _follows;

    /// <param name="Reached">False after the follower lacked a folder on the way to <paramref name="Target"/>.</param>
    private sealed record FollowedFolder(Tab Leader, Tab Follower, string Target, bool Reached);

    internal void ToggleFollowFolderChanges()
    {
        FollowsFolderChanges = !FollowsFolderChanges;
        _followed = null;
        PropertyChanged?.Invoke(this, new(nameof(FollowsFolderChanges)));
    }

    /// <summary>
    /// The active tab's entry into a folder, or its step up, moves the other panel the same way. When the other panel lacks
    /// the folder, it stays and its status line says so, and the mode stays on: the panel follows again once the active
    /// panel is back at a folder that both have.
    /// </summary>
    private void OnStepped(object? sender, FolderStep step)
    {
        if (!FollowsFolderChanges || sender is not Tab tab)
            return;
        var follower = OtherTab;
        if (!ReferenceEquals(tab, ActiveTab))
        {
            // A folder that no follow asked for ends the relation of the two folders.
            if (_followed is { } followed && ReferenceEquals(tab, followed.Follower))
                _followed = FolderStep.IsSame(tab.Path, followed.Target) ? followed with { Reached = true } : null;
            return;
        }
        if (_followed is { } earlier && !(ReferenceEquals(earlier.Leader, tab) && ReferenceEquals(earlier.Follower, follower)))
            _followed = null;
        if (step is FolderStep.Other || CoveredSide == Opposite(ActiveSide) || !follower.HasFolder)
        {
            _followed = null;
            return;
        }
        if (follower.Search is not null || follower.Lock == TabLock.Locked)
        {
            _followed = null;
            follower.ShowFollowFailure(follower.Search is not null ? FollowFailure.ShowsResults : FollowFailure.Locked);
            return;
        }
        var from = _followed?.Target ?? follower.Path;
        if ((step is FolderStep.Into into ? Path.Join(from, into.Name) : FolderStep.Parent(from)) is not { } target)
        {
            _followed = null;
            follower.ShowFollowFailure(FollowFailure.NoParent);
            return;
        }
        var reached = _followed?.Reached ?? true;
        if (FolderStep.IsSame(target, follower.Path))
        {
            _followed = new(tab, follower, target, Reached: true);
            // Reading the folder again ends a read that a step before this one started, and takes back the status line's
            // word that the panel stayed.
            if (!reached || follower.IsNavigating)
                _ = Work.ObserveAsync(FollowAsync(follower, target, ++_follows));
            return;
        }
        _followed = new(tab, follower, target, reached);
        // Below a folder the other panel lacks, every folder is missing too, so the panel stays without a read.
        if (!reached && FolderStep.IsBelow(target, follower.Path))
            return;
        _ = Work.ObserveAsync(FollowAsync(follower, target, ++_follows));
    }

    private async Task FollowAsync(Tab follower, string target, int follow)
    {
        // A false answer also comes from a read that another read replaced; only the last follow's own failure reports.
        if (await follower.NavigateAsync(target) || follow != _follows || follower.IsNavigating ||
            _followed is not { } followed || !ReferenceEquals(followed.Follower, follower))
            return;
        _followed = followed with { Reached = false };
        follower.ShowFollowFailure(FollowFailure.NoFolder, Path.GetFileName(target));
    }

    internal void ToggleFavorite(string path) => Favorites = FavoriteTree.Toggle(Favorites, path);

    internal async Task EditFavoritesAsync()
    {
        if (RequestFavorites is { } request &&
            await request(Favorites, ActiveTab.HasFolder ? ActiveTab.Path : null) is { } edited)
            Favorites = edited;
    }
}
