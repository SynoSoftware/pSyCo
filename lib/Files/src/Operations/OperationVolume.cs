using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Syno.Files;

internal readonly record struct VolumeId(string Value);

/// <summary>What decides how many files a copy moves at once, ordered from fastest to slowest,
/// so the slower end of a volume pair decides (goz DESIGN, D8).</summary>
internal enum StorageClass
{
    Ssd,
    /// <summary>A USB bulk-only device without a seek penalty, which serves one file at a time.</summary>
    Usb,
    /// <summary>A seek penalty, or storage that does not say.</summary>
    HardDisk,
    Share
}

internal sealed partial class OperationVolume
{
    private const uint GetVolumeDiskExtents = 0x00560000;
    private const uint QueryStorageProperty = 0x002D1400;
    private const int DeviceProperty = 0;
    private const int SeekPenaltyProperty = 7;
    private const int UsbBus = 7;
    private const int MoreData = 234;
    private const int ExtentsOffset = 8;
    private const int ExtentSize = 24;
    private const int MaxExtents = 1024;

    private OperationVolume(VolumeId id, ImmutableArray<DeviceId> devices, Guid? volumeGuid = null,
        StorageClass storage = StorageClass.HardDisk)
    {
        Id = id;
        VolumeGuid = volumeGuid;
        Storage = storage;
        Devices = devices.IsEmpty ? [new DeviceId("volume:" + id.Value)] : devices;
    }

    internal VolumeId Id { get; }
    internal Guid? VolumeGuid { get; }
    internal ImmutableArray<DeviceId> Devices { get; }
    internal StorageClass Storage { get; }

    /// <summary>The volume is a FAT drive of this PC, which keeps local time. A server that shares one translates the times.</summary>
    internal bool KeepsLocalTime { get; private init; }

    /// <summary>How many files a copy between the two volumes moves at once: goz's Automatic values, except
    /// that a share copies one file at a time, so the transfer's stall watch can set a hung share aside.</summary>
    internal static int CopyWorkers(OperationVolume from, OperationVolume to) =>
        (StorageClass)Math.Max((int)from.Storage, (int)to.Storage) switch
        {
            StorageClass.Ssd => 16,
            StorageClass.Usb => 2,
            _ => 1
        };

    /// <summary>Identifies the held location on an operation's preparation worker.</summary>
    internal static OperationVolume? Read(EntryHandle entry) => Read(entry, resolve: false, out _);

    internal static OperationVolume? Read(EntryHandle entry, bool resolve, out string? resolvedPath)
    {
        var local = entry.ReadLocalPath(resolve);
        resolvedPath = local?.Resolved;
        if (local is { } location)
        {
            var root = location.Path[..location.RootLength].ToUpperInvariant();
            using var volume = EntryHandle.OpenVolume(root);
            return new OperationVolume(new(root), QueryDisks(volume), location.Volume, QueryStorage(volume))
            {
                KeepsLocalTime = entry.IsOnFat()
            };
        }

        if (entry.ReadFinalPath(VolumePath.Dos) is { } dosPath)
        {
            var share = FromShare(dosPath);
            if (share is not null)
                return share;

            if (dosPath.Length >= 7 && dosPath.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                char.IsAsciiLetter(dosPath[4]) && dosPath[5] == ':' && dosPath[6] == '\\' &&
                MappedShare(dosPath[4..6]) is { } mapped)
                return mapped;
        }

        // A volume without a GUID path, such as a drive that a WinFsp program makes, is known by its device. Windows
        // does not say what stores it, so it copies one file at a time.
        const string devices = @"\Device\";
        var ntPath = entry.ReadFinalPath(VolumePath.Nt);
        if (ntPath is null || ntPath.Length == devices.Length || !ntPath.StartsWith(devices, StringComparison.OrdinalIgnoreCase))
            return null;

        var separator = ntPath.IndexOf('\\', devices.Length);
        var device = separator < 0 ? ntPath : ntPath[..separator];
        return new OperationVolume(new(device.ToUpperInvariant()), []);
    }

    /// <returns>The bytes this person can still write on the volume that holds <paramref name="folder"/>; null when
    /// Windows does not say.</returns>
    internal static ulong? ReadFreeBytes(string folder)
    {
        if (WindowsPath.Extend(folder) is not { } path)
            return null;
        // A share's path needs the closing backslash.
        return GetDiskFreeSpaceExW(path.EndsWith('\\') ? path : path + "\\", out var available, out _, out _) != 0 ? available : null;
    }

    internal static OperationVolume? FromShare(ReadOnlySpan<char> path)
    {
        if (path.StartsWith(WindowsPath.ExtendedUnc, StringComparison.OrdinalIgnoreCase))
            path = path[WindowsPath.ExtendedUnc.Length..];
        else if (path.StartsWith(@"\\", StringComparison.Ordinal) &&
            !path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal))
            path = path[2..];
        else
            return null;

        var serverEnd = path.IndexOf('\\');
        if (serverEnd <= 0)
            return null;

        var share = path[(serverEnd + 1)..];
        var shareEnd = share.IndexOf('\\');
        if (shareEnd >= 0)
            share = share[..shareEnd];
        if (share.IsEmpty)
            return null;

        var server = path[..serverEnd].ToString().ToUpperInvariant();
        var root = WindowsPath.ExtendedUnc + server + "\\" + share.ToString().ToUpperInvariant();
        return new OperationVolume(new(root), [new DeviceId("server:" + server)], storage: StorageClass.Share);
    }

    private static unsafe OperationVolume? MappedShare(string drive)
    {
        Span<char> buffer = stackalloc char[260];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var length = (uint)buffer.Length;
            uint error;
            fixed (char* remote = buffer)
                error = WNetGetConnectionW(drive, remote, &length);

            if (error == 0)
            {
                var end = buffer.IndexOf('\0');
                return end > 0 ? FromShare(buffer[..end]) : null;
            }
            if (attempt != 0 || error != MoreData || length <= buffer.Length || length > 32_768)
                return null;
            buffer = new char[length];
        }
        return null;
    }

    private static unsafe StorageClass QueryStorage(SafeFileHandle volume)
    {
        if (volume.IsInvalid)
            return StorageClass.HardDisk;

        // STORAGE_PROPERTY_QUERY, DEVICE_SEEK_PENALTY_DESCRIPTOR and the fixed part of STORAGE_DEVICE_DESCRIPTOR.
        Span<int> query = [SeekPenaltyProperty, 0, 0];
        Span<byte> penalty = stackalloc byte[12];
        if (!Query(query, penalty) || penalty[8] != 0)
            return StorageClass.HardDisk;

        query[0] = DeviceProperty;
        Span<byte> device = stackalloc byte[40];
        var usbBulkOnly = Query(query, device) && BinaryPrimitives.ReadInt32LittleEndian(device[28..]) == UsbBus &&
            device[11] == 0;
        return usbBulkOnly ? StorageClass.Usb : StorageClass.Ssd;

        bool Query(Span<int> property, Span<byte> output)
        {
            uint returned = 0;
            fixed (int* input = property)
            fixed (byte* answer = output)
                return DeviceIoControl(volume, QueryStorageProperty, input, (uint)(property.Length * sizeof(int)),
                    answer, (uint)output.Length, &returned, 0) != 0 && returned >= output.Length;
        }
    }

    private static unsafe ImmutableArray<DeviceId> QueryDisks(SafeFileHandle handle)
    {
        if (handle.IsInvalid)
            return [];

        Span<byte> buffer = stackalloc byte[ExtentsOffset + ExtentSize];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            uint returned = 0;
            int succeeded;
            fixed (byte* output = buffer)
                succeeded = DeviceIoControl(handle, GetVolumeDiskExtents, null, 0, output, (uint)buffer.Length, &returned, 0);

            if (succeeded != 0)
                return returned <= buffer.Length ? ReadDisks(buffer[..(int)returned]) : [];

            if (attempt != 0 || Marshal.GetLastPInvokeError() != MoreData || returned < sizeof(uint))
                return [];

            var count = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            if (count is <= 1 or > MaxExtents)
                return [];
            buffer = new byte[ExtentsOffset + (int)count * ExtentSize];
        }
        return [];
    }

    internal static ImmutableArray<DeviceId> ReadDisks(ReadOnlySpan<byte> bytes)
    {
        // The native array starts at the alignment of DISK_EXTENT on x64 and ARM64.
        if (bytes.Length < ExtentsOffset)
            return [];

        var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (count is 0 or > MaxExtents || count > (bytes.Length - ExtentsOffset) / ExtentSize)
            return [];

        var numbers = new SortedSet<uint>();
        for (var index = 0; index < count; index++)
        {
            var extent = bytes[(ExtentsOffset + index * ExtentSize)..];
            numbers.Add(BinaryPrimitives.ReadUInt32LittleEndian(extent));
        }
        return numbers.Select(number => new DeviceId("disk:" + number.ToString(CultureInfo.InvariantCulture))).ToImmutableArray();
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetDiskFreeSpaceExW(string lpDirectoryName, out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes, out ulong lpTotalNumberOfFreeBytes);

    [LibraryImport("mpr.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint WNetGetConnectionW(string lpLocalName, char* lpRemoteName, uint* lpnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, void* lpInBuffer,
        uint nInBufferSize, void* lpOutBuffer, uint nOutBufferSize, uint* lpBytesReturned, nint lpOverlapped);
}
