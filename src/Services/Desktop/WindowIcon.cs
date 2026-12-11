using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Syno.SyCo.Services.Desktop;

internal sealed class WindowIcon : SafeHandleZeroOrMinusOneIsInvalid
{
    private const uint ImageIcon = 1;
    private const uint LoadFromFile = 0x0010;
    private const int Size = 48;

    public WindowIcon() : base(ownsHandle: true) { }

    internal static WindowIcon Load() => Load(Size);

    /// <param name="size">The width and height in pixels; reads the file, so call it off the UI thread.</param>
    internal static WindowIcon Load(int size) => LoadImageW(0,
        Path.Combine(AppContext.BaseDirectory, "Assets", "pSyCo.ico"), ImageIcon, size, size, LoadFromFile);

    protected override bool ReleaseHandle() => DestroyIcon(handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern WindowIcon LoadImageW(nint instance, string name, uint type, int width, int height, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);
}
