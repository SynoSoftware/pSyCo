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
    internal static DateTimeOffset? Created(EntryRow row) => row.Created;
    internal static int Group(EntryRow row) => row.GroupOrder;

    // The index's values: the table sorts a row without one after every row with one, in both directions.
    internal static ulong? Files(EntryRow row) => row.Totals?.Files;
    internal static ulong? Folders(EntryRow row) => row.Totals?.Folders;
    internal static uint? Writes(EntryRow row) => row.Writes?.Count;
    internal static ulong? Written(EntryRow row) => row.Writes?.Bytes;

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
    internal int Compare(EntryRow left, EntryRow right) => Column switch
    {
        EntryColumn.Files => KnownFirst(Files(left), Files(right)),
        EntryColumn.Folders => KnownFirst(Folders(left), Folders(right)),
        EntryColumn.Writes => KnownFirst(Writes(left), Writes(right)),
        EntryColumn.Written => KnownFirst(Written(left), Written(right)),
        _ => Descending ? Ordered(right, left) : Ordered(left, right)
    };

    private int Ordered(EntryRow left, EntryRow right) => Column switch
    {
        EntryColumn.Name => TextOrder.Compare(Name(left), Name(right)),
        EntryColumn.Extension => TextOrder.Compare(Extension(left), Extension(right)),
        EntryColumn.Size => Comparer<ulong?>.Default.Compare(Size(left), Size(right)),
        EntryColumn.Modified => Comparer<DateTimeOffset?>.Default.Compare(Modified(left), Modified(right)),
        EntryColumn.Created => Comparer<DateTimeOffset?>.Default.Compare(Created(left), Created(right)),
        EntryColumn.Group => Group(left).CompareTo(Group(right)),
        _ => throw new ArgumentOutOfRangeException(nameof(Column))
    };

    private int KnownFirst<T>(T? left, T? right) where T : struct, IComparable<T> => (left, right) switch
    {
        (null, null) => 0,
        (null, _) => 1,
        (_, null) => -1,
        ({ } known, { } other) => Descending ? other.CompareTo(known) : known.CompareTo(other)
    };
}
