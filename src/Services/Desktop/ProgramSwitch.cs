using System.Runtime.InteropServices;

namespace Syno.SyCo.Services.Desktop;

/// <summary>
/// Knows whether the last activation of a window came from another program or from one of pSyCo's own windows, which
/// WinUI's Activated event does not say. Create and dispose it on the window's thread.
/// </summary>
internal sealed class ProgramSwitch : IDisposable
{
    private const nuint SubclassId = 0x5053_4B03;
    private const uint WmActivate = 0x0006;

    private readonly WindowSubclass _subclass;

    internal ProgramSwitch(nint window) => _subclass = new WindowSubclass(window, SubclassId, OnMessage);

    /// <summary>Already current when the window raises Activated, because the subclass sees the message first.</summary>
    internal bool CameFromOtherProgram { get; private set; } = true;

    public void Dispose() => _subclass.Dispose();

    private bool OnMessage(uint message, nuint wParam, nint lParam)
    {
        // The low word is zero when the window loses the activation. lParam is the window that loses it, or zero.
        if (message == WmActivate && (wParam & 0xFFFF) != 0)
        {
            _ = GetWindowThreadProcessId(lParam, out var process);
            CameFromOtherProgram = process != (uint)Environment.ProcessId;
        }
        return false;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}
