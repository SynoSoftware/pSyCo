using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace Syno.SyCo.Services.Desktop;

/// <summary>What became of the shortcut to one entry.</summary>
/// <param name="Error">The Windows error; 0 when the shortcut was written or an earlier one was kept.</param>
internal sealed record ShortcutOutcome(string Target, bool Exists, int Error)
{
    internal bool IsWritten => !Exists && Error == 0;
}

/// <summary>Writes shortcut files (.lnk) through the shell.</summary>
internal static class ShellLink
{
    private const string Extension = ".lnk";

    /// <summary>
    /// Writes a shortcut to each target into <paramref name="folder"/>, named after the target with its extension, so
    /// report.txt and report.doc get two shortcuts. One failure leaves the others to be written.
    /// </summary>
    /// <param name="replace">Writes over shortcuts that were there before; otherwise they stay and their outcome says so.</param>
    internal static Task<ImmutableArray<ShortcutOutcome>> CreateAsync(IReadOnlyList<string> targets, string folder, bool replace) =>
        ShellItem.RunStaAsync<ImmutableArray<ShortcutOutcome>>(() =>
        {
            if (!Directory.Exists(folder))
                return [.. targets.Select(static target => new ShortcutOutcome(target, Exists: false, ErrorPathNotFound))];

            // Results can hold the same name from two folders; the second gets a number, not the first one's file.
            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var outcomes = ImmutableArray.CreateBuilder<ShortcutOutcome>(targets.Count);
            foreach (var target in targets)
            {
                var name = NameOf(target);
                var link = Path.Join(folder, name + Extension);
                for (var number = 2; written.Contains(link); number++)
                    link = Path.Join(folder, $"{name} ({number}){Extension}");
                if (!replace && Path.Exists(link))
                {
                    outcomes.Add(new(target, Exists: true, 0));
                    continue;
                }
                var error = Write(target, link);
                if (error == 0)
                    written.Add(link);
                outcomes.Add(new(target, Exists: false, error));
            }
            return outcomes.MoveToImmutable();
        });

    private static string NameOf(string target) => Path.GetFileName(Path.TrimEndingDirectorySeparator(target));

    private static int Write(string target, string link)
    {
        object? shortcut = null;
        try
        {
            shortcut = new ShellLinkObject();
            var shell = (IShellLinkW)shortcut;
            shell.SetPath(target);
            if (Path.GetDirectoryName(target) is { } folder)
                shell.SetWorkingDirectory(folder);
            ((IPersistFile)shortcut).Save(link, fRemember: false);
            return 0;
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The runtime turns the errors it knows, such as access denied, into its own exceptions.
            return ShellItem.Win32Error(error.HResult);
        }
        finally
        {
            if (shortcut is not null)
                Marshal.FinalReleaseComObject(shortcut);
        }
    }

    internal const int ErrorPathNotFound = 3;
    internal const int ErrorAccessDenied = 5;

    // The members up to SetPath keep their places in the interface; the ones not called take plain pointers.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath(nint file, int length, nint data, uint flags);
        void GetIDList(out nint items);
        void SetIDList(nint items);
        void GetDescription(nint text, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory(nint folder, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string folder);
        void GetArguments(nint arguments, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation(nint file, int length, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string file, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046"), ClassInterface(ClassInterfaceType.None)]
    private class ShellLinkObject;
}
