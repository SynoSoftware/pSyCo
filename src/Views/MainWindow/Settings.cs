using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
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

    /// <summary>Gives the saved settings to their owners: the language, the window's theme, the commands' keys, the engine's limits, the window's presence in Windows, Search's box and row menu, and Select by mask.</summary>
    private void ApplyPreferences()
    {
        var preferences = _preferences.Current;
        Strings.Apply(preferences.Language);
        ShowLanguageChoice();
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
        ApplyListFormats(preferences);
        ApplyKeyBar();
        FileIcons.SetShown(preferences.ShowIcons);
        ApplyUpdateSetting(preferences);
        Search.SearchesAsYouType = preferences.SearchAsYouType;
        SearchPage.SelectsQueryOnClick = preferences.SelectQueryOnClick;
        SearchPage.RowMenuChoices = preferences.SearchMenu;
        if (Search.ListsEverythingWhenEmpty != preferences.ShowEverythingWhenEmpty)
        {
            Search.ListsEverythingWhenEmpty = preferences.ShowEverythingWhenEmpty;
            if (_searchModel is { } search)
                _ = Work.ObserveAsync(search.ApplyEmptyBoxAsync());
        }
        Tab.MaskSelectsFolders = preferences.MaskSelectsFolders;
    }

    /// <summary>The language of the relative dates' words on screen; null while the lists show no relative dates.</summary>
    private string? _relativeDatesLanguage;

    /// <summary>
    /// Once a minute while the lists show relative dates: applies the list formats again, so their words follow the local
    /// day, and rewords the narrow date cells' "5 min ago". The other formats' short texts do not change with the clock.
    /// </summary>
    private DispatcherQueueTimer? _dayTimer;

    /// <summary>
    /// The panels and Search show a changed format at once, and relative dates a changed day or language.
    /// Synchronize folders and Multi-Rename show it in their next list.
    /// </summary>
    private void ApplyListFormats(Preferences preferences)
    {
        var relative = preferences.DateFormat == DateFormat.Relative;
        var today = relative ? DateOnly.FromDateTime(DateTime.Now) : default;
        var language = relative ? Strings.Language : null;
        if (ListFormats.Sizes == preferences.SizeFormat && ListFormats.Dates == preferences.DateFormat &&
            ListFormats.Today == today && _relativeDatesLanguage == language)
            return;
        ListFormats.Sizes = preferences.SizeFormat;
        ListFormats.Dates = preferences.DateFormat;
        ListFormats.Today = today;
        _relativeDatesLanguage = language;
        if (relative)
        {
            _dayTimer ??= CreateDayTimer();
            _dayTimer.Start();
        }
        else
            _dayTimer?.Stop();
        foreach (var side in new[] { Side.Left, Side.Right })
        {
            foreach (var tab in _model.Commander.Tabs(side).All)
            {
                foreach (var row in tab.Rows)
                    row.PublishFormats();
            }
        }
        if (_searchModel is { } search)
        {
            foreach (var row in search.Rows)
                row.PublishFormats();
        }
    }

    private DispatcherQueueTimer CreateDayTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMinutes(1);
        timer.Tick += (sender, args) =>
        {
            if (_isClosing)
                return;
            ApplyListFormats(_preferences.Current);
            DateCell.Reword();
        };
        return timer;
    }

    /// <summary>The View menu's key bar item, which changes the setting, as the theme button does.</summary>
    private ToggleMenuFlyoutItem? _keyBarItem;

    private ToggleMenuFlyoutItem KeyBarItem()
    {
        var item = new ToggleMenuFlyoutItem { Text = Strings.Get("menu", "key_bar"), IsChecked = _preferences.Current.ShowKeyBar };
        item.Click += (sender, args) => _ = Work.ObserveAsync(ShowKeyBarAsync(item.IsChecked));
        _keyBarItem = item;
        return item;
    }

    private async Task ShowKeyBarAsync(bool shown)
    {
        await _settings.KeyBar.Submit(shown);
        // A save that failed keeps the setting, so the menu item shows it again.
        ApplyKeyBar();
    }

    /// <summary>The setting hides the key bar on the Commander page only; the other pages keep their page key in it.</summary>
    private void ApplyKeyBar()
    {
        var shown = _preferences.Current.ShowKeyBar;
        KeyBar.Visibility = shown || _model.Page != PageId.Commander ? Visibility.Visible : Visibility.Collapsed;
        if (_keyBarItem is { } item)
            item.IsChecked = shown;
    }

    private async Task ApplyLimitsAsync(Preferences preferences)
    {
        var engine = (await _opening).Operations;
        engine.SetPerDevice(OperationLane.Transfers, preferences.TransfersPerDevice);
        engine.SetPerDevice(OperationLane.Deletes, preferences.DeletesPerDevice);
    }

    /// <summary>The language of the Settings page's labels; null before the page first shows.</summary>
    private string? _settingsLanguage;

    /// <summary>
    /// Shows or hides the Settings page, which is created when it first shows. Leaving it saves a value still being
    /// typed. The page takes a changed language when it shows again, because building its rows again while it shows
    /// would take the focus from the list the person just chose the language in.
    /// </summary>
    private void ShowSettingsPage(bool shown)
    {
        if (shown && _settingsLanguage != Strings.Language)
        {
            var created = _settingsView ?? new SettingsView();
            created.Configure(_settings.Build(), _settings.Tasks);
            _settingsLanguage = Strings.Language;
            if (_settingsView is null)
                PageHost.Children.Add(_settingsView = created);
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
