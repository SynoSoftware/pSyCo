using System.Collections.Immutable;

namespace Syno.SyCo.Models;

public sealed record ViewState
{
    internal const int RecentLimit = 10;
    internal const int SavedRecentLimit = RecentLimit + 1;
    internal const int FavoriteLimit = 50;
    internal const int InactiveTabLimit = 256;
    internal const bool DefaultShowHiddenFiles = true;

    public WindowPlacement? Placement { get; init; }
    public Side ActiveSide { get; init; } = Side.Left;
    public string? LeftFolder { get; init; }
    public string? RightFolder { get; init; }
    public ImmutableArray<string> LeftRecent { get; init; } = [];
    public ImmutableArray<string> RightRecent { get; init; } = [];

    /// <summary>The panel's order; null is the listing's own order, which a file saved before panels kept a sort also gives.</summary>
    public EntrySort? LeftSort { get; init; }
    public EntrySort? RightSort { get; init; }

    /// <summary>The panel's column order and shown columns; null, as in a file saved before panels kept them, is the default.</summary>
    public PanelColumns? LeftColumns { get; init; }
    public PanelColumns? RightColumns { get; init; }

    /// <summary>
    /// The side's other folder tabs, in their order. The tab the side shows is the one the folder, sort and columns
    /// above describe, and it stands at the active tab index among them. A file saved before tabs has none, so each
    /// side opens with one tab.
    /// </summary>
    public ImmutableArray<SavedTab> LeftInactiveTabs { get; init; } = [];
    public ImmutableArray<SavedTab> RightInactiveTabs { get; init; } = [];
    public int LeftActiveTabIndex { get; init; }
    public int RightActiveTabIndex { get; init; }
    public ImmutableArray<string> Favorites { get; init; } = [];
    public bool ShowHiddenFiles { get; init; } = DefaultShowHiddenFiles;
    public double Splitter { get; init; } = 0.5;
}

/// <summary>
/// A panel's columns by their table ids: their order, and whether each one shows. The panel's table ignores an id
/// it does not know, and a column a file does not name keeps its default place and visibility.
/// </summary>
public sealed record PanelColumns(ImmutableArray<string> Order, ImmutableDictionary<string, bool> Shown)
{
    internal const int Limit = 64;
}

/// <summary>A folder tab that a side keeps but does not show.</summary>
public sealed record SavedTab(string Folder, EntrySort? Sort, PanelColumns? Columns);

public sealed record WindowPlacement
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public bool Maximized { get; init; }
}

public sealed record ViewStateLoad(ViewState State, Exception? Error = null);
