using System.Collections.Immutable;
using System.Diagnostics;

namespace Syno.Files;

/// <summary>Decides how many files one copy copies at once, by the kinds of its drives and by the numbers that the person chose for
/// them. For a drive that does not say what it is, and when the person asks, it finds the fastest number. The copy itself is the
/// measurement: a lane copies for a second with its first number, then with twice as many on a share, and with fewer when
/// more are not faster. The number is kept for the drive, so the next copy starts with it.</summary>
/// <remarks>From goz, at_once.rs. Every lower number is tried, because a hard disk is as slow with 2 large files as with 16 and
/// fast only with one.</remarks>
internal sealed class CopyPace
{
    /// <summary>The most files at once. More take the processor's time.</summary>
    internal const int Most = 64;
    private static readonly long Second = Stopwatch.Frequency;
    // Files that are half done at either end of a measurement decide it when there are fewer.
    private const int LeastFiles = 16;
    // Without a file for this long, the copy was paused or had nothing to do.
    private static readonly long Gap = 3 * Stopwatch.Frequency;
    // A number wins only by this much, so chance does not decide.
    private const double Faster = 1.1;
    // The least that a search begins with when the person asked for one.
    private const int WantedFrom = 16;
    // The drive gains from more files at once, so the numbers left are not worth a try.
    private const double MuchFaster = 1.5;
    private readonly Lock _gate = new();
    private readonly CopyNumbers _numbers;
    private readonly DriveMemory _drives;
    private readonly ImmutableArray<CopyDrive> _all;
    // The drives that the numbers belong to. Empty when either end can be the slow one: then they hold for this copy alone.
    private readonly DriveName[] _judged;
    // Null for a lane whose number is not questioned.
    private Search? _small;
    private Search? _large;
    private long _requests;
    // The numbers while neither lane is searched, so that a file then costs no lock.
    private volatile FixedNumbers? _fixed;
    private (int Number, AtOnceOrigin Origin) _shown;
    private long? _smallEnded;
    private bool _besideLarge;

    internal CopyPace(CopyNumbers numbers, DriveMemory drives, IReadOnlyCollection<OperationVolume> sources, OperationVolume destination)
    {
        _numbers = numbers;
        _drives = drives;
        _all = drives.Meet([.. sources, destination]);
        var isWithinOne = sources.SelectMany(static source => source.Devices).Intersect(destination.Devices).Any();
        _judged = isWithinOne || sources.All(static source => source.Storage == StorageClass.Ssd) ? NamesOf(destination.Devices)
            : destination.Storage == StorageClass.Ssd ? NamesOf(sources.SelectMany(static source => source.Devices)) : [];
        Begin();

        DriveName[] NamesOf(IEnumerable<DeviceId> devices) =>
            [.. _all.Where(drive => devices.Contains(drive.Device)).Select(static drive => drive.Name)];
    }

    private sealed record FixedNumbers(long Version, int Small, int Large);

    /// <summary>The number that a lane starts with.</summary>
    internal int First(CopyLane lane)
    {
        lock (_gate)
            return NumberOf(lane);
    }

    private int NumberOf(CopyLane lane) => Known(lane) ?? SearchOf(lane)?.Number ?? Limit(lane, Usual(lane));

    private int Usual(CopyLane lane) => lane == CopyLane.Small ? _numbers.Small : _numbers.Large;

    /// <summary>Takes up what the person chose, and starts the searches that are needed.</summary>
    private void Begin()
    {
        // Read first, so what the person asks meanwhile still changes it.
        var version = _drives.Version;
        _requests = _drives.RequestsOf(_all);
        _small = _numbers.IsSearched || _all.Any(Detects) ? NewSearch(CopyLane.Small) : null;
        _large = _numbers.IsSearched ? NewSearch(CopyLane.Large) : null;
        _smallEnded = null;
        _shown = default;
        Fix(version);
    }

    private void Fix(long version) =>
        _fixed = _small is null && _large is null ? new(version, NumberOf(CopyLane.Small), NumberOf(CopyLane.Large)) : null;

    // Runs inside the gate.
    private void Follow()
    {
        var version = _drives.Version;
        if (_drives.RequestsOf(_all) != _requests)
            Begin();
        else if (_fixed is not null)
            Fix(version);
    }

    private int? FixedNumber(CopyLane lane) => _fixed is { } numbers && numbers.Version == _drives.Version
        ? lane == CopyLane.Small ? numbers.Small : numbers.Large : null;

    /// <summary>How many files the lane copies at once, after a file that does not count.</summary>
    internal int Passed(CopyLane lane)
    {
        if (FixedNumber(lane) is { } number)
            return number;
        lock (_gate)
        {
            Follow();
            return NumberOf(lane);
        }
    }

    /// <summary>Counts a file that a lane finished.</summary>
    /// <param name="now">A <see cref="Stopwatch"/> timestamp.</param>
    /// <returns>How many files the lane copies at once from here on.</returns>
    internal int Ended(CopyLane lane, long bytes, long now)
    {
        if (FixedNumber(lane) is { } number)
            return number;
        lock (_gate)
        {
            Follow();
            if (Known(lane) is { } known)
                return known;
            if (SearchOf(lane) is null)
                return NumberOf(lane);
            if (lane == CopyLane.Small)
                _smallEnded = now;
            // Small files whose number changes disturb the measurement of the large ones.
            else if (_small is { Found: null } && _smallEnded is { } ended && now - ended < Second)
                _large = NewSearch(lane);
            var search = SearchOf(lane)!;
            if (search.Found is null && search.Ended(bytes, now) is { } found)
                _drives.KeepFound(_judged, lane, found, _all, _requests);
            if (lane == CopyLane.Small)
                Show(search.Number, search.Found is null ? AtOnceOrigin.Detecting : AtOnceOrigin.Detected);
            return search.Number;
        }
    }

    /// <summary>Small files are slower beside a large one, so their search starts again when that changes.</summary>
    internal void RunsBesideLarge(bool isBeside)
    {
        if (_fixed is not null)
            return;
        lock (_gate)
        {
            if (_besideLarge == isBeside)
                return;
            _besideLarge = isBeside;
            if (_small is { Found: null })
                _small = NewSearch(CopyLane.Small);
        }
    }

    private Search? SearchOf(CopyLane lane) => lane == CopyLane.Small ? _small : _large;

    private void Show(int number, AtOnceOrigin origin)
    {
        if (_shown == (number, origin))
            return;
        _shown = (number, origin);
        foreach (var drive in _all.Where(Decides))
            _drives.Show(drive.Device, number, origin);
    }

    /// <summary>Whether the drive is of the slower kind of the two ends, whose number the copy uses. The other end's number only
    /// limits the copy.</summary>
    private bool Decides(CopyDrive drive) => _all.All(other => other.Storage <= drive.Storage);

    /// <summary>Whether the person asked to detect the number of the drive, and this copy can: the other end must not be the slow
    /// one.</summary>
    private bool Detects(CopyDrive drive) => _judged.Contains(drive.Name) && _drives.IsWanted(drive.Name);

    /// <summary>Whether the number that is kept for the drive is this copy's number. A copy found it where the drive alone could be
    /// the slow one, so it holds only for such a copy: the 64 files that a share takes from an SSD would all seek on a hard disk. The
    /// person's number always holds.</summary>
    private bool Holds(CopyDrive drive, CopyLane lane) => _judged.Contains(drive.Name) || lane == CopyLane.Small && _drives.IsChosen(drive.Name);

    private int? Known(CopyLane lane)
    {
        if (_all.Any(Detects))
            return null;
        int? least = null;
        foreach (var drive in _all)
        {
            if (Decides(drive) && Holds(drive, lane) && _drives.Find(drive.Name, lane) is { } number)
                least = Math.Min(least ?? number, number);
        }
        return least is { } found ? Limit(lane, found) : null;
    }

    /// <summary>A number that is kept for a drive is the most that it takes, also where the other end is the slow one. A USB drive at
    /// the faster end takes no more than its kind does.</summary>
    private int Limit(CopyLane lane, int number)
    {
        foreach (var drive in _all)
        {
            var usual = lane == CopyLane.Small && drive.Storage == StorageClass.Usb && !Decides(drive) ? CopyNumbers.SmallOf(drive.Storage) : number;
            number = Math.Min(number, _drives.Find(drive.Name, lane) ?? usual);
        }
        return number;
    }

    private Search NewSearch(CopyLane lane)
    {
        var usual = Usual(lane);
        var start = Limit(lane, lane == CopyLane.Small && _all.Any(Detects) ? Math.Max(usual, WantedFrom) : usual);
        // Only the drive that decides the speed may get more files than it starts with.
        var most = lane == CopyLane.Small && _numbers.HasShare && _judged.Length != 0 ? Math.Max(Limit(lane, Most), start) : start;
        return new(start, most);
    }

    /// <summary>Files and bytes a second. A copy that goes from small files to larger ones raises one of the two and lowers the
    /// other, so a number is faster only when both say so.</summary>
    private readonly record struct Rate(int Number, double Files, double Bytes)
    {
        internal bool Beats(Rate other, double by) => Files >= other.Files * by && Bytes >= other.Bytes * by;
    }

    private enum Phase { First, Up, Down, Check }

    private sealed class Search(int start, int most)
    {
        private readonly int _start = start;
        private Phase _phase = Phase.First;
        // The fastest number so far.
        private Rate _best;
        // The files that still run from the number before, which do not count.
        private int _before = start;
        private long? _began;
        private long? _last;
        private int _files;
        private long _bytes;

        internal int Number { get; private set; } = start;
        internal int? Found { get; private set; }

        /// <returns>The fastest number once it is found.</returns>
        internal int? Ended(long bytes, long now)
        {
            if (Measure(bytes, now) is not { } rate)
                return null;
            switch (_phase)
            {
                case Phase.First:
                    _best = rate;
                    return Number < most ? Try(Phase.Up, Math.Min(Number * 2, most)) : Down(_start / 2);
                case Phase.Up when rate.Beats(_best, Faster):
                    _best = rate;
                    return Number < most ? Try(Phase.Up, Math.Min(Number * 2, most)) : Check();
                case Phase.Up:
                    // Even when more is much slower, fewer can be faster.
                    return _best.Number > _start ? Check() : Down(_start / 2);
                case Phase.Down when _best.Beats(rate, MuchFaster):
                    return Check();
                case Phase.Down:
                    if (rate.Beats(_best, Faster))
                        _best = rate;
                    return Down(rate.Number / 2);
                default:
                    // The first seconds of a copy can be faster or slower than the rest, so the best had to win twice.
                    return Settle(_best.Beats(rate, Faster) ? _best.Number : _start);
            }
        }

        private int? Down(int number) => number == 0 ? Check() : Try(Phase.Down, number);

        private int? Check() => _best.Number == _start ? Settle(_start) : Try(Phase.Check, _start);

        private int? Settle(int number)
        {
            Number = number;
            Found = number;
            return number;
        }

        private int? Try(Phase phase, int number)
        {
            Restart(Number, null);
            (_phase, Number) = (phase, number);
            return null;
        }

        private void Restart(int before, long? began) => (_before, _began, _last, _files, _bytes) = (before, began, began, 0, 0);

        private Rate? Measure(long bytes, long now)
        {
            var paused = _last is { } last && now - last > Gap;
            _last = now;
            if (paused || _before > 0)
            {
                Restart(paused ? 0 : _before - 1, now);
                return null;
            }
            _files++;
            _bytes += bytes;
            var took = now - _began!.Value;
            if (took < Second || _files < Math.Max(LeastFiles, 4 * Number))
                return null;
            var seconds = (double)took / Second;
            return new(Number, _files / seconds, _bytes / seconds);
        }
    }
}
