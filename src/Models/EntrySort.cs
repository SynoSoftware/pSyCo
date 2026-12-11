namespace Syno.SyCo.Models;

/// <summary>
/// The order of a panel's rows: one column, ascending or descending. The panel's table sorts by the keys
/// and comparer declared here, so quick search finds the first match in the order the person sees.
/// </summary>
public readonly record struct EntrySort(EntryColumn Column, bool Descending = false)
{
    internal static readonly StringComparer TextOrder = StringComparer.OrdinalIgnoreCase;

    internal static string Name(EntryRow row) => row.Name;
    internal static string Extension(EntryRow row) => row.Extension;
    internal static ulong? Size(EntryRow row) => row.Size;
    internal static DateTimeOffset? Modified(EntryRow row) => row.Modified;
    internal static int Group(EntryRow row) => row.GroupOrder;

    /// <summary>
    /// The order a click on <paramref name="column"/>'s header gives, as the panel's table decides it: the ascending
    /// sorted column reverses, and any other order becomes ascending by that column.
    /// </summary>
    internal static EntrySort By(EntryColumn column, EntrySort? current) =>
        current is { Descending: false } sorted && sorted.Column == column ? sorted with { Descending = true } : new(column);

    /// <summary>
    /// Compares as the table does, before it falls back to the listing's order between equal keys,
    /// which it keeps in both directions.
    /// </summary>
    internal int Compare(EntryRow left, EntryRow right)
    {
        if (Descending)
            (left, right) = (right, left);
        return Column switch
        {
            EntryColumn.Name => TextOrder.Compare(Name(left), Name(right)),
            EntryColumn.Extension => TextOrder.Compare(Extension(left), Extension(right)),
            EntryColumn.Size => Comparer<ulong?>.Default.Compare(Size(left), Size(right)),
            EntryColumn.Modified => Comparer<DateTimeOffset?>.Default.Compare(Modified(left), Modified(right)),
            EntryColumn.Group => Group(left).CompareTo(Group(right)),
            _ => throw new ArgumentOutOfRangeException(nameof(Column))
        };
    }
}
