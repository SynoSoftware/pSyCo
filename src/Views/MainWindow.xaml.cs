using System.ComponentModel;
using Kit.Controls;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Syno.Files;
using Syno.Index;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;
using Windows.System;

namespace Syno.SyCo.Views;

public sealed partial class MainWindow : Window
{
    private readonly MainViewModel _model;
    private readonly ViewStateFile _store;
    private readonly CommanderPage _commander;
    // The key bar's commands, in the order of its buttons.
    private static readonly CommandId[] KeyBarOrder =
        [CommandId.Rename, CommandId.View, CommandId.Copy, CommandId.Move, CommandId.NewFolder, CommandId.Delete];

    private readonly Dialogs _dialogs;
    private readonly Operations _operations;
    private readonly Problems _problems;
    // How long the person gives no input before the window opens Not done by itself.
    private const int QuietMilliseconds = 2000;
    // When the person last pressed a key, pressed or moved the pointer, or turned the wheel in the window, in
    // milliseconds of Environment.TickCount64.
    private long _lastInput;
    // Runs while Not done waits for the moment to open.
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _notDoneTimer;
    private readonly PanelClipboard _clipboard;
    private readonly StatusBar _statusBar;
    private readonly WriteWarnings _warnings;
    private readonly WorkStatus _status;
    private readonly TaskbarButton _taskbar;
    private readonly ProgramSwitch _programSwitch;
    private readonly ActionButton[] _commanderKeys;
    private readonly IndexClient _index;
    private readonly IndexHealth _indexHealth;
    private SearchPage? _search;
    private Search? _searchModel;
    // The Search filter pane as the last run kept it, saved again unchanged when the Search page never opens.
    private readonly SearchFilterPane _searchFilterPane;
    private OperationsPage? _operationsPage;
    private RenamePage? _renamePage;
    private readonly RenameRulesFile _renameRules;
    private SynchronizeWindow? _synchronize;
    private Control? _commanderFocus;

    internal MainWindow(ViewStateFile store, ViewState state, PreferencesFile preferences, IndexClient index,
        Task<OpenedFileOperations> opening, string viewFolder, SignInStart signIn, RenameRulesFile renameRules)
    {
        _store = store;
        _renameRules = renameRules;
        _index = index;
        _searchFilterPane = state.SearchFilterPane;
        _preferences = preferences;
        _dailyUpdates = new DailyUpdateCheck(_updates, preferences);
        _opening = opening;
        InitializeComponent();
        _commanderKeys = [RenameKey, ViewKey, CopyKey, MoveKey, NewFolderKey, DeleteKey];

        _dialogs = new Dialogs(Root)
        {
            DefaultPolicy = () => preferences.Current.ExistingFiles,
            DefaultVerify = () => preferences.Current.VerifyCopies,
        };
        var commander = new Commander(state, new Engine(new Folders(index), new FileSearch(index))
        {
            ViewFolder = viewFolder,
            RequestPassword = _dialogs.RequestPasswordAsync,
        });
        _operations = new Operations(commander, opening, _dialogs.ConfirmDeleteAsync, ShowNoticeAsync,
            _dialogs.ConfirmTransferAsync)
        {
            ArchiveQuestions = new(_dialogs.ConfirmUnpackAsync, _dialogs.ConfirmPackAsync, _dialogs.RequestPasswordAsync),
            ShowUnlock = _dialogs.ShowUnlockAsync,
        };
        commander.ObserveOperations(_operations);
        commander.RequestFavorites = _dialogs.EditFavoritesAsync;
        _clipboard = new PanelClipboard(commander, _operations, ShowNoticeAsync);
        var shell = new PanelShell(commander, ShowNoticeAsync, () => preferences.Current.Editor, () => preferences.Current.Viewer);
        _model = new MainViewModel(RequestExit, commander, ShowFolderMenu, _dialogs.EditNameAsync,
            _operations.DeleteAsync, _operations.TransferAsync, EditPath, new CommandActions
            {
                Clipboard = _clipboard,
                Shell = shell,
                RequestMask = _dialogs.EditMaskAsync,
                RequestFilterMask = _dialogs.EditFilterMaskAsync,
                View = (files, index) => ViewerWindow.Open(files, index, this),
                MultiRename = OpenMultiRenameAsync,
                SynchronizeFolders = ShowSynchronize,
                CompareByContent = CompareByContentAsync,
                RequestFindText = _dialogs.EditFindTextAsync,
                Listing = new PanelListing(commander, ShowNoticeAsync, PickListingFileAsync),
                ShowSearchSyntax = _dialogs.ShowSearchSyntaxAsync,
                ShowAbout = _dialogs.ShowAboutAsync,
                CheckForUpdates = CheckForUpdatesAsync,
                ChangeAttributes = tab => _operations.ChangeAttributesAsync(tab, _dialogs.EditAttributesAsync),
                Unlock = _operations.UnlockAsync,
                CreateChecksums = tab => _operations.CreateChecksumsAsync(tab, _dialogs.EditChecksumsAsync),
                VerifyChecksums = tab => _operations.VerifyChecksumsAsync(tab, (activity, files) =>
                {
                    if (!_isClosing)
                        ChecksumWindow.Open(activity, files, tab, this);
                }),
                VerifyClipboardChecksum = async tab => await _operations.VerifyPastedChecksumAsync(tab,
                    await ClipboardText.ReadAsync(), (activity, file, expected) =>
                    {
                        if (!_isClosing)
                            ChecksumWindow.Open(activity, file, tab, this, expected);
                    }),
                CopyToSameFolder = _operations.CopyToSameFolderAsync,
                CreateShortcuts = tab => shell.CreateShortcutsAsync(tab, commander.DefaultDestination, _dialogs.EditShortcutsAsync),
                ViewArchiveFiles = (archive, files, index) =>
                    ViewerWindow.Open(files, index, this, new ViewedArchive(archive, viewFolder)),
                Unpack = _operations.UnpackAsync,
                Pack = _operations.PackAsync,
                TestArchives = _operations.TestArchivesAsync,
                FocusPathBar = FocusPathBar,
                ShowTitleSearch = OpenTitleSearch,
                RequestTabName = _dialogs.EditTabNameAsync,
                ShowTabList = ShowTabList,
                TabFile = new TabFile(commander, ShowNoticeAsync, PickTabFileAsync),
                MarkList = new MarkList(commander, ShowNoticeAsync, PickMarkListAsync, ClipboardText.ReadAsync),
                ShowFolderTree = ShowFolderTreeAsync,
                FindDuplicates = tab => _operations.FindDuplicatesAsync(tab, _dialogs.EditDuplicateSearchAsync),
                RequestDuplicateKeep = _dialogs.EditDuplicateKeepAsync,
                TransferTarget = _operations.TransferEntryAsync,
                DeleteTarget = _operations.DeleteEntryAsync,
                RenameTarget = folder => commander.FolderTree.RenameAsync(folder, _dialogs.EditNameAsync, ShowNoticeAsync),
                CreateFolderInTarget = folder =>
                    commander.FolderTree.CreateFolderAsync(folder, _dialogs.EditNameAsync, ShowNoticeAsync),
            }, state.SearchInspector);
        _titleSearch = new TitleSearch(_model.Commands, commander, state.RecentCommands);
        InitializeTitleSearch();
        _commander = new CommanderPage(commander, _model.CommandLine, state.Splitter);
        _commander.GotFocus += RememberCommanderFocus;
        _commander.EntryMenuRequested += ShowEntryMenu;
        _commander.FolderAreaMenuRequested += ShowFolderAreaMenu;
        _commander.TabMenuRequested += ShowTabMenu;
        _commander.TreeMenuRequested += ShowTreeMenu;
        _commander.RunShortcut = RunShortcut;
        _commander.FilesDropped += (kind, paths, folder) => _ = Work.ObserveAsync(_clipboard.DropAsync(kind, paths, folder));
        PageHost.Children.Add(_commander);
        Menus.GettingFocus += OnMenusGettingFocus;
        Menus.KeyDown += (_, args) =>
        {
            // An open menu takes Esc itself, so this Esc leaves the menu bar.
            if (args.Key != Windows.System.VirtualKey.Escape)
                return;
            args.Handled = true;
            FocusPage(_model.Page);
        };
        Root.PreviewKeyDown += (_, _) =>
        {
            _leavesMenus = false;
            _lastInput = Environment.TickCount64;
        };
        // A press, a movement and the wheel, also where a control handled them.
        var noteInput = new PointerEventHandler((_, _) => _lastInput = Environment.TickCount64);
        Root.AddHandler(UIElement.PointerPressedEvent, noteInput, handledEventsToo: true);
        Root.AddHandler(UIElement.PointerMovedEvent, noteInput, handledEventsToo: true);
        Root.AddHandler(UIElement.PointerWheelChangedEvent, noteInput, handledEventsToo: true);
        _problems = new Problems(_operations);
        _problems.Remained += ShowRemainingProblems;
        // The page exists by then: the window creates it when it becomes the page.
        _model.NotDoneRequested += firstQuestion => _operationsPage?.ShowNotDone(firstQuestion);
        _statusBar = new StatusBar(_operations, _problems);
        _dailyUpdates.Found += _statusBar.ShowRelease;
        _status = new WorkStatus(_statusBar, CommandFor(CommandId.ShowOperations), CommandFor(CommandId.ShowProblems),
            CommandFor(CommandId.CheckForUpdates), _model.ShowLane, () => _model.ShowNotDone(firstQuestion: true));
        _model.LaneRequested += lane => _operationsPage?.ShowLane(lane);
        _status.RoomChanged += FitKeyBar;
        _status.LosesFocus += () => FocusPage(_model.Page, returns: true);
        StatusHost.Children.Add(_status);
        _warnings = new WriteWarnings(index, preferences, IsSeen);
        var warningBar = new WarningBar(_warnings, ShowWarning);
        warningBar.LosesFocus += () => FocusPage(_model.Page, returns: true);
        WarningHost.Children.Add(warningBar);
        _taskbar = new TaskbarButton(Win32Interop.GetWindowFromWindowId(AppWindow.Id));
        _operations.PropertyChanged += OnOperationsChanged;
        ConfigureCommands();
        _indexHealth = new IndexHealth(index);
        _globalShortcuts = new GlobalShortcuts(Win32Interop.GetWindowFromWindowId(AppWindow.Id));
        _notificationIcon = new NotificationIcon(Win32Interop.GetWindowFromWindowId(AppWindow.Id), NotificationTip.For(0, null),
            NotificationMenu);
        ObservePresence();
        _settings = new SettingsCatalog(preferences,
            new ShortcutEditor(_model.Commands, preferences, Strings.Caption, key => Strings.ShortcutText(key)), signIn,
            new GlobalShortcutEditor(preferences, _globalShortcuts, key => Strings.ShortcutText(key)), index: _indexHealth,
            drives: new DriveHealth(_indexHealth, index), window: AppWindow.Id);
        preferences.Changed += ApplyPreferences;
        ApplyPreferences();
        _model.Commands.ShortcutsChanged += RefreshShortcuts;
        InstallAccelerators();
        Strings.Changed += ApplyText;
        ApplyText();
        _model.PropertyChanged += OnPageChanged;
        Root.Loaded += OnLoaded;
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);

        InitializeCaption();
        AppWindow.Changed += OnWindowChanged;
        Root.SizeChanged += (_, _) => FitKeyBar();
        RestorePlacement(state.Placement);
        ViewerWindow.Placement = state.ViewerPlacement;
        ViewModels.CompareDocument.Choices = state.Compare;
        AppWindow.Closing += OnClosing;
        _programSwitch = new ProgramSwitch(Win32Interop.GetWindowFromWindowId(AppWindow.Id));
        Activated += (sender, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated && _programSwitch.CameFromOtherProgram &&
                _model.Page == PageId.Search &&
                _preferences.Current.SelectQueryOnActivation)
                _search?.FocusQuery();
        };
        SaveStateWhileActive();
        // Not in OnLoaded: a start at sign-in can stay hidden, and the warnings come then too.
        _warnings.Start();
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= OnLoaded;
        Root.XamlRoot.Changed += OnRootChanged;
        FileIcons.Follow(Root.XamlRoot);
        UpdateCaption();
        // Only buttons in the window have their final size.
        MeasureKeyBar();
        _ = Work.ObserveAsync(ToolWindow.SetIconAsync(this));
        _commander.FocusActivePanel();
#if DEBUG
        StartDispatcherWatch();
#endif
        _ = Work.ObserveAsync(_commander.LoadFoldersAsync());
        _ = Work.ObserveAsync(_operations.RestoreAsync());
        _ = Work.ObserveAsync(_dailyUpdates.CheckWhenDueAsync());
    }

    private Task ShowNoticeAsync(string message)
    {
        _statusBar.ShowNotice(message);
        return Task.CompletedTask;
    }

    private void OnOperationsChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(Operations.Taskbar))
            _taskbar.Show(_operations.Taskbar is not null, _operations.Taskbar?.Fraction);
    }

    /// <summary>A copy left problems, so the window opens Not done once, at the first moment that takes nothing from the
    /// person. <see cref="ShowNotDoneWhenQuiet"/> finds that moment.</summary>
    private void ShowRemainingProblems()
    {
        if (_notDoneTimer is null)
        {
            _notDoneTimer = DispatcherQueue.CreateTimer();
            _notDoneTimer.Interval = TimeSpan.FromMilliseconds(500);
            _notDoneTimer.Tick += (_, _) => ShowNotDoneWhenQuiet();
        }
        _notDoneTimer.Start();
    }

    /// <summary>Opens the File operations page on Not done when no operation works and the person gave no key, click or
    /// pointer movement for <see cref="QuietMilliseconds"/>: the page never changes while an operation's progress
    /// shows, or under a key that was meant for the page before. It also waits while the person is busy with something
    /// it would cover: another page, a dialog, a menu, a text box or a quick search, which types into the panel
    /// itself. It gives up when no problem waits for the person any more, or the person has opened Not done.</summary>
    private void ShowNotDoneWhenQuiet()
    {
        var isOpen = _model.VisiblePage == PageId.Operations && _operationsPage is { Model.ShowsNotDone: true };
        if (_isClosing || isOpen || !_problems.HasUnanswered)
        {
            _notDoneTimer?.Stop();
            return;
        }
        if (_operations.Items.Any(static activity => activity.IsAdvancing) ||
            Environment.TickCount64 - _lastInput < QuietMilliseconds ||
            _model.VisiblePage is not (PageId.Commander or PageId.Operations) || _dialogs.IsOpen ||
            !VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot).All(static popup => popup.Child is ToolTip) ||
            FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox or RichEditBox or PasswordBox ||
            _model.VisiblePage == PageId.Commander && _model.Commander.ActiveTab.QuickSearch.Mode != QuickSearchMode.Closed)
            return;
        _notDoneTimer?.Stop();
        _model.ShowNotDone();
    }

    private void CompareProblem(Problem problem)
    {
        if (problem.Existing is { } existing)
            _ = Work.ObserveAsync(CompareAsync(new CompareTargets.Pair(problem.FullPath, existing.Path)));
    }

    // Commander shows first, because a hidden panel does not move its cursor to the entry.
    private Task ShowInCommanderAsync(string path)
    {
        if (_isClosing)
            return Task.CompletedTask;
        _model.Show(PageId.Commander);
        return _model.Commander.ActiveTab.ShowEntryAsync(path);
    }

    // The page is created with its first capture, because it has nothing to show before one.
    private async Task OpenMultiRenameAsync(Tab tab)
    {
        if (await _operations.CaptureRenameAsync(tab) is not { } draft || _isClosing)
            return;
        if (_renamePage is null)
            PageHost.Children.Add(_renamePage = new RenamePage(_operations, _dialogs, _renameRules));
        _renamePage.Open(draft);
        _model.Show(PageId.MultiRename);
    }

    /// <summary>Opens Synchronize folders from the active panel's folder to the other panel's, one window at a time.</summary>
    private void ShowSynchronize()
    {
        if (_isClosing)
            return;
        if (_synchronize is { } open)
        {
            open.Activate();
            return;
        }

        var commander = _model.Commander;
        var model = new Synchronize(_operations.CompareTreesAsync, _operations.SynchronizeAsync,
            commander.ActiveDiskFolder, commander.DefaultDestination);
        var window = new SynchronizeWindow(model);
        ToolWindow.FollowTheme(window, this);
        ToolWindow.Place(window, this, 1100, 700);
        _ = Work.ObserveAsync(ToolWindow.SetIconAsync(window));
        window.Closed += (_, _) => _synchronize = null;
        _synchronize = window;
        window.Activate();
    }

    private Command CommandFor(CommandId id) => _model.Commands.All.Single(command => command.Id == id);

    // The menus name what people look for in them. Every other command is in the title bar search, on its key, or in the
    // menu of the row, the tab or the column header it acts on. A null is a separator.
    private static readonly CommandId?[] FileItems =
    [
        CommandId.View, CommandId.Edit, CommandId.OpenWith, null,
        CommandId.NewFolder, CommandId.NewFile, null,
        CommandId.Copy, CommandId.Move, CommandId.Rename, CommandId.MultiRename, CommandId.Delete, CommandId.Unlock, null,
        CommandId.Pack, CommandId.Unpack, null,
        CommandId.CompareByContent, CommandId.SynchronizeFolders, null,
        CommandId.ShowProperties, null,
        CommandId.Exit,
    ];

    private static readonly CommandId?[] EditItems =
    [
        CommandId.CutToClipboard, CommandId.CopyToClipboard, CommandId.PasteFromClipboard, CommandId.CopyPaths, null,
        CommandId.SelectAll, CommandId.ClearSelection, CommandId.InvertSelection, null,
        CommandId.SelectByMask, CommandId.UnselectByMask,
    ];

    private static readonly CommandId?[] ViewItems =
    [
        CommandId.ShowSearch, CommandId.ShowOperations, CommandId.ShowProblems, CommandId.ShowSettings, null,
        CommandId.QuickView, CommandId.TreeInPanel, CommandId.BranchView, CommandId.FilterByMask, null,
        CommandId.VerticalArrangement, CommandId.ToggleHiddenFiles, null,
        CommandId.RefreshFolder, CommandId.SwapPanels,
    ];

    private static readonly CommandId?[] GoItems =
    [
        CommandId.FolderBack, CommandId.FolderForward, CommandId.ParentFolder, null,
        CommandId.Favorites, CommandId.FolderHistory, CommandId.FolderTree, CommandId.EditPath, null,
        CommandId.LeftDrives, CommandId.RightDrives, null,
        CommandId.NewTab, CommandId.CloseTab, CommandId.ReopenClosedTab, CommandId.TabList,
    ];

    private static readonly CommandId?[] HelpItems = [CommandId.SearchSyntax, CommandId.CheckForUpdates, CommandId.About];

    private void ConfigureCommands()
    {
        Fill(FileMenu, FileItems);
        Fill(EditMenu, EditItems);
        Fill(ViewMenu, ViewItems);
        Fill(GoMenu, GoItems);
        Fill(HelpMenu, HelpItems);
        foreach (var item in MenuItems())
            item.Click += (_, _) => _leavesMenus = true;
        BackButton.Command = CommandFor(CommandId.Back);
        for (var index = 0; index < KeyBarOrder.Length; index++)
            _commanderKeys[index].Command = CommandFor(KeyBarOrder[index]);
        PageKey.Command = CommandFor(CommandId.ShowSearch);

        void Fill(MenuBarItem menu, CommandId?[] items)
        {
            foreach (var id in items)
            {
                if (id is not { } known)
                {
                    menu.Items.Add(new MenuFlyoutSeparator());
                    continue;
                }
                menu.Items.Add(MenuItem(CommandFor(known), followsState: true));
                if (known == CommandId.ToggleHiddenFiles)
                    menu.Items.Add(KeyBarItem());
            }
        }
    }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>
    /// Sets the captions that code builds: the menus' items, the key bar and the tooltips with a shortcut. The XAML's
    /// fixed captions follow the language through their bindings. Nothing else changes: no folder is read again, no
    /// search runs, and the selection, the scroll position and the focus stay.
    /// </summary>
    private void ApplyText()
    {
        foreach (var item in MenuItems())
        {
            if (item.Command is Command command)
                item.Text = Strings.MenuText(command.Id);
        }
        if (_keyBarItem is { } keyBar)
            keyBar.Text = Strings.Get("menu", "key_bar");
        LanguageLabel.Text = Strings.Language.Split('-')[0].ToUpperInvariant();
        ShowThemeButton();
        ShowShortcuts();
    }

    private void RefreshShortcuts()
    {
        InstallAccelerators();
        ShowShortcuts();
    }

    private void InstallAccelerators()
    {
        Root.KeyboardAccelerators.Clear();
        foreach (var shortcut in _model.Commands.Shortcuts)
            InstallAccelerator(shortcut);
    }

    /// <summary>The keys that the menus, the key bar and Back's tooltip show beside the captions.</summary>
    private void ShowShortcuts()
    {
        var commands = _model.Commands;
        ToolTipService.SetToolTip(BackButton, Strings.WithShortcut(Strings.Caption(CommandId.Back),
            Strings.ShortcutText(commands.PrimaryShortcut((Command)BackButton.Command))));

        foreach (var item in MenuItems())
        {
            if (item.Command is Command command)
                item.KeyboardAcceleratorTextOverride = Strings.ShortcutText(commands.PrimaryShortcut(command));
        }

        var search = Strings.ShortcutText(commands.PrimaryShortcut(CommandFor(CommandId.TitleSearch)));
        SearchBox.ShowKey(search);
        ToolTipService.SetToolTip(SearchButton, Strings.WithShortcut(Strings.Caption(CommandId.TitleSearch), search));
        MeasureKeyBar();
    }

    private IEnumerable<MenuFlyoutItem> MenuItems() =>
        new[] { FileMenu.Items, EditMenu.Items, ViewMenu.Items, GoMenu.Items, HelpMenu.Items }
            .SelectMany(items => items).OfType<MenuFlyoutItem>();

    // A menu item was chosen and the person has not pressed a key or the mouse in the window since.
    private bool _leavesMenus;

    /// <summary>
    /// A closing menu, or the dialog its command opened, gives the focus back to the menu bar, where the arrow keys open
    /// menus. After a command the keyboard belongs to the page, so it stays there or goes back there.
    /// </summary>
    private void OnMenusGettingFocus(UIElement sender, GettingFocusEventArgs args)
    {
        if (!_leavesMenus)
            return;
        _leavesMenus = false;
        if (!VisualTree.IsWithin(args.OldFocusedElement, PageHost) || !args.TryCancel())
            DispatcherQueue.TryEnqueue(() => FocusPage(_model.Page));
    }

    private void ShowFolderMenu(Side side, FolderMenu menu) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_isClosing && _model.Page == PageId.Commander)
            _commander.ShowFolderMenu(side, menu);
    });

    private void EditPath(Side side)
    {
        if (!_isClosing && _model.Page == PageId.Commander)
            _commander.EditPath(side);
    }

    private void ShowTabList() => _commander.ShowTabList();

    private void FocusPathBar(Side side)
    {
        if (!_isClosing && _model.Page == PageId.Commander)
            _commander.FocusPathBar(side);
    }

    /// <summary>A command's menu item; a command that switches a state gets a check item, checked while the state is on.</summary>
    /// <param name="target">The folder the command acts on in place of the active panel; null for the active panel.</param>
    /// <param name="followsState">
    /// The item lives as long as the window, so its check follows the state. A context menu's item shows the state of the
    /// moment it was built and does not subscribe, so a closed menu is not kept alive.
    /// </param>
    private static MenuFlyoutItem MenuItem(Command command, CommandTarget? target = null, bool followsState = false)
    {
        if (command.IsOn is not { } isOn)
            return new() { CommandParameter = target, Command = command, Text = Strings.MenuText(command.Id) };

        var item = new ToggleMenuFlyoutItem
        {
            CommandParameter = target, Command = command, Text = Strings.MenuText(command.Id), IsChecked = isOn,
        };
        void ShowState() => item.IsChecked = command.IsOn == true;
        // WinUI turns the check over by itself, also when the command is cancelled or still asks, so the state decides it.
        item.Click += (_, _) => ShowState();
        if (followsState)
            command.PropertyChanged += (_, _) => ShowState();
        // WinUI's template starts a toggle item's shortcut where the column starts; every other item's ends where it ends.
        item.Loaded += (_, _) =>
        {
            if (VisualTreeHelper.GetChildrenCount(item) > 0 && VisualTreeHelper.GetChild(item, 0) is FrameworkElement template &&
                template.FindName("KeyboardAcceleratorTextBlock") is TextBlock shortcut)
                shortcut.TextAlignment = TextAlignment.Right;
        };
        return item;
    }

    /// <summary>
    /// Fills the caption's language list with <see cref="Strings.LanguageChoices"/>, the person's choice checked. Each item
    /// writes the setting that Settings' Language row writes.
    /// </summary>
    private void FillLanguageItems(IList<MenuFlyoutItemBase> items)
    {
        items.Clear();
        var chosen = Strings.Match(_preferences.Current.Language);
        foreach (var language in Strings.LanguageChoices)
        {
            var item = new RadioMenuFlyoutItem
            {
                GroupName = "Language",
                Text = Strings.LanguageName(language),
                IsChecked = language == chosen,
            };
            item.Click += (sender, args) =>
            {
                _leavesMenus = true;
                _ = Work.ObserveAsync(_settings.Language.Submit(language));
            };
            items.Add(item);
        }
    }

    /// <summary>The menu of a panel's rows.</summary>
    private void ShowEntryMenu(FrameworkElement target, Windows.Foundation.Point? position) => ShowCommandMenu(target, position,
    [
        CommandId.View, CommandId.Edit, CommandId.OpenWith, null,
        CommandId.CutToClipboard, CommandId.CopyToClipboard, CommandId.PasteFromClipboard, CommandId.CopyPaths, null,
        CommandId.Rename, CommandId.Delete, null,
        CommandId.CompareByContent, CommandId.ChangeAttributes, null,
        CommandId.ShowInExplorer, CommandId.ShowProperties,
    ]);

    /// <summary>The menu of a folder tab, which acts on that tab, as Total Commander's tab menu does.</summary>
    private void ShowTabMenu(FrameworkElement target, Windows.Foundation.Point? position) => ShowCommandMenu(target, position,
    [
        CommandId.NewTab, CommandId.NewBackgroundTab, null,
        CommandId.LockTab, CommandId.LockTabAllowingFolderChanges, CommandId.GoToLockedFolder, CommandId.RenameTab, null,
        CommandId.MoveTabToOtherPanel, CommandId.CopyTabToOtherPanel, null,
        CommandId.SaveTabs, CommandId.LoadTabs, CommandId.AddTabsFromFile, null,
        CommandId.CloseTab, CommandId.CloseOtherTabs, CommandId.CloseDuplicateTabs, CommandId.ReopenClosedTab,
    ]);

    /// <summary>
    /// The menu of a panel's empty area, below its last row: the acts on the folder itself that
    /// Total Commander and File Explorer both offer there.
    /// </summary>
    private void ShowFolderAreaMenu(FrameworkElement target, Windows.Foundation.Point? position) => ShowCommandMenu(target, position,
    [
        CommandId.RefreshFolder, null,
        CommandId.PasteFromClipboard, null,
        CommandId.NewFolder, CommandId.NewFile, null,
        CommandId.SelectAll, null,
        CommandId.OpenTerminal, CommandId.OpenFolderInExplorer, CommandId.ShowFolderProperties,
    ]);

    /// <summary>
    /// The menu of a folder of the folder tree: Open, which shows it in the panel as Enter does, then the commands that
    /// act on that one folder, with the same keys as in the panel.
    /// </summary>
    private void ShowTreeMenu(FrameworkElement target, Windows.Foundation.Point? position, CommandTarget folder, Action open)
    {
        var item = new MenuFlyoutItem { Text = Strings.Get("buttons", "open") };
        item.Click += (_, _) => open();
        ShowCommandMenu(target, position,
        [
            CommandId.OpenInNewTab, null,
            CommandId.CutToClipboard, CommandId.CopyToClipboard, CommandId.CopyPaths, null,
            CommandId.Copy, CommandId.Move, CommandId.Rename, CommandId.NewFolder, CommandId.Delete, null,
            CommandId.ShowProperties,
        ], folder, [item, new MenuFlyoutSeparator()]);
    }

    /// <summary>
    /// A context menu of the window's commands, so each item acts and is enabled as its key and its
    /// menu bar item are. A null item is a separator.
    /// </summary>
    /// <param name="folder">The folder the commands act on in place of the active panel; null for the active panel.</param>
    /// <param name="leading">Items placed before the commands, for acts that are no command.</param>
    private void ShowCommandMenu(FrameworkElement target, Windows.Foundation.Point? position, CommandId?[] items,
        CommandTarget? folder = null, MenuFlyoutItemBase[]? leading = null)
    {
        var menu = new MenuFlyout();
        foreach (var first in leading ?? [])
            menu.Items.Add(first);
        var shortcuts = _model.Commands;
        foreach (var id in items)
        {
            if (id is not { } known)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                continue;
            }
            if (shortcuts.All.FirstOrDefault(command => command.Id == known) is not { } command)
                continue;
            var item = MenuItem(command, folder);
            item.KeyboardAcceleratorTextOverride = Strings.ShortcutText(shortcuts.PrimaryShortcut(command));
            menu.Items.Add(item);
        }
        if (position is { } point)
            menu.ShowAt(target, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = point });
        else
            menu.ShowAt(target);
    }

    private void InstallAccelerator(Shortcut shortcut)
    {
        var accelerator = new KeyboardAccelerator
        {
            Key = shortcut.Key,
            Modifiers = shortcut.Modifiers
        };
        accelerator.Invoked += (_, args) => args.Handled = RunShortcut(shortcut);
        Root.KeyboardAccelerators.Add(accelerator);
    }

    /// <summary>Runs the command the key has here; false when it has none, so the key keeps its other meaning.</summary>
    private bool RunShortcut(Shortcut shortcut)
    {
        if (_isClosing || _dialogs.IsOpen)
            return false;

        var focused = FocusManager.GetFocusedElement(Root.XamlRoot);
        // The shortcut editor's key box takes every key as the shortcut the person is choosing.
        if (focused is ShortcutKeyBox)
            return false;
        // Delete is a key of the results, so in a filter, a list or the inspector beside them it leaves them alone.
        if (_model.Page == PageId.Search && shortcut == new Shortcut(VirtualKey.Delete) &&
            !_search!.IsInResults(focused as DependencyObject))
            return false;
        // In the folder tree, a command acts on the folder that has the keyboard.
        var target = _model.Page == PageId.Commander ? _commander.TreeTarget(focused as DependencyObject) : null;
        var command = _model.Commands.Resolve(shortcut, focused is TextBox or RichEditBox or PasswordBox, target);
        if (command is null)
            return false;

        command.Execute(target);
        return true;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        _leavesMenus = false;
        if (_dialogs.IsOpen || args.GetCurrentPoint(Root).Properties.PointerUpdateKind != PointerUpdateKind.XButton1Pressed)
            return;
        var command = (Command)BackButton.Command;
        if (!command.CanExecute(null))
            return;

        args.Handled = true;
        command.Execute(null);
    }

    private void RememberCommanderFocus(object sender, RoutedEventArgs args) =>
        _commanderFocus = FocusManager.GetFocusedElement(Root.XamlRoot) as Control;

    /// <summary>
    /// The window's own parts that work only while their page is the visible one: the Settings page's view of the
    /// index service, and Multi-Rename's open menus. Search and File operations follow the visible page themselves.
    /// </summary>
    private void OnVisiblePageChanged()
    {
        var page = _model.VisiblePage;
        _indexHealth.SetViewing(IndexViewer.SettingsPage, page == PageId.Settings);
        _renamePage?.SetShown(page == PageId.MultiRename);
    }

    private void OnPageChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainViewModel.VisiblePage))
        {
            OnVisiblePageChanged();
            return;
        }
        if (args.PropertyName != nameof(MainViewModel.Page))
            return;

        var page = _model.Page;
        // A page is created when it first shows and then stays loaded, so returning keeps its focus and scroll.
        if (page == PageId.Search && _search is null)
        {
            _searchModel = new Search(new FileSearch(_index), _model, ShowInCommanderAsync, _operations, _searchFilterPane,
                _indexHealth);
            _model.SetResults(_searchModel);
            PageHost.Children.Add(_search = new SearchPage(_searchModel, _model, Win32Interop.GetWindowFromWindowId(AppWindow.Id)));
            _search.RunShortcut = RunShortcut;
            _search.ShowRepairs(_indexHealth);
        }
        if (page == PageId.Operations && _operationsPage is null)
            PageHost.Children.Add(_operationsPage = new OperationsPage(_operations, _problems, _model,
                _dialogs.ConfirmContinueDeleteAsync, _dialogs.ConfirmAsync, _dialogs.ConfirmReplaceAsync, CompareProblem,
                problem => _ = Work.ObserveAsync(ShowInCommanderAsync(problem.ShownPath)),
                problem => _ = Work.ObserveAsync(_clipboard.PutTextAsync([problem.ShownPath], fullPaths: true))));

        var onCommander = Shown(page == PageId.Commander);
        _commander.Visibility = onCommander;
        GoMenu.Visibility = onCommander;
        foreach (var key in _commanderKeys)
            key.Visibility = onCommander;
        ApplyKeyBar();
        BackButton.Visibility = Shown(page != PageId.Commander);
        SetPageKey(page == PageId.Commander ? CommandId.ShowSearch : CommandId.Back);
        if (_search is not null)
            _search.Visibility = Shown(page == PageId.Search);
        if (_operationsPage is not null)
            _operationsPage.Visibility = Shown(page == PageId.Operations);
        if (_renamePage is not null)
            _renamePage.Visibility = Shown(page == PageId.MultiRename);
        ShowSettingsPage(page == PageId.Settings);
        // The File operations page shows all of the operations, so the status bar says nothing of them there.
        _statusBar.ShowsOperations = page != PageId.Operations;

        // A page shown for the first time takes focus only after its first layout.
        if (!FocusPage(page))
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosing && _model.Page == page)
                    FocusPage(page);
            });

        static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <param name="returns">The focus comes back to the page from a control that goes, so the page keeps what the
    /// person selected.</param>
    private bool FocusPage(PageId page, bool returns = false)
    {
        switch (page)
        {
            case PageId.Search:
                return _search!.FocusQuery();
            case PageId.Operations:
                return _operationsPage!.FocusContent(keepsSelection: returns);
            case PageId.MultiRename:
                return _renamePage!.FocusContent();
            case PageId.Settings:
                return FocusSettings();
            default:
                // Keyboard state, so a restored row shows its focus visual, which is the panel's cursor.
                if (_commanderFocus?.Focus(FocusState.Keyboard) != true)
                    _commander.FocusInPlaceOf(_commanderFocus);
                return true;
        }
    }
}
