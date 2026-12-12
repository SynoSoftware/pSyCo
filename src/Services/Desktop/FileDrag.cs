using System.Runtime.InteropServices;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace Syno.SyCo.Services.Desktop;

/// <summary>
/// A drag of files to File Explorer, the desktop, another program or a panel, as File Explorer drags
/// them: the shell's own data object and drop source, its drag image, and Copy, Move and Link offered,
/// so the target chooses by its own rules and keys. Call it on the window's thread.
/// </summary>
/// <remarks>
/// The shell's drop source ends the drag when the button that started it goes up, left or right. During
/// a right-button drag the target sees the right button held, so File Explorer shows its menu at the drop.
/// </remarks>
/// <remarks>
/// The data holds only the path list, built from the names the rows already hold, so starting a drag
/// reads nothing from the disk however many entries it carries. After the drop nothing is done here:
/// a target that moved the files has moved them, and the listings follow the disk.
/// </remarks>
internal static class FileDrag
{
    private const int DragWidthMetric = 68;
    private const int DragHeightMetric = 69;

    /// <summary>The Windows drag distance in device-independent pixels. A pointer that moves less is a click.</summary>
    internal static double Width { get; } = GetSystemMetricsForDpi(DragWidthMetric, 96);

    /// <inheritdoc cref="Width"/>
    internal static double Height { get; } = GetSystemMetricsForDpi(DragHeightMetric, 96);

    /// <summary>Runs the drag until the person drops or cancels it. Windows runs its own message loop
    /// meanwhile, so the window keeps answering.</summary>
    /// <returns>0, or the error that stopped the drag.</returns>
    internal static int Start(nint window, IReadOnlyList<string> paths)
    {
        // A drag begun after the button went up would drop at once wherever the pointer is.
        if (GetKeyState(LeftButton) >= 0 && GetKeyState(RightButton) >= 0)
            return 0;
        var ole = OleInitialize(0);
        if (ole < 0)
            return ole;
        try
        {
            var created = SHCreateDataObject(0, 0, 0, 0, DataObjectId, out var pointer);
            if (created < 0)
                return created;
            var wrapper = Marshal.GetObjectForIUnknown(pointer);
            try
            {
                var data = (ComTypes.IDataObject)wrapper;
                var files = FileClipboard.AllocateDropFiles(paths);
                if (files == 0)
                    return Marshal.GetLastPInvokeError();
                var format = new ComTypes.FORMATETC
                {
                    cfFormat = CfHdrop,
                    dwAspect = ComTypes.DVASPECT.DVASPECT_CONTENT,
                    lindex = -1,
                    tymed = ComTypes.TYMED.TYMED_HGLOBAL
                };
                var medium = new ComTypes.STGMEDIUM { tymed = ComTypes.TYMED.TYMED_HGLOBAL, unionmember = files };
                try
                {
                    // On success the data object owns the memory.
                    data.SetData(ref format, ref medium, true);
                }
                catch (COMException error)
                {
                    GlobalFree(files);
                    return error.HResult;
                }
                var dragged = SHDoDragDrop(window, pointer, 0, DropEffectCopy | DropEffectMove | DropEffectLink, out _);
                return dragged < 0 ? dragged : 0;
            }
            finally
            {
                Marshal.ReleaseComObject(wrapper);
                Marshal.Release(pointer);
            }
        }
        finally
        {
            OleUninitialize();
        }
    }

    /// <summary>Brings the window to the front, so the menu of a drop from another program takes the keys.
    /// Call it while the drop is handled, as File Explorer does before its drop menu.</summary>
    internal static void Activate(nint window) => SetForegroundWindow(window);

    private const short CfHdrop = 15;
    private const int LeftButton = 0x01;
    private const int RightButton = 0x02;
    private const uint DropEffectCopy = 1;
    private const uint DropEffectMove = 2;
    private const uint DropEffectLink = 4;
    private static readonly Guid DataObjectId = new("0000010E-0000-0000-C000-000000000046");

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int OleInitialize(nint pvReserved);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void OleUninitialize();

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHCreateDataObject(nint pidlFolder, uint cidl, nint apidl, nint pdtInner, in Guid riid,
        out nint ppv);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHDoDragDrop(nint hwnd, nint pdata, nint pdsrc, uint dwEffect, out uint pdwEffect);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GlobalFree(nint hMem);
}
