using System.Windows.Input;
using Syno.Files;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Windows.System;

namespace Syno.SyCo.Commands;

public readonly record struct Shortcut(VirtualKey Key, VirtualKeyModifiers Modifiers = VirtualKeyModifiers.None)
{
    internal bool IsReservedInEditor => (Modifiers & ~VirtualKeyModifiers.Shift) switch
    {
        VirtualKeyModifiers.None => (int)Key is < (int)VirtualKey.F1 or > (int)VirtualKey.F24,
        VirtualKeyModifiers.Control => Key is VirtualKey.A or VirtualKey.C or VirtualKey.V or VirtualKey.X or
            VirtualKey.Y or VirtualKey.Z or VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down or
            VirtualKey.Home or VirtualKey.End or VirtualKey.Back or VirtualKey.Delete or VirtualKey.Insert,
        _ => false
    };
}

public sealed class Command : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;

    internal Command(CommandId id, Action execute, Func<bool>? canExecute = null)
    {
        Id = id;
        CaptionKey = $"Command.{id}";
        _execute = execute;
        _canExecute = canExecute;
    }

    public CommandId Id { get; }
    public string CaptionKey { get; }
    internal IReadOnlyList<Shortcut> DefaultShortcuts { get; init; } = [];
    public bool RunsInEditor { get; init; }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

    public void Execute(object? parameter)
    {
        if (CanExecute(parameter))
            _execute();
    }

    internal void Refresh()
    {
        if (_canExecute is not null)
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}

public sealed class CommandTable
{
    private readonly Dictionary<Shortcut, Command[]> _defaults;
    private Dictionary<Shortcut, Command[]> _shortcuts;

    internal CommandTable(MainViewModel window, Action exit, Action<Side, FolderMenu> showMenu,
        Func<EntryNamePrompt, Task<string?>> requestName, Func<Tab, Task>? requestDelete,
        Func<Tab, FileOperationKind, Task>? requestTransfer, Action<Side>? editPath)
    {
        var commander = window.Commander;
        bool IsCommander() => window.Page == PageId.Commander;
        bool CanOpenRoot() => IsCommander() && commander.ActiveTab.Root is { } root && commander.ActiveTab.Path != root;
        bool CanMeasure() => IsCommander() && commander.ActiveTab is { HasFolder: true, IsMeasuring: false };
        bool HasTargets() => IsCommander() && commander.ActiveTab.HasSelection;
        void Go(int step)
        {
            var tab = commander.ActiveTab;
            _ = Work.ObserveAsync(tab.GoToHistoryAsync(tab.HistoryIndex + step));
        }
        void EditName(EntryNameAction action) => _ = Work.ObserveAsync(commander.ActiveTab.EditNameAsync(action, requestName));
        void Measure(FolderSizeScope scope) => _ = Work.ObserveAsync(commander.ActiveTab.MeasureSizesAsync(scope));
        var rename = new Command(CommandId.Rename, () => EditName(EntryNameAction.Rename),
            () => IsCommander() && commander.ActiveTab.Current is not null)
        {
            DefaultShortcuts = [new(VirtualKey.F2), new(VirtualKey.F6, VirtualKeyModifiers.Shift)], RunsInEditor = true,
        };
        var calculateSizes = new Command(CommandId.CalculateFolderSizes, () => Measure(FolderSizeScope.Targets), CanMeasure);
        var calculatePanelSizes = new Command(CommandId.CalculatePanelSizes, () => Measure(FolderSizeScope.Panel), CanMeasure)
        {
            DefaultShortcuts = [new(VirtualKey.Enter, VirtualKeyModifiers.Menu | VirtualKeyModifiers.Shift)],
        };
        var markDifferences = new Command(CommandId.MarkDifferences, () => _ = Work.ObserveAsync(commander.MarkDifferencesAsync()),
            () => IsCommander() && commander.Left.CanCompare && commander.Right.CanCompare)
        {
            DefaultShortcuts = [new(VirtualKey.F2, VirtualKeyModifiers.Shift)],
        };
        var delete = requestDelete is null ? null : new Command(CommandId.Delete,
            () => _ = Work.ObserveAsync(requestDelete(commander.ActiveTab)), HasTargets)
        {
            DefaultShortcuts = [new(VirtualKey.F8), new(VirtualKey.Delete)], RunsInEditor = true,
        };
        Command[] transfers = requestTransfer is null ? [] :
        [
            new(CommandId.Copy, () => _ = Work.ObserveAsync(requestTransfer(commander.ActiveTab, FileOperationKind.Copy)), HasTargets)
            {
                DefaultShortcuts = [new(VirtualKey.F5)], RunsInEditor = true,
            },
            new(CommandId.Move, () => _ = Work.ObserveAsync(requestTransfer(commander.ActiveTab, FileOperationKind.Move)), HasTargets)
            {
                DefaultShortcuts = [new(VirtualKey.F6)], RunsInEditor = true,
            },
        ];

        All = Array.AsReadOnly<Command>([
            new(CommandId.Back, window.Back, () => window.CanGoBack)
            {
                DefaultShortcuts = [new(VirtualKey.Left, VirtualKeyModifiers.Menu), new(VirtualKey.Right, VirtualKeyModifiers.Menu)],
                RunsInEditor = true,
            },
            new(CommandId.ShowCommander, () => window.Show(PageId.Commander), () => window.Page != PageId.Commander),
            new(CommandId.ShowSearch, () => window.Show(PageId.Search), () => window.Page != PageId.Search)
            {
                DefaultShortcuts = [new(VirtualKey.F7, VirtualKeyModifiers.Menu)],
                RunsInEditor = true,
            },
            new(CommandId.ShowOperations, () => window.Show(PageId.Operations), () => window.Page != PageId.Operations),
            rename,
            .. transfers,
            new(CommandId.NewFolder, () => EditName(EntryNameAction.CreateFolder),
                () => IsCommander() && commander.ActiveTab.HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.F7)], RunsInEditor = true,
            },
            .. (delete is null ? Array.Empty<Command>() : new[] { delete }),
            calculateSizes,
            calculatePanelSizes,
            markDifferences,
            new(CommandId.RefreshFolder, () => commander.ActiveTab.Refresh(),
                () => IsCommander() && commander.ActiveTab.HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.R, VirtualKeyModifiers.Control)], RunsInEditor = true,
            },
            new(CommandId.ToggleHiddenFiles, commander.ToggleHiddenFiles, IsCommander),
            new(CommandId.SwapPanels, commander.SwapPanels, IsCommander)
            {
                DefaultShortcuts = [new(VirtualKey.U, VirtualKeyModifiers.Control)], RunsInEditor = true,
            },
            new(CommandId.OpenTerminal, () => _ = Work.ObserveAsync(window.CommandLine.OpenTerminalAsync()),
                () => IsCommander() && commander.ActiveTab.HasFolder),
            new(CommandId.Exit, exit),
            new(CommandId.FolderBack, () => Go(-1), () => IsCommander() && commander.ActiveTab.CanGoBack)
            {
                DefaultShortcuts = [new(VirtualKey.Left, VirtualKeyModifiers.Menu)], RunsInEditor = true,
            },
            new(CommandId.FolderForward, () => Go(1), () => IsCommander() && commander.ActiveTab.CanGoForward)
            {
                DefaultShortcuts = [new(VirtualKey.Right, VirtualKeyModifiers.Menu)], RunsInEditor = true,
            },
            new(CommandId.ParentFolder, () => _ = Work.ObserveAsync(commander.ActiveTab.UpAsync()),
                () => IsCommander() && commander.ActiveTab.Parent is { Length: > 0 })
            {
                DefaultShortcuts = [new(VirtualKey.PageUp, VirtualKeyModifiers.Control)],
                RunsInEditor = true,
            },
            new(CommandId.DriveRoot, () =>
            {
                var tab = commander.ActiveTab;
                if (tab.Root is { } root)
                    _ = Work.ObserveAsync(tab.NavigateAsync(root));
            }, CanOpenRoot),
            new(CommandId.LeftDrives, () => showMenu(Side.Left, FolderMenu.Drives), IsCommander)
            {
                DefaultShortcuts = [new(VirtualKey.F1, VirtualKeyModifiers.Menu)], RunsInEditor = true,
            },
            new(CommandId.RightDrives, () => showMenu(Side.Right, FolderMenu.Drives), IsCommander)
            {
                DefaultShortcuts = [new(VirtualKey.F2, VirtualKeyModifiers.Menu)], RunsInEditor = true,
            },
            new(CommandId.FolderHistory, () => showMenu(commander.ActiveSide, FolderMenu.History), IsCommander)
            {
                DefaultShortcuts = [new(VirtualKey.Down, VirtualKeyModifiers.Menu)], RunsInEditor = true,
            },
            new(CommandId.Favorites, () => showMenu(commander.ActiveSide, FolderMenu.Favorites), IsCommander)
            {
                DefaultShortcuts = [new(VirtualKey.D, VirtualKeyModifiers.Control)],
            },
            .. (editPath is null ? Array.Empty<Command>() :
            [
                new(CommandId.EditPath, () => editPath(commander.ActiveSide), IsCommander)
                {
                    DefaultShortcuts = [new(VirtualKey.L, VirtualKeyModifiers.Control)], RunsInEditor = true,
                },
            ]),
        ]);
        _defaults = All.SelectMany(command => command.DefaultShortcuts.Select(shortcut => (shortcut, command)))
            .GroupBy(binding => binding.shortcut, binding => binding.command)
            .ToDictionary(group => group.Key, group => group.ToArray());
        _shortcuts = _defaults;

        window.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MainViewModel.Page))
            {
                Refresh();
            }
        };
        commander.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(Commander.ActiveSide))
                Refresh();
        };
        commander.Left.HistoryChanged += (_, _) => Refresh();
        commander.Right.HistoryChanged += (_, _) => Refresh();
        commander.Left.PropertyChanged += OnTabChanged;
        commander.Right.PropertyChanged += OnTabChanged;

        void OnTabChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
        {
            if (change.PropertyName is nameof(Tab.Rows) or nameof(Tab.CanCompare))
                markDifferences.Refresh();
            if (!ReferenceEquals(sender, commander.ActiveTab))
                return;
            if (change.PropertyName is nameof(Tab.Current) or nameof(Tab.Rows))
                rename.Refresh();
            if (change.PropertyName is nameof(Tab.HasSelection) or nameof(Tab.Rows) or nameof(Tab.CanCompare))
            {
                delete?.Refresh();
                foreach (var transfer in transfers)
                    transfer.Refresh();
            }
            if (change.PropertyName is nameof(Tab.IsMeasuring) or nameof(Tab.Rows))
            {
                calculateSizes.Refresh();
                calculatePanelSizes.Refresh();
            }
        }
    }

    public IReadOnlyList<Command> All { get; }
    internal IEnumerable<Shortcut> Shortcuts => _shortcuts.Keys;
    internal event Action? ShortcutsChanged;

    // Apply validated overrides on the window thread so observers can update accelerator registrations.
    internal void SetOverrides(IReadOnlyDictionary<Shortcut, CommandId> overrides)
    {
        var shortcuts = new Dictionary<Shortcut, Command[]>(_defaults);
        foreach (var (shortcut, id) in overrides)
            shortcuts[shortcut] = [All.Single(command => command.Id == id)];

        _shortcuts = shortcuts;
        ShortcutsChanged?.Invoke();
    }

    internal Shortcut? PrimaryShortcut(Command command)
    {
        foreach (var shortcut in command.DefaultShortcuts)
        {
            if (_shortcuts.TryGetValue(shortcut, out var commands) && Array.IndexOf(commands, command) >= 0)
                return shortcut;
        }

        foreach (var (shortcut, commands) in _shortcuts)
        {
            if (Array.IndexOf(commands, command) >= 0)
                return shortcut;
        }

        return null;
    }

    public Command? Resolve(Shortcut shortcut, bool editingText)
    {
        if (!_shortcuts.TryGetValue(shortcut, out var commands) || (editingText && shortcut.IsReservedInEditor))
            return null;

        foreach (var command in commands)
        {
            if ((!editingText || command.RunsInEditor) && command.CanExecute(null))
                return command;
        }

        return null;
    }

    private void Refresh()
    {
        foreach (var command in All)
            command.Refresh();
    }
}
