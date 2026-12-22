using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Syno.Files;

/// <summary>The windows of other programs, which releasing an item asks to close.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class ProgramWindows
{
    // The taskbars and the desktop belong to the same process as File Explorer's folders, and never close.
    private static readonly string[] ShellClasses = ["Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW"];

    /// <summary>The processes that have a window a person can close.</summary>
    internal static HashSet<uint> ReadPrograms() => [.. ReadClosable().Select(ProgramOf)];

    internal static List<nint> ReadWindows(uint process) => ReadClosable().FindAll(window => ProgramOf(window) == process);

    /// <returns>The process that draws the desktop; 0 when there is none.</returns>
    internal static uint ReadShell() => GetShellWindow() is var shell and not 0 ? ProcessOf(shell) : 0;

    /// <summary>Asks the window to close, as its Close button does.</summary>
    /// <returns>False when Windows does not pass the question on, as to a program with more rights.</returns>
    internal static bool AskToClose(nint window)
    {
        const uint wmClose = 0x0010;
        return PostMessageW(window, wmClose, 0, 0) != 0;
    }

    /// <summary>Whether the window takes input. One that does not is asking a question in another window.</summary>
    internal static bool TakesInput(nint window) => IsWindowEnabled(window) != 0;

    /// <summary>Whether the window handles messages now. This waits up to 200 ms.</summary>
    internal static bool Answers(nint window)
    {
        const uint abortIfHung = 0x0002;
        const uint wait = 200;
        return SendMessageTimeoutW(window, 0, 0, 0, abortIfHung, wait, null) != 0;
    }

    /// <summary>Brings the window to the front, or the question it asks.</summary>
    internal static void BringForward(nint window) => _ = SetForegroundWindow(GetLastActivePopup(window));

    private static List<nint> ReadClosable()
    {
        const uint owner = 4;
        const int extendedStyle = -20;
        const nint toolWindow = 0x80;
        List<nint> windows = [];
        var found = GCHandle.Alloc(windows);
        try
        {
            _ = EnumWindows(&Add, GCHandle.ToIntPtr(found));
        }
        finally
        {
            found.Free();
        }
        windows.RemoveAll(static window => IsWindowVisible(window) == 0 || GetWindow(window, owner) != 0 ||
            (GetWindowLongPtrW(window, extendedStyle) & toolWindow) != 0 || ShellClasses.Contains(ReadClass(window)));
        return windows;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Add(nint window, nint found)
    {
        ((List<nint>)GCHandle.FromIntPtr(found).Target!).Add(window);
        return 1;
    }

    // Windows shows a Store app inside a frame that belongs to a process of its own.
    private static uint ProgramOf(nint window) => ReadClass(window) == "ApplicationFrameWindow" &&
        FindWindowExW(window, 0, "Windows.UI.Core.CoreWindow", null) is var app and not 0 ? ProcessOf(app) : ProcessOf(window);

    private static uint ProcessOf(nint window)
    {
        uint process = 0;
        _ = GetWindowThreadProcessId(window, &process);
        return process;
    }

    private static string ReadClass(nint window)
    {
        // Windows allows a class name 256 characters.
        var name = stackalloc char[257];
        return new string(name, 0, GetClassNameW(window, name, 257));
    }

    [LibraryImport("user32.dll")]
    private static partial int EnumWindows(delegate* unmanaged[Stdcall]<nint, nint, int> lpEnumFunc, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial nint GetShellWindow();

    [LibraryImport("user32.dll")]
    private static partial int IsWindowVisible(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial int IsWindowEnabled(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint hWnd, uint uCmd);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [LibraryImport("user32.dll")]
    private static partial int GetClassNameW(nint hWnd, char* lpClassName, int nMaxCount);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowExW(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hWnd, uint* lpdwProcessId);

    [LibraryImport("user32.dll")]
    private static partial int PostMessageW(nint hWnd, uint Msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial nint SendMessageTimeoutW(nint hWnd, uint Msg, nuint wParam, nint lParam, uint fuFlags, uint uTimeout,
        nuint* lpdwResult);

    [LibraryImport("user32.dll")]
    private static partial nint GetLastActivePopup(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial int SetForegroundWindow(nint hWnd);
}
