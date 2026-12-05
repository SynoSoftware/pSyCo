using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Syno.Files;

internal readonly record struct VolumeId(string Value);

internal sealed partial class OperationVolume
{
    private const uint GetVolumeDiskExtents = 0x00560000;
    private const int MoreData = 234;
    private const int ExtentsOffset = 8;
    private const int ExtentSize = 24;
    private const int MaxExtents = 1024;

    private OperationVolume(VolumeId id, ImmutableArray<DeviceId> devices, Guid? volumeGuid = null)
    {
        Id = id;
        VolumeGuid = volumeGuid;
        Devices = devices.IsEmpty ? [new DeviceId("volume:" + id.Value)] : devices;
    }

    internal VolumeId Id { get; }
    internal Guid? VolumeGuid { get; }
    internal ImmutableArray<DeviceId> Devices { get; }

    /// <summary>Identifies the held location on an operation's preparation worker.</summary>
    [SupportedOSPlatform("windows")]
    internal static OperationVolume? Read(EntryHandle entry) => Read(entry, resolve: false, out _);

    [SupportedOSPlatform("windows")]
    internal static OperationVolume? Read(EntryHandle entry, bool resolve, out string? resolvedPath)
    {
        var local = entry.ReadLocalPath(resolve);
        resolvedPath = local?.Resolved;
        if (local is { } location)
        {
            var root = location.Path[..location.RootLength].ToUpperInvariant();
            return new OperationVolume(new(root), QueryDisks(root), location.Volume);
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

        const string diskPrefix = @"\Device\HarddiskVolume";
        var ntPath = entry.ReadFinalPath(VolumePath.Nt);
        if (ntPath is null || !ntPath.StartsWith(diskPrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var separator = ntPath.IndexOf('\\', diskPrefix.Length);
        var device = separator < 0 ? ntPath : ntPath[..separator];
        return new OperationVolume(new(device.ToUpperInvariant()), []);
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
        return new OperationVolume(new(root), [new DeviceId("server:" + server)]);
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

    [SupportedOSPlatform("windows")]
    private static unsafe ImmutableArray<DeviceId> QueryDisks(string volume)
    {
        using var handle = EntryHandle.OpenVolume(volume);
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

    [LibraryImport("mpr.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint WNetGetConnectionW(string lpLocalName, char* lpRemoteName, uint* lpnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, void* lpInBuffer,
        uint nInBufferSize, void* lpOutBuffer, uint nOutBufferSize, uint* lpBytesReturned, nint lpOverlapped);
}
