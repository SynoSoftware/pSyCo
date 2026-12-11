using System.Collections.Immutable;
using System.ComponentModel;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

/// <summary>The folder tabs of one side, in their order, and the one of them that the side shows.</summary>
internal sealed record PanelTabs(ImmutableArray<Tab> All, Tab Active);

public sealed class Commander : INotifyPropertyChanged
{
    private readonly Engine _engine;
    private ReadCancellation? _comparison;
    private Operations? _operations;
    private PanelTabs _left;
    private PanelTabs _right;

    public Commander(ViewState state, Engine engine)
    {
        _engine = engine;
        ActiveSide = state.ActiveSide;
        ShowHiddenFiles = state.ShowHiddenFiles;
        Favorites = state.Favorites;
        _left = RestoreTabs(NewTab(state.LeftFolder ?? string.Empty, state.LeftRecent, state.LeftSort, state.LeftColumns),
            state.LeftInactiveTabs, state.LeftActiveTabIndex);
        _right = RestoreTabs(NewTab(state.RightFolder ?? string.Empty, state.RightRecent, state.RightSort, state.RightColumns),
            state.RightInactiveTabs, state.RightActiveTabIndex);
    }

    public Side ActiveSide { get; private set; }

    /// <summary>The tab that the left side shows.</summary>
    public Tab Left => _left.Active;

    /// <summary>The tab that the right side shows.</summary>
    public Tab Right => _right.Active;
    public string LeftFolder => Left.Path;
    public string RightFolder => Right.Path;
    internal Tab ActiveTab => Tab(ActiveSide);
    internal bool ShowHiddenFiles { get; private set; }
    internal ImmutableArray<string> Favorites { get; private set; }

    /// <summary>Whether the Commander page shows. Only then is the tab each side shows active.</summary>
    internal bool IsShown { get; private set; } = true;

    /// <summary>
    /// Whether Quick View replaces the panel of the side that is not active, as Total Commander's Ctrl+Q does. The
    /// covered side follows the active side, so Swap or a switch of sides never covers the active panel.
    /// </summary>
    internal bool IsQuickViewOpen { get; private set; }

    /// <summary>The side whose panel Quick View replaces; null while Quick View is closed.</summary>
    internal Side? QuickViewSide => IsQuickViewOpen ? Opposite(ActiveSide) : null;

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

    internal void ToggleQuickView() => SetQuickView(!IsQuickViewOpen);

    internal void CloseQuickView() => SetQuickView(false);

    private void SetQuickView(bool open)
    {
        if (IsQuickViewOpen == open)
            return;
        IsQuickViewOpen = open;
        if (open)
            CancelComparison();
        ApplyActivity();
        PropertyChanged?.Invoke(this, new(nameof(IsQuickViewOpen)));
    }

    /// <summary>
    /// The one rule for the shown tabs: a tab is active while the page shows and Quick View does not cover its side.
    /// A tab that a side does not show is made inactive where it stops showing.
    /// </summary>
    private void ApplyActivity()
    {
        Left.SetActive(IsShown && QuickViewSide != Side.Left);
        Right.SetActive(IsShown && QuickViewSide != Side.Right);
    }

    private static Side Opposite(Side side) => side == Side.Left ? Side.Right : Side.Left;

    /// <summary>
    /// Opens a tab after the side's last tab, with the sort and columns of the tab the side shows, as Total
    /// Commander does. A tab that is not activated reads its folder when it first shows.
    /// </summary>
    internal Tab OpenTab(Side side, string folder, bool activate)
    {
        var tabs = Tabs(side);
        var source = tabs.Active;
        var tab = NewTab(folder, source.Recent, source.Sort, source.Columns);
        tab.SetActive(false);
        if (_operations is { } operations)
            tab.ObserveOperations(operations);
        TabOpened?.Invoke(this, tab);
        SetTabs(side, new(tabs.All.Add(tab), activate ? tab : source));
        return tab;
    }

    /// <summary>
    /// Opens the folder under the active tab's cursor in a new tab behind it, as Total Commander's Ctrl+Up does. On a
    /// file, the new tab shows the tab's own folder.
    /// </summary>
    internal void OpenInNewTab()
    {
        var source = ActiveTab;
        if (!source.HasFolder)
            return;
        var folder = source.Current is { } row && source.ChildPath(row) is { } child ? child : source.Path;
        OpenTab(ActiveSide, folder, activate: false);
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
    /// Closes a tab; the last tab of a side stays open. A closed active tab gives way to the tab after it, or to the
    /// one before it when it was the last. The closed tab's reads and deliveries end; the operations it started go on.
    /// </summary>
    internal void CloseTab(Tab tab)
    {
        var side = SideOf(tab);
        var tabs = Tabs(side);
        var index = tabs.All.IndexOf(tab);
        if (index < 0 || tabs.All.Length == 1)
            return;
        var remaining = tabs.All.RemoveAt(index);
        var shown = ReferenceEquals(tab, tabs.Active) ? remaining[Math.Min(index, remaining.Length - 1)] : tabs.Active;
        SetTabs(side, new(remaining, shown));
        tab.Close();
    }

    internal void CloseOtherTabs(Tab tab)
    {
        var side = SideOf(tab);
        var tabs = Tabs(side);
        if (!tabs.All.Contains(tab) || tabs.All.Length == 1)
            return;
        SetTabs(side, new([tab], tab));
        foreach (var other in tabs.All)
        {
            if (!ReferenceEquals(other, tab))
                other.Close();
        }
    }

    /// <summary>Ends the reads and deliveries of every tab, at Exit.</summary>
    internal void Close()
    {
        CancelComparison();
        foreach (var tab in AllTabs)
            tab.Close();
    }

    /// <summary>The tabs of the side that it does not show, as the view state saves them.</summary>
    internal ImmutableArray<SavedTab> InactiveTabs(Side side)
    {
        var tabs = Tabs(side);
        return [.. tabs.All.Where(tab => !ReferenceEquals(tab, tabs.Active)).Select(tab => new SavedTab(tab.Path, tab.Sort, tab.Columns))];
    }

    internal int ActiveTabIndex(Side side) => Tabs(side).All.IndexOf(Tabs(side).Active);

    private Tab NewTab(string folder, ImmutableArray<string> recent, EntrySort? sort, PanelColumns? columns) =>
        new(_engine, folder, recent, () => ShowHiddenFiles) { Sort = sort, Columns = columns };

    /// <summary>The saved tabs stay inactive, and read nothing, until they first show.</summary>
    private PanelTabs RestoreTabs(Tab shown, ImmutableArray<SavedTab> inactive, int shownIndex)
    {
        var tabs = ImmutableArray.CreateBuilder<Tab>(inactive.Length + 1);
        foreach (var saved in inactive)
        {
            var tab = NewTab(saved.Folder, shown.Recent, saved.Sort, saved.Columns);
            tab.SetActive(false);
            tabs.Add(tab);
        }
        tabs.Insert(Math.Clamp(shownIndex, 0, inactive.Length), shown);
        return new(tabs.MoveToImmutable(), shown);
    }

    /// <summary>The one place a side's tabs change, so the tab it stops showing always becomes inactive.</summary>
    private void SetTabs(Side side, PanelTabs tabs)
    {
        var shown = Tabs(side).Active;
        if (side == Side.Left)
            _left = tabs;
        else
            _right = tabs;
        if (!ReferenceEquals(shown, tabs.Active))
        {
            CancelComparison();
            shown.SetActive(false);
            ApplyActivity();
        }
        TabsChanged?.Invoke(this, EventArgs.Empty);
    }

    internal Task<CompareTargets> CaptureCompareTargetsAsync(CancellationToken cancellationToken = default)
    {
        var active = ActiveTab;
        var other = ReferenceEquals(active, Left) ? Right : Left;
        return active.CaptureSelection() is { } selection
            ? Engine.ResolveCompareTargetsAsync(selection, other.CaptureSelection(), cancellationToken)
            : Task.FromResult<CompareTargets>(new CompareTargets.None());
    }

    /// <summary>
    /// Shows in the panel at <paramref name="side"/> the folder under the active panel's cursor, or the folder that
    /// holds the file under it with the file focused, as Total Commander's Ctrl+Left and Ctrl+Right do. The active
    /// panel stays active.
    /// </summary>
    internal Task ShowInPanelAsync(Side side)
    {
        // The person asks to see a folder in the panel Quick View covers, so the panel returns.
        if (side == QuickViewSide)
            CloseQuickView();
        var source = ActiveTab;
        var target = Tab(side);
        if (!source.HasFolder)
            return Task.CompletedTask;
        if (source.Current is not { } row)
            return ReferenceEquals(source, target) ? Task.CompletedTask : target.NavigateAsync(source.Path);
        if (source.ChildPath(row) is { } folder)
            return target.NavigateAsync(folder);
        return ReferenceEquals(source, target) ? Task.CompletedTask : target.ShowEntryAsync(Path.Join(row.Folder, row.Name));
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
                left.ShowOnly(marks.Left);
            if (_comparison == request && right.Matches(second))
            {
                right.RequestMarks(marks.Right);
                if (hideEqual)
                    right.ShowOnly(marks.Right);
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

    internal void ToggleFavorite(string path)
    {
        var index = Favorites.IndexOf(path);
        if (index >= 0)
            Favorites = Favorites.RemoveAt(index);
        else if (Favorites.Length < ViewState.FavoriteLimit)
            Favorites = Favorites.Add(path);
    }
}
