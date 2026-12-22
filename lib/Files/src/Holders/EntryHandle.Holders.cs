using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Syno.Files;

/// <summary>What the search for programs that use a file asks about a handle, also one copied from another process.</summary>
internal sealed partial class EntryHandle
{
    internal static EntryHandle Adopt(SafeFileHandle handle) => new(handle);

    /// <summary>Whether this is a file or folder on a disk, and with <paramref name="shares"/> also on a network share.</summary>
    /// <remarks>This answer never waits, unlike the name of a pipe that another program reads, so ask it first.</remarks>
    internal unsafe bool IsOnDisk(bool shares)
    {
        const int fileFsDeviceInformation = 4;
        const uint fileDeviceDisk = 7;
        const uint fileRemoteDevice = 0x10;
        FILE_FS_DEVICE_INFORMATION device = default;
        IO_STATUS_BLOCK io = default;
        var status = NtQueryVolumeInformationFile(_handle, &io, &device, (uint)sizeof(FILE_FS_DEVICE_INFORMATION),
            fileFsDeviceInformation);
        return status >= 0 && device.DeviceType == fileDeviceDisk && (shares || (device.Characteristics & fileRemoteDevice) == 0);
    }

    /// <summary>Whether the handle is surely in no call: Windows signals it when a call on it ends.</summary>
    internal bool IsSignaled() => WaitForSingleObject(_handle, 0) == 0;

    internal bool IsFolder() => Read(InformationClass.FileStandardInfo, out FILE_STANDARD_INFO info) == 0 && info.Directory != 0;

    /// <returns>The rights the handle was opened with, a Windows access mask; null when Windows does not say.</returns>
    internal unsafe uint? ReadGrantedAccess()
    {
        PUBLIC_OBJECT_BASIC_INFORMATION info = default;
        return NtQueryObject(_handle, 0, &info, (uint)sizeof(PUBLIC_OBJECT_BASIC_INFORMATION), null) >= 0
            ? info.GrantedAccess : null;
    }

    /// <summary>The processes that use this entry in any way: an open handle, the program they run, a library they loaded or
    /// the folder they work in. It needs no rights to those processes.</summary>
    /// <returns>The process ids; null when Windows does not answer.</returns>
    /// <remarks>It takes about 40 ms and does not cover what a folder holds.</remarks>
    internal unsafe uint[]? ReadUsers()
    {
        const int fileProcessIdsUsingFileInformation = 47;
        const int limit = 8 * 1024;
        // The count, then one process id for each, all of a pointer's size.
        var answer = new nuint[1 + limit];
        IO_STATUS_BLOCK io = default;
        int status;
        fixed (nuint* buffer = answer)
            status = NtQueryInformationFile(_handle, &io, buffer, (uint)(answer.Length * sizeof(nuint)),
                fileProcessIdsUsingFileInformation);
        if (status < 0)
            return null;
        var count = (int)Math.Min((uint)answer[0], limit);
        return Array.ConvertAll(answer[1..(count + 1)], static id => (uint)id);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_FS_DEVICE_INFORMATION
    {
        internal uint DeviceType;
        internal uint Characteristics;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct PUBLIC_OBJECT_BASIC_INFORMATION
    {
        internal uint Attributes;
        internal uint GrantedAccess;
        internal uint HandleCount;
        internal uint PointerCount;
        internal fixed uint Reserved[10];
    }

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtQueryVolumeInformationFile(SafeFileHandle FileHandle, IO_STATUS_BLOCK* IoStatusBlock,
        void* FsInformation, uint Length, int FsInformationClass);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtQueryObject(SafeFileHandle Handle, int ObjectInformationClass, void* ObjectInformation,
        uint ObjectInformationLength, uint* ReturnLength);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(SafeFileHandle hHandle, uint dwMilliseconds);
}
