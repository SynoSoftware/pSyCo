using Microsoft.UI.Windowing;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>
/// The window's presence in Windows when it is not in front: the notification icon that keeps pSyCo running after
/// the window closes, the shortcuts that show it from any program, and the start at sign-in.
/// </summary>
public sealed partial class MainWindow
{
    private readonly NotificationIcon _notificationIcon;
    private readonly GlobalShortcuts _globalShortcuts;
    private bool _isShowingRunningNotice;

    private void ObservePresence()
    {
        _notificationIcon.Selected += () => Post(BringForward);
        _globalShortcuts.Pressed += shortcut => Post(() => ShowFromAnywhere(shortcut switch
        {
            GlobalShortcut.ShowCommander => CommandId.ShowCommander,
            _ => CommandId.ShowSearch
        }));
        _warnings.Arrived += warning =>
        {
            if (!IsSeen())
                _ = Work.ObserveAsync(NotifyAsync(warning));
        };
        _statusBar.WorkChanged += (unfinished, status) => _notificationIcon.SetTip(NotificationTip.For(unfinished, status));
    }

    /// <summary>Whether the window is on the screen, not in the notification area or minimized.</summary>
    private bool IsSeen() =>
        AppWindow.IsVisible && AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    /// <summary>Gives the presence settings to their owners: the notification icon and the shortcuts.</summary>
    private void ApplyPresence(Preferences preferences)
    {
        _globalShortcuts.Set(GlobalShortcut.ShowCommander, preferences.ShowCommanderShortcut);
        _globalShortcuts.Set(GlobalShortcut.ShowSearch, preferences.ShowSearchShortcut);
        if (preferences.KeepRunning)
            _notificationIcon.Show();
        else
            _notificationIcon.Remove();
    }

    // Windows calls these from inside the window procedure; the window changes its pages after that call returns.
    private void Post(Action action) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_isClosing)
            action();
    });

    // Built each time the person opens the menu, so it is in the language the window shows.
    private IReadOnlyList<NotificationMenuItem> NotificationMenu() =>
    [
        new(MenuText(GlobalShortcutRow.LabelOf(GlobalShortcut.ShowCommander), _preferences.Current.ShowCommanderShortcut),
            () => Post(() => ShowFromAnywhere(CommandId.ShowCommander))),
        new(MenuText(GlobalShortcutRow.LabelOf(GlobalShortcut.ShowSearch), _preferences.Current.ShowSearchShortcut),
            () => Post(() => ShowFromAnywhere(CommandId.ShowSearch))),
        new(Strings.Caption(CommandId.ShowOperations), () => Post(() => ShowFromAnywhere(CommandId.ShowOperations))),
        new(null, null),
        new(Strings.Caption(CommandId.Exit), () => Post(RequestExit)),
    ];

    private static string MenuText(string caption, Shortcut? key) => key is { } shortcut ? $"{caption}\t{Strings.ShortcutText(shortcut)}" : caption;

    /// <summary>Shows the window on a page from the notification area or from behind other windows, with the page's own command.</summary>
    private void ShowFromAnywhere(CommandId page)
    {
        BringForward();
        // An open dialog keeps its page, as the window's own keys do.
        if (_dialogs.IsOpen)
            return;
        var command = CommandFor(page);
        if (command.CanExecute(null))
            command.Execute(null);
    }

    /// <summary>Shows the window as the person left it, also when it is hidden in the notification area or minimized.</summary>
    private void BringForward()
    {
        if (_isClosing)
            return;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            if (_isMaximizedAtFirstShow)
            {
                _isMaximizedAtFirstShow = false;
                presenter.Maximize();
            }
            else if (presenter.State == OverlappedPresenterState.Minimized)
                presenter.Restore();
        }
        if (!AppWindow.IsVisible)
            AppWindow.Show();
        _model.SetInNotificationArea(false);
        Activate();
    }

    /// <summary>
    /// A start at sign-in leaves a running window as it is. The first window stays hidden in the notification area,
    /// or starts minimized when pSyCo does not keep running there.
    /// </summary>
    private void StartSignedIn()
    {
        if (AppWindow.IsVisible || _preferences.Current.KeepRunning)
            return;
        // A window shown minimized has had its first show; restoring it gives its restored size.
        _isMaximizedAtFirstShow = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.Minimize();
    }

    /// <summary>Closing the window hides it when pSyCo keeps running in the notification area; otherwise it is Exit.</summary>
    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        if (!_preferences.Current.KeepRunning)
        {
            RequestExit();
            return;
        }
        AppWindow.Hide();
        _model.SetInNotificationArea(true);
        if (!_preferences.Current.HasShownRunningNotice && !_isShowingRunningNotice)
            _ = Work.ObserveAsync(ShowRunningNoticeAsync());
    }

    /// <summary>
    /// The first time Close hides the window, a Windows notification says that pSyCo still runs and how to end it.
    /// It shows once per installation: the settings file remembers it once Explorer took it.
    /// </summary>
    private async Task ShowRunningNoticeAsync()
    {
        _isShowingRunningNotice = true;
        try
        {
            if (!await _notificationIcon.ShowNoticeAsync(Strings.Get("presence", "notice_title"),
                    Strings.Get("presence", "notice_text")) ||
                _isClosing)
                return;
            await _preferences.UpdateAsync(current => current with { HasShownRunningNotice = true });
        }
        finally
        {
            _isShowingRunningNotice = false;
        }
    }

    /// <summary>
    /// Shows a warning as a Windows notification while nobody can see the window. A click goes to what it is about, or only
    /// shows the window with its warning bar when more than one notification was shown.
    /// </summary>
    private async Task NotifyAsync(WriteWarning warning)
    {
        if (await _notificationIcon.ShowNoticeAsync(warning.Title, warning.Message, () => Post(() =>
            {
                BringForward();
                if (warning.Action is not null)
                    ShowWarning(warning);
            })) && !_isClosing)
            _warnings.Remember(warning);
    }

    /// <summary>Goes to what a warning is about: the drive's most written files in Search, or the entry in the active panel.</summary>
    private void ShowWarning(WriteWarning warning)
    {
        // An open dialog keeps its page, as the window's own keys do.
        if (_isClosing || _dialogs.IsOpen)
            return;
        _warnings.Dismiss(warning);
        Apply(new StartRequest(null, warning.Action, []));
    }

    /// <summary>Releases the shortcuts and removes the icon; Exit waits for the removal, so no icon outlives the process.</summary>
    private Task ClosePresenceAsync()
    {
        _globalShortcuts.Dispose();
        _programSwitch.Dispose();
        return _notificationIcon.CloseAsync();
    }
}
