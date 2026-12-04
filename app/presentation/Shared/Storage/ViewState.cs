using Syno.SynapseCommander.Panels;

namespace Syno.SynapseCommander.Shared.Storage;

public sealed record ViewState
{
    public WindowPlacement? Placement { get; init; }
    public Side ActiveSide { get; init; } = Side.Left;
    public string? LeftFolder { get; init; }
    public string? RightFolder { get; init; }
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
