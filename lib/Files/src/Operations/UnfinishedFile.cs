namespace Syno.Files;

/// <summary>How a file whose copy did not end is known: by its modified date while its copy takes long, and by its name
/// while it stands beside the file that it replaces.</summary>
internal static class UnfinishedFile
{
    /// <summary>The modified date of a file until its copy is whole: 1980-03-24 13:57:46 UTC, which no program sets by
    /// chance. FAT begins in 1980 and keeps even seconds, so it can hold the date. gozler uses the same one, so each
    /// program knows the unfinished files of the other.</summary>
    internal static readonly DateTimeOffset Mark = DateTimeOffset.FromFileTime(119_672_278_660_000_000).ToUniversalTime();

    /// <summary>How long a copy runs before its output gets the mark. A shorter copy gets none, because each call for a
    /// file slows a copy of many small files.</summary>
    internal static readonly TimeSpan MarkAfter = TimeSpan.FromSeconds(1);

    /// <summary>The size from which a file is copied beside the one that it replaces. The second name costs a large copy
    /// next to nothing, and a small one a third of its time on a share.</summary>
    internal const long BesideFrom = 32 << 20;

    private const string PartSuffix = ".psyco-part";
    private const int LongestName = 255;

    /// <summary>Whether <paramref name="existing"/> is a copy that did not end. A source that itself has the mark gives
    /// it to a whole copy.</summary>
    internal static bool IsUnfinished(TransferEntry source, TransferEntry existing) =>
        existing.Kind == TransferKind.File && HasMark(existing) && !HasMark(source);

    /// <summary>Whether the entry has the mark, also one hour off, as a FAT drive shows it after a daylight saving change.</summary>
    internal static bool HasMark(TransferEntry entry) =>
        entry.Modified is { } modified && (modified - Mark).Duration() is { Ticks: 0 or TimeSpan.TicksPerHour };

    /// <summary>Whether a copy of the source can have the mark. A source without a date gives none back, so its whole copy
    /// would keep the mark.</summary>
    internal static bool CanMark(DateTimeOffset? modified) => modified is { } time && time.ToFileTime() != 0;

    /// <summary>The name that a copy has beside <paramref name="name"/> until it is whole; null when it would be too long.
    /// No other program makes a file of this name, so one that is there is what an interrupted copy left.</summary>
    internal static string? PartName(string name) => name.Length + PartSuffix.Length <= LongestName ? name + PartSuffix : null;

    /// <summary>The name that the copy called <paramref name="name"/> gets once it is whole; null when it is no such copy.</summary>
    internal static string? WholeName(string name) => name.Length > PartSuffix.Length && name.EndsWith(PartSuffix, StringComparison.Ordinal)
        ? name[..^PartSuffix.Length] : null;
}
