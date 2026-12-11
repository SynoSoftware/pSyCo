using System.Collections.Immutable;

namespace Syno.SyCo.Models;

public sealed record ViewState
{
    internal const int RecentLimit = 10;
    internal const int SavedRecentLimit = RecentLimit + 1;
    internal const int FavoriteLimit = 50;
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
    public ImmutableArray<string> Favorites { get; init; } = [];
    public bool ShowHiddenFiles { get; init; } = DefaultShowHiddenFiles;
    public double Splitter { get; init; } = 0.5;
}

public sealed record WindowPlacement
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public bool Maximized { get; init; }
}

public sealed record ViewStateLoad(ViewState State, Exception? Error = null);
