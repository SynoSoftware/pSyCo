using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Syno.SyCo.Models;

namespace Syno.SyCo.Services.Desktop;

/// <summary>An icon's pixels: <see cref="Size"/> by <see cref="Size"/>, blue, green, red and premultiplied alpha, top row first.</summary>
internal sealed record IconPixels(int Size, byte[] Bgra);

/// <summary>
/// Reads the shell's icon of a file type. A type's icon can come from any program's icon handler, so the shell is
/// asked on one thread of its own, one type at a time; a handler that does not answer in 10 seconds keeps that thread,
/// and the next reads go to a new one (goz DESIGN, "Icons").
/// </summary>
internal static class ShellIcons
{
    private static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(10);

    // Read and replaced only on the UI thread.
    private static Reader? _reader;

    /// <summary>Call on the UI thread.</summary>
    /// <returns>The icon at <paramref name="pixels"/> by <paramref name="pixels"/>; null when Windows gives none, or
    /// when the reader gave up on a handler.</returns>
    internal static async Task<IconPixels?> ReadAsync(FileType type, int pixels)
    {
        var reader = _reader ??= new Reader();
        var read = reader.ReadAsync(type, pixels);
        // A read that waits behind other reads waits on, as long as the reader is not stuck in one.
        while (await Task.WhenAny(read, Task.Delay(GiveUp)) != read)
        {
            if (!ReferenceEquals(_reader, reader))
                return null;
            if (!reader.IsStuck(GiveUp))
                continue;
            reader.Abandon();
            _reader = null;
            return null;
        }
        return await read;
    }

    private sealed record Request(FileType Type, int Pixels)
    {
        internal TaskCompletionSource<IconPixels?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Reader
    {
        private readonly BlockingCollection<Request> _requests = [];
        // The shell's image lists, smallest first, with their icon sizes and the overlay that holds the link arrow
        // (0 for none); read on the reader's thread only.
        private (IImageList List, int Size, int LinkOverlay)[]? _lists;
        // Environment.TickCount64 when the read in progress started; 0 while the reader waits.
        private long _started;
        private volatile bool _abandoned;

        internal Reader()
        {
            var thread = new Thread(Run) { IsBackground = true, Name = "Shell icons" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        internal Task<IconPixels?> ReadAsync(FileType type, int pixels)
        {
            var request = new Request(type, pixels);
            _requests.Add(request);
            return request.Done.Task;
        }

        internal bool IsStuck(TimeSpan limit)
        {
            var started = Volatile.Read(ref _started);
            return started != 0 && Environment.TickCount64 - started > limit.TotalMilliseconds;
        }

        /// <summary>Stops the reader after the read in progress; the requests still queued are never answered.</summary>
        internal void Abandon()
        {
            _abandoned = true;
            _requests.CompleteAdding();
        }

        private void Run()
        {
            foreach (var request in _requests.GetConsumingEnumerable())
            {
                if (_abandoned)
                    return;
                Volatile.Write(ref _started, Environment.TickCount64);
                IconPixels? icon = null;
                try
                {
                    icon = Read(request.Type, request.Pixels);
                }
                // Another program's icon handler runs here; its failure costs one icon, never the reader.
                catch (Exception error)
                {
                    Trace.TraceError("{0}", error);
                }
                Volatile.Write(ref _started, 0);
                request.Done.TrySetResult(icon);
            }
        }

        private IconPixels? Read(FileType type, int pixels)
        {
            var index = type.Kind switch
            {
                FileKind.Folder => StockIndex(StockFolder),
                FileKind.OpenFolder => StockIndex(StockFolderOpen),
                FileKind.NoExtension => StockIndex(StockNoAssociation),
                FileKind.Program => ProgramIndex(type.Program) ?? ExtensionIndex(".exe"),
                _ => ExtensionIndex(type.Extension)
            };
            if (index is not { } found)
                return null;

            // The smallest list whose icons are at least as large as the box, so the drawing only shrinks.
            var lists = _lists ??= ImageLists();
            var (list, _, linkOverlay) = lists.FirstOrDefault(candidate => candidate.Size >= pixels, lists[^1]);
            // The list draws the link arrow into the icon it gives, so a link's icon is one image like any other.
            var flags = DrawTransparent | (type.IsLink ? (uint)linkOverlay << 8 : 0);
            if (list.GetIcon(found, flags, out var icon) < 0 || icon == 0)
                return null;
            try
            {
                return Draw(icon, pixels);
            }
            finally
            {
                DestroyIcon(icon);
            }
        }

        private static (IImageList List, int Size, int LinkOverlay)[] ImageLists()
        {
            var arrow = StockIndex(StockLink);
            List<(IImageList, int, int)> lists = [];
            foreach (var kind in new[] { ImageListSmall, ImageListLarge, ImageListExtraLarge })
            {
                if (SHGetImageList(kind, ImageListInterface, out var list) >= 0 && list.GetIconSize(out var width, out _) >= 0)
                    lists.Add((list, width, arrow is { } image ? LinkOverlay(list, image) : 0));
            }
            if (lists.Count == 0)
                throw new COMException("Windows gave no system image list.");
            lists.Sort(static (left, right) => left.Item2.CompareTo(right.Item2));
            return [.. lists];
        }

        /// <summary>The overlay of <paramref name="list"/> that shows the image <paramref name="arrow"/>; 0 when
        /// Windows set none. Reads the list's overlays, because <c>SHGetIconOverlayIndexW</c> would load every
        /// installed overlay handler into the process.</summary>
        private static int LinkOverlay(IImageList list, int arrow)
        {
            // An image list has overlays 1 to 15.
            for (var overlay = 1; overlay <= 15; overlay++)
            {
                if (list.GetOverlayImage(overlay, out var image) >= 0 && image == arrow)
                    return overlay;
            }
            return 0;
        }
    }

    /// <summary>The type's place in the system image list, from the extension alone: Windows reads no file.</summary>
    private static int? ExtensionIndex(string extension)
    {
        var info = new ShellFileInfo();
        return SHGetFileInfoW("file" + extension, FileAttributeNormal, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(),
            InfoSystemIconIndex | InfoUseFileAttributes) != 0 ? info.Icon : null;
    }

    /// <summary>The icon inside the program's file.</summary>
    private static int? ProgramIndex(string path)
    {
        var info = new ShellFileInfo();
        return SHGetFileInfoW(path, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), InfoSystemIconIndex) != 0 ? info.Icon : null;
    }

    private static int? StockIndex(uint stock)
    {
        var info = new StockIconInfo { Size = (uint)Marshal.SizeOf<StockIconInfo>() };
        return SHGetStockIconInfo(stock, StockSystemIconIndex, ref info) >= 0 ? info.SystemImageIndex : null;
    }

    /// <summary>Draws the icon at <paramref name="size"/> pixels into premultiplied BGRA.</summary>
    private static IconPixels? Draw(nint icon, int size)
    {
        if (DrawLayer(icon, size, DrawNormal, fill: 0) is not { } bgra)
            return null;
        // An icon without an alpha channel draws its pixels with alpha 0; its mask says which pixels are opaque.
        if (!HasAlpha(bgra))
        {
            if (DrawLayer(icon, size, DrawMask, fill: 0xFF) is not { } mask)
                return null;
            for (var pixel = 0; pixel < bgra.Length; pixel += 4)
            {
                if (mask[pixel] == 0)
                    bgra[pixel + 3] = 0xFF;
                else
                    Array.Clear(bgra, pixel, 4);
            }
        }
        return new IconPixels(size, bgra);
    }

    private static bool HasAlpha(byte[] bgra)
    {
        for (var pixel = 3; pixel < bgra.Length; pixel += 4)
        {
            if (bgra[pixel] != 0)
                return true;
        }
        return false;
    }

    private static byte[]? DrawLayer(nint icon, int size, uint flags, byte fill)
    {
        var context = CreateCompatibleDC(0);
        if (context == 0)
            return null;
        // A negative height makes the first row the top one.
        var header = new BitmapInfoHeader { Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(), Width = size, Height = -size, Planes = 1, BitCount = 32 };
        var bitmap = CreateDIBSection(context, in header, DibRgbColors, out var bits, 0, 0);
        try
        {
            if (bitmap == 0 || bits == 0)
                return null;
            var bytes = new byte[size * size * 4];
            Array.Fill(bytes, fill);
            Marshal.Copy(bytes, 0, bits, bytes.Length);
            var previous = SelectObject(context, bitmap);
            var drawn = DrawIconEx(context, 0, 0, icon, size, size, 0, 0, flags);
            GdiFlush();
            SelectObject(context, previous);
            if (!drawn)
                return null;
            Marshal.Copy(bits, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            if (bitmap != 0)
                DeleteObject(bitmap);
            DeleteDC(context);
        }
    }

    private const uint FileAttributeNormal = 0x80;
    private const uint InfoSystemIconIndex = 0x4000;
    private const uint InfoUseFileAttributes = 0x10;
    private const uint StockSystemIconIndex = 0x4000;
    private const uint StockNoAssociation = 0;
    private const uint StockFolder = 3;
    private const uint StockFolderOpen = 4;
    private const uint StockLink = 29;
    private const int ImageListLarge = 0;
    private const int ImageListSmall = 1;
    private const int ImageListExtraLarge = 2;
    private const uint DrawTransparent = 1;
    private const uint DrawMask = 1;
    private const uint DrawNormal = 3;
    private const uint DibRgbColors = 0;
    private static readonly Guid ImageListInterface = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public nint IconHandle;
        public int Icon;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string TypeName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StockIconInfo
    {
        public uint Size;
        public nint Icon;
        public int SystemImageIndex;
        public int IconIndex;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Path;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    /// <summary>The methods other than <see cref="GetIcon"/>, <see cref="GetIconSize"/> and <see cref="GetOverlayImage"/>
    /// hold their places in the table; pSyCo never calls them.</summary>
    [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        void Add();
        void ReplaceIcon();
        void SetOverlayImage();
        void Replace();
        void AddMasked();
        void Draw();
        void Remove();
        [PreserveSig] int GetIcon(int index, uint flags, out nint icon);
        void GetImageInfo();
        void Copy();
        void Merge();
        void Clone();
        void GetImageRect();
        [PreserveSig] int GetIconSize(out int width, out int height);
        void SetIconSize();
        void GetImageCount();
        void SetImageCount();
        void SetBkColor();
        void GetBkColor();
        void BeginDrag();
        void EndDrag();
        void DragEnter();
        void DragLeave();
        void DragMove();
        void SetDragCursorImage();
        void DragShowNolock();
        void GetDragImage();
        void GetItemFlags();
        [PreserveSig] int GetOverlayImage(int overlay, out int index);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref ShellFileInfo psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetStockIconInfo(uint siid, uint uFlags, ref StockIconInfo psii);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetImageList(int iImageList, in Guid riid, out IImageList ppvObj);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(nint hdc, int xLeft, int yTop, nint hIcon, int cxWidth, int cyWidth,
        uint istepIfAniCur, nint hbrFlickerFreeDraw, uint diFlags);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint CreateDIBSection(nint hdc, in BitmapInfoHeader pbmi, uint usage, out nint ppvBits,
        nint hSection, uint offset);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GdiFlush();

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint ho);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hdc);
}
