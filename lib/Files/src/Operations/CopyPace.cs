using System.Collections.Concurrent;
using System.Diagnostics;

namespace Syno.Files;

/// <summary>The numbers of files at once that copies have found for shares and for disks that do not say what they are. Each is
/// kept for the drive, so the next copy starts with it.</summary>
internal sealed class DriveNumbers
{
    private readonly ConcurrentDictionary<(DeviceId Drive, CopyLane Lane), int> _found = new();

    internal int? Find(DeviceId drive, CopyLane lane) => _found.TryGetValue((drive, lane), out var number) ? number : null;

    internal void Keep(DeviceId drive, CopyLane lane, int number) => _found[(drive, lane)] = number;
}

/// <summary>Finds how many files at once are fastest on a drive that does not say what it is. The copy itself is the
/// measurement: a lane copies for a second with its first number, then with twice as many on a share, and with fewer when
/// more are not faster.</summary>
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
    // The drive gains from more files at once, so the numbers left are not worth a try.
    private const double MuchFaster = 1.5;
    private readonly Lock _gate = new();
    private readonly CopyNumbers _numbers;
    private readonly DriveNumbers _drives;
    private readonly DeviceId[] _all;
    // The drives that the numbers belong to. Empty when either end can be the slow one: then they hold for this copy alone.
    private readonly DeviceId[] _judged;
    private Search? _small;
    private Search? _large;
    private long? _smallEnded;
    private bool _besideLarge;

    internal CopyPace(CopyNumbers numbers, DriveNumbers drives, IReadOnlyCollection<OperationVolume> sources, OperationVolume destination)
    {
        _numbers = numbers;
        _drives = drives;
        DeviceId[] from = [.. sources.SelectMany(static source => source.Devices).Distinct()];
        DeviceId[] to = [.. destination.Devices];
        _all = [.. from, .. to];
        _judged = from.Intersect(to).Any() || sources.All(static source => source.Storage == StorageClass.Ssd) ? to
            : destination.Storage == StorageClass.Ssd ? from : [];
        _small = NewSearch(CopyLane.Small);
        _large = NewSearch(CopyLane.Large);
    }

    /// <summary>The number that a lane starts with.</summary>
    internal int First(CopyLane lane)
    {
        lock (_gate)
            return Known(lane) ?? SearchOf(lane)!.Number;
    }

    /// <summary>Counts a file that a lane finished.</summary>
    /// <param name="now">A <see cref="Stopwatch"/> timestamp.</param>
    /// <returns>How many files the lane copies at once from here on.</returns>
    internal int Ended(CopyLane lane, long bytes, long now)
    {
        lock (_gate)
        {
            if (Known(lane) is { } known)
                return known;
            if (lane == CopyLane.Small)
                _smallEnded = now;
            // Small files whose number changes disturb the measurement of the large ones.
            else if (_small is { Found: null } && _smallEnded is { } ended && now - ended < Second)
                _large = NewSearch(lane);
            var search = SearchOf(lane)!;
            if (search.Found is null && search.Ended(bytes, now) is { } found)
            {
                foreach (var drive in _judged)
                    _drives.Keep(drive, lane, found);
            }
            return search.Number;
        }
    }

    /// <summary>Small files are slower beside a large one, so their search starts again when that changes.</summary>
    internal void RunsBesideLarge(bool isBeside)
    {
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

    private int? Known(CopyLane lane)
    {
        int? least = null;
        foreach (var drive in _judged)
        {
            if (_drives.Find(drive, lane) is { } number)
                least = Math.Min(least ?? number, number);
        }
        return least is { } found ? Limit(lane, found) : null;
    }

    /// <summary>A number that is kept for a drive is the most that it takes, also where the other end is the slow one.</summary>
    private int Limit(CopyLane lane, int number)
    {
        foreach (var drive in _all)
            number = Math.Min(number, _drives.Find(drive, lane) ?? number);
        return number;
    }

    private Search NewSearch(CopyLane lane)
    {
        var start = Limit(lane, lane == CopyLane.Small ? _numbers.Small : _numbers.Large);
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
