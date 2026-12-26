namespace Syno.Files;

/// <summary>The rule that calls a source file and a destination file the same, for the tree comparison and for Sync.
/// The default compares the size and the last write time, as far as the file system of the existing file can keep the time.</summary>
/// <param name="ByContent">Files that the size and date rule calls the same are the same only when their bytes match.</param>
/// <param name="IgnoreDate">The last write time does not count, so files with the same size are the same.</param>
public readonly record struct FileMatch(bool ByContent = false, bool IgnoreDate = false)
{
    /// <summary>One of the two volumes keeps local time and the other does not, so after a daylight saving change the times
    /// of the same file are an hour apart.</summary>
    internal bool AllowsHourApart { get; init; }

    /// <summary>Whether two files are the same by size and date. With <see cref="ByContent"/>, their bytes decide after that.
    /// Two links of one kind are the same when they lead to the same place, whatever their dates are.</summary>
    internal bool MetadataMatches(TransferEntry source, TransferEntry existing) => source.Link is { } link
        ? source.Kind == existing.Kind && link == existing.Link
        : source.Kind == TransferKind.File && existing.Kind == TransferKind.File && source.Size is not null &&
          source.Size == existing.Size && !UnfinishedFile.IsUnfinished(source, existing) &&
          (IgnoreDate || IsSameTime(source.Modified, existing.Modified));

    /// <summary>Whether <paramref name="found"/> is the time of the same file at the destination. Either end can be the drive
    /// that rounded it. An unknown time is no match.</summary>
    internal bool IsSameTime(DateTimeOffset? source, DateTimeOffset? found) => source is { } time && found is { } kept &&
        (IsOneTime(time, kept) || AllowsHourApart &&
            (IsOneTime(time, kept.AddTicks(TimeSpan.TicksPerHour)) || IsOneTime(time, kept.AddTicks(-TimeSpan.TicksPerHour))));

    private static bool IsOneTime(DateTimeOffset first, DateTimeOffset second) => IsKeptAs(first, second) || IsKeptAs(second, first);

    /// <summary>Whether <paramref name="kept"/> is the time itself, or the time rounded down or up to what exFAT, HFS+ or FAT
    /// keeps. The name of the file system does not tell, because a server gives another one for the FAT drive that it shares.</summary>
    private static bool IsKeptAs(DateTimeOffset time, DateTimeOffset kept)
    {
        var (exact, found) = (time.UtcTicks, kept.UtcTicks);
        return exact == found || IsRoundedTo(10 * TimeSpan.TicksPerMillisecond) || IsRoundedTo(TimeSpan.TicksPerSecond) ||
            IsRoundedTo(2 * TimeSpan.TicksPerSecond);

        bool IsRoundedTo(long unit) => found % unit == 0 && Math.Abs(found - exact) < unit;
    }
}
