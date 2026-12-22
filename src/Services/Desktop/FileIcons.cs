using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Syno.SyCo.Models;

namespace Syno.SyCo.Services.Desktop;

/// <summary>One cached icon: a file type at one pixel size, which follows the window's scale.</summary>
internal readonly record struct IconKey(FileType Type, int Pixels)
{
    /// <summary>The icon box's size in effective pixels at 100 %.</summary>
    internal const int BoxSize = 16;

    internal static IconKey For(FileType type, double scale) => new(type, PixelsAt(scale));

    internal static int PixelsAt(double scale) => (int)Math.Round(BoxSize * scale);
}

/// <summary>
/// The icons kept, at most <c>capacity</c>, so a folder of numbered extensions such as .001 to .999 cannot grow the
/// cache without bound. Each lookup marks its icon as the most recent; a full cache drops the least recent one.
/// </summary>
internal sealed class IconCache<TImage>(int capacity) where TImage : class
{
    private readonly Dictionary<IconKey, LinkedListNode<(IconKey Key, TImage Image)>> _entries = [];
    private readonly LinkedList<(IconKey Key, TImage Image)> _recent = new();

    internal int Count => _entries.Count;

    internal TImage? Find(IconKey key)
    {
        if (!_entries.TryGetValue(key, out var node))
            return null;
        if (node != _recent.First)
        {
            _recent.Remove(node);
            _recent.AddFirst(node);
        }
        return node.Value.Image;
    }

    internal void Add(IconKey key, TImage image)
    {
        if (_entries.Remove(key, out var replaced))
            _recent.Remove(replaced);
        else if (_entries.Count == capacity && _recent.Last is { } oldest)
        {
            _recent.RemoveLast();
            _entries.Remove(oldest.Value.Key);
        }
        _entries[key] = _recent.AddFirst((key, image));
    }

    /// <summary>Drops the icons of <paramref name="pixels"/> by <paramref name="pixels"/>.</summary>
    internal void RemoveSize(int pixels)
    {
        for (var node = _recent.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.Key.Pixels == pixels)
            {
                _recent.Remove(node);
                _entries.Remove(node.Value.Key);
            }
            node = next;
        }
    }
}

/// <summary>
/// The file icons of the lists' Name cells. A cell's <see cref="Image"/> gets its row's <see cref="Models.FileType"/>
/// through <see cref="FileTypeProperty"/>; it shows the icon from the cache at once, or the shell's icon of a file of
/// no known type until <see cref="ShellIcons"/> answers. Everything here runs on the UI thread.
/// </summary>
public static class FileIcons
{
    internal const int Capacity = 512;

    private static readonly IconCache<ImageSource> Cache = new(Capacity);

    // The cells that wait for an icon being read, by the icon they wait for. A cell recycled to another row
    // meanwhile is checked again when the icon arrives.
    private static readonly Dictionary<IconKey, HashSet<Image>> Waiting = [];

    // Every icon cell that lives, so Show icons reaches the cells on screen; a cell leaves when it is collected.
    private static readonly ConditionalWeakTable<Image, object> Cells = new();
    private static readonly object Listed = new();

    private static double _scale = 1;
    private static bool _isShown = true;

    // The default differs from null, so a cell's first row reaches Show even when that row has no type yet.
    private static readonly object NotBound = new();

    public static readonly DependencyProperty FileTypeProperty = DependencyProperty.RegisterAttached(
        "FileType",
        typeof(object),
        typeof(FileIcons),
        new PropertyMetadata(NotBound, OnFileTypeChanged)
    );

    public static object? GetFileType(DependencyObject element) => element.GetValue(FileTypeProperty);

    public static void SetFileType(DependencyObject element, object? value) => element.SetValue(FileTypeProperty, value);

    /// <summary>Icons follow the scale of <paramref name="root"/>, the main window's, which changes when the window moves
    /// to a monitor of another scale or the scale setting changes.</summary>
    internal static void Follow(XamlRoot root)
    {
        _scale = root.RasterizationScale;
        root.Changed += (sender, _) => ChangeScale(sender.RasterizationScale);
    }

    /// <summary>Drops the icons of the old size and shows each loaded cell's icon at the new size. A cell the list
    /// holds for later rows is not loaded; it asks for its icon when it is loaded again.</summary>
    /// <remarks>The collapsed panels of hidden tabs stay loaded, so their cells ask too: one shell read per type the
    /// cache does not hold yet, never one per row. Nothing else tells such a cell that its panel shows again.</remarks>
    private static void ChangeScale(double scale)
    {
        var previous = IconKey.PixelsAt(_scale);
        _scale = scale;
        if (IconKey.PixelsAt(scale) == previous)
            return;
        Cache.RemoveSize(previous);
        foreach (var (cell, _) in Cells)
        {
            if (cell.IsLoaded)
            {
                Show(cell, request: true);
                continue;
            }
            cell.Source = null;
            cell.Loaded -= ShowWhenLoaded;
            cell.Loaded += ShowWhenLoaded;
        }
    }

    private static void ShowWhenLoaded(object sender, RoutedEventArgs args)
    {
        var cell = (Image)sender;
        cell.Loaded -= ShowWhenLoaded;
        Show(cell, request: true);
    }

    /// <summary>Shows or hides the icons of every cell; hidden, a cell has no icon box at all.</summary>
    internal static void SetShown(bool shown)
    {
        if (_isShown == shown)
            return;
        _isShown = shown;
        foreach (var (cell, _) in Cells)
            Show(cell, request: shown);
    }

    private static void OnFileTypeChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not Image cell)
            return;
        Cells.AddOrUpdate(cell, Listed);
        Show(cell, request: true);
    }

    /// <param name="request">Whether a missing icon is asked for; an arriving icon shows its cells without asking again.</param>
    private static void Show(Image cell, bool request)
    {
        cell.Visibility = _isShown ? Visibility.Visible : Visibility.Collapsed;
        // A row with no type yet, such as a search result not read yet, keeps its empty box, so its name does not move.
        if (!_isShown || cell.GetValue(FileTypeProperty) is not FileType type)
        {
            cell.Source = null;
            return;
        }
        var key = IconKey.For(type, _scale);
        if (Cache.Find(key) is { } icon)
        {
            cell.Source = icon;
            return;
        }
        // A type not read yet shows the icon Windows gives a file of no known type, as File Explorer does.
        var standIn = key with { Type = FileType.NoExtension };
        var hasStandIn = type.Kind is FileKind.ByExtension or FileKind.Program;
        cell.Source = hasStandIn ? Cache.Find(standIn) : null;
        if (!request)
            return;
        Request(key, cell);
        if (hasStandIn && cell.Source is null)
            Request(standIn, cell);
    }

    private static void Request(IconKey key, Image cell)
    {
        if (Waiting.TryGetValue(key, out var cells))
        {
            cells.Add(cell);
            return;
        }
        Waiting.Add(key, [cell]);
        _ = Work.ObserveAsync(ReadAsync(key));
    }

    /// <summary>A type Windows gives no icon for keeps the stand-in; the next row that shows it asks again.</summary>
    private static async Task ReadAsync(IconKey key)
    {
        IconPixels? pixels = null;
        try
        {
            pixels = await ShellIcons.ReadAsync(key.Type, key.Pixels);
        }
        finally
        {
            // An icon read at the size before a change of scale would only take a place in the cache.
            if (pixels is not null && key.Pixels == IconKey.PixelsAt(_scale))
                Cache.Add(key, ToImage(pixels));
            if (Waiting.Remove(key, out var cells))
            {
                foreach (var cell in cells)
                    Show(cell, request: false);
            }
        }
    }

    private static WriteableBitmap ToImage(IconPixels pixels)
    {
        var image = new WriteableBitmap(pixels.Size, pixels.Size);
        pixels.Bgra.CopyTo(image.PixelBuffer);
        image.Invalidate();
        return image;
    }
}
