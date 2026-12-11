using System.ComponentModel;
using System.Diagnostics;

namespace Syno.SyCo.Services.Desktop;

internal static class ShellOpen
{
    /// <summary>Opens a file with its program, as Explorer's Open does, off the UI thread.</summary>
    /// <returns>0 when the shell accepted the file; otherwise the Windows error.</returns>
    internal static Task<int> OpenAsync(string file, string folder) => Task.Run(() => Start(new ProcessStartInfo
    {
        FileName = file,
        WorkingDirectory = folder,
        UseShellExecute = true,
    }));

    /// <summary>
    /// Opens a file in an editor, off the UI thread: the program of Explorer's Edit command for the
    /// file's type, or Notepad, Total Commander's default editor, for a type that has none.
    /// </summary>
    /// <returns>0 when an editor accepted the file; otherwise the Windows error.</returns>
    internal static Task<int> EditAsync(string file, string folder) => Task.Run(() =>
    {
        var error = Start(new ProcessStartInfo
        {
            FileName = file,
            Verb = "edit",
            WorkingDirectory = folder,
            UseShellExecute = true,
        });
        if (error != ErrorNoAssociation)
            return error;

        var notepad = new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "notepad.exe"))
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
        };
        notepad.ArgumentList.Add(file);
        // Notepad's own absence must not read as the file's.
        var opened = Start(notepad);
        return opened is ErrorFileNotFound or ErrorPathNotFound ? ErrorNoAssociation : opened;
    });

    /// <summary>Opens a folder in a File Explorer window, also when another program opens folders by default.</summary>
    /// <returns>0 when the shell accepted the folder; otherwise the Windows error.</returns>
    internal static Task<int> ExploreAsync(string folder) => Task.Run(() => Start(new ProcessStartInfo
    {
        FileName = folder,
        Verb = "explore",
        UseShellExecute = true,
    }));

    /// <returns>What to tell the person about a result of this class; null when there is nothing to say.</returns>
    internal static string? Describe(int error, string name) => error switch
    {
        0 or ErrorCancelled => null,
        ErrorFileNotFound or ErrorPathNotFound => $"“{name}” no longer exists.",
        ErrorAccessDenied => $"Access to “{name}” is denied.",
        ErrorNoAssociation => $"No app is set to open “{name}”.",
        _ => $"Couldn’t open “{name}” (Windows error {error})."
    };

    private static int Start(ProcessStartInfo start)
    {
        try
        {
            using var process = Process.Start(start);
            return 0;
        }
        catch (Win32Exception failure)
        {
            return failure.NativeErrorCode;
        }
    }

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorNoAssociation = 1155;
    private const int ErrorCancelled = 1223;
}
