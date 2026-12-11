using System.ComponentModel;
using Kit.Controls;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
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
        _preferences = preferences;
        _opening = opening;
        InitializeComponent();
        _commanderKeys = [RenameKey, ViewKey, CopyKey, MoveKey, NewFolderKey, DeleteKey];

        var commander = new Commander(state, new Engine(new Folders(index), new FileSearch(index))
        {
            ViewFolder = viewFolder,
            RequestPassword = prompt => _dialogs.RequestPasswordAsync(prompt),
        });
        _dialogs = new Dialogs(Root) { DefaultPolicy = () => preferences.Current.ExistingFiles };
        _operations = new Operations(commander, opening, _dialogs.ConfirmDeleteAsync, ShowNoticeAsync,
            _dialogs.ConfirmTransferAsync)
        {
            ArchiveQuestions = new(_dialogs.ConfirmUnpackAsync, _dialogs.ConfirmPackAsync, _dialogs.RequestPasswordAsync),
        };
        commander.ObserveOperations(_operations);
        var clipboard = new PanelClipboard(commander, _operations, ShowNoticeAsync);
        _model = new MainViewModel(RequestExit, commander, ShowFolderMenu, _dialogs.EditNameAsync,
            _operations.DeleteAsync, _operations.TransferAsync, EditPath, new CommandActions
            {
                Clipboard = clipboard,
                Shell = new PanelShell(commander, ShowNoticeAsync, () => preferences.Current.Editor,
                    () => preferences.Current.Viewer),
                RequestMask = _dialogs.EditMaskAsync,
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
                ViewArchiveFile = (archive, entry) =>
                    ViewerWindow.Open(Path.Join(archive.Path, entry), this, new ArchiveFile(archive, entry, viewFolder)),
                Unpack = _operations.UnpackAsync,
                Pack = _operations.PackAsync,
                TestArchives = _operations.TestArchivesAsync,
                FocusPathBar = FocusPathBar,
                RequestTabName = _dialogs.EditTabNameAsync,
                ShowTabList = () => _commander.ShowTabList(),
                ShowFolderTree = ShowFolderTreeAsync,
                FindDuplicates = tab => _operations.FindDuplicatesAsync(tab, _dialogs.EditDuplicateSearchAsync),
                RequestDuplicateKeep = _dialogs.EditDuplicateKeepAsync,
            }, state.SearchInspector);
        _commander = new CommanderPage(commander, _model.CommandLine, state.Splitter, new Folders(index));
        _commander.GotFocus += RememberCommanderFocus;
        _commander.EntryMenuRequested += ShowEntryMenu;
        _commander.FolderAreaMenuRequested += ShowFolderAreaMenu;
        _commander.TabMenuRequested += ShowTabMenu;
        _commander.FilesDropped += (kind, paths, folder) => _ = Work.ObserveAsync(clipboard.DropAsync(kind, paths, folder));
        PageHost.Children.Add(_commander);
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
            new ShortcutEditor(_model.Commands, preferences, CaptionFor, key => ShortcutText(key)), signIn,
            new GlobalShortcutEditor(preferences, _globalShortcuts, key => ShortcutText(key)), index: _indexHealth,
            window: AppWindow.Id);
        preferences.Changed += ApplyPreferences;
        ApplyPreferences();
        _model.Commands.ShortcutsChanged += RefreshShortcuts;
        RefreshShortcuts();
        _model.PropertyChanged += OnPageChanged;
        Root.Loaded += OnLoaded;
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);

        InitializeCaption();
        AppWindow.Changed += OnWindowChanged;
        RestorePlacement(state.Placement);
        ViewerWindow.Placement = state.ViewerPlacement;
        AppWindow.Closing += OnClosing;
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
        _ = Work.ObserveAsync(CheckForUpdatesAfterStartAsync());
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
                // Only a folder tab's menu shows it, as in Total Commander.
                case CommandId.CloseOtherTabs:
                case CommandId.LockTab:
                case CommandId.RenameTab:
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
                    ViewMenu.Items.Add(MenuItem(command));
                    if (command.Id == CommandId.SortBySize)
                        ViewMenu.Items.Add(new MenuFlyoutSeparator());
                    break;
                case CommandId.CutToClipboard:
                case CommandId.CopyToClipboard:
                case CommandId.PasteFromClipboard:
                case CommandId.CopyPaths:
                case CommandId.CopyNames:
                case CommandId.CopyDetails:
                case CommandId.CopyNamesWithDetails:
                case CommandId.SelectAll:
                case CommandId.InvertSelection:
                case CommandId.SelectByMask:
                case CommandId.UnselectByMask:
                    if (command.Id == CommandId.SelectAll)
                        EditMenu.Items.Add(new MenuFlyoutSeparator());
                    EditMenu.Items.Add(MenuItem(command));
                    break;
                case CommandId.SelectSameExtension:
                case CommandId.UnselectSameExtension:
                case CommandId.RestoreSelection:
                case CommandId.SelectDuplicates:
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
                    if (command.Id == CommandId.QuickFilter)
                        ViewMenu.Items.Add(new MenuFlyoutSeparator());
                    ViewMenu.Items.Add(MenuItem(command));
                    if (command.Id == CommandId.ShowAllEntries)
                        ViewMenu.Items.Add(new MenuFlyoutSeparator());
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
                    ViewMenu.Items.Add(HiddenFilesItem(command));
                    ViewMenu.Items.Add(KeyBarItem());
                    break;
                default:
                    GoMenu.Items.Add(MenuItem(command));
                    break;
            }
        }
        PageKey.Command = CommandFor(CommandId.ShowSearch);
    }

    private void RefreshShortcuts()
    {
        var commands = _model.Commands;
        Root.KeyboardAccelerators.Clear();
        foreach (var shortcut in commands.Shortcuts)
            InstallAccelerator(shortcut);

        var back = ShortcutText(commands.PrimaryShortcut((Command)BackButton.Command));
        ToolTipService.SetToolTip(BackButton, back.Length == 0 ? "Back" : $"Back ({back})");

        foreach (var menu in new[] { FileMenu, EditMenu, ViewMenu, GoMenu, HelpMenu })
        {
            foreach (var item in menu.Items.OfType<MenuFlyoutItem>())
            {
                if (item.Command is Command command)
                    item.KeyboardAcceleratorTextOverride = ShortcutText(commands.PrimaryShortcut(command));
            }
        }

        foreach (var key in _commanderKeys)
            UpdateKey(key);
        UpdateKey(PageKey);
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

    // An ellipsis marks a command that asks something before it acts.
    private static MenuFlyoutItem MenuItem(Command command) => new()
    {
        Command = command,
        Text = command.Id is CommandId.Rename or CommandId.Copy or CommandId.Move or CommandId.NewFolder or CommandId.Delete
            or CommandId.SelectByMask or CommandId.UnselectByMask or CommandId.MultiRename or CommandId.SynchronizeFolders
            or CommandId.SaveListing or CommandId.NewFile or CommandId.ChangeAttributes
            or CommandId.OpenWith or CommandId.CopyToSameFolder
            or CommandId.CreateChecksums
            or CommandId.Pack or CommandId.Unpack
            or CommandId.RenameTab
            or CommandId.FindDuplicates or CommandId.SelectDuplicates
            ? CaptionFor(command.Id) + "…" : CaptionFor(command.Id)
    };

    /// <summary>Lock tab with a check that shows whether the tab the menu acts on is locked.</summary>
    private ToggleMenuFlyoutItem LockItem(Command command) => new()
    {
        Command = command,
        Text = CaptionFor(command.Id),
        IsChecked = _model.Commander.ActiveTab.IsLocked,
    };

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
        CommandId.NewTab, null,
        CommandId.LockTab, CommandId.RenameTab, null,
        CommandId.CloseTab, CommandId.CloseOtherTabs, CommandId.ReopenClosedTab,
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
    /// A context menu of the window's commands, so each item acts and is enabled as its key and its
    /// menu bar item are. A null item is a separator.
    /// </summary>
    private void ShowCommandMenu(FrameworkElement target, Windows.Foundation.Point? position, CommandId?[] items)
    {
        var menu = new MenuFlyout();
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
            var item = known == CommandId.LockTab ? LockItem(command) : MenuItem(command);
            item.KeyboardAcceleratorTextOverride = ShortcutText(shortcuts.PrimaryShortcut(command));
            menu.Items.Add(item);
        }
        if (position is { } point)
            menu.ShowAt(target, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = point });
        else
            menu.ShowAt(target);
    }

    private ToggleMenuFlyoutItem HiddenFilesItem(Command command)
    {
        var commander = _model.Commander;
        var item = new ToggleMenuFlyoutItem
        {
            Command = command,
            Text = CaptionFor(command.Id),
            IsChecked = commander.ShowHiddenFiles,
        };
        commander.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(Commander.ShowHiddenFiles))
                item.IsChecked = commander.ShowHiddenFiles;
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
        accelerator.Invoked += (_, args) =>
        {
            if (_isClosing || _dialogs.IsOpen)
                return;

            var focused = FocusManager.GetFocusedElement(Root.XamlRoot);
            // The shortcut editor's key box takes every key as the shortcut the person is choosing.
            if (focused is ShortcutKeyBox)
                return;
            var command = _model.Commands.Resolve(shortcut, focused is TextBox or RichEditBox or PasswordBox);
            if (command is null)
                return;

            args.Handled = true;
            command.Execute(null);
        };
        Root.KeyboardAccelerators.Add(accelerator);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs args)
    {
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

    private void OnPageChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(MainViewModel.Page))
            return;

        var page = _model.Page;
        // A page is created when it first shows and then stays loaded, so returning keeps its focus and scroll.
        if (page == PageId.Search && _search is null)
        {
            _searchModel = new Search(new FileSearch(_index), ShowInCommanderAsync, _operations);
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
        {
            _search.Visibility = Shown(page == PageId.Search);
            _search.SetShown(page == PageId.Search);
        }
        if (_operationsPage is not null)
        {
            _operationsPage.Visibility = Shown(page == PageId.Operations);
            _operationsPage.SetShown(page == PageId.Operations);
        }
        if (_renamePage is not null)
        {
            _renamePage.Visibility = Shown(page == PageId.MultiRename);
            _renamePage.SetShown(page == PageId.MultiRename);
        }
        _commander.SetShown(page == PageId.Commander);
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
                    _commander.FocusActivePanel();
                return true;
        }
    }

    private void SetPageKey(CommandId id)
    {
        PageKey.Command = CommandFor(id);
        UpdateKey(PageKey);
    }

    private void UpdateKey(ActionButton button)
    {
        var command = (Command)button.Command;
        var caption = CaptionFor(command.Id);
        var shortcut = ShortcutText(_model.Commands.PrimaryShortcut(command));
        button.Glyph = CommandIcons.For(command.Id);
        button.Text = shortcut.Length == 0 ? caption : $"{shortcut}  {caption}";
        AutomationProperties.SetName(button, caption);
    }

    private static string CaptionFor(CommandId id) => id switch
    {
        CommandId.Back => "Back",
        CommandId.ShowCommander => "Commander",
        CommandId.ShowSearch => "Search",
        CommandId.ShowOperations => "File operations",
        CommandId.ShowSettings => "Settings",
        CommandId.NewFolder => "New folder",
        CommandId.Rename => "Rename",
        CommandId.Copy => "Copy",
        CommandId.Move => "Move",
        CommandId.Delete => "Delete",
        CommandId.CalculateFolderSizes => "Calculate folder sizes",
        CommandId.CalculatePanelSizes => "Calculate all folder sizes",
        CommandId.RefreshFolder => "Refresh",
        CommandId.ToggleHiddenFiles => "Show hidden and system files",
        CommandId.OpenTerminal => "Open terminal",
        CommandId.SwapPanels => "Swap panels",
        CommandId.MarkDifferences => "Mark differences",
        CommandId.Exit => "Exit",
        CommandId.FolderBack => "Folder back",
        CommandId.FolderForward => "Folder forward",
        CommandId.ParentFolder => "Parent folder",
        CommandId.DriveRoot => "Drive or share root",
        CommandId.LeftDrives => "Left drives and recent folders",
        CommandId.RightDrives => "Right drives and recent folders",
        CommandId.FolderHistory => "Folder history",
        CommandId.Favorites => "Favorites",
        CommandId.EditPath => "Edit path",
        CommandId.SelectAll => "Select all",
        CommandId.InvertSelection => "Invert selection",
        CommandId.SelectByMask => "Select",
        CommandId.UnselectByMask => "Unselect",
        CommandId.CutToClipboard => "Cut",
        CommandId.CopyToClipboard => "Copy",
        CommandId.PasteFromClipboard => "Paste",
        CommandId.CopyPaths => "Copy path",
        CommandId.CopyNames => "Copy name",
        CommandId.ShowProperties => "Properties",
        CommandId.ShowInExplorer => "Show in File Explorer",
        CommandId.View => "View",
        CommandId.MultiRename => "Multi-Rename",
        CommandId.SynchronizeFolders => "Synchronize folders",
        CommandId.CompareByContent => "Compare by content",
        CommandId.Edit => "Edit",
        CommandId.ShowFolderProperties => "Folder properties",
        CommandId.OpenFolderInExplorer => "Open in File Explorer",
        CommandId.CopyDetails => "Copy path with details",
        CommandId.CopyNamesWithDetails => "Copy name with details",
        CommandId.SaveListing => "Save listing",
        CommandId.SearchSyntax => "Search syntax",
        CommandId.About => "About pSyCo",
        CommandId.CheckForUpdates => "Check for updates",
        CommandId.NewFile => "New file",
        CommandId.ChangeAttributes => "Attributes",
        CommandId.Pack => "Pack",
        CommandId.Unpack => "Unpack",
        CommandId.TestArchive => "Test archive",
        CommandId.OpenAsArchive => "Open as archive",
        CommandId.LeftPathBar => "Left path bar",
        CommandId.RightPathBar => "Right path bar",
        CommandId.CreateChecksums => "Create checksums",
        CommandId.VerifyChecksums => "Verify checksums",
        CommandId.VerifyClipboardChecksum => "Verify checksum from clipboard",
        CommandId.QuickFilter => "Quick filter",
        CommandId.FindInPanel => "Find in folder",
        CommandId.FindDuplicates => "Find duplicates",
        CommandId.SelectDuplicates => "Select duplicates",
        CommandId.BranchView => "Branch view",
        CommandId.QuickView => "Quick View",
        CommandId.SeparateTree => "Folder tree in other panel",
        CommandId.TreeInPanel => "Folder tree in this panel",
        CommandId.Inspector => "Inspector",
        CommandId.ShowOnlyMarked => "Show only selected",
        CommandId.HideEqualEntries => "Hide equal entries",
        CommandId.ShowAllEntries => "Show all entries",
        CommandId.SelectSameExtension => "Select same extension",
        CommandId.UnselectSameExtension => "Unselect same extension",
        CommandId.RestoreSelection => "Restore selection",
        CommandId.ShowInLeftPanel => "Show in left panel",
        CommandId.ShowInRightPanel => "Show in right panel",
        CommandId.NewTab => "New tab",
        CommandId.OpenInNewTab => "Open in new tab",
        CommandId.NextTab => "Next tab",
        CommandId.PreviousTab => "Previous tab",
        CommandId.CloseTab => "Close tab",
        CommandId.CloseOtherTabs => "Close other tabs",
        CommandId.ShowFolderInOtherPanel => "Same folder in other panel",
        CommandId.SortByName => "Sort by name",
        CommandId.SortByExtension => "Sort by extension",
        CommandId.SortByDate => "Sort by date",
        CommandId.SortBySize => "Sort by size",
        CommandId.CopyToSameFolder => "Copy here",
        CommandId.OpenWith => "Open with",
        CommandId.ViewExternally => "View with external viewer",
        CommandId.LockTab => "Lock tab",
        CommandId.RenameTab => "Rename tab",
        CommandId.ReopenClosedTab => "Reopen closed tab",
        CommandId.TabList => "Tab list",
        CommandId.FolderTree => "Folder tree",
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    private static string ShortcutText(Shortcut? shortcut) => shortcut switch
    {
        { } key => string.Concat(
            key.Modifiers.HasFlag(VirtualKeyModifiers.Control) ? "Ctrl+" : "",
            key.Modifiers.HasFlag(VirtualKeyModifiers.Menu) ? "Alt+" : "",
            key.Modifiers.HasFlag(VirtualKeyModifiers.Shift) ? "Shift+" : "",
            key.Modifiers.HasFlag(VirtualKeyModifiers.Windows) ? "Win+" : "",
            key.Key switch
            {
                VirtualKey.Back => "Backspace",
                VirtualKey.PageUp => "PgUp",
                VirtualKey.PageDown => "PgDn",
                VirtualKey.Add => "Num +",
                VirtualKey.Subtract => "Num -",
                VirtualKey.Multiply => "Num *",
                VirtualKey.Divide => "Num /",
                CommandTable.BackslashKey => "\\",
                // The other punctuation keys, named as on the US layout, which the shortcut editor can give a command.
                (VirtualKey)186 => ";",
                (VirtualKey)187 => "=",
                CommandTable.CommaKey => ",",
                (VirtualKey)189 => "-",
                (VirtualKey)190 => ".",
                (VirtualKey)191 => "/",
                (VirtualKey)192 => "`",
                (VirtualKey)219 => "[",
                (VirtualKey)221 => "]",
                (VirtualKey)222 => "'",
                _ => key.Key.ToString()
            }),
        null => string.Empty
    };
}
