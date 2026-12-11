using System.ComponentModel;
using System.Diagnostics;

namespace Syno.SyCo.Services.Desktop;

internal static class ShellOpen
{
    /// <summary>Opens a file with its program, as Explorer's Open does, off the UI thread.</summary>
    /// <returns>0 when the shell accepted the file; otherwise the Windows error.</returns>
    internal static Task<int> OpenAsync(string file, string folder) => Task.Run(() =>
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = file,
                WorkingDirectory = folder,
                UseShellExecute = true,
            });
            return 0;
        }
        catch (Win32Exception failure)
        {
            return failure.NativeErrorCode;
        }
    });
}
