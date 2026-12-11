using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace Syno.SyCo.Views;

/// <summary>
/// A panel's listing as a drop target. Files from File Explorer, another program or a drag of pSyCo's own
/// rows go into the folder row under the pointer, else into the panel's folder. The drop returns as soon as
/// the paths are known; the copy or move runs as a paste's does.
/// </summary>
internal sealed class FolderDropTarget
{
    private readonly Tab _tab;
    private readonly Table _listing;
    private readonly FrameworkElement _frame;
    private readonly FrameworkElement _highlight;
    private readonly Action<FileOperationKind, IReadOnlyList<string>, string> _drop;

    /// <summary>The drag whose files <see cref="_reading"/> reads. A drag that reaches a row raises
    /// DragEnter again, so its files are read only once.</summary>
    private DataPackageView? _view;
    private Task<DroppedFiles?>? _reading;

    /// <summary>What <see cref="_reading"/> found; null while it runs.</summary>
    private DroppedFiles? _files;

    private FolderDropTarget(Tab tab, Table listing, FrameworkElement frame, FrameworkElement highlight,
        Action<FileOperationKind, IReadOnlyList<string>, string> drop)
    {
        _tab = tab;
        _listing = listing;
        _frame = frame;
        _highlight = highlight;
        _drop = drop;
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

    /// <summary>The drop does what the pointer showed. The source hears Copy even for a move, because
    /// pSyCo moves the files itself, and a source that hears Move may delete its originals as well.</summary>
    private async Task DropAsync(DragEventArgs args)
    {
        args.Handled = true;
        Hide();
        var target = TargetAt(args.OriginalSource);
        var allowed = args.AllowedOperations;
        var keys = args.Modifiers;
        FileOperationKind? kind = null;
        DroppedFiles? files = null;
        var deferral = args.GetDeferral();
        try
        {
            if (!ReferenceEquals(args.DataView, _view) || _reading is null)
                _reading = ReadAsync(args.DataView);
            files = await _reading;
            kind = target is { } folder ? files?.KindFor(folder.Path, allowed, keys) : null;
            args.AcceptedOperation = kind is null ? DataPackageOperation.None : DataPackageOperation.Copy;
        }
        finally
        {
            _view = null;
            _reading = null;
            _files = null;
            deferral.Complete();
        }
        if (kind is { } chosen && files is not null && target is { } destination)
            _drop(chosen, files.Paths, destination.Path);
    }

    private void Show(DragEventArgs args)
    {
        args.Handled = true;
        var target = TargetAt(args.OriginalSource);
        if (target is not { } folder || _files?.KindFor(folder.Path, args.AllowedOperations, args.Modifiers) is not { } kind)
        {
            args.AcceptedOperation = DataPackageOperation.None;
            Hide();
            return;
        }

        args.AcceptedOperation = kind == FileOperationKind.Move ? DataPackageOperation.Move : DataPackageOperation.Copy;
        args.DragUIOverride.Caption = kind == FileOperationKind.Move
            ? Strings.Format("panel", "drop_move", NameOf(folder.Path))
            : Strings.Format("panel", "drop_copy", NameOf(folder.Path));
        args.DragUIOverride.IsCaptionVisible = true;
        args.DragUIOverride.IsGlyphVisible = true;
        Highlight(folder.Row);
    }

    /// <summary>The folder a drop at <paramref name="source"/> goes into: the folder row under the pointer,
    /// else the panel's folder.</summary>
    private (string Path, FrameworkElement? Row)? TargetAt(object source)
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

    /// <summary>A drag that passes from row to row leaves each row. Only a drag that leaves the listing lets
    /// go of its files, so the source's data is not held long after its drag.</summary>
    private void Leave(DragEventArgs args)
    {
        Hide();
        var point = args.GetPosition(_listing);
        if (point.X > 0 && point.Y > 0 && point.X < _listing.ActualWidth && point.Y < _listing.ActualHeight)
            return;
        _view = null;
        _reading = null;
        _files = null;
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
