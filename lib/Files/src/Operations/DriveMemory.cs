using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;

namespace Syno.Files;

/// <summary>Names a drive in <see cref="DriveMemory"/>.</summary>
/// <param name="IsLasting">The name is the drive's own, such as its serial number, so it holds after this session too.</param>
internal readonly record struct DriveName(string Key, bool IsLasting);

/// <summary>One drive of a copy.</summary>
internal readonly record struct CopyDrive(DeviceId Device, DriveName Name, StorageClass Storage);

/// <summary>Where the number of files that a drive copies at once comes from.</summary>
public enum AtOnceOrigin
{
    /// <summary>The kind of the drive, or the person.</summary>
    Set,
    Detected,
    /// <summary>A copy looks for the fastest number, or the next one will.</summary>
    Detecting
}

/// <summary>How many files that are not large a drive copies at once.</summary>
/// <param name="Default">The number for its kind; null for a drive that does not say what it is.</param>
public readonly record struct AtOnce(int Number, int? Default, AtOnceOrigin Origin);

/// <summary>What the person chose and what earlier copies showed of each drive: the numbers of files at once, and the most that it did
/// in one second. A file keeps it for the next session.</summary>
/// <param name="file">Null keeps nothing after this session.</param>
internal sealed class DriveMemory(string? file = null)
{
    private const int MostBytes = 1024 * 1024;

    private enum Source { Unknown, Chosen, Detected, Wanted }

    /// <param name="Small">0 when <paramref name="From"/> gives none.</param>
    /// <param name="Large">0 when it is not known.</param>
    private readonly record struct Entry(int Small, Source From, int Large, DrivePeak Peak);

    /// <param name="Now">What the drive copies at once while no number is kept for it.</param>
    /// <param name="Requests">Counts what the person asked for, after which a running copy takes its numbers anew.</param>
    private readonly record struct Used(DriveName Name, AtOnce Now, long Requests);

    private readonly Lock _gate = new();
    // The person's choice and the end of the session can save at the same time.
    private readonly Lock _writing = new();
    private readonly Dictionary<DriveName, Entry> _drives = [];
    // The drives that a copy of this session uses, because the person points at a drive and not at its name.
    private readonly Dictionary<DeviceId, Used> _used = [];
    private bool _isSaved = true;
    private long _version;

    /// <summary>Changes with every number that is kept.</summary>
    internal long Version => Volatile.Read(ref _version);

    /// <summary>Reads the file. A drive whose values are damaged is learned again.</summary>
    internal static DriveMemory Load(string file)
    {
        var memory = new DriveMemory(file);
        try
        {
            if (new FileInfo(file) is not { Exists: true, Length: <= MostBytes })
                return memory;
            using var document = JsonDocument.Parse(File.ReadAllBytes(file));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return memory;
            foreach (var drive in document.RootElement.EnumerateObject())
            {
                if (drive.Value.ValueKind == JsonValueKind.Object)
                {
                    var small = Number(drive.Value, "small");
                    var from = small == 0 ? Is(drive.Value, "wanted") ? Source.Wanted : Source.Unknown
                        : Is(drive.Value, "chosen") ? Source.Chosen : Source.Detected;
                    memory._drives[new(drive.Name, IsLasting: true)] = new(small, from, Number(drive.Value, "large"),
                        new(Amount(drive.Value, "bytesPerSecond"), Amount(drive.Value, "requestsPerSecond")));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read what earlier copies showed of the drives: {0}", error.Message);
        }
        return memory;

        static bool Is(JsonElement drive, string name) => drive.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

        static int Number(JsonElement drive, string name) => drive.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number is >= 1 and <= CopyPace.Most ? number : 0;

        static double Amount(JsonElement drive, string name) => drive.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var amount) && double.IsFinite(amount) && amount > 0 ? amount : 0;
    }

    /// <summary>Writes the file when something changed. A failure costs only that the next session measures again.</summary>
    internal void Save()
    {
        if (file is null)
            return;
        lock (_writing)
            Write(file);
    }

    private void Write(string file)
    {
        KeyValuePair<DriveName, Entry>[] drives;
        lock (_gate)
        {
            if (_isSaved)
                return;
            _isSaved = true;
            drives = [.. _drives.Where(static drive => drive.Key.IsLasting)];
        }
        try
        {
            var written = file + ".tmp";
            using (var stream = File.Create(written))
            using (var writer = new Utf8JsonWriter(stream, new() { Indented = true }))
            {
                writer.WriteStartObject();
                foreach (var (name, entry) in drives)
                {
                    writer.WriteStartObject(name.Key);
                    if (entry.Small != 0)
                        writer.WriteNumber("small", entry.Small);
                    if (entry.From is Source.Chosen or Source.Wanted)
                        writer.WriteBoolean(entry.From == Source.Chosen ? "chosen" : "wanted", true);
                    if (entry.Large != 0)
                        writer.WriteNumber("large", entry.Large);
                    if (entry.Peak.Bytes != 0)
                        writer.WriteNumber("bytesPerSecond", Math.Round(entry.Peak.Bytes));
                    if (entry.Peak.Requests != 0)
                        writer.WriteNumber("requestsPerSecond", Math.Round(entry.Peak.Requests));
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            File.Move(written, file, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            lock (_gate)
                _isSaved = false;
            Trace.TraceWarning("Could not save what the copies showed of the drives: {0}", error.Message);
        }
    }

    /// <summary>Takes in the drives of a copy, so the person can choose their numbers.</summary>
    /// <remarks>It opens each disk once.</remarks>
    internal ImmutableArray<CopyDrive> Meet(IEnumerable<OperationVolume> volumes)
    {
        ImmutableArray<CopyDrive> drives = [.. volumes.SelectMany(static volume => volume.Devices.Select(device => (Device: device, volume.Storage)))
            .DistinctBy(static drive => drive.Device).Select(static drive => new CopyDrive(drive.Device, Devices.NameOf(drive.Device), drive.Storage))];
        lock (_gate)
        {
            foreach (var drive in drives)
            {
                // Another copy can already look for the number of the same drive.
                if (_used.TryGetValue(drive.Device, out var known) && known.Name == drive.Name)
                    continue;
                var usual = CopyNumbers.SmallOf(drive.Storage);
                _used[drive.Device] = new(drive.Name, CopyNumbers.IsSearchedOn(drive.Storage) ? new(usual, null, AtOnceOrigin.Detecting)
                    : new(usual, usual, AtOnceOrigin.Set), known.Requests);
            }
        }
        return drives;
    }

    /// <returns>Null when no copy of this session uses the drive.</returns>
    internal AtOnce? AtOnceOf(DeviceId device)
    {
        lock (_gate)
        {
            if (!_used.TryGetValue(device, out var used))
                return null;
            var entry = _drives.GetValueOrDefault(used.Name);
            return entry.From switch
            {
                Source.Chosen => used.Now with { Number = entry.Small, Origin = AtOnceOrigin.Set },
                Source.Detected => used.Now with { Number = entry.Small, Origin = AtOnceOrigin.Detected },
                Source.Wanted => used.Now with { Origin = AtOnceOrigin.Detecting },
                _ => used.Now
            };
        }
    }

    /// <summary>Shows the number that a copy tries.</summary>
    internal void Show(DeviceId device, int number, AtOnceOrigin origin)
    {
        lock (_gate)
        {
            if (_used.TryGetValue(device, out var used))
                _used[device] = used with { Now = used.Now with { Number = number, Origin = origin } };
        }
    }

    /// <summary>Sets the person's number, also for the copies that run. The default is not kept.</summary>
    internal void Choose(DeviceId device, int number) => Change(device, (entry, normal) =>
        number == normal ? entry with { Small = 0, From = Source.Unknown } : entry with { Small = number, From = Source.Chosen });

    /// <summary>Forgets the numbers of a drive, so that the copy that runs, or the next one, measures it.</summary>
    internal void Detect(DeviceId device) => Change(device, static (entry, _) => entry with { Small = 0, From = Source.Wanted, Large = 0 });

    private void Change(DeviceId device, Func<Entry, int?, Entry> change)
    {
        lock (_gate)
        {
            if (!_used.TryGetValue(device, out var used))
                return;
            _used[device] = used with
            {
                Requests = used.Requests + 1,
                Now = used.Now.Default is { } normal ? new(normal, normal, AtOnceOrigin.Set) : used.Now
            };
            Put(used.Name, change(_drives.GetValueOrDefault(used.Name), used.Now.Default));
            Volatile.Write(ref _version, _version + 1);
        }
    }

    /// <summary>How often the person asked something of these drives. It changes with each request.</summary>
    internal long RequestsOf(ImmutableArray<CopyDrive> drives)
    {
        lock (_gate)
            return drives.Sum(drive => _used.GetValueOrDefault(drive.Device).Requests);
    }

    internal bool IsChosen(DriveName drive) => FromOf(drive) == Source.Chosen;

    /// <summary>The person asked to detect the number, and no copy has found it yet.</summary>
    internal bool IsWanted(DriveName drive) => FromOf(drive) == Source.Wanted;

    private Source FromOf(DriveName drive)
    {
        lock (_gate)
            return _drives.GetValueOrDefault(drive).From;
    }

    /// <summary>How many files at once are kept for a drive; null when nobody chose or found it.</summary>
    internal int? Find(DriveName drive, CopyLane lane)
    {
        lock (_gate)
        {
            var entry = _drives.GetValueOrDefault(drive);
            return (lane == CopyLane.Small ? entry.Small : entry.Large) is var number and not 0 ? number : null;
        }
    }

    /// <summary>Keeps the number that a copy found for each of the drives that it judged.</summary>
    /// <param name="drives">All drives of the copy. When the person has asked something of them since the copy counted
    /// <paramref name="requests"/>, the number is not an answer to that.</param>
    internal void KeepFound(DriveName[] judged, CopyLane lane, int number, ImmutableArray<CopyDrive> drives, long requests)
    {
        lock (_gate)
        {
            if (RequestsOf(drives) != requests)
                return;
            foreach (var drive in judged)
                Keep(drive, lane, number);
        }
    }

    /// <summary>Keeps a number that a copy found.</summary>
    internal void Keep(DriveName drive, CopyLane lane, int number)
    {
        lock (_gate)
        {
            var entry = _drives.GetValueOrDefault(drive);
            // The person can have chosen one since the copy last asked.
            if (lane == CopyLane.Small && entry.From != Source.Chosen)
                Put(drive, entry with { Small = number, From = Source.Detected });
            else if (lane == CopyLane.Large)
                Put(drive, entry with { Large = number });
            Volatile.Write(ref _version, _version + 1);
        }
    }

    internal DrivePeak PeakOf(DriveName drive)
    {
        lock (_gate)
            return _drives.GetValueOrDefault(drive).Peak;
    }

    internal void Keep(DriveName drive, DrivePeak peak)
    {
        lock (_gate)
            Put(drive, _drives.GetValueOrDefault(drive) with { Peak = peak });
    }

    private void Put(DriveName drive, Entry entry)
    {
        if (_drives.GetValueOrDefault(drive) == entry)
            return;
        _drives[drive] = entry;
        _isSaved &= !drive.IsLasting;
    }
}
