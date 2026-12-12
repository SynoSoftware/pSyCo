using System.Runtime.InteropServices;

namespace Syno.SyCo.Services.Desktop;

internal static class KnownFolders
{
    private static readonly (KnownPlace Place, Guid Id)[] Places =
    [
        (KnownPlace.Desktop, new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641")),
        (KnownPlace.Documents, new("FDD39AD0-238F-46AF-ADB4-6C85480369C7")),
        (KnownPlace.Downloads, new("374DE290-123F-4565-9164-39C4925E467B"))
    ];

    // KF_FLAG_DONT_VERIFY: Windows names the folder without checking it, so a redirected folder on a share that does
    // not answer does not hold the call.
    private const uint DontVerify = 0x4000;

    /// <summary>
    /// The person's Desktop, Documents and Downloads, in that order, as Windows names them; a folder Windows does not
    /// name is left out. Windows' known folder manager can wait, so call it off the UI thread.
    /// </summary>
    internal static IReadOnlyList<(KnownPlace Place, string Path)> ReadPlaces()
    {
        var found = new List<(KnownPlace, string)>(Places.Length);
        foreach (var (place, id) in Places)
        {
            if (Read(id) is { Length: > 0 } path)
                found.Add((place, path));
        }
        return found;
    }

    private static string? Read(Guid id)
    {
        var result = SHGetKnownFolderPath(id, DontVerify, IntPtr.Zero, out var path);
        try
        {
            return result == 0 ? Marshal.PtrToStringUni(path) : null;
        }
        finally
        {
            // Windows asks the caller to free the buffer whether the call succeeded or not.
            Marshal.FreeCoTaskMem(path);
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
}
