using System.Runtime.InteropServices;

namespace Syno.SyCo.Services.Desktop;

/// <summary>The entry an act on several entries could not reach, with the Windows error.</summary>
internal readonly record struct ShellFailure(string Path, int Error);

/// <summary>
/// Shell and clipboard acts on entries named by path: Explorer with the entries selected, the
/// Properties dialog and text on the clipboard. Each runs off the UI thread, because the shell and
/// the clipboard answer as slowly as another program or a share does.
/// </summary>
internal static class ShellItem
{
    private const int ClipboardAttempts = 5;
    private static readonly TimeSpan ClipboardRetryDelay = TimeSpan.FromMilliseconds(20);

    /// <summary>Opens each entry's folder in Explorer with the entry selected, one window for
    /// the entries of one folder.</summary>
    /// <returns>The first entry Windows could not name or show, or null when every entry showed.</returns>
    internal static Task<ShellFailure?> ShowInExplorerAsync(IReadOnlyList<string> paths) => RunStaAsync(() =>
    {
        ShellFailure? first = null;
        foreach (var folder in paths.GroupBy(path => Path.GetDirectoryName(path) ?? path, StringComparer.OrdinalIgnoreCase))
        {
            var failure = SelectInFolder(folder.Key, [.. folder]);
            first ??= failure;
        }
        return first;
    });

    /// <summary>Shows the shell's Properties dialog of the entries: one entry's own, or one sheet for
    /// several entries of one folder. The dialog runs on the shell's own thread, so this returns once
    /// Windows has accepted the request.</summary>
    /// <returns>The first entry Windows could not name or show, or null when every entry showed.</returns>
    internal static Task<ShellFailure?> ShowPropertiesAsync(IReadOnlyList<string> paths) => RunStaAsync<ShellFailure?>(() =>
    {
        if (paths is [var path])
        {
            // The index can be behind the disk, so a missing entry is reported as Open reports it.
            if (!Path.Exists(path))
                return new ShellFailure(path, ErrorFileNotFound);
            if (SHObjectProperties(0, ShopFilePath, path, null))
                return null;
            var error = Marshal.GetLastPInvokeError();
            return new ShellFailure(path, error == 0 ? ErrorGeneralFailure : error);
        }

        ShellFailure? first = null;
        foreach (var folder in paths.GroupBy(entry => Path.GetDirectoryName(entry) ?? entry, StringComparer.OrdinalIgnoreCase))
        {
            var failure = ShowSheet(folder.Key, [.. folder]);
            first ??= failure;
        }
        return first;
    });

    /// <summary>Puts <paramref name="text"/> on the clipboard as Unicode text. A clipboard that
    /// another program holds is tried again a few times.</summary>
    /// <returns>0, or the Windows error of the last attempt.</returns>
    internal static async Task<int> CopyTextAsync(string text)
    {
        var error = 0;
        for (var attempt = 0; attempt < ClipboardAttempts; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(ClipboardRetryDelay).ConfigureAwait(false);
            error = await Task.Run(() => PutText(text)).ConfigureAwait(false);
            if (error != ErrorClipboardBusy)
                return error;
        }
        return error;
    }

    /// <returns>What to tell the person about <see cref="CopyTextAsync"/>'s result; null when there is nothing to say.</returns>
    internal static string? DescribeClipboard(int error) => error switch
    {
        0 => null,
        ErrorClipboardBusy => "Another app is using the clipboard. Try again.",
        _ => $"Couldn’t copy to the clipboard (Windows error {error})."
    };

    private static ShellFailure? SelectInFolder(string folder, string[] entries)
    {
        ShellFailure? first = null;
        List<nint> items = [];
        nint parent = 0;
        try
        {
            foreach (var entry in entries)
            {
                var result = SHParseDisplayName(entry, 0, out var item, 0, out _);
                if (result < 0)
                    first ??= new(entry, Win32Error(result));
                else
                    items.Add(item);
            }
            if (items.Count == 0)
                return first;

            int shown;
            // One entry needs no folder: Windows opens the folder that holds it, a drive root's too.
            if (items.Count == 1)
                shown = SHOpenFolderAndSelectItems(items[0], 0, null, 0);
            else
            {
                var parsed = SHParseDisplayName(folder, 0, out parent, 0, out _);
                if (parsed < 0)
                    return first ?? new(folder, Win32Error(parsed));
                shown = SHOpenFolderAndSelectItems(parent, (uint)items.Count, [.. items.Select(ILFindLastID)], 0);
            }
            return shown < 0 ? first ?? new(entries[0], Win32Error(shown)) : first;
        }
        finally
        {
            foreach (var item in items)
                Marshal.FreeCoTaskMem(item);
            Marshal.FreeCoTaskMem(parent);
        }
    }

    /// <summary>One Properties sheet for the entries of <paramref name="folder"/> that Windows can name.</summary>
    private static ShellFailure? ShowSheet(string folder, string[] entries)
    {
        ShellFailure? first = null;
        List<nint> items = [];
        nint parent = 0;
        nint data = 0;
        try
        {
            foreach (var entry in entries)
            {
                var result = SHParseDisplayName(entry, 0, out var item, 0, out _);
                if (result < 0)
                    first ??= new(entry, Win32Error(result));
                else
                    items.Add(item);
            }
            if (items.Count == 0)
                return first;

            var parsed = SHParseDisplayName(folder, 0, out parent, 0, out _);
            if (parsed < 0)
                return first ?? new(folder, Win32Error(parsed));
            var created = SHCreateDataObject(parent, (uint)items.Count, [.. items.Select(ILFindLastID)], 0,
                DataObjectInterface, out data);
            if (created < 0)
                return first ?? new(entries[0], Win32Error(created));
            var shown = SHMultiFileProperties(data, 0);
            return shown < 0 ? first ?? new(entries[0], Win32Error(shown)) : first;
        }
        finally
        {
            // The sheet holds its own reference to the data object.
            if (data != 0)
                Marshal.Release(data);
            foreach (var item in items)
                Marshal.FreeCoTaskMem(item);
            Marshal.FreeCoTaskMem(parent);
        }
    }

    private static int PutText(string text)
    {
        // A clipboard opened without a window cannot take data, so a message-only window owns it
        // for the call; the text stays on the clipboard after the window is destroyed.
        var window = CreateWindowExW(0, "Static", null, 0, 0, 0, 0, 0, MessageOnlyParent, 0, 0, 0);
        if (window == 0)
            return Marshal.GetLastPInvokeError();
        try
        {
            if (!OpenClipboard(window))
                return ErrorClipboardBusy;
            try
            {
                if (!EmptyClipboard())
                    return Marshal.GetLastPInvokeError();
                var bytes = (text.Length + 1) * sizeof(char);
                var memory = GlobalAlloc(GmemMoveable, (nuint)bytes);
                if (memory == 0)
                    return Marshal.GetLastPInvokeError();
                var target = GlobalLock(memory);
                if (target == 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    GlobalFree(memory);
                    return error;
                }
                Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
                Marshal.WriteInt16(target, text.Length * sizeof(char), 0);
                GlobalUnlock(memory);
                // After a successful SetClipboardData Windows owns the memory.
                if (SetClipboardData(CfUnicodeText, memory) != 0)
                    return 0;
                var failed = Marshal.GetLastPInvokeError();
                GlobalFree(memory);
                return failed;
            }
            finally
            {
                CloseClipboard();
            }
        }
        finally
        {
            DestroyWindow(window);
        }
    }

    /// <summary>Runs <paramref name="work"/> on a thread of its own in a single-threaded
    /// apartment, which the shell's COM objects need.</summary>
    private static Task<T> RunStaAsync<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                done.SetResult(work());
            }
            catch (Exception error)
            {
                done.SetException(error);
            }
        })
        { IsBackground = true, Name = "Shell item" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static int Win32Error(int result) =>
        (result & 0xFFFF0000) == 0x80070000 ? result & 0xFFFF : result;

    private const uint ShopFilePath = 2;
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 2;
    private const nint MessageOnlyParent = -3;
    private const int ErrorFileNotFound = 2;
    private const int ErrorGeneralFailure = 31;
    private const int ErrorClipboardBusy = 1418;
    private static readonly Guid DataObjectInterface = new("0000010e-0000-0000-C000-000000000046");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string pszName, nint pbc, out nint ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(nint pidlFolder, uint cidl, nint[]? apidl, uint dwFlags);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern nint ILFindLastID(nint pidl);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHObjectProperties(nint hwnd, uint shopObjectType, string pszObjectName, string? pszPropertyPage);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHCreateDataObject(nint pidlFolder, uint cidl, nint[] apidl, nint pdtInner, in Guid riid, out nint ppv);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHMultiFileProperties(nint pdtobj, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateWindowExW(uint dwExStyle, string lpClassName, string? lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint SetClipboardData(uint uFormat, nint hMem);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GlobalFree(nint hMem);
}
