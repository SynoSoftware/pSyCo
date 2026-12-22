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
using Syno.TableView;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;
using Windows.Foundation;

namespace Syno.SyCo.Views;

/// <summary>
/// A place of the window that takes a drop of files: a panel's listing, a folder tab, a segment of the path bar or a
/// folder of the tree. Files from File Explorer, another program or a drag of pSyCo's own rows go into the folder under
/// the pointer. The drop returns as soon as the paths are known; the copy or move runs as a paste's does. A right-button
/// drop asks with a menu at the drop point, as File Explorer's does. A place that scrolls does so during a drag near its
/// top or bottom edge, and a place that acts on a rest, such as a tab that shows, acts after the drag rests a second.
/// </summary>
/// <remarks>Each place says only which folder lies under a point and which element shows it.</remarks>
internal sealed class FolderDropTarget
{
    /// <summary>How close to the rows' top or bottom edge a drag scrolls them: the band of the table's own
    /// selection rectangle, so both gestures scroll alike.</summary>
    private const double ScrollBand = 24;

    /// <summary>The scroll per tick at the very edge, scaled down across the band.</summary>
    private const double ScrollStepAtEdge = 24;

    // Longer than the gap between an element's DragLeave and the next element's DragEnter, which come in one pointer move.
    private const int EndedAfterMilliseconds = 250;

    /// <summary>How long a drag rests on one element before the place acts on it, as a browser shows a tab.</summary>
    private const int RestMilliseconds = 1000;

    private readonly FrameworkElement _area;
    private readonly FrameworkElement _frame;
    private readonly FrameworkElement _highlight;
    private readonly Func<DependencyObject?, DropPoint> _pointAt;
    private readonly Action<FileOperationKind, IReadOnlyList<string>, string> _drop;
    private readonly bool _scrolls;
    private readonly Action<FrameworkElement>? _rest;
    private readonly Func<bool>? _isOwnDrag;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };

    /// <summary>When the drag last left an element inside the area with no drag event since; null otherwise.</summary>
    private long? _leftAt;

    /// <summary>The operations and the keys and buttons of the last DragEnter or DragOver. The button that
    /// drags is up by the drop, so these say whether the drag was a right-button one.</summary>
    private DataPackageOperation _allowed;
    private DragDropModifiers _keys;

    /// <summary>The pointer in the rows' viewport, which the scroll moves the rows under.</summary>
    private Point _pointer;
    private ScrollViewer? _rows;

    /// <summary>The element the drag rests on, and since when; the time is null once the place has acted on it.</summary>
    private FrameworkElement? _restingOn;
    private long? _restSince;

    private FolderDropTarget(FrameworkElement area, FrameworkElement frame, FrameworkElement highlight,
        Func<DependencyObject?, DropPoint> pointAt, Action<FileOperationKind, IReadOnlyList<string>, string> drop,
        bool scrolls, Action<FrameworkElement>? rest, Func<bool>? isOwnDrag)
    {
        _area = area;
        _frame = frame;
        _highlight = highlight;
        _pointAt = pointAt;
        _drop = drop;
        _scrolls = scrolls;
        _rest = rest;
        _isOwnDrag = isOwnDrag;
        _timer.Tick += (_, _) => OnTick();
    }

    /// <param name="area">The element that takes the drag's events.</param>
    /// <param name="frame">The element the highlight lies over, in the same grid cell.</param>
    /// <param name="highlight">Marks the folder that receives: the whole frame, or the element of the folder.</param>
    /// <param name="pointAt">What lies under the element a drag event came from.</param>
    /// <param name="drop">Starts the copy or move of the paths into the folder.</param>
    /// <param name="scrolls">The area's rows scroll during a drag near their top or bottom edge.</param>
    /// <param name="rest">Acts on the element a drag has rested on, such as showing a tab.</param>
    /// <param name="isOwnDrag">True while the place's own drag runs, such as a tab that moves between the strips; the
    /// target leaves that drag's events to the place.</param>
    internal static void Attach(FrameworkElement area, FrameworkElement frame, FrameworkElement highlight,
        Func<DependencyObject?, DropPoint> pointAt, Action<FileOperationKind, IReadOnlyList<string>, string> drop,
        bool scrolls = false, Action<FrameworkElement>? rest = null, Func<bool>? isOwnDrag = null)
    {
        var target = new FolderDropTarget(area, frame, highlight, pointAt, drop, scrolls, rest, isOwnDrag);
        area.AllowDrop = true;
        // The lists inside a tab strip, a tree and a path bar can mark a drag's events handled for their own use.
        area.AddHandler(UIElement.DragEnterEvent,
            new DragEventHandler((_, args) => _ = Work.ObserveAsync(target.EnterAsync(args))), true);
        area.AddHandler(UIElement.DragOverEvent, new DragEventHandler((_, args) => target.Over(args)), true);
        area.AddHandler(UIElement.DragLeaveEvent, new DragEventHandler((_, args) => target.Leave(args)), true);
        area.AddHandler(UIElement.DropEvent,
            new DragEventHandler((_, args) => _ = Work.ObserveAsync(target.DropAsync(args))), true);
        area.Unloaded += (_, _) => target.End();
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

    private bool IsOwnDrag() => _isOwnDrag?.Invoke() == true;

    private async Task EnterAsync(DragEventArgs args)
    {
        if (IsOwnDrag())
            return;
        args.Handled = true;
        _leftAt = null;
        var reading = CurrentDrag.ReadOnceAsync(args.DataView, this);
        if (reading.IsCompleted)
        {
            Over(args);
            return;
        }

        var deferral = args.GetDeferral();
        try
        {
            await reading;
            // Over would start the timer again for a drag that left while its files were read.
            if (_leftAt is null && CurrentDrag.IsOver(this, reading))
                Over(args);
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
        if (IsOwnDrag())
            return;
        args.Handled = true;
        _timer.Stop();
        Hide();
        var target = _pointAt(args.OriginalSource as DependencyObject);
        var allowed = args.AllowedOperations;
        var keys = args.Modifiers;
        var asks = _keys.HasFlag(DragDropModifiers.RightButton);
        var point = args.GetPosition(_area);
        if (asks && _area.XamlRoot?.ContentIslandEnvironment is { } environment)
            FileDrag.Activate(Win32Interop.GetWindowFromWindowId(environment.AppWindowId));
        DropChoices? choices = null;
        DroppedFiles? files = null;
        var deferral = args.GetDeferral();
        try
        {
            files = await CurrentDrag.ReadOnceAsync(args.DataView, this);
            choices = target.Folder is { } folder ? files?.ChoicesFor(folder, allowed, keys) : null;
            args.AcceptedOperation = choices is null ? DataPackageOperation.None : DataPackageOperation.Copy;
        }
        finally
        {
            End();
            deferral.Complete();
        }
        if (choices is not { } offered || files is null || target.Folder is not { } destination)
            return;
        var paths = files.Paths;
        if (!asks)
            _drop(offered.Default, paths, destination);
        else
            _area.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low,
                () => ShowDropMenu(offered, paths, destination, point));
    }

    /// <summary>The menu of a right-button drop, as File Explorer's: Copy here, Move here and Cancel, with the
    /// default in bold and focused, so Enter runs it. Escape and a click elsewhere close it.</summary>
    private void ShowDropMenu(DropChoices choices, IReadOnlyList<string> paths, string destination, Point point)
    {
        if (_area.XamlRoot is null)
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
        menu.ShowAt(_area, new FlyoutShowOptions { Position = point });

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

    private void Over(DragEventArgs args)
    {
        if (IsOwnDrag())
            return;
        args.Handled = true;
        _leftAt = null;
        _allowed = args.AllowedOperations;
        _keys = args.Modifiers;
        if (_scrolls && Rows() is { } rows)
        {
            _pointer = args.GetPosition(rows);
            // Start restarts a running timer's interval, and drag events come faster than its ticks.
            if (ScrollStep(_pointer.Y, rows.ActualHeight) == 0)
            {
                if (_restSince is null)
                    _timer.Stop();
            }
            else if (!_timer.IsEnabled)
                _timer.Start();
        }

        var target = _pointAt(args.OriginalSource as DependencyObject);
        if (Mark(target) is not { } kind || target.Folder is not { } folder)
        {
            args.AcceptedOperation = DataPackageOperation.None;
            return;
        }
        args.AcceptedOperation = kind == FileOperationKind.Move ? DataPackageOperation.Move : DataPackageOperation.Copy;
        args.DragUIOverride.Caption = kind == FileOperationKind.Move
            ? Strings.Format("panel", "drop_move", NameOf(folder))
            : Strings.Format("panel", "drop_copy", NameOf(folder));
        args.DragUIOverride.IsCaptionVisible = true;
        args.DragUIOverride.IsGlyphVisible = true;
    }

    /// <summary>Marks the folder a drop at <paramref name="target"/> goes into, and starts the rest on its element.</summary>
    /// <returns>What the drop does there; null when it does nothing.</returns>
    private FileOperationKind? Mark(DropPoint target)
    {
        RestOn(target.Element);
        if (target.Folder is not { } folder || CurrentDrag.Files?.KindFor(folder, _allowed, _keys) is not { } kind)
        {
            Hide();
            return null;
        }
        Highlight(target.Element);
        return kind;
    }

    private void RestOn(FrameworkElement? element)
    {
        if (_rest is null || ReferenceEquals(element, _restingOn))
            return;
        _restingOn = element;
        _restSince = element is null ? null : Environment.TickCount64;
        if (element is not null && !_timer.IsEnabled)
            _timer.Start();
    }

    /// <summary>Ends a drag that left without a drop, acts on the element the drag has rested on, and scrolls one
    /// step, then marks the folder the scroll brought under the resting pointer.</summary>
    private void OnTick()
    {
        var now = Environment.TickCount64;
        if (_leftAt is { } left)
        {
            if (now - left >= EndedAfterMilliseconds)
                End();
            return;
        }
        if (_restingOn is { } resting && _restSince is { } since && now - since >= RestMilliseconds)
        {
            _restSince = null;
            _rest?.Invoke(resting);
        }
        var rows = _scrolls ? Rows() : null;
        var step = rows is null ? 0 : ScrollStep(_pointer.Y, rows.ActualHeight);
        if (rows is null || step == 0)
        {
            if (_restSince is null)
                _timer.Stop();
            return;
        }
        ScrollBy(rows, step);
        _area.UpdateLayout();
        var point = rows.TransformToVisual(null).TransformPoint(_pointer);
        Mark(_pointAt(VisualTreeHelper.FindElementsInHostCoordinates(point, _area).FirstOrDefault()));
    }

    private void ScrollBy(ScrollViewer rows, double step)
    {
        // The table scrolls through its own method, which also lays out rows the host has only just supplied.
        if (_area is Table table)
            table.ScrollTo(table.VerticalOffset + step);
        else
            rows.ChangeView(null, rows.VerticalOffset + step, null, disableAnimation: true);
    }

    /// <summary>The area's row viewport, below a table's header. A template applied again makes a new one.</summary>
    private ScrollViewer? Rows() => _rows is { IsLoaded: true } ? _rows : _rows = VisualTree.Descendant<ScrollViewer>(_area);

    private void Highlight(FrameworkElement? element)
    {
        if (element is null)
        {
            _highlight.Margin = default;
            _highlight.Width = double.NaN;
            _highlight.Height = double.NaN;
            _highlight.HorizontalAlignment = HorizontalAlignment.Stretch;
            _highlight.VerticalAlignment = VerticalAlignment.Stretch;
        }
        else
        {
            // An element half scrolled out of the frame is marked only where it shows.
            var origin = element.TransformToVisual(_frame).TransformPoint(new Point(0, 0));
            var top = Math.Max(origin.Y, 0);
            var bottom = Math.Min(origin.Y + element.ActualHeight, _frame.ActualHeight);
            _highlight.Margin = new Thickness(Math.Max(origin.X, 0), top, 0, 0);
            _highlight.Width = Math.Max(Math.Min(element.ActualWidth, _frame.ActualWidth - Math.Max(origin.X, 0)), 0);
            _highlight.Height = Math.Max(bottom - top, 0);
            _highlight.HorizontalAlignment = HorizontalAlignment.Left;
            _highlight.VerticalAlignment = VerticalAlignment.Top;
        }
        _highlight.Visibility = Visibility.Visible;
    }

    /// <summary>A drag that passes from element to element leaves each and enters the next at once. A leave inside the
    /// area that no drag event follows is a drag that ended there without a drop: Escape, or a release where the drop
    /// does nothing.</summary>
    private void Leave(DragEventArgs args)
    {
        if (IsOwnDrag())
            return;
        Hide();
        _restingOn = null;
        _restSince = null;
        var point = args.GetPosition(_area);
        if (point.X > 0 && point.Y > 0 && point.X < _area.ActualWidth && point.Y < _area.ActualHeight)
        {
            _leftAt = Environment.TickCount64;
            if (!_timer.IsEnabled)
                _timer.Start();
            return;
        }
        End();
    }

    /// <summary>Stops the timer and lets go of the drag's files, so the source's data is not held after its drag.</summary>
    private void End()
    {
        _timer.Stop();
        Hide();
        _leftAt = null;
        _keys = default;
        _restingOn = null;
        _restSince = null;
        CurrentDrag.Release(this, _area.DispatcherQueue);
    }

    private void Hide() => _highlight.Visibility = Visibility.Collapsed;

    private static string NameOf(string folder) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder;

    /// <summary>
    /// The files of the drag over the window, read once however many targets the drag crosses, such as a tab and then
    /// that tab's listing. Window thread only; Windows runs one drag at a time.
    /// </summary>
    private static class CurrentDrag
    {
        private static DataPackageView? _view;
        private static Task<DroppedFiles?>? _reading;

        /// <summary>The target the drag is over; null once it has left them all.</summary>
        private static FolderDropTarget? _holder;

        /// <summary>The files once read; null while the read runs, and when the data holds no files.</summary>
        internal static DroppedFiles? Files { get; private set; }

        /// <summary>The read of the drag's files, which the drag's first target starts.</summary>
        internal static Task<DroppedFiles?> ReadOnceAsync(DataPackageView view, FolderDropTarget holder)
        {
            _holder = holder;
            if (!ReferenceEquals(view, _view) || _reading is null)
            {
                _view = view;
                Files = null;
                _reading = KeepAsync(view);
            }
            return _reading;
        }

        /// <returns>True while the drag that <paramref name="reading"/> reads is over <paramref name="target"/>.</returns>
        internal static bool IsOver(FolderDropTarget target, Task<DroppedFiles?> reading) =>
            ReferenceEquals(target, _holder) && ReferenceEquals(reading, _reading);

        private static async Task<DroppedFiles?> KeepAsync(DataPackageView view)
        {
            var files = await ReadAsync(view);
            // A read that ends after its drag has gone must not give its files to the next drag.
            if (ReferenceEquals(view, _view))
                Files = files;
            return files;
        }

        /// <summary>The target that a drag leaves for another hears the next target's DragEnter in the same pointer
        /// move, so the files are let go only after it, when no target took them.</summary>
        internal static void Release(FolderDropTarget holder, DispatcherQueue queue)
        {
            if (!ReferenceEquals(holder, _holder))
                return;
            _holder = null;
            if (!queue.TryEnqueue(DispatcherQueuePriority.Low, Forget))
                Forget();
        }

        private static void Forget()
        {
            if (_holder is not null)
                return;
            _view = null;
            _reading = null;
            Files = null;
        }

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
}

/// <summary>What lies under the pointer of a drag over a drop target.</summary>
/// <param name="Folder">The folder a drop there goes into; null when a drop there does nothing.</param>
/// <param name="Element">The element that marks the folder and that a rest acts on; null marks the whole frame.</param>
internal readonly record struct DropPoint(string? Folder, FrameworkElement? Element);
