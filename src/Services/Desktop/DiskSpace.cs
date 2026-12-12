using System.Runtime.InteropServices;

namespace Syno.SyCo.Services.Desktop;

internal static class DiskSpace
{
    /// <summary>Asks Windows, so call it off the UI thread: a share that does not answer blocks the call.</summary>
    /// <returns>The bytes this person can still write on the volume that holds <paramref name="folder"/>; null when Windows cannot say.</returns>
    internal static ulong? ReadFree(string folder) =>
        GetDiskFreeSpaceExW(folder, out var available, out _, out _) ? available : null;

    /// <summary>Asks Windows, so call it off the UI thread: a share that does not answer blocks the call.</summary>
    /// <returns>The free bytes for this person and the size of the volume that holds <paramref name="folder"/>; null when Windows cannot say.</returns>
    internal static Models.DriveSpace? ReadSpace(string folder) =>
        GetDiskFreeSpaceExW(folder, out var available, out var total, out _) ? new(available, total) : null;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directoryName, out ulong freeBytesAvailableToCaller,
        out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);
}
