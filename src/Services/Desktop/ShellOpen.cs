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

    /// <summary>Shows Windows' Open with dialog for a file, off the UI thread, so the person picks the program.</summary>
    /// <returns>0 when the shell accepted the file; otherwise the Windows error.</returns>
    internal static Task<int> OpenWithAsync(string file, string folder) => Task.Run(() => Start(new ProcessStartInfo
    {
        FileName = file,
        Verb = "openas",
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

    /// <summary>Starts <paramref name="program"/>, a full path, with <paramref name="file"/> as its one argument, off the UI thread.</summary>
    /// <returns>0 when the program started; otherwise the Windows error, which <see cref="DescribeProgram"/> words.</returns>
    internal static Task<int> StartAsync(string program, string file, string folder) => Task.Run(() =>
    {
        var start = new ProcessStartInfo(program)
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(file);
        return Start(start);
    });

    /// <returns>What to tell the person when <paramref name="program"/> did not start; null when it started.</returns>
    internal static string? DescribeProgram(int error, string program) => error switch
    {
        ErrorFileNotFound or ErrorPathNotFound => Strings.Format("shell", "program_missing", program),
        _ => Describe(error, Path.GetFileName(program))
    };

    /// <summary>Opens a folder in a File Explorer window, also when another program opens folders by default.</summary>
    /// <returns>0 when the shell accepted the folder; otherwise the Windows error.</returns>
    internal static Task<int> ExploreAsync(string folder) => Task.Run(() => Start(new ProcessStartInfo
    {
        FileName = folder,
        Verb = "explore",
        UseShellExecute = true,
    }));

    /// <summary>Opens a web page in the person's default browser, off the UI thread.</summary>
    /// <returns>0 when the shell accepted the page; otherwise the Windows error.</returns>
    internal static Task<int> OpenPageAsync(Uri page) => Task.Run(() => Start(new ProcessStartInfo
    {
        FileName = page.AbsoluteUri,
        UseShellExecute = true,
    }));

    /// <returns>What to tell the person about a result of this class; null when there is nothing to say.</returns>
    internal static string? Describe(int error, string name) => error switch
    {
        0 or ErrorCancelled => null,
        ErrorFileNotFound or ErrorPathNotFound => Strings.Format("shell", "missing", name),
        ErrorAccessDenied => Strings.Format("shell", "access_denied", name),
        ErrorNoAssociation => Strings.Format("shell", "no_app", name),
        _ => Strings.Format("shell", "open_failed", name, error)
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
