using System.Diagnostics;
using System.Text.Json;

namespace Syno.Files;

/// <summary>Names a drive in <see cref="DriveMemory"/>.</summary>
/// <param name="IsLasting">The name is the drive's own, such as its serial number, so it holds after this session too.</param>
internal readonly record struct DriveName(string Key, bool IsLasting);

/// <summary>What earlier copies showed of each drive: the numbers of files at once that were fastest, and the most that it did in
/// one second. A file keeps it for the next session.</summary>
/// <param name="file">Null keeps nothing after this session.</param>
internal sealed class DriveMemory(string? file = null)
{
    private const int MostBytes = 1024 * 1024;
    // 0 stands for a value that is not known.
    private readonly record struct Entry(int Small, int Large, DrivePeak Peak);

    private readonly Lock _gate = new();
    private readonly Dictionary<DriveName, Entry> _drives = [];
    private bool _isSaved = true;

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
                    memory._drives[new(drive.Name, IsLasting: true)] = new(Number(drive.Value, "small"), Number(drive.Value, "large"),
                        new(Amount(drive.Value, "bytesPerSecond"), Amount(drive.Value, "requestsPerSecond")));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read what earlier copies showed of the drives: {0}", error.Message);
        }
        return memory;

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
            Trace.TraceWarning("Could not save what the copies showed of the drives: {0}", error.Message);
        }
    }

    /// <summary>How many files at once were fastest; null when no copy has found it.</summary>
    internal int? Find(DriveName drive, CopyLane lane)
    {
        lock (_gate)
        {
            var entry = _drives.GetValueOrDefault(drive);
            return (lane == CopyLane.Small ? entry.Small : entry.Large) is var number and not 0 ? number : null;
        }
    }

    internal void Keep(DriveName drive, CopyLane lane, int number)
    {
        lock (_gate)
        {
            var entry = _drives.GetValueOrDefault(drive);
            Put(drive, lane == CopyLane.Small ? entry with { Small = number } : entry with { Large = number });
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
