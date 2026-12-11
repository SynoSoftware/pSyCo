using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;
using SettingsView = Syno.Settings.View;

namespace Syno.SyCo.Views;

public sealed partial class MainWindow
{
    private readonly PreferencesFile _preferences;
    private readonly Task<OpenedFileOperations> _opening;
    private readonly SettingsCatalog _settings;
    private SettingsView? _settingsView;

    /// <summary>Gives the saved settings to their owners: the window's theme, the commands' keys, the engine's limits and the window's presence in Windows.</summary>
    private void ApplyPreferences()
    {
        var preferences = _preferences.Current;
        Root.RequestedTheme = preferences.Theme switch
        {
            Theme.Light => ElementTheme.Light,
            Theme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        if (!ReferenceEquals(_model.Commands.Changes, preferences.Shortcuts))
            _model.Commands.SetShortcuts(preferences.Shortcuts);
        _ = Work.ObserveAsync(ApplyLimitsAsync(preferences));
        ApplyPresence(preferences);
    }

    private async Task ApplyLimitsAsync(Preferences preferences)
    {
        var engine = (await _opening).Operations;
        engine.SetPerDevice(OperationLane.Transfers, preferences.TransfersPerDevice);
        engine.SetPerDevice(OperationLane.Deletes, preferences.DeletesPerDevice);
    }

    /// <summary>Shows or hides the Settings page, which is created when it first shows. Leaving it saves a value still being typed.</summary>
    private void ShowSettingsPage(bool shown)
    {
        if (shown && _settingsView is null)
        {
            _settingsView = new SettingsView();
            _settingsView.Configure(_settings.Catalog, _settings.Tasks);
            PageHost.Children.Add(_settingsView);
        }
        _indexHealth.SetViewing(IndexViewer.SettingsPage, shown);
        if (_settingsView is not { } view)
            return;
        view.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (!shown)
            _ = Work.ObserveAsync(view.PrepareClose());
    }

    private bool FocusSettings() => _settingsView is { IsLoaded: true } view &&
        FocusManager.FindFirstFocusableElement(view) is UIElement first && first.Focus(FocusState.Programmatic);

    /// <summary>Saves a value still being typed on the Settings page and waits for the saves of its values.</summary>
    private Task CloseSettingsAsync() => _settingsView?.PrepareClose() ?? Task.CompletedTask;
}
