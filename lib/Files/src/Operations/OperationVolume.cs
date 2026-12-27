using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Syno.Files;

internal readonly record struct VolumeId(string Value);

/// <summary>What decides how many files a copy moves at once, ordered from fastest to slowest,
/// so the slower end of a volume pair decides (<see cref="CopyNumbers"/>).</summary>
internal enum StorageClass
{
    Ssd,
    /// <summary>A USB bulk-only device without a seek penalty, which serves one file at a time.</summary>
    Usb,
    /// <summary>A seek penalty.</summary>
    HardDisk,
    /// <summary>Storage that does not say whether it seeks.</summary>
    Unknown,
    Share
}

internal sealed partial class OperationVolume
{
    private const uint GetVolumeDiskExtents = 0x00560000;
    private const uint QueryStorageProperty = 0x002D1400;
    private const int DeviceProperty = 0;
    private const int SeekPenaltyProperty = 7;
    private const int UsbBus = 7;
    // BusTypeVirtual and BusTypeFileBackedVirtual.
    private const int VirtualBus = 14;
    private const int VirtualFileBus = 15;
    // A virtual disk can lie on another one.
    private const int MostHosts = 8;
    private const int MoreData = 234;
    private const int ExtentsOffset = 8;
    private const int ExtentSize = 24;
    private const int MaxExtents = 1024;

    internal OperationVolume(VolumeId id, ImmutableArray<DeviceId> devices, Guid? volumeGuid = null,
        StorageClass storage = StorageClass.Unknown)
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
            var (disks, storage) = ReadStorage(volume, MostHosts);
            return new OperationVolume(new(root), disks, location.Volume, storage)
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
        // does not say what stores it.
        const string devices = @"\Device\";
        var ntPath = entry.ReadFinalPath(VolumePath.Nt);
        if (ntPath is null || ntPath.Length == devices.Length || !ntPath.StartsWith(devices, StringComparison.OrdinalIgnoreCase))
            return null;

        var separator = ntPath.IndexOf('\\', devices.Length);
        var device = separator < 0 ? ntPath : ntPath[..separator];
        return new OperationVolume(new(device.ToUpperInvariant()), []);
    }

    /// <summary>The devices that a copy holds while it runs. An SSD beside a slower drive is not one of them: the slower drive sets
    /// the speed, so the SSD has room for other copies.</summary>
    internal static IEnumerable<DeviceId> HeldBy(IEnumerable<OperationVolume> sources, OperationVolume destination)
    {
        foreach (var source in sources)
        {
            var slower = source.Storage > destination.Storage ? source.Storage : destination.Storage;
            foreach (var volume in new[] { source, destination })
            {
                if (volume.Storage == StorageClass.Ssd && slower != StorageClass.Ssd)
                    continue;
                foreach (var device in volume.Devices)
                    yield return device;
            }
        }
    }

    /// <summary>The drives that a copy works on, with what it does there.</summary>
    internal static ImmutableArray<DriveUse> UsedBy(IEnumerable<OperationVolume> sources, OperationVolume destination)
    {
        var read = sources.SelectMany(static source => source.Devices).ToHashSet();
        return [.. read.Union(destination.Devices).Select(device => new DriveUse(device, read.Contains(device), destination.Devices.Contains(device)))];
    }

    /// <returns>The disks, or the server, behind a drive letter such as "C:". It asks no server.</returns>
    internal static ImmutableArray<DeviceId> DevicesOf(string letter)
    {
        if (MappedShare(letter) is { } share)
            return share.Devices;
        using var volume = EntryHandle.OpenVolume(@"\\.\" + letter);
        return ReadStorage(volume, MostHosts).Devices;
    }

    /// <summary>Reads what an open disk is.</summary>
    internal static (StorageClass Storage, bool IsUsb) ReadStorageClass(SafeFileHandle disk)
    {
        var storage = QueryStorage(disk, out _, out var isUsb);
        return (storage, isUsb);
    }

    /// <summary>Reads the disks of a volume and what they are. A virtual disk that is a file counts as the disks that hold the
    /// file, or as a disk of its own when Windows does not name them, as for a file on a share.</summary>
    private static (ImmutableArray<DeviceId> Devices, StorageClass Storage) ReadStorage(SafeFileHandle volume, int hosts)
    {
        var storage = QueryStorage(volume, out var isVirtual, out _);
        if (isVirtual && hosts > 0 && ReadHostVolume(volume) is { } host)
        {
            using var holder = EntryHandle.OpenVolume(host);
            if (ReadStorage(holder, hosts - 1) is { Devices.IsEmpty: false } held)
                return held;
        }
        return (QueryDisks(volume), storage);
    }

    /// <returns>The volume that holds the file of a virtual disk; the first one when its files lie on several.</returns>
    private static unsafe string? ReadHostVolume(SafeFileHandle volume)
    {
        const int hostVolumes = 1;
        const int answerSize = 4096;
        // Numbers of 64 bits align the buffer for the pointers in the answer.
        var answer = stackalloc ulong[answerSize / sizeof(ulong)];
        new Span<byte>(answer, answerSize).Clear();
        var info = (STORAGE_DEPENDENCY_INFO*)answer;
        info->Version = 2;
        if (GetStorageDependencyInformation(volume, hostVolumes, answerSize, info, null) != 0 || info->NumberEntries == 0 ||
            info->First.HostVolumeName is null)
            return null;
        var name = new string(info->First.HostVolumeName);
        return name.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) ? name.TrimEnd('\\') : null;
    }

    /// <returns>The bytes this person can still write on the volume that holds <paramref name="folder"/>; null when
    /// Windows does not say.</returns>
    internal static ulong? ReadFreeBytes(string folder) => ReadSpace(folder, out _);

    /// <inheritdoc cref="ReadFreeBytes"/>
    /// <param name="size">The size of the volume; null when Windows does not say.</param>
    internal static ulong? ReadSpace(string folder, out ulong? size)
    {
        size = null;
        if (WindowsPath.Extend(folder) is not { } path)
            return null;
        // A share's path needs the closing backslash.
        if (GetDiskFreeSpaceExW(path.EndsWith('\\') ? path : path + "\\", out var available, out var total, out _) == 0)
            return null;
        size = total;
        return available;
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
        return new OperationVolume(new(root), [DeviceId.OfServer(server)], storage: StorageClass.Share);
    }

    private static OperationVolume? MappedShare(string drive) => ReadRemote(drive) is { } share ? FromShare(share) : null;

    /// <returns>The share behind a drive letter such as "Z:"; null when it is not one of a share. It asks no server.</returns>
    internal static unsafe string? ReadRemote(string drive)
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
                return end > 0 ? new string(buffer[..end]) : null;
            }
            if (attempt != 0 || error != MoreData || length <= buffer.Length || length > 32_768)
                return null;
            buffer = new char[length];
        }
        return null;
    }

    private static unsafe StorageClass QueryStorage(SafeFileHandle volume, out bool isVirtual, out bool isUsb)
    {
        isVirtual = isUsb = false;
        if (volume.IsInvalid)
            return StorageClass.Unknown;

        // STORAGE_PROPERTY_QUERY, DEVICE_SEEK_PENALTY_DESCRIPTOR and the fixed part of STORAGE_DEVICE_DESCRIPTOR.
        Span<int> query = [SeekPenaltyProperty, 0, 0];
        Span<byte> penalty = stackalloc byte[12];
        var knowsSeek = Query(query, penalty);

        query[0] = DeviceProperty;
        Span<byte> device = stackalloc byte[40];
        int? bus = Query(query, device) ? BinaryPrimitives.ReadInt32LittleEndian(device[28..]) : null;
        isVirtual = bus is VirtualBus or VirtualFileBus;
        isUsb = bus == UsbBus;
        if (!knowsSeek)
            return StorageClass.Unknown;
        if (penalty[8] != 0)
            return StorageClass.HardDisk;
        return bus == UsbBus && device[11] == 0 ? StorageClass.Usb : StorageClass.Ssd;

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
        return numbers.Select(number => DeviceId.Disk(number)).ToImmutableArray();
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetDiskFreeSpaceExW(string lpDirectoryName, out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes, out ulong lpTotalNumberOfFreeBytes);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct STORAGE_DEPENDENCY_INFO
    {
        internal uint Version;
        internal uint NumberEntries;
        internal STORAGE_DEPENDENCY_INFO_TYPE_2 First;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct STORAGE_DEPENDENCY_INFO_TYPE_2
    {
        internal uint DependencyTypeFlags;
        internal uint ProviderSpecificFlags;
        internal uint VirtualStorageDeviceId;
        internal Guid VirtualStorageVendorId;
        internal uint AncestorLevel;
        internal char* DependencyDeviceName;
        internal char* HostVolumeName;
        internal char* DependentVolumeName;
        internal char* DependentVolumeRelativePath;
    }

    [LibraryImport("virtdisk.dll")]
    private static unsafe partial uint GetStorageDependencyInformation(SafeFileHandle ObjectHandle, int Flags,
        uint StorageDependencyInfoSize, STORAGE_DEPENDENCY_INFO* StorageDependencyInfo, uint* SizeUsed);

    [LibraryImport("mpr.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint WNetGetConnectionW(string lpLocalName, char* lpRemoteName, uint* lpnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, void* lpInBuffer,
        uint nInBufferSize, void* lpOutBuffer, uint nOutBufferSize, uint* lpBytesReturned, nint lpOverlapped);
}
