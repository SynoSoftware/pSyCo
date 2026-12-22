using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Windows.Graphics;

namespace Syno.SyCo.Views;

public sealed partial class MainWindow
{
    private RectInt32? _restoredBounds;
    private OverlappedPresenterState _placementState = OverlappedPresenterState.Restored;
    private bool _isClosing;
    private bool _isAskingExit;
    private bool _isMaximizedAtFirstShow;

    // In logical pixels, as the person sees them at any display scale.
    private const int SmallestWidth = 600;
    private const int SmallestHeight = 400;

    // The most work with tabs and favorites that a crash can lose.
    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(10);

    private void LimitSize(double scale)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
            return;
        presenter.PreferredMinimumWidth = (int)(SmallestWidth * scale);
        presenter.PreferredMinimumHeight = (int)(SmallestHeight * scale);
    }

    private void RestorePlacement(WindowPlacement? saved)
    {
        var display = saved is null
            ? DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest)
            : DisplayArea.GetFromRect(new RectInt32(saved.X, saved.Y, saved.Width, saved.Height),
                DisplayAreaFallback.Nearest);
        if (display is not null)
        {
            // The work area is in desktop coordinates, as a window's position is.
            var work = display.WorkArea;
            var left = work.X;
            var top = work.Y;
            var width = Math.Min(Math.Max(saved?.Width ?? 1100, SmallestWidth), work.Width);
            var height = Math.Min(Math.Max(saved?.Height ?? 680, SmallestHeight), work.Height);
            var x = Math.Clamp(saved?.X ?? left + (work.Width - width) / 2, left, left + work.Width - width);
            var y = Math.Clamp(saved?.Y ?? top + (work.Height - height) / 2, top, top + work.Height - height);
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }

        RememberPlacement();
        // Maximizing shows the window, and a start at sign-in can stay in the notification area, so the window
        // maximizes when it first shows.
        if (saved?.Maximized == true)
        {
            _isMaximizedAtFirstShow = true;
            _placementState = OverlappedPresenterState.Maximized;
        }
    }

    private void OnWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_isClosing)
            return;

        // The window can have come from the notification area or back from minimized.
        _warnings.NoteSeen();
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

    private void RequestExit()
    {
        if (!_isClosing && !_isAskingExit)
            _ = Work.ObserveAsync(ExitAsync());
    }

    /// <summary>Exits at once when no operation runs. Otherwise the person first confirms what Exit stops.</summary>
    private async Task ExitAsync()
    {
        _isAskingExit = true;
        try
        {
            // A Compare window with unsaved text asks first; Cancel there keeps pSyCo running.
            if (!await CompareWindow.SettleAllChangesAsync())
                return;
            var unfinished = await _operations.ReadExitAsync();
            if (!unfinished.IsEmpty)
            {
                // Exit from the notification icon's menu asks in a window that may be hidden.
                BringForward();
                // The Exit question takes the place of an open dialog, whose draft is dropped as Cancel drops it.
                _dialogs.Dismiss();
                if (!await _dialogs.ConfirmExitAsync(unfinished))
                    return;
            }
        }
        finally
        {
            _isAskingExit = false;
        }

        Exit();
    }

    private void Exit()
    {
        if (_isClosing)
            return;

        _isClosing = true;
        _dailyUpdates.Close();
        _warnings.Close();
        _model.Commands.ShortcutsChanged -= RefreshShortcuts;
        _preferences.Changed -= ApplyPreferences;
        Strings.Changed -= ApplyText;
        _commander.CancelFolderReads();
        if (_searchModel is { } search)
            _ = Work.ObserveAsync(search.CloseAsync());
        if (_renamePage is { } rename)
            _ = Work.ObserveAsync(rename.Model.CloseAsync());
        _synchronize?.Close();
        ViewerWindow.CloseAll();
        CompareWindow.CloseAll();
        ChecksumWindow.CloseAll();
        _dialogs.Close();
#if DEBUG
        _dispatcherWatch.Cancel();
        _dispatcherWatch.Dispose();
#endif
        AppWindow.Closing -= OnClosing;
        AppWindow.Changed -= OnWindowChanged;
        if (Root.XamlRoot is { } xaml)
            xaml.Changed -= OnRootChanged;

        // The Viewers closed above, so the state holds the place of the last one that closed.
        var state = CaptureState();
        AppWindow.Hide();
        _ = FinishExitAsync(state);
    }

    private ViewState CaptureState() => _model.Commander.Save(new ViewState
    {
        Placement = _restoredBounds is { } bounds ? new WindowPlacement
        {
            X = bounds.X,
            Y = bounds.Y,
            Width = bounds.Width,
            Height = bounds.Height,
            Maximized = _placementState == OverlappedPresenterState.Maximized
        } : null,
        ViewerPlacement = ViewerWindow.Placement,
        RecentCommands = _titleSearch.Recent,
        Splitter = _commander.Splitter,
        SearchInspector = _model.SearchInspector,
        Compare = ViewModels.CompareDocument.Choices,
        SearchFilterPane = _searchModel?.SavedFilterPane ?? _searchFilterPane
    });

    /// <summary>
    /// Saves the view state at intervals while the window is active and once when it stops being active. A crash, a
    /// killed process and the end of the Windows session run no Exit, so what was saved here is what the next start
    /// opens with.
    /// </summary>
    private void SaveStateWhileActive()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = SaveInterval;
        timer.Tick += (_, _) => SaveState();
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
            {
                timer.Start();
                return;
            }
            timer.Stop();
            SaveState();
        };
    }

    private void SaveState()
    {
        if (!_isClosing)
            _ = Work.ObserveAsync(_store.SaveAsync(CaptureState()));
    }

    private async Task FinishExitAsync(ViewState state)
    {
        // Operations stop while the state is saved. Each has its own 10 second limit, so Exit never hangs.
        var stopping = _operations.CloseAsync();
        try
        {
            await Task.WhenAll(_store.SaveAsync(state), CloseSettingsAsync(), ClosePresenceAsync()).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException)
        {
            Trace.TraceWarning("Unable to save the window state: {0}", error);
        }

        try
        {
            await stopping;
        }
        finally
        {
            Close();
        }
    }
}
