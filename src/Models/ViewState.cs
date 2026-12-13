using System.Collections.Immutable;
using Syno.Files;

namespace Syno.SyCo.Models;

public sealed record ViewState
{
    internal const int RecentLimit = 10;
    internal const int SavedRecentLimit = RecentLimit + 1;
    internal const int InactiveTabLimit = 256;
    internal const int TabNameLimit = 256;
    internal const bool DefaultShowHiddenFiles = true;

    public WindowPlacement? Placement { get; init; }

    /// <summary>Where the last Viewer window was; null, as in a file saved before Viewers kept it, places a Viewer on the main window.</summary>
    public WindowPlacement? ViewerPlacement { get; init; }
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

    /// <summary>The name the person gave the tab each side shows; null, as in a file saved before tabs had names, shows the folder's name.</summary>
    public string? LeftTabName { get; init; }
    public string? RightTabName { get; init; }
    public TabLock LeftTabLock { get; init; }
    public TabLock RightTabLock { get; init; }

    /// <summary>The filter by mask of the tab each side shows; null, as in a file saved before panels kept one, shows every entry.</summary>
    public NameMask? LeftMaskFilter { get; init; }
    public NameMask? RightMaskFilter { get; init; }
    public ImmutableArray<FavoriteNode> Favorites { get; init; } = [];
    public bool ShowHiddenFiles { get; init; } = DefaultShowHiddenFiles;
    /// <summary>The left panel's part of the two, in either arrangement.</summary>
    public double Splitter { get; init; } = 0.5;

    /// <summary>A file saved before the panels could stand one above the other has them side by side.</summary>
    public PanelArrangement Arrangement { get; init; }

    /// <summary>The inspector pane below the Search results; a file saved before the pane existed has it hidden.</summary>
    public InspectorLayout SearchInspector { get; init; } = InspectorLayout.Default;

    /// <summary>The filter pane beside the Search results; a file saved before it was kept has it hidden and clear.</summary>
    public SearchFilterPane SearchFilterPane { get; init; } = SearchFilterPane.Default;

    /// <summary>The commands last chosen in the title bar search, newest first; a file saved before it existed has none.</summary>
    public ImmutableArray<CommandId> RecentCommands { get; init; } = [];

    /// <summary>The choices the next Compare window starts with; a file saved before Compare kept them has the defaults.</summary>
    public CompareChoices Compare { get; init; } = CompareChoices.Default;
}

/// <summary>
/// The Compare choices that hold for any two files, as Total Commander keeps them. Compare as Hex and the encodings
/// belong to one pair of files, so they are not kept.
/// </summary>
/// <param name="Context">The rows shown around each difference while only differences show.</param>
public sealed record CompareChoices(bool CaseSensitive, bool IgnoreRepeatedSpaces, bool OnlyDifferences, int Context)
{
    internal const int MaxContext = 999;
    internal static readonly CompareChoices Default = new(false, true, false, 2);
}

/// <summary>
/// The Search page's filter pane as gozler-ui keeps it across restarts: whether it shows, the choices the person made in
/// it, and the latest folders chosen for Location, oldest first.
/// </summary>
public sealed record SearchFilterPane
{
    /// <summary>As many latest folders as the Location list keeps, gozler-ui's 5.</summary>
    internal const int LatestFolderLimit = 5;
    internal static readonly SearchFilterPane Default = new();

    internal bool IsOpen { get; init; }
    internal SearchFilters Filters { get; init; } = SearchFilters.None;
    internal ImmutableArray<string> LatestFolders { get; init; } = [];
}

/// <summary>Whether an inspector pane shows, and the height the person gave it, in effective pixels.</summary>
public sealed record InspectorLayout(bool IsOpen, double Height)
{
    internal const double DefaultHeight = 240;
    internal const double MaxHeight = 4096;
    internal static readonly InspectorLayout Default = new(false, DefaultHeight);
}

/// <summary>
/// A panel's columns by their table ids: their order, and whether each one shows. The panel's table ignores an id
/// it does not know, and a column a file does not name keeps its default place and visibility.
/// </summary>
public sealed record PanelColumns(ImmutableArray<string> Order, ImmutableDictionary<string, bool> Shown)
{
    internal const int Limit = 64;
}

/// <summary>
/// A folder tab as the view state and a tab file keep it; <paramref name="Name"/> is the name the person gave it. A tab
/// locked with folder changes allowed is kept at its locked folder, where it returns when it shows again.
/// </summary>
public sealed record SavedTab(string Folder, EntrySort? Sort, PanelColumns? Columns, string? Name = null, TabLock Lock = TabLock.None,
    NameMask? MaskFilter = null);

/// <summary>The tabs of both sides as a tab file keeps them; a side the file holds no readable tab for is null.</summary>
internal sealed record TabSet(SideTabs? Left, SideTabs? Right);

/// <summary>A side's tabs in their order, and the index of the one it shows.</summary>
internal sealed record SideTabs(ImmutableArray<SavedTab> Tabs, int ActiveIndex);

public sealed record WindowPlacement
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public bool Maximized { get; init; }

    /// <summary>
    /// The placement inside the work area it overlaps most, no larger than that area, as the main window keeps a
    /// saved place on its screen. Null when it overlaps none of <paramref name="workAreas"/>, such as on a screen
    /// that was removed, so the window takes its default place.
    /// </summary>
    /// <param name="workAreas">Each screen's work area, in screen pixels.</param>
    internal WindowPlacement? FitIn(IEnumerable<(int X, int Y, int Width, int Height)> workAreas)
    {
        (int X, int Y, int Width, int Height)? best = null;
        long bestOverlap = 0;
        foreach (var area in workAreas)
        {
            long overlapWidth = Math.Min(X + (long)Width, area.X + (long)area.Width) - Math.Max(X, area.X);
            long overlapHeight = Math.Min(Y + (long)Height, area.Y + (long)area.Height) - Math.Max(Y, area.Y);
            if (overlapWidth <= 0 || overlapHeight <= 0 || overlapWidth * overlapHeight <= bestOverlap)
                continue;
            bestOverlap = overlapWidth * overlapHeight;
            best = area;
        }
        if (best is not { } fit)
            return null;
        var width = Math.Min(Width, fit.Width);
        var height = Math.Min(Height, fit.Height);
        return this with
        {
            X = Math.Clamp(X, fit.X, fit.X + fit.Width - width),
            Y = Math.Clamp(Y, fit.Y, fit.Y + fit.Height - height),
            Width = width,
            Height = height,
        };
    }
}

public sealed record ViewStateLoad(ViewState State, Exception? Error = null);
