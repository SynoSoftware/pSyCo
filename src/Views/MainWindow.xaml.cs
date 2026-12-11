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
        [CommandId.Rename, CommandId.Copy, CommandId.Move, CommandId.NewFolder, CommandId.Delete];

    private readonly Dialogs _dialogs;
    private readonly Operations _operations;
    private readonly WorkStatus _status;
    private readonly TaskbarButton _taskbar;
    private readonly ActionButton[] _commanderKeys;
    private readonly IndexClient _index;
    private SearchPage? _search;
    private Search? _searchModel;
    private OperationsPage? _operationsPage;
    private Control? _commanderFocus;

    public MainWindow(ViewStateFile store, ViewState state, IndexClient index, Task<OpenedFileOperations> opening)
    {
        _store = store;
        _index = index;
        InitializeComponent();
        _commanderKeys = [RenameKey, CopyKey, MoveKey, NewFolderKey, DeleteKey];

        var commander = new Commander(state, new Engine(new Folders(index)));
        _dialogs = new Dialogs(Root);
        _operations = new Operations(commander, opening, _dialogs.ConfirmDeleteAsync, ShowNoticeAsync,
            _dialogs.ConfirmTransferAsync);
        commander.ObserveOperations(_operations);
        _model = new MainViewModel(RequestExit, commander, ShowFolderMenu, _dialogs.EditNameAsync,
            _operations.DeleteAsync, _operations.TransferAsync, EditPath);
        _commander = new CommanderPage(commander, _model.CommandLine, state.Splitter);
        _commander.GotFocus += RememberCommanderFocus;
        PageHost.Children.Add(_commander);
        _status = new WorkStatus(_operations, CommandFor(CommandId.ShowOperations));
        StatusHost.Children.Add(_status);
        _taskbar = new TaskbarButton(Win32Interop.GetWindowFromWindowId(AppWindow.Id));
        _operations.PropertyChanged += OnOperationsChanged;
        _operations.RecoveryRequired += ShowInterruptedOperations;
        ConfigureCommands();
        _model.Commands.ShortcutsChanged += RefreshShortcuts;
        RefreshShortcuts();
        _model.PropertyChanged += OnPageChanged;
        Root.Loaded += OnLoaded;
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);

        InitializeCaption();
        AppWindow.Changed += OnWindowChanged;
        RestorePlacement(state.Placement);
        AppWindow.Closing += OnClosing;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= OnLoaded;
        Root.XamlRoot.Changed += OnRootChanged;
        UpdateCaption();
        _ = Work.ObserveAsync(SetWindowIconAsync());
        _commander.FocusActivePanel();
#if DEBUG
        StartDispatcherWatch();
#endif
        _ = Work.ObserveAsync(_commander.LoadFoldersAsync());
        _ = Work.ObserveAsync(_operations.RestoreAsync());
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
                case CommandId.Copy:
                case CommandId.Move:
                case CommandId.NewFolder:
                case CommandId.Delete:
                    FileMenu.Items.Add(MenuItem(command));
                    _commanderKeys[Array.IndexOf(KeyBarOrder, command.Id)].Command = command;
                    break;
                case CommandId.Exit:
                case CommandId.CalculateFolderSizes:
                case CommandId.CalculatePanelSizes:
                case CommandId.OpenTerminal:
                    FileMenu.Items.Add(MenuItem(command));
                    break;
                case CommandId.ShowCommander:
                case CommandId.ShowSearch:
                case CommandId.ShowOperations:
                case CommandId.RefreshFolder:
                case CommandId.SwapPanels:
                case CommandId.MarkDifferences:
                    ViewMenu.Items.Add(MenuItem(command));
                    break;
                case CommandId.ToggleHiddenFiles:
                    ViewMenu.Items.Add(HiddenFilesItem(command));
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

        foreach (var menu in new[] { FileMenu, ViewMenu, GoMenu })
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

    // An ellipsis marks a command that asks something before it acts.
    private static MenuFlyoutItem MenuItem(Command command) => new()
    {
        Command = command,
        Text = command.Id is CommandId.Rename or CommandId.Copy or CommandId.Move or CommandId.NewFolder or CommandId.Delete
            ? CaptionFor(command.Id) + "…" : CaptionFor(command.Id)
    };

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
            _searchModel = new Search(new FileSearch(_index), ShowInCommanderAsync);
            PageHost.Children.Add(_search = new SearchPage(_searchModel));
        }
        if (page == PageId.Operations && _operationsPage is null)
            PageHost.Children.Add(_operationsPage = new OperationsPage(_operations, _dialogs.ConfirmContinueDeleteAsync));

        var onCommander = Shown(page == PageId.Commander);
        _commander.Visibility = onCommander;
        GoMenu.Visibility = onCommander;
        foreach (var key in _commanderKeys)
            key.Visibility = onCommander;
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
        _commander.SetShown(page == PageId.Commander);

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
                _ => key.Key.ToString()
            }),
        null => string.Empty
    };
}
