namespace Syno.Files;

/// <summary>The most that a drive did in one second; 0 where no second has shown it.</summary>
public readonly record struct DrivePeak(double Bytes, double Requests);

public enum DriveState
{
    /// <summary>The drive can do more, or nothing says whether it can.</summary>
    HasRoom,
    /// <summary>The drive can't do more, and its speed is good.</summary>
    Full,
    /// <summary>The drive can't do more, and its speed is low, as with small files.</summary>
    Overloaded
}

/// <summary>What a drive did in the last second, for every program.</summary>
/// <param name="Requests">Null when nothing counts them, as for a server; <paramref name="Bytes"/> is then what pSyCo copied.</param>
public readonly record struct DriveLoad(double Bytes, double? Requests, DrivePeak Peak, DriveState State)
{
    /// <summary>The part of the drive's peak, at most 1; null while no peak is known.</summary>
    public double? ByteShare => Peak.Bytes > 0 ? Math.Min(Bytes / Peak.Bytes, 1) : null;
    public double? RequestShare => Peak.Requests > 0 && Requests is { } requests ? Math.Min(requests / Peak.Requests, 1) : null;

    /// <summary>The requests come nearer to their peak than the bytes, so they limit the drive.</summary>
    public bool IsLimitedByRequests => RequestShare is { } share && share > (ByteShare ?? -1);
}

/// <summary>Says once a second how busy a drive is. Read one drive from one thread at a time.</summary>
/// <remarks>From goz, docs/DESIGN.md, "The drive cards".</remarks>
public sealed class DriveMeter
{
    // Windows calls a disk fully used that was idle for less than this part of the second.
    private const double Busy = 0.10;
    // A full drive stays full until it rests for this part, or falls below this part of its peak, so its state does not flicker.
    private const double Rested = 0.20;
    private const double StillFull = 0.80;
    private const double NearPeak = 0.90;
    private const double GoodSpeed = 0.50;
    // Small requests say nothing about the bytes that the drive can reach.
    private const double LargeRequest = 128 * 1024;
    // A clock that was set, or a PC that slept, must not make a peak, because a peak stays.
    private static readonly TimeSpan ShortestSecond = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan LongestSecond = TimeSpan.FromSeconds(5);
    private readonly DeviceId _device;
    private readonly bool _seeks;
    private readonly DriveName _name;
    private readonly DriveMemory _memory;
    private DeviceCounters? _last;
    private bool _isFull;

    internal DriveMeter(DeviceId device, bool seeks, DriveName name, DriveMemory memory) =>
        (_device, _seeks, _name, _memory) = (device, seeks, name, memory);

    public DrivePeak Peak => _memory.PeakOf(_name);

    /// <summary>Forgets the last second, because the drive was not measured without a gap.</summary>
    public void Rest() => (_last, _isFull) = (null, false);

    /// <summary>Asks Windows what the disk did since the call before. Windows can keep the caller waiting when the disk hangs.</summary>
    /// <param name="load">Null for the first call, after a gap, and when the last call was less than a second ago.</param>
    /// <returns>False when nothing counts for this drive; then use <see cref="Measure(double)"/>.</returns>
    public bool TryMeasure(out DriveLoad? load)
    {
        load = null;
        if (Devices.ReadCounters(_device) is not { } counters)
            return false;
        load = Measure(counters);
        return true;
    }

    /// <summary>Takes in what pSyCo copied in the last second.</summary>
    public DriveLoad Measure(double bytesPerSecond)
    {
        var peak = Peak;
        if (bytesPerSecond > peak.Bytes)
            _memory.Keep(_name, peak = peak with { Bytes = bytesPerSecond });
        // Nothing says how long the drive had no work, so nothing says that it is full.
        return new(bytesPerSecond, Requests: null, peak, DriveState.HasRoom);
    }

    internal DriveLoad? Measure(DeviceCounters now)
    {
        var last = _last;
        _last = now;
        if (last is not { } before)
            return null;
        var span = now.At - before.At;
        // Lower counts say that Windows started to count again.
        if (span < ShortestSecond || span > LongestSecond || now.Bytes < before.Bytes || now.Idle < before.Idle)
            return null;

        var bytes = (now.Bytes - before.Bytes) / span.TotalSeconds;
        var requests = unchecked(now.Requests - before.Requests) / span.TotalSeconds;
        var idle = (now.Idle - before.Idle) / span;
        var peak = Peak;
        // Only a second without rest shows what the drive can do.
        if (idle < Busy)
        {
            var raised = new DrivePeak(bytes >= requests * LargeRequest ? Math.Max(peak.Bytes, bytes) : peak.Bytes,
                Math.Max(peak.Requests, requests));
            if (raised != peak)
                _memory.Keep(_name, peak = raised);
        }

        var load = new DriveLoad(bytes, requests, peak, DriveState.HasRoom);
        // Small files keep a drive that seeks busy far below its best second. One stream can keep any other busy without filling it.
        _isFull = idle < (_isFull ? Rested : Busy) &&
            (_seeks || Math.Max(load.ByteShare ?? 0, load.RequestShare ?? 0) >= (_isFull ? StillFull : NearPeak));
        return !_isFull || load.ByteShare is not { } share ? load
            : load with { State = share >= GoodSpeed ? DriveState.Full : DriveState.Overloaded };
    }
}
