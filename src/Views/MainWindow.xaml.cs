using System.ComponentModel;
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
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;
using Windows.System;

namespace Syno.SyCo.Views;

public sealed partial class MainWindow : Window
{
    private readonly MainViewModel _model;
    private readonly ViewStateFile _store;
    private readonly CommanderPage _commander;
    private readonly Dialogs _dialogs;
    private SearchPage? _search;
    private Control? _commanderFocus;

    public MainWindow(ViewStateFile store, ViewState state)
    {
        _store = store;
        InitializeComponent();

        var commander = new Commander(state, new Engine(new Folders(new IndexClient())));
        _dialogs = new Dialogs(Root);
        _model = new MainViewModel(RequestExit, commander, ShowFolderMenu, _dialogs.EditNameAsync, editPath: EditPath);
        _commander = new CommanderPage(commander, _model.CommandLine, state.Splitter);
        _commander.GotFocus += RememberCommanderFocus;
        PageHost.Children.Add(_commander);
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
    }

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
                case CommandId.Exit:
                case CommandId.Rename:
                case CommandId.CalculateFolderSizes:
                case CommandId.CalculatePanelSizes:
                case CommandId.OpenTerminal:
                    FileMenu.Items.Add(MenuItem(command));
                    break;
                case CommandId.NewFolder:
                    FileMenu.Items.Add(MenuItem(command));
                    NewFolderKey.Command = command;
                    break;
                case CommandId.ShowCommander:
                case CommandId.ShowSearch:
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
        PageKey.Command = commands.Single(command => command.Id == CommandId.ShowSearch);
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

        UpdateKey(NewFolderKey);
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

    private static MenuFlyoutItem MenuItem(Command command) => new()
    {
        Command = command,
        Text = command.Id is CommandId.NewFolder or CommandId.Rename ? CaptionFor(command.Id) + "…" : CaptionFor(command.Id)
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

        if (_model.Page == PageId.Search)
        {
            GoMenu.Visibility = Visibility.Collapsed;
            if (_search is null)
            {
                _search = new SearchPage();
                PageHost.Children.Add(_search);
            }
            _search.Visibility = Visibility.Visible;
            BackButton.Visibility = Visibility.Visible;
            if (!_search.FocusQuery())
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_isClosing && _model.Page == PageId.Search)
                        _search.FocusQuery();
                });
            _commander.SetShown(false);
            _commander.Visibility = Visibility.Collapsed;
            NewFolderKey.Visibility = Visibility.Collapsed;
            SetPageKey(CommandId.Back);
            return;
        }

        _commander.Visibility = Visibility.Visible;
        GoMenu.Visibility = Visibility.Visible;
        NewFolderKey.Visibility = Visibility.Visible;
        _commander.SetShown(true);
        // Keyboard state, so a restored row shows its focus visual, which is the panel's cursor.
        if (_commanderFocus?.Focus(FocusState.Keyboard) != true)
            _commander.FocusActivePanel();
        if (_search is not null)
            _search.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Collapsed;
        SetPageKey(CommandId.ShowSearch);
    }

    private void SetPageKey(CommandId id)
    {
        PageKey.Command = _model.Commands.All.Single(command => command.Id == id);
        UpdateKey(PageKey);
    }

    private void UpdateKey(Button button)
    {
        var command = (Command)button.Command;
        var caption = CaptionFor(command.Id);
        var shortcut = ShortcutText(_model.Commands.PrimaryShortcut(command));
        button.Content = shortcut.Length == 0 ? caption : $"{shortcut}  {caption}";
        AutomationProperties.SetName(button, caption);
    }

    private static string CaptionFor(CommandId id) => id switch
    {
        CommandId.Back => "Back",
        CommandId.ShowCommander => "Commander",
        CommandId.ShowSearch => "Search",
        CommandId.NewFolder => "New folder",
        CommandId.Rename => "Rename",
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
