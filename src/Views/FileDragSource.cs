using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Syno.SyCo.Services.Desktop;
using Syno.TableView;
using Windows.Foundation;

namespace Syno.SyCo.Views;

/// <summary>
/// Starts a file drag from a table's rows, as File Explorer does: a mouse or pen press on a row that
/// moves past the Windows drag distance drags the files that the rows' commands act on. A press beside
/// the rows still draws the table's selection rectangle. The right button drags too, so the target can
/// ask what to do; a right-button drag from a row outside the selection selects that row first, as the
/// table's right-click does.
/// </summary>
/// <remarks>
/// The table has no drag of its rows to other programs, only its reorder. A press it cannot reorder
/// becomes its selection rectangle at the drag distance, so the rectangle is withheld while a press on
/// a row lasts.
/// </remarks>
internal sealed class FileDragSource
{
    private readonly Table _table;
    private readonly Func<object, IReadOnlyList<string>> _pathsFor;
    private uint? _pointer;
    private Point _origin;
    private object? _row;
    private bool _isRightButton;
    private bool _wasMarqueeEnabled;

    private FileDragSource(Table table, Func<object, IReadOnlyList<string>> pathsFor)
    {
        _table = table;
        _pathsFor = pathsFor;
    }

    /// <param name="pathsFor">The paths to drag when the press began on this row's item; empty drags nothing.</param>
    internal static void Attach(Table table, Func<object, IReadOnlyList<string>> pathsFor)
    {
        var source = new FileDragSource(table, pathsFor);
        // The table marks pointer input handled, so each handler also takes handled events.
        table.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(source.OnPressed), true);
        table.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(source.OnMoved), true);
        table.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(source.OnEnded), true);
        table.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(source.OnEnded), true);
    }

    private void OnPressed(object sender, PointerRoutedEventArgs args)
    {
        End();
        var point = args.GetCurrentPoint(_table);
        var buttons = point.Properties;
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Touch ||
            buttons.IsLeftButtonPressed == buttons.IsRightButtonPressed || RowAt(args.OriginalSource) is not { } row)
            return;

        _pointer = args.Pointer.PointerId;
        _origin = point.Position;
        _row = row;
        _isRightButton = buttons.IsRightButtonPressed;
        _wasMarqueeEnabled = _table.IsMarqueeEnabled;
        _table.IsMarqueeEnabled = false;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerId != _pointer || _row is not { } row)
            return;
        var point = args.GetCurrentPoint(_table);
        if (!(_isRightButton ? point.Properties.IsRightButtonPressed : point.Properties.IsLeftButtonPressed))
        {
            End();
            return;
        }
        if (Math.Abs(point.Position.X - _origin.X) < FileDrag.Width && Math.Abs(point.Position.Y - _origin.Y) < FileDrag.Height)
            return;

        _pointer = null;
        _row = null;
        if (_isRightButton && !_table.Selection.Items.Contains(row))
            _table.Selection = new Selection([row], row);
        var paths = _pathsFor(row);
        if (paths.Count == 0 || _table.XamlRoot?.ContentIslandEnvironment is not { } environment)
        {
            End();
            return;
        }
        var window = Win32Interop.GetWindowFromWindowId(environment.AppWindowId);
        // Windows runs the drag in a loop of its own, which starts after this input event has returned.
        // The rectangle stays withheld until the drag ends, so the press cannot become one meanwhile.
        if (!_table.DispatcherQueue.TryEnqueue(() =>
            {
                var error = FileDrag.Start(window, paths);
                if (error != 0)
                    Trace.TraceWarning("The file drag failed with 0x{0:X8}.", error);
                End();
            }))
            End();
    }

    private void OnEnded(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerId == _pointer)
            End();
    }

    /// <summary>Gives the table its rectangle back.</summary>
    private void End()
    {
        _pointer = null;
        _row = null;
        if (!_table.IsMarqueeEnabled && _wasMarqueeEnabled)
            _table.IsMarqueeEnabled = true;
        _wasMarqueeEnabled = false;
    }

    private object? RowAt(object source)
    {
        for (var node = source as DependencyObject; node is not null && !ReferenceEquals(node, _table);
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is Syno.TableView.Body.Row { DataContext: { } item })
                return item;
        }
        return null;
    }
}
