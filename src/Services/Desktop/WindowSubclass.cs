using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Syno.SyCo.Services.Desktop;

/// <summary>
/// Sees a window's messages before the window's own procedure does, until it is disposed. Create and dispose it on
/// the window's thread, before the window is destroyed. The handler runs inside the window procedure, so it must not
/// throw.
/// </summary>
internal sealed class WindowSubclass : IDisposable
{
    /// <returns>True when the handler took the message, which then reaches no other procedure.</returns>
    internal delegate bool Handler(uint message, nuint wParam, nint lParam);

    private readonly nint _window;
    private readonly nuint _id;
    // Windows calls this delegate until RemoveWindowSubclass, so the field keeps it alive.
    private readonly SubclassProcedure _procedure;
    private bool _isDisposed;

    /// <param name="id">Unique among the subclasses of one window.</param>
    internal WindowSubclass(nint window, nuint id, Handler handler)
    {
        _window = window;
        _id = id;
        _procedure = (target, message, wParam, lParam, _, _) =>
            handler(message, wParam, lParam) ? 0 : DefSubclassProc(target, message, wParam, lParam);
        if (!SetWindowSubclass(window, _procedure, id, 0))
            throw new Win32Exception("Windows did not let pSyCo receive its window's messages.");
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        RemoveWindowSubclass(_window, _procedure, _id);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProcedure(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint window, SubclassProcedure procedure, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint window, SubclassProcedure procedure, nuint id);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
}
