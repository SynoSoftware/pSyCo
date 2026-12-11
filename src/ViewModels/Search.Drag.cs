namespace Syno.SyCo.ViewModels;

public sealed partial class Search
{
    /// <summary>
    /// The paths a drag that began on <paramref name="pressed"/> carries: the entries that Copy path acts on,
    /// when the pressed row is among them. A selection still being read, or one whose entries are all gone,
    /// drags nothing, as Copy path offers nothing.
    /// </summary>
    internal IReadOnlyList<string> DragPaths(ResultRow pressed)
    {
        var rows = Targets;
        return CanCopy && Array.IndexOf(rows, pressed) >= 0 ? TargetPaths(rows) : [];
    }
}
