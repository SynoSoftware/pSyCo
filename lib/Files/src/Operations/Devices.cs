using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Syno.Files;

/// <summary>A physical disk, a server, or a volume whose disk Windows does not name.</summary>
public readonly record struct DeviceId(string Value)
{
    private const string DiskPrefix = "disk:";
    private const string ServerPrefix = "server:";

    internal static DeviceId Disk(uint number) => new(DiskPrefix + number.ToString(CultureInfo.InvariantCulture));

    internal static DeviceId OfServer(string name) => new(ServerPrefix + name);

    /// <summary>The server's name; null for a drive of this PC.</summary>
    public string? Server => Value.StartsWith(ServerPrefix, StringComparison.Ordinal) ? Value[ServerPrefix.Length..] : null;

    internal uint? DiskNumber => Value.StartsWith(DiskPrefix, StringComparison.Ordinal) &&
        uint.TryParse(Value.AsSpan(DiskPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
}

/// <summary>A drive that an operation works on, and what it does there. An operation that only deletes neither reads nor writes.</summary>
public readonly record struct DriveUse(DeviceId Device, bool Reads, bool Writes);

public enum DeviceKind { Unknown, Ssd, HardDisk, Usb, Server }

/// <summary>What a drive is, for a person.</summary>
/// <param name="Number">Its place among the drives of its kind, from 1; for a disk that does not say what it is, the number that
/// Windows gives it; null for a server and for a volume whose disk Windows does not name.</param>
/// <param name="Letters">Its drive letters in order, such as "C" and "G".</param>
/// <param name="Serial">Null when the drive tells none.</param>
public sealed record DeviceDescription(DeviceKind Kind, int? Number, ImmutableArray<char> Letters, string? Model, string? Serial);

/// <summary>What a disk did since Windows started to count, for every program.</summary>
/// <param name="Idle">How long it had no work.</param>
/// <param name="At">When Windows gave this answer.</param>
public readonly record struct DeviceCounters(ulong Bytes, uint Requests, TimeSpan Idle, TimeSpan At);

/// <summary>Reads what the disks of this PC are and do. It needs no administrator rights, and reads no disk's content.</summary>
public static partial class Devices
{
    private const uint DiskPerformance = 0x00070020;
    private const int PerformanceSize = 88;
    private const uint QueryStorageProperty = 0x002D1400;
    // Windows answers within milliseconds.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    /// <returns>Null for a server, and for a disk that is gone or whose driver does not count.</returns>
    public static unsafe DeviceCounters? ReadCounters(DeviceId device)
    {
        // The disk is open only for the call, because an open handle can keep Windows from ejecting it.
        using var disk = Open(device);
        if (disk is null or { IsInvalid: true })
            return null;
        Span<byte> answer = stackalloc byte[PerformanceSize];
        uint returned = 0;
        fixed (byte* output = answer)
        {
            if (DeviceIoControl(disk, DiskPerformance, null, 0, output, PerformanceSize, &returned, 0) == 0 || returned < PerformanceSize)
                return null;
        }
        return ReadCounters(answer);
    }

    /// <param name="performance">DISK_PERFORMANCE.</param>
    internal static DeviceCounters ReadCounters(ReadOnlySpan<byte> performance)
    {
        var read = BinaryPrimitives.ReadUInt64LittleEndian(performance);
        var written = BinaryPrimitives.ReadUInt64LittleEndian(performance[8..]);
        var idle = BinaryPrimitives.ReadInt64LittleEndian(performance[32..]);
        var reads = BinaryPrimitives.ReadUInt32LittleEndian(performance[40..]);
        var writes = BinaryPrimitives.ReadUInt32LittleEndian(performance[44..]);
        var at = BinaryPrimitives.ReadInt64LittleEndian(performance[56..]);
        return new(unchecked(read + written), unchecked(reads + writes), new(idle), new(at));
    }

    /// <summary>Describes the devices and every drive that has a letter. It asks no server.</summary>
    /// <remarks>Windows can hang on one disk. After <see cref="Patience"/> that one stays without a kind and a name, or its letter is
    /// not known, and the others are described.</remarks>
    public static async Task<IReadOnlyDictionary<DeviceId, DeviceDescription>> DescribeAsync(IEnumerable<DeviceId> devices)
    {
        var letters = devices.Distinct().ToDictionary(static device => device, static _ => new List<char>());
        var roots = Environment.GetLogicalDrives();
        var held = await Task.WhenAll(roots.Select(static root => AskAsync(() => OperationVolume.DevicesOf(root[..2]), []))).ConfigureAwait(false);
        foreach (var (root, own) in roots.Zip(held))
        {
            foreach (var device in own)
            {
                if (!letters.TryGetValue(device, out var known))
                    letters.Add(device, known = []);
                known.Add(root[0]);
            }
        }

        DeviceId[] ordered = [.. letters.Keys.OrderBy(static device => device.DiskNumber ?? uint.MaxValue)];
        var asked = await Task.WhenAll(ordered.Select(static device => AskAsync(() => Ask(device), (DeviceKind.Unknown, null, null)))).ConfigureAwait(false);
        var described = new Dictionary<DeviceId, DeviceDescription>();
        var counts = new Dictionary<DeviceKind, int>();
        foreach (var (device, (kind, model, serial)) in ordered.Zip(asked))
        {
            int? number = device.DiskNumber is not { } windows ? null
                : kind == DeviceKind.Unknown ? (int)windows
                : counts[kind] = counts.GetValueOrDefault(kind) + 1;
            described.Add(device, new(kind, number, [.. letters[device].Order()], model, serial));
        }
        return described;
    }

    private static (DeviceKind Kind, string? Model, string? Serial) Ask(DeviceId device)
    {
        if (device.Server is not null)
            return (DeviceKind.Server, null, null);
        using var disk = Open(device);
        if (disk is null or { IsInvalid: true })
            return (DeviceKind.Unknown, null, null);
        var (model, serial) = ReadDescriptor(disk);
        return (KindOf(disk), model, serial);
    }

    /// <summary>Asks Windows on a thread of its own, which a disk that hangs keeps.</summary>
    private static async Task<T> AskAsync<T>(Func<T> ask, T unanswered)
    {
        try
        {
            return await Task.Run(ask).WaitAsync(Patience).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return unanswered;
        }
    }

    private static DeviceKind KindOf(SafeFileHandle disk) => OperationVolume.ReadStorageClass(disk) switch
    {
        (_, true) => DeviceKind.Usb,
        (StorageClass.Ssd, _) => DeviceKind.Ssd,
        (StorageClass.HardDisk, _) => DeviceKind.HardDisk,
        _ => DeviceKind.Unknown
    };

    /// <summary>Names a drive for <see cref="DriveMemory"/>. It opens the disk.</summary>
    internal static DriveName NameOf(DeviceId device)
    {
        using var disk = Open(device);
        var (model, serial) = disk is { IsInvalid: false } ? ReadDescriptor(disk) : default;
        return NameOf(device, model, serial);
    }

    // Some drives of one maker have the same serial number, so the model stands with it. A disk without one can get another number
    // from Windows at the next start.
    internal static DriveName NameOf(DeviceId device, string? model, string? serial) =>
        device.Server is { } server ? new(@"\\" + server.ToUpperInvariant(), IsLasting: true)
        : serial is not null ? new($"{model} {serial}".Trim(), IsLasting: true)
        : new($"{device.Value} {model}", IsLasting: false);

    private static unsafe (string? Model, string? Serial) ReadDescriptor(SafeFileHandle disk)
    {
        // STORAGE_PROPERTY_QUERY for StorageDeviceProperty.
        var query = stackalloc int[3];
        new Span<int>(query, 3).Clear();
        var answer = new byte[1024];
        uint returned = 0;
        fixed (byte* output = answer)
        {
            if (DeviceIoControl(disk, QueryStorageProperty, query, 3 * sizeof(int), output, (uint)answer.Length, &returned, 0) == 0)
                return default;
        }
        return ReadDescriptor(answer.AsSpan(0, (int)Math.Min(returned, (uint)answer.Length)));
    }

    /// <param name="descriptor">STORAGE_DEVICE_DESCRIPTOR with the texts behind it, at the offsets that it holds.</param>
    internal static (string? Model, string? Serial) ReadDescriptor(ReadOnlySpan<byte> descriptor)
    {
        const int vendorOffset = 12;
        if (descriptor.Length < 40)
            return default;
        var vendor = Text(descriptor, vendorOffset);
        var product = Text(descriptor, vendorOffset + 4);
        return (vendor is null ? product : product is null ? vendor : $"{vendor} {product}", Text(descriptor, vendorOffset + 12));

        static string? Text(ReadOnlySpan<byte> bytes, int field)
        {
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes[field..]);
            // Windows gives 0 for a text that the drive does not have, and some drivers give all ones.
            if (offset == 0 || offset >= bytes.Length)
                return null;
            var text = bytes[(int)offset..];
            var end = text.IndexOf((byte)0);
            return Encoding.ASCII.GetString(end < 0 ? text : text[..end]).Trim() is { Length: > 0 } found ? found : null;
        }
    }

    private static SafeFileHandle? Open(DeviceId device) =>
        device.DiskNumber is { } number ? EntryHandle.OpenVolume(string.Create(CultureInfo.InvariantCulture, $@"\\.\PhysicalDrive{number}")) : null;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, void* lpInBuffer,
        uint nInBufferSize, void* lpOutBuffer, uint nOutBufferSize, uint* lpBytesReturned, nint lpOverlapped);
}
