using System.Diagnostics;
using Microsoft.UI.Windowing;
using Syno.SynapseCommander.Models;
using Windows.Graphics;

namespace Syno.SynapseCommander.Views;

public sealed partial class MainWindow
{
    private RectInt32? _restoredBounds;
    private OverlappedPresenterState _placementState = OverlappedPresenterState.Restored;
    private bool _isClosing;

    private void RestorePlacement(WindowPlacement? saved)
    {
        var display = saved is null
            ? DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest)
            : DisplayArea.GetFromRect(new RectInt32(saved.X, saved.Y, saved.Width, saved.Height),
                DisplayAreaFallback.Nearest);
        if (display is not null)
        {
            var outer = display.OuterBounds;
            var work = display.WorkArea;
            var left = outer.X + work.X;
            var top = outer.Y + work.Y;
            var width = Math.Min(Math.Max(saved?.Width ?? 1100, 640), work.Width);
            var height = Math.Min(Math.Max(saved?.Height ?? 680, 420), work.Height);
            var x = Math.Clamp(saved?.X ?? left + (work.Width - width) / 2, left, left + work.Width - width);
            var y = Math.Clamp(saved?.Y ?? top + (work.Height - height) / 2, top, top + work.Height - height);
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }

        RememberPlacement();
        if (saved?.Maximized == true && AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.Maximize();
    }

    private void OnWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_isClosing)
            return;

        if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)
            RememberPlacement();
        if (args.DidSizeChange || args.DidPresenterChange)
            QueueCaptionUpdate();
    }

    private void RememberPlacement()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter ||
            presenter.State == OverlappedPresenterState.Minimized)
            return;

        _placementState = presenter.State;
        if (_placementState != OverlappedPresenterState.Restored)
            return;

        var position = AppWindow.Position;
        var size = AppWindow.Size;
        _restoredBounds = new RectInt32(position.X, position.Y, size.Width, size.Height);
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        RequestExit();
    }

    private void RequestExit()
    {
        if (_isClosing)
            return;

        _isClosing = true;
        _model.Commands.ShortcutsChanged -= RefreshShortcuts;
        _commander.CancelFolderReads();
        _dialogs.Close();
#if DEBUG
        _dispatcherWatch.Cancel();
        _dispatcherWatch.Dispose();
#endif
        AppWindow.Closing -= OnClosing;
        AppWindow.Changed -= OnWindowChanged;
        if (Root.XamlRoot is { } xaml)
            xaml.Changed -= OnRootChanged;

        var commander = _model.Commander;
        var state = new ViewState
        {
            Placement = _restoredBounds is { } bounds ? new WindowPlacement
            {
                X = bounds.X,
                Y = bounds.Y,
                Width = bounds.Width,
                Height = bounds.Height,
                Maximized = _placementState == OverlappedPresenterState.Maximized
            } : null,
            ActiveSide = commander.ActiveSide,
            LeftFolder = commander.LeftFolder,
            RightFolder = commander.RightFolder,
            LeftRecent = commander.Left.Recent,
            RightRecent = commander.Right.Recent,
            Favorites = commander.Favorites,
            ShowHiddenFiles = commander.ShowHiddenFiles,
            Splitter = _commander.Splitter
        };
        AppWindow.Hide();
        _ = FinishExitAsync(state);
    }

    private async Task FinishExitAsync(ViewState state)
    {
        try
        {
            await _store.SaveAsync(state).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException)
        {
            Trace.TraceWarning("Unable to save the window state: {0}", error);
        }
        finally
        {
            Close();
        }
    }
}
