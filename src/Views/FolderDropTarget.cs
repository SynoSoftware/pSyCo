using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;
using Windows.Foundation;

namespace Syno.SyCo.Views;

/// <summary>
/// A panel's listing as a drop target. Files from File Explorer, another program or a drag of pSyCo's own
/// rows go into the folder row under the pointer, else into the panel's folder. The drop returns as soon as
/// the paths are known; the copy or move runs as a paste's does. A right-button drop asks with a menu at
/// the drop point, as File Explorer's does. A drag near the top or bottom edge of the rows scrolls them.
/// </summary>
internal sealed class FolderDropTarget
{
    /// <summary>How close to the rows' top or bottom edge a drag scrolls them: the band of the table's own
    /// selection rectangle, so both gestures scroll alike.</summary>
    private const double ScrollBand = 24;

    /// <summary>The scroll per tick at the very edge, scaled down across the band.</summary>
    private const double ScrollStepAtEdge = 24;

    private readonly Tab _tab;
    private readonly Table _listing;
    private readonly FrameworkElement _frame;
    private readonly FrameworkElement _highlight;
    private readonly Action<FileOperationKind, IReadOnlyList<string>, string> _drop;
    private readonly DispatcherTimer _scroll = new() { Interval = TimeSpan.FromMilliseconds(50) };

    // Longer than the gap between a row's DragLeave and the next row's DragEnter, which come in one pointer move.
    private const int EndedAfterMilliseconds = 250;

    /// <summary>When the drag last left a row inside the listing with no drag event since; null otherwise.</summary>
    private long? _leftAt;

    /// <summary>The drag whose files <see cref="_reading"/> reads. A drag that reaches a row raises
    /// DragEnter again, so its files are read only once.</summary>
    private DataPackageView? _view;
    private Task<DroppedFiles?>? _reading;

    /// <summary>What <see cref="_reading"/> found; null while it runs.</summary>
    private DroppedFiles? _files;

    /// <summary>The operations and the keys and buttons of the last DragEnter or DragOver. The button that
    /// drags is up by the drop, so these say whether the drag was a right-button one.</summary>
    private DataPackageOperation _allowed;
    private DragDropModifiers _keys;

    /// <summary>The pointer in the rows' viewport, which the scroll moves the rows under.</summary>
    private Point _pointer;
    private ScrollViewer? _rows;

    private FolderDropTarget(Tab tab, Table listing, FrameworkElement frame, FrameworkElement highlight,
        Action<FileOperationKind, IReadOnlyList<string>, string> drop)
    {
        _tab = tab;
        _listing = listing;
        _frame = frame;
        _highlight = highlight;
        _drop = drop;
        _scroll.Tick += (_, _) => ScrollOnce();
    }

    /// <param name="frame">The element the highlight lies over, in the same grid cell.</param>
    /// <param name="highlight">Marks the folder that receives: the whole frame, or one folder row.</param>
    /// <param name="drop">Starts the copy or move of the paths into the folder.</param>
    internal static void Attach(Tab tab, Table listing, FrameworkElement frame, FrameworkElement highlight,
        Action<FileOperationKind, IReadOnlyList<string>, string> drop)
    {
        var target = new FolderDropTarget(tab, listing, frame, highlight, drop);
        listing.AllowDrop = true;
        listing.DragEnter += (_, args) => _ = Work.ObserveAsync(target.EnterAsync(args));
        listing.DragOver += (_, args) => target.Show(args);
        listing.DragLeave += (_, args) => target.Leave(args);
        listing.Drop += (_, args) => _ = Work.ObserveAsync(target.DropAsync(args));
        listing.Unloaded += (_, _) => target._scroll.Stop();
    }

    /// <summary>
    /// How far the rows scroll per tick while a drag is at <paramref name="y"/> in a row viewport
    /// <paramref name="height"/> tall: up (negative) in the band at the top, down in the band at the
    /// bottom, faster nearer the edge, and not at all between the bands. Above the rows, over the
    /// header, is the full speed up.
    /// </summary>
    internal static double ScrollStep(double y, double height)
    {
        var intoTop = ScrollBand - y;
        if (intoTop > 0)
            return -Math.Min(intoTop, ScrollBand) / ScrollBand * ScrollStepAtEdge;
        var intoBottom = y - (height - ScrollBand);
        return intoBottom > 0 ? Math.Min(intoBottom, ScrollBand) / ScrollBand * ScrollStepAtEdge : 0;
    }

    private async Task EnterAsync(DragEventArgs args)
    {
        args.Handled = true;
        if (ReferenceEquals(args.DataView, _view) && _reading is { IsCompleted: true })
        {
            Show(args);
            return;
        }

        var deferral = args.GetDeferral();
        try
        {
            if (!ReferenceEquals(args.DataView, _view) || _reading is null)
            {
                _view = args.DataView;
                _files = null;
                _reading = ReadAsync(args.DataView);
            }
            var reading = _reading;
            var files = await reading;
            if (ReferenceEquals(reading, _reading))
                _files = files;
            Show(args);
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>
    /// The drop does what the pointer showed. The source hears Copy even for a move, because pSyCo moves the
    /// files itself, and a source that hears Move may delete its originals as well.
    /// </summary>
    /// <remarks>
    /// A right-button drop opens its menu after the drop has returned, so the source is not held while the
    /// person chooses. The source has heard Copy by then, which costs it nothing if the person cancels.
    /// </remarks>
    private async Task DropAsync(DragEventArgs args)
    {
        args.Handled = true;
        _scroll.Stop();
        _leftAt = null;
        Hide();
        var target = TargetAt(args.OriginalSource);
        var allowed = args.AllowedOperations;
        var keys = args.Modifiers;
        var asks = _keys.HasFlag(DragDropModifiers.RightButton);
        var point = args.GetPosition(_listing);
        if (asks && _listing.XamlRoot?.ContentIslandEnvironment is { } environment)
            FileDrag.Activate(Win32Interop.GetWindowFromWindowId(environment.AppWindowId));
        DropChoices? choices = null;
        DroppedFiles? files = null;
        var deferral = args.GetDeferral();
        try
        {
            if (!ReferenceEquals(args.DataView, _view) || _reading is null)
                _reading = ReadAsync(args.DataView);
            files = await _reading;
            choices = target is { } folder ? files?.ChoicesFor(folder.Path, allowed, keys) : null;
            args.AcceptedOperation = choices is null ? DataPackageOperation.None : DataPackageOperation.Copy;
        }
        finally
        {
            _view = null;
            _reading = null;
            _files = null;
            _keys = default;
            deferral.Complete();
        }
        if (choices is not { } offered || files is null || target is not { } destination)
            return;
        var paths = files.Paths;
        if (!asks)
            _drop(offered.Default, paths, destination.Path);
        else
            _listing.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low,
                () => ShowDropMenu(offered, paths, destination.Path, point));
    }

    /// <summary>The menu of a right-button drop, as File Explorer's: Copy here, Move here and Cancel, with the
    /// default in bold and focused, so Enter runs it. Escape and a click elsewhere close it.</summary>
    private void ShowDropMenu(DropChoices choices, IReadOnlyList<string> paths, string destination, Point point)
    {
        if (_listing.XamlRoot is null)
            return;
        var copy = Item(FileOperationKind.Copy, Strings.Get("panel", "drop_menu_copy"), choices.CanCopy);
        var move = Item(FileOperationKind.Move, Strings.Get("panel", "drop_menu_move"), choices.CanMove);
        var preferred = choices.Default == FileOperationKind.Move ? move : copy;
        preferred.FontWeight = FontWeights.SemiBold;
        var menu = new MenuFlyout();
        menu.Items.Add(copy);
        menu.Items.Add(move);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(new MenuFlyoutItem { Text = Strings.Get("buttons", "cancel") });
        menu.Opened += (_, _) => preferred.Focus(FocusState.Programmatic);
        menu.ShowAt(_listing, new FlyoutShowOptions { Position = point });

        MenuFlyoutItem Item(FileOperationKind kind, string text, bool isEnabled)
        {
            var item = new MenuFlyoutItem
            {
                Text = text, Icon = new FontIcon { Glyph = CommandIcons.For(kind) }, IsEnabled = isEnabled
            };
            item.Click += (_, _) => _drop(kind, paths, destination);
            return item;
        }
    }

    private void Show(DragEventArgs args)
    {
        args.Handled = true;
        _leftAt = null;
        _allowed = args.AllowedOperations;
        _keys = args.Modifiers;
        if (Rows() is { } rows)
        {
            _pointer = args.GetPosition(rows);
            // Start restarts a running timer's interval, and drag events come faster than its ticks.
            if (ScrollStep(_pointer.Y, rows.ActualHeight) == 0)
                _scroll.Stop();
            else if (!_scroll.IsEnabled)
                _scroll.Start();
        }

        var target = TargetAt(args.OriginalSource);
        if (target is not { } folder || Mark(target) is not { } kind)
        {
            args.AcceptedOperation = DataPackageOperation.None;
            return;
        }
        args.AcceptedOperation = kind == FileOperationKind.Move ? DataPackageOperation.Move : DataPackageOperation.Copy;
        args.DragUIOverride.Caption = kind == FileOperationKind.Move
            ? Strings.Format("panel", "drop_move", NameOf(folder.Path))
            : Strings.Format("panel", "drop_copy", NameOf(folder.Path));
        args.DragUIOverride.IsCaptionVisible = true;
        args.DragUIOverride.IsGlyphVisible = true;
    }

    /// <summary>Marks the folder a drop on <paramref name="target"/> goes into.</summary>
    /// <returns>What the drop does there; null when it does nothing.</returns>
    private FileOperationKind? Mark((string Path, FrameworkElement? Row)? target)
    {
        if (target is not { } folder || _files?.KindFor(folder.Path, _allowed, _keys) is not { } kind)
        {
            Hide();
            return null;
        }
        Highlight(folder.Row);
        return kind;
    }

    /// <summary>Scrolls one step, then marks the folder the scroll brought under the resting pointer, the
    /// folder a drop there would go into.</summary>
    private void ScrollOnce()
    {
        if (_leftAt is { } left)
        {
            if (Environment.TickCount64 - left >= EndedAfterMilliseconds)
                End();
            return;
        }
        var rows = Rows();
        var step = rows is null ? 0 : ScrollStep(_pointer.Y, rows.ActualHeight);
        if (rows is null || step == 0)
        {
            _scroll.Stop();
            return;
        }
        _listing.ScrollTo(_listing.VerticalOffset + step);
        _listing.UpdateLayout();
        var point = rows.TransformToVisual(null).TransformPoint(_pointer);
        Mark(TargetAt(VisualTreeHelper.FindElementsInHostCoordinates(point, _listing).FirstOrDefault()));
    }

    /// <summary>The table's row viewport, below its header. A template applied again makes a new one.</summary>
    private ScrollViewer? Rows() => _rows is { IsLoaded: true } ? _rows : _rows = VisualTree.Descendant<ScrollViewer>(_listing);

    /// <summary>The folder a drop at <paramref name="source"/> goes into: the folder row under the pointer,
    /// else the panel's folder.</summary>
    private (string Path, FrameworkElement? Row)? TargetAt(object? source)
    {
        for (var node = source as DependencyObject; node is not null && !ReferenceEquals(node, _listing);
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is Syno.TableView.Body.Row { DataContext: EntryRow { Entry.IsDirectory: true } row } element)
                return (Path.Join(row.Folder, row.Name), element);
        }
        return _tab.HasFolder ? (_tab.Path, null) : null;
    }

    private void Highlight(FrameworkElement? row)
    {
        if (row is null)
        {
            _highlight.Margin = default;
            _highlight.Width = double.NaN;
            _highlight.Height = double.NaN;
            _highlight.HorizontalAlignment = HorizontalAlignment.Stretch;
            _highlight.VerticalAlignment = VerticalAlignment.Stretch;
        }
        else
        {
            // A row half scrolled out of the listing is marked only where it shows.
            var origin = row.TransformToVisual(_frame).TransformPoint(new Point(0, 0));
            var top = Math.Max(origin.Y, 0);
            var bottom = Math.Min(origin.Y + row.ActualHeight, _frame.ActualHeight);
            _highlight.Margin = new Thickness(Math.Max(origin.X, 0), top, 0, 0);
            _highlight.Width = Math.Max(Math.Min(row.ActualWidth, _frame.ActualWidth - Math.Max(origin.X, 0)), 0);
            _highlight.Height = Math.Max(bottom - top, 0);
            _highlight.HorizontalAlignment = HorizontalAlignment.Left;
            _highlight.VerticalAlignment = VerticalAlignment.Top;
        }
        _highlight.Visibility = Visibility.Visible;
    }

    /// <summary>A drag that passes from row to row leaves each row and enters the next at once. A leave inside the
    /// listing that no drag event follows is a drag that ended there without a drop: Escape, or a release where
    /// the drop does nothing.</summary>
    private void Leave(DragEventArgs args)
    {
        Hide();
        var point = args.GetPosition(_listing);
        if (point.X > 0 && point.Y > 0 && point.X < _listing.ActualWidth && point.Y < _listing.ActualHeight)
        {
            _leftAt = Environment.TickCount64;
            if (!_scroll.IsEnabled)
                _scroll.Start();
            return;
        }
        End();
    }

    /// <summary>Stops the scroll and lets go of the drag's files, so the source's data is not held after its drag.</summary>
    private void End()
    {
        _scroll.Stop();
        Hide();
        _leftAt = null;
        _view = null;
        _reading = null;
        _files = null;
        _keys = default;
    }

    private void Hide() => _highlight.Visibility = Visibility.Collapsed;

    private static string NameOf(string folder) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder;

    /// <summary>Reads the dropped items' paths. Windows makes the item list off the window's thread, and the
    /// paths are taken from it there too, so thousands of items do not hold the window.</summary>
    /// <returns>Null when the data holds no files, such as text or a link, or no item has a path.</returns>
    private static async Task<DroppedFiles?> ReadAsync(DataPackageView view)
    {
        if (!view.Contains(StandardDataFormats.StorageItems))
            return null;
        try
        {
            var items = await view.GetStorageItemsAsync().AsTask().ConfigureAwait(false);
            return DroppedFiles.From(items.Select(item => item.Path));
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            Trace.TraceWarning("The dropped items could not be read: {0}", error.Message);
            return null;
        }
    }
}
