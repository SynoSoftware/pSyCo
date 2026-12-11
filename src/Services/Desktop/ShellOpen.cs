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

    /// <returns>What to tell the person about <see cref="OpenAsync"/>'s result; null when there is nothing to say.</returns>
    internal static string? Describe(int error, string name) => error switch
    {
        0 or ErrorCancelled => null,
        ErrorFileNotFound or ErrorPathNotFound => $"“{name}” no longer exists.",
        ErrorAccessDenied => $"Access to “{name}” is denied.",
        ErrorNoAssociation => $"No app is set to open “{name}”.",
        _ => $"Couldn’t open “{name}” (Windows error {error})."
    };

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorNoAssociation = 1155;
    private const int ErrorCancelled = 1223;
}
