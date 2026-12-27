namespace Syno.Files;

/// <summary>How a copy uses the drives of its two ends: how many files at once, and how it writes the large ones. The
/// slower end decides. The measurements are in goz, docs/BENCHMARKS.md.</summary>
/// <param name="Small">How many files under <paramref name="LargeFrom"/> are copied at once.</param>
/// <param name="Large">How many files from <paramref name="LargeFrom"/> on.</param>
/// <param name="LargeAlone">No other file is copied beside a large one, because the disk seeks.</param>
/// <param name="IsSearched">The drive does not say what it is, so the copy looks for the fastest number (<see cref="CopyPace"/>).</param>
/// <param name="HasShare">One end is a share, which can gain from more files at once than <paramref name="Small"/>.</param>
/// <param name="Flushes">How many files wait at once until the disk has written them.</param>
/// <param name="FlushesLargeAlone">Only one file of 4 MiB or more waits at once, because the disk would jump between them.</param>
/// <param name="PastCacheFrom">The size from which a file goes past Windows' file cache; null for never.</param>
/// <param name="InOneSeekingDisk">The copy reads and writes one disk that seeks.</param>
internal readonly record struct CopyNumbers(int Small, int Large, long LargeFrom, bool LargeAlone, bool IsSearched, bool HasShare,
    int Flushes, bool FlushesLargeAlone, long? PastCacheFrom, bool InOneSeekingDisk)
{
    private const long LargeOnSlowDrive = 4L << 20;
    private const long Big = 32L << 20;
    private const int LocalFlushes = 4;
    // Within one disk that seeks, Windows' own pieces of about 1 MiB make the disk jump twice for each piece.
    private const uint LargestPiece = 32u << 20;
    private const uint PieceStep = 1u << 20;

    internal static CopyNumbers Between(IReadOnlyCollection<OperationVolume> sources, OperationVolume destination)
    {
        var from = sources.Max(static source => source.Storage);
        var to = destination.Storage;
        var slower = from > to ? from : to;
        var faster = from > to ? to : from;
        var seeks = MaySeek(slower) || MaySeek(faster);
        var large = seeks ? 1 : slower switch
        {
            StorageClass.Share or StorageClass.Ssd => 2,
            _ => 1
        };
        var small = SmallOf(slower);
        if (faster == StorageClass.Usb)
            small = Math.Min(small, SmallOf(faster));
        var isShare = slower == StorageClass.Share;
        return new(small, large, LargeFrom: isShare || MaySeek(slower) ? LargeOnSlowDrive : Big, LargeAlone: seeks,
            IsSearched: IsSearchedOn(slower), HasShare: isShare,
            Flushes: to == StorageClass.Share ? small : LocalFlushes, FlushesLargeAlone: MaySeek(to), PastCacheFrom: isShare ? null : Big,
            InOneSeekingDisk: MaySeek(slower) && sources.Any(source => source.Devices.Intersect(destination.Devices).Any()));
    }

    /// <summary>How many files that are not large a drive copies at once when nobody chose or found another number.</summary>
    internal static int SmallOf(StorageClass storage) => storage switch
    {
        StorageClass.Ssd => Math.Clamp(Environment.ProcessorCount, 1, CopyPace.Most),
        StorageClass.Usb => 2,
        StorageClass.HardDisk => 4,
        _ => 16
    };

    /// <summary>Whether the drive does not say what it is, so a copy looks for its number.</summary>
    internal static bool IsSearchedOn(StorageClass storage) => storage is StorageClass.Unknown or StorageClass.Share;

    private static bool MaySeek(StorageClass storage) => storage is StorageClass.HardDisk or StorageClass.Unknown;

    internal bool IsLarge(long size) => size >= LargeFrom;

    internal bool FlushesAlone(long size) => FlushesLargeAlone && size >= LargeOnSlowDrive;

    /// <summary>How Windows copies a file of the size.</summary>
    internal CopyPlan PlanFor(long size) => size >= PastCacheFrom
        ? new(CopyMode.Unbuffered) { Piece = InOneSeekingDisk ? EvenPiece(size) : 0 } : new(CopyMode.Buffered);

    /// <summary>Equal pieces, because Windows writes the last one at its full size and then cuts the file.</summary>
    internal static uint EvenPiece(long size)
    {
        var pieces = Math.Max((size + LargestPiece - 1) / LargestPiece, 1);
        var piece = (size + pieces - 1) / pieces;
        return (uint)Math.Min((piece + PieceStep - 1) / PieceStep * PieceStep, LargestPiece);
    }
}
