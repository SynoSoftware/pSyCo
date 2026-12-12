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
    private readonly WorkStatus _status;
    private readonly TaskbarButton _taskbar;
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
        _opening = opening;
        InitializeComponent();
        _commanderKeys = [RenameKey, ViewKey, CopyKey, MoveKey, NewFolderKey, DeleteKey];

        var commander = new Commander(state, new Engine(new Folders(index), new FileSearch(index))
        {
            ViewFolder = viewFolder,
            RequestPassword = prompt => _dialogs.RequestPasswordAsync(prompt),
        });
        _dialogs = new Dialogs(Root)
        {
            DefaultPolicy = () => preferences.Current.ExistingFiles,
            DefaultVerify = () => preferences.Current.VerifyCopies,
        };
        _operations = new Operations(commander, opening, _dialogs.ConfirmDeleteAsync, ShowNoticeAsync,
            _dialogs.ConfirmTransferAsync)
        {
            ArchiveQuestions = new(_dialogs.ConfirmUnpackAsync, _dialogs.ConfirmPackAsync, _dialogs.RequestPasswordAsync),
        };
        commander.ObserveOperations(_operations);
        commander.RequestFavorites = _dialogs.EditFavoritesAsync;
        var clipboard = new PanelClipboard(commander, _operations, ShowNoticeAsync);
        var shell = new PanelShell(commander, ShowNoticeAsync, () => preferences.Current.Editor, () => preferences.Current.Viewer);
        _model = new MainViewModel(RequestExit, commander, ShowFolderMenu, _dialogs.EditNameAsync,
            _operations.DeleteAsync, _operations.TransferAsync, EditPath, new CommandActions
            {
                Clipboard = clipboard,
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
                CreateShortcuts = tab => shell.CreateShortcutsAsync(tab, _operations.OtherFolder(tab), _dialogs.EditShortcutsAsync),
                ViewArchiveFiles = (archive, files, index) =>
                    ViewerWindow.Open(files, index, this, new ViewedArchive(archive, viewFolder)),
                Unpack = _operations.UnpackAsync,
                Pack = _operations.PackAsync,
                TestArchives = _operations.TestArchivesAsync,
                FocusPathBar = FocusPathBar,
                RequestTabName = _dialogs.EditTabNameAsync,
                ShowTabList = () => _commander.ShowTabList(),
                TabFile = new TabFile(commander, ShowNoticeAsync, PickTabFileAsync),
                MarkList = new MarkList(commander, ShowNoticeAsync, PickMarkListAsync, ClipboardText.ReadAsync),
                ShowFolderTree = ShowFolderTreeAsync,
                FindDuplicates = tab => _operations.FindDuplicatesAsync(tab, _dialogs.EditDuplicateSearchAsync),
                RequestDuplicateKeep = _dialogs.EditDuplicateKeepAsync,
                TransferTarget = _operations.TransferEntryAsync,
                DeleteTarget = _operations.DeleteEntryAsync,
                RenameTarget = folder => _commander.SeparateTree.RenameAsync(folder, _dialogs.EditNameAsync, ShowNoticeAsync),
                CreateFolderInTarget = folder =>
                    _commander.SeparateTree.CreateFolderAsync(folder, _dialogs.EditNameAsync, ShowNoticeAsync),
            }, state.SearchInspector);
        _commander = new CommanderPage(commander, _model.CommandLine, state.Splitter, new Folders(index));
        _commander.GotFocus += RememberCommanderFocus;
        _commander.EntryMenuRequested += ShowEntryMenu;
        _commander.FolderAreaMenuRequested += ShowFolderAreaMenu;
        _commander.TabMenuRequested += ShowTabMenu;
        _commander.TreeMenuRequested += ShowTreeMenu;
        _commander.RunShortcut = RunShortcut;
        _commander.SeparateTree.ObserveOperations(_operations);
        _commander.FilesDropped += (kind, paths, folder) => _ = Work.ObserveAsync(clipboard.DropAsync(kind, paths, folder));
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
        Root.PreviewKeyDown += (_, _) => _leavesMenus = false;
        _status = new WorkStatus(_operations, CommandFor(CommandId.ShowOperations));
        StatusHost.Children.Add(_status);
        _taskbar = new TaskbarButton(Win32Interop.GetWindowFromWindowId(AppWindow.Id));
        _operations.PropertyChanged += OnOperationsChanged;
        _operations.RecoveryRequired += ShowInterruptedOperations;
        ConfigureCommands();
        _indexHealth = new IndexHealth(index);
        _globalShortcuts = new GlobalShortcuts(Win32Interop.GetWindowFromWindowId(AppWindow.Id));
        _notificationIcon = new NotificationIcon(Win32Interop.GetWindowFromWindowId(AppWindow.Id), NotificationTip.For(0, null),
            NotificationMenu);
        ObservePresence();
        _settings = new SettingsCatalog(preferences,
            new ShortcutEditor(_model.Commands, preferences, Strings.Caption, key => Strings.ShortcutText(key)), signIn,
            new GlobalShortcutEditor(preferences, _globalShortcuts, key => Strings.ShortcutText(key)), index: _indexHealth,
            window: AppWindow.Id);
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
        Root.SizeChanged += OnRootSizeChanged;
        RestorePlacement(state.Placement);
        ViewerWindow.Placement = state.ViewerPlacement;
        ViewModels.CompareDocument.Choices = state.Compare;
        AppWindow.Closing += OnClosing;
        Activated += (sender, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated && _model.Page == PageId.Search &&
                _preferences.Current.SelectQueryOnActivation)
                _search?.FocusQuery();
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= OnLoaded;
        Root.XamlRoot.Changed += OnRootChanged;
        FileIcons.Follow(Root.XamlRoot);
        UpdateCaption();
        _ = Work.ObserveAsync(ToolWindow.SetIconAsync(this));
        _commander.FocusActivePanel();
#if DEBUG
        StartDispatcherWatch();
#endif
        _ = Work.ObserveAsync(_commander.LoadFoldersAsync());
        _ = Work.ObserveAsync(_operations.RestoreAsync());
        _ = Work.ObserveAsync(CheckForUpdatesWhenDueAsync());
    }

    private Task ShowNoticeAsync(string message)
    {
        _status.ShowNotice(message);
        return Task.CompletedTask;
    }

    private void OnOperationsChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(Operations.Taskbar))
            _taskbar.Show(_operations.Taskbar is not null, _operations.Taskbar?.Fraction);
    }

    // New work waits until the person continues or dismisses what the last exit interrupted.
    private void ShowInterruptedOperations()
    {
        if (!_isClosing)
            _model.Show(PageId.Operations);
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
        var active = commander.ActiveTab;
        var other = ReferenceEquals(active, commander.Left) ? commander.Right : commander.Left;
        var model = new Synchronize(_operations.CompareTreesAsync, _operations.SynchronizeAsync,
            active.HasFolder ? new FolderReference(active.Path) : null, other.HasFolder ? other.Path : string.Empty);
        var window = new SynchronizeWindow(model);
        ToolWindow.FollowTheme(window, this);
        ToolWindow.Place(window, this, 1100, 700);
        _ = Work.ObserveAsync(ToolWindow.SetIconAsync(window));
        window.Closed += (_, _) => _synchronize = null;
        _synchronize = window;
        window.Activate();
    }

    private Command CommandFor(CommandId id) => _model.Commands.All.Single(command => command.Id == id);

    private void ConfigureCommands()
    {
        var commands = _model.Commands.All;
        foreach (var command in commands)
        {
            // The first item of a group of a long menu.
            if (command.Id is CommandId.Rename or CommandId.ChangeAttributes or CommandId.SynchronizeFolders or CommandId.Pack or
                CommandId.OpenTerminal)
                FileMenu.Items.Add(new MenuFlyoutSeparator());
            else if (command.Id is CommandId.FolderBack or CommandId.LeftDrives or CommandId.EditPath or CommandId.SaveTabs)
                GoMenu.Items.Add(new MenuFlyoutSeparator());
            else if (command.Id == CommandId.MarkDifferences)
                ViewMenu.Items.Add(new MenuFlyoutSeparator());
            switch (command.Id)
            {
                case CommandId.Back:
                    BackButton.Command = command;
                    break;
                case CommandId.Rename:
                case CommandId.View:
                case CommandId.Copy:
                case CommandId.Move:
                case CommandId.NewFolder:
                case CommandId.Delete:
                    FileMenu.Items.Add(MenuItem(command));
                    _commanderKeys[Array.IndexOf(KeyBarOrder, command.Id)].Command = command;
                    break;
                case CommandId.SearchSyntax:
                case CommandId.CheckForUpdates:
                case CommandId.About:
                    HelpMenu.Items.Add(MenuItem(command));
                    break;
                // Only the menu of a panel's empty area shows these, where the person points at the folder itself.
                case CommandId.OpenFolderInExplorer:
                case CommandId.ShowFolderProperties:
                    break;
                // Keys only, as in Total Commander.
                case CommandId.NameToCommandLine:
                case CommandId.PathToCommandLine:
                case CommandId.FolderToCommandLine:
                    break;
                // Only a folder tab's menu shows it, as in Total Commander.
                case CommandId.CloseOtherTabs:
                case CommandId.CloseDuplicateTabs:
                case CommandId.LockTab:
                case CommandId.LockTabAllowingFolderChanges:
                case CommandId.RenameTab:
                    break;
                // Ten numbered items would crowd the Go menu; the tab strip and the tab list show tabs, the keys reach them.
                case CommandId.ShowTab1:
                case CommandId.ShowTab2:
                case CommandId.ShowTab3:
                case CommandId.ShowTab4:
                case CommandId.ShowTab5:
                case CommandId.ShowTab6:
                case CommandId.ShowTab7:
                case CommandId.ShowTab8:
                case CommandId.ShowTab9:
                case CommandId.ShowTab10:
                    break;
                case CommandId.NewTab:
                    GoMenu.Items.Add(new MenuFlyoutSeparator());
                    GoMenu.Items.Add(MenuItem(command));
                    break;
                case CommandId.Exit:
                    FileMenu.Items.Add(new MenuFlyoutSeparator());
                    FileMenu.Items.Add(MenuItem(command));
                    break;
                // Eight key-bar buttons with their words do not fit the narrowest window, so Edit has no button.
                case CommandId.Edit:
                case CommandId.MultiRename:
                case CommandId.SaveListing:
                case CommandId.ShowProperties:
                case CommandId.ShowInExplorer:
                case CommandId.CalculateFolderSizes:
                case CommandId.CalculatePanelSizes:
                case CommandId.OpenTerminal:
                case CommandId.SynchronizeFolders:
                case CommandId.CompareByContent:
                case CommandId.NewFile:
                case CommandId.ChangeAttributes:
                case CommandId.CreateChecksums:
                case CommandId.VerifyChecksums:
                case CommandId.VerifyClipboardChecksum:
                case CommandId.OpenWith:
                case CommandId.ViewExternally:
                case CommandId.CopyToSameFolder:
                case CommandId.CreateShortcut:
                case CommandId.Pack:
                case CommandId.Unpack:
                case CommandId.TestArchive:
                case CommandId.OpenAsArchive:
                    FileMenu.Items.Add(MenuItem(command));
                    break;
                case CommandId.SortByName:
                case CommandId.SortByExtension:
                case CommandId.SortByDate:
                case CommandId.SortBySize:
                case CommandId.ClearSort:
                    ViewMenu.Items.Add(MenuItem(command));
                    if (command.Id == CommandId.ClearSort)
                        ViewMenu.Items.Add(new MenuFlyoutSeparator());
                    break;
                case CommandId.VerticalArrangement:
                    ViewMenu.Items.Add(PanelsItem(command, nameof(Commander.Arrangement),
                        static commander => commander.Arrangement == PanelArrangement.Stacked));
                    break;
                case CommandId.SynchronousNavigation:
                    ViewMenu.Items.Add(PanelsItem(command, nameof(Commander.FollowsFolderChanges),
                        static commander => commander.FollowsFolderChanges));
                    ViewMenu.Items.Add(new MenuFlyoutSeparator());
                    break;
                case CommandId.CutToClipboard:
                case CommandId.CopyToClipboard:
                case CommandId.PasteFromClipboard:
                case CommandId.CopyPaths:
                case CommandId.CopyNames:
                case CommandId.CopyNetworkPaths:
                case CommandId.CopyOtherPanelPath:
                case CommandId.CopyDetails:
                case CommandId.CopyNamesWithDetails:
                case CommandId.SelectAll:
                case CommandId.ClearSelection:
                case CommandId.InvertSelection:
                case CommandId.SelectByMask:
                case CommandId.UnselectByMask:
                    if (command.Id == CommandId.SelectAll)
                        EditMenu.Items.Add(new MenuFlyoutSeparator());
                    EditMenu.Items.Add(MenuItem(command));
                    break;
                case CommandId.SelectSameExtension:
                case CommandId.UnselectSameExtension:
                case CommandId.SelectSameName:
                case CommandId.UnselectSameName:
                case CommandId.SelectSameNameAndExtension:
                case CommandId.UnselectSameNameAndExtension:
                case CommandId.SelectSameFolder:
                case CommandId.UnselectSameFolder:
                    if (command.Id == CommandId.SelectSameExtension)
                    {
                        EditMenu.Items.Add(new MenuFlyoutSeparator());
                        EditMenu.Items.Add(_sameMenu);
                    }
                    _sameMenu.Items.Add(MenuItem(command));
                    break;
                case CommandId.RestoreSelection:
                case CommandId.SaveSelection:
                case CommandId.SaveSelectionToFile:
                case CommandId.LoadSelectionFromFile:
                case CommandId.LoadSelectionFromClipboard:
                case CommandId.GoToNextSelected:
                case CommandId.GoToPreviousSelected:
                case CommandId.SelectDuplicates:
                    if (command.Id is CommandId.RestoreSelection or CommandId.GoToNextSelected)
                        EditMenu.Items.Add(new MenuFlyoutSeparator());
                    EditMenu.Items.Add(MenuItem(command));
                    break;
                case CommandId.QuickFilter:
                case CommandId.FindInPanel:
                case CommandId.FindDuplicates:
                case CommandId.BranchView:
                case CommandId.QuickView:
                case CommandId.SeparateTree:
                case CommandId.TreeInPanel:
                case CommandId.Inspector:
                case CommandId.ShowOnlyMarked:
                case CommandId.HideEqualEntries:
                case CommandId.ShowAllEntries:
                    ViewMenu.Items.Add(MenuItem(command));
                    if (command.Id == CommandId.ShowAllEntries)
                        ViewMenu.Items.Add(new MenuFlyoutSeparator());
                    break;
                case CommandId.FilterByMask:
                    ViewMenu.Items.Add(MaskFilterItem(command, static tab => tab.MaskFilter is not null && !tab.ShowsOnlyPrograms));
                    break;
                case CommandId.ShowOnlyPrograms:
                    ViewMenu.Items.Add(MaskFilterItem(command, static tab => tab.ShowsOnlyPrograms));
                    break;
                case CommandId.ShowCommander:
                case CommandId.ShowSearch:
                case CommandId.ShowOperations:
                case CommandId.ShowSettings:
                case CommandId.RefreshFolder:
                case CommandId.SwapPanels:
                case CommandId.MarkDifferences:
                    ViewMenu.Items.Add(MenuItem(command));
                    break;
                case CommandId.ToggleHiddenFiles:
                    ViewMenu.Items.Add(PanelsItem(command, nameof(Commander.ShowHiddenFiles),
                        static commander => commander.ShowHiddenFiles));
                    ViewMenu.Items.Add(KeyBarItem());
                    break;
                default:
                    GoMenu.Items.Add(MenuItem(command));
                    break;
            }
        }
        ViewMenu.Items.Add(new MenuFlyoutSeparator());
        ViewMenu.Items.Add(LanguageMenu());
        foreach (var item in MenuItems())
            item.Click += (_, _) => _leavesMenus = true;
        PageKey.Command = CommandFor(CommandId.ShowSearch);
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
                item.Text = MenuText(command.Id);
        }
        _sameMenu.Text = Strings.Get("menu", "same_as_item");
        if (_keyBarItem is { } keyBar)
            keyBar.Text = Strings.Get("menu", "key_bar");
        if (_languageMenu is { } languages)
            languages.Text = Strings.Get("languages", "title");
        ShowLanguageChoice();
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

        FitKeyBar();
    }

    /// <summary>Edit > Same as this item: the commands that mark what shares the name, extension or folder of the entry.</summary>
    private readonly MenuFlyoutSubItem _sameMenu = new();

    private IEnumerable<MenuFlyoutItem> MenuItems() =>
        new[] { FileMenu.Items, EditMenu.Items, ViewMenu.Items, GoMenu.Items, HelpMenu.Items, _sameMenu.Items }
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

    private void FocusPathBar(Side side)
    {
        if (!_isClosing && _model.Page == PageId.Commander)
            _commander.FocusPathBar(side);
    }

    /// <param name="target">The folder the command acts on in place of the active panel; null for the active panel.</param>
    private static MenuFlyoutItem MenuItem(Command command, CommandTarget? target = null) =>
        new() { CommandParameter = target, Command = command, Text = MenuText(command.Id) };

    // An ellipsis marks a command that asks something before it acts.
    private static string MenuText(CommandId id) => id is CommandId.Rename or CommandId.Copy or CommandId.Move
        or CommandId.NewFolder or CommandId.Delete
        or CommandId.SelectByMask or CommandId.UnselectByMask or CommandId.MultiRename or CommandId.SynchronizeFolders
        or CommandId.SaveListing or CommandId.NewFile or CommandId.ChangeAttributes
        or CommandId.OpenWith or CommandId.CopyToSameFolder or CommandId.CreateShortcut
        or CommandId.CreateChecksums
        or CommandId.Pack or CommandId.Unpack
        or CommandId.RenameTab or CommandId.SaveTabs or CommandId.LoadTabs or CommandId.AddTabsFromFile
        or CommandId.FindDuplicates or CommandId.SelectDuplicates or CommandId.FilterByMask
        or CommandId.SaveSelectionToFile or CommandId.LoadSelectionFromFile
        ? Strings.Caption(id) + "…" : Strings.Caption(id);

    /// <summary>View > Language; the caption's language button lists the same choices.</summary>
    private MenuFlyoutSubItem? _languageMenu;

    private MenuFlyoutSubItem LanguageMenu() => _languageMenu = new MenuFlyoutSubItem();

    /// <summary>
    /// Fills a language list with <see cref="Strings.LanguageChoices"/>, the person's choice checked. View > Language and
    /// the caption's language button show it, and each item writes the setting that Settings' Language row writes. WinUI
    /// keeps one checked item per radio group name across menus, so each list passes its own group.
    /// </summary>
    private void FillLanguageItems(IList<MenuFlyoutItemBase> items, string group)
    {
        items.Clear();
        var chosen = Strings.Match(_preferences.Current.Language);
        foreach (var language in Strings.LanguageChoices)
        {
            var item = new RadioMenuFlyoutItem
            {
                GroupName = group,
                Text = Strings.LanguageName(language),
                IsChecked = language == chosen,
            };
            item.Click += (sender, args) =>
            {
                _leavesMenus = true;
                _ = Work.ObserveAsync(ChooseLanguageAsync(language));
            };
            items.Add(item);
        }
    }

    private async Task ChooseLanguageAsync(string? language)
    {
        await _settings.Language.Submit(language);
        // A save that failed keeps the language, so the items show it again.
        ShowLanguageChoice();
    }

    private void ShowLanguageChoice()
    {
        if (_languageMenu is { } menu)
            FillLanguageItems(menu.Items, "Language");
    }

    /// <summary>A lock of the tab menu, checked when the tab the menu acts on has that lock, as in Total Commander.</summary>
    private ToggleMenuFlyoutItem LockItem(Command command, TabLock kind) =>
        ToggleItem(command, _model.Commander.ActiveTab.Lock == kind);

    private static ToggleMenuFlyoutItem ToggleItem(Command command, bool isChecked)
    {
        var item = new ToggleMenuFlyoutItem { Command = command, Text = MenuText(command.Id), IsChecked = isChecked };
        // WinUI's template starts a toggle item's shortcut where the column starts; every other item's ends where it ends.
        item.Loaded += (_, _) =>
        {
            if (VisualTreeHelper.GetChildrenCount(item) > 0 && VisualTreeHelper.GetChild(item, 0) is FrameworkElement template &&
                template.FindName("KeyboardAcceleratorTextBlock") is TextBlock shortcut)
                shortcut.TextAlignment = TextAlignment.Right;
        };
        return item;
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
            MenuFlyoutItem item = known switch
            {
                CommandId.LockTab => LockItem(command, TabLock.Locked),
                CommandId.LockTabAllowingFolderChanges => LockItem(command, TabLock.FolderChangesAllowed),
                _ => MenuItem(command, folder),
            };
            item.KeyboardAcceleratorTextOverride = Strings.ShortcutText(shortcuts.PrimaryShortcut(command));
            menu.Items.Add(item);
        }
        if (position is { } point)
            menu.ShowAt(target, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = point });
        else
            menu.ShowAt(target);
    }

    /// <summary>A command that sets the filter by mask, checked while the active tab has the filter it sets.</summary>
    private ToggleMenuFlyoutItem MaskFilterItem(Command command, Func<Tab, bool> isOn)
    {
        var item = ToggleItem(command, isOn(_model.Commander.ActiveTab));
        void ShowCheck() => item.IsChecked = isOn(_model.Commander.ActiveTab);
        // The command table raises this when the active tab or its filter changes.
        command.CanExecuteChanged += (_, _) => ShowCheck();
        // A click turns the check over by itself, also when the person then cancels the question for the mask.
        item.Click += (_, _) => ShowCheck();
        return item;
    }

    /// <summary>A command that switches a state of both panels, checked while <paramref name="isOn"/> holds.</summary>
    /// <param name="property">The commander's property that the state is read from.</param>
    private ToggleMenuFlyoutItem PanelsItem(Command command, string property, Func<Commander, bool> isOn)
    {
        var commander = _model.Commander;
        var item = ToggleItem(command, isOn(commander));
        commander.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == property)
                item.IsChecked = isOn(commander);
        };
        return item;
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
    /// Tells each page whether it is the one shown. Search, File operations and Multi-Rename also count as not shown
    /// while the window is hidden in the notification area, which stops their timed reads. The Commander page keeps
    /// its state there: a size calculation or a comparison the person started goes on, and its folder watches do no
    /// work while nothing changes.
    /// </summary>
    private void ApplyShown()
    {
        var page = _model.Page;
        var isVisible = !_isInNotificationArea;
        _search?.SetShown(isVisible && page == PageId.Search);
        _operationsPage?.SetShown(isVisible && page == PageId.Operations);
        _renamePage?.SetShown(isVisible && page == PageId.MultiRename);
        _commander.SetShown(page == PageId.Commander);
    }

    private void OnPageChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(MainViewModel.Page))
            return;

        var page = _model.Page;
        // A page is created when it first shows and then stays loaded, so returning keeps its focus and scroll.
        if (page == PageId.Search && _search is null)
        {
            _searchModel = new Search(new FileSearch(_index), ShowInCommanderAsync, _operations, _searchFilterPane, _indexHealth);
            PageHost.Children.Add(_search = new SearchPage(_searchModel, _model, Win32Interop.GetWindowFromWindowId(AppWindow.Id)));
            _search.ShowRepairs(_indexHealth);
        }
        if (page == PageId.Operations && _operationsPage is null)
            PageHost.Children.Add(_operationsPage = new OperationsPage(_operations, _dialogs.ConfirmContinueDeleteAsync));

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
        ApplyShown();
        ShowSettingsPage(page == PageId.Settings);

        // A page shown for the first time takes focus only after its first layout.
        if (!FocusPage(page))
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosing && _model.Page == page)
                    FocusPage(page);
            });

        static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool FocusPage(PageId page)
    {
        switch (page)
        {
            case PageId.Search:
                return _search!.FocusQuery();
            case PageId.Operations:
                return _operationsPage!.FocusContent();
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

    private void SetPageKey(CommandId id)
    {
        PageKey.Command = CommandFor(id);
        FitKeyBar();
    }

    private bool _keysShowWords = true;

    /// <summary>A window too narrow for the key bar's words shows each button's icon and key alone, so no button is cut off.</summary>
    private void FitKeyBar()
    {
        ShowWords(true);
        KeyBar.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        _keyBarWidth = KeyBar.DesiredSize.Width;
        ShowWords(_keyBarWidth <= Root.ActualWidth || Root.ActualWidth == 0);

        void ShowWords(bool shown)
        {
            _keysShowWords = shown;
            foreach (var key in _commanderKeys)
                UpdateKey(key);
            UpdateKey(PageKey);
        }
    }

    // The bar's width with its words.
    private double _keyBarWidth;

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_keysShowWords != _keyBarWidth <= args.NewSize.Width)
            FitKeyBar();
    }

    private void UpdateKey(ActionButton button)
    {
        var command = (Command)button.Command;
        var caption = Strings.Caption(command.Id);
        var shortcut = Strings.ShortcutText(_model.Commands.PrimaryShortcut(command));
        button.Glyph = CommandIcons.For(command.Id);
        button.Text = shortcut.Length == 0 ? caption : _keysShowWords ? Strings.Format("keys", "button", shortcut, caption) : shortcut;
        ToolTipService.SetToolTip(button, _keysShowWords ? null : caption);
        AutomationProperties.SetName(button, caption);
    }
}
