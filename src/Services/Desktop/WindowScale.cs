using System.Runtime.InteropServices;
using Microsoft.UI;

namespace Syno.SyCo.Services.Desktop;

/// <summary>
/// The display scale of a window, which its XamlRoot gives only after it first shows.
/// </summary>
internal static class WindowScale
{
    internal static double Of(WindowId window) => GetDpiForWindow(Win32Interop.GetWindowFromWindowId(window)) / 96.0;

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(nint window);
}
