using System.Windows.Input;
using Syno.Files;
using Syno.SyCo.Models;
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

/// <summary>
/// What the commands ask of the window and of other features, beyond the constructor's own
/// delegates. A member left null leaves its commands out of the table.
/// </summary>
internal sealed record CommandActions
{
    internal PanelClipboard? Clipboard { get; init; }
    internal PanelShell? Shell { get; init; }

    /// <summary>Asks for the mask of Select (true) or Unselect; null when the person cancels.</summary>
    internal Func<bool, Task<NameMask?>>? RequestMask { get; init; }

    /// <summary>Opens the file at this path in a Viewer window.</summary>
    internal Action<string>? View { get; init; }
    internal Func<Tab, Task>? MultiRename { get; init; }
    internal Action? SynchronizeFolders { get; init; }

    /// <summary>Compares the two files the panels' selections give, or says why they give none.</summary>
    internal Func<Task>? CompareByContent { get; init; }

    /// <summary>Asks for the names to find below this folder; null when the person cancels.</summary>
    internal Func<string, Task<string?>>? RequestFindText { get; init; }
    internal PanelListing? Listing { get; init; }
    internal Func<Task>? ShowSearchSyntax { get; init; }
    internal Func<Task>? ShowAbout { get; init; }

    /// <summary>Asks how the marked entries' attributes and date change, then starts the change.</summary>
    internal Func<Tab, Task>? ChangeAttributes { get; init; }
}

public sealed class CommandTable
{
    private readonly Dictionary<Shortcut, Command[]> _defaults;
    private Dictionary<Shortcut, Command[]> _shortcuts;

    internal CommandTable(MainViewModel window, Action exit, Action<Side, FolderMenu> showMenu,
        Func<EntryNamePrompt, Task<string?>> requestName, Func<Tab, Task>? requestDelete,
        Func<Tab, FileOperationKind, Task>? requestTransfer, Action<Side>? editPath, CommandActions? actions = null)
    {
        var commander = window.Commander;
        actions ??= new();
        bool IsCommander() => window.Page == PageId.Commander;
        bool HasFolder() => IsCommander() && commander.ActiveTab.HasFolder;
        bool HasFile() => IsCommander() && commander.ActiveTab.Current is { Entry.IsDirectory: false };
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

        Command[] selection =
        [
            new(CommandId.SelectAll, () => commander.ActiveTab.MarkAll(), HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.A, VirtualKeyModifiers.Control)],
            },
            new(CommandId.InvertSelection, () => commander.ActiveTab.InvertMarks(), HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.Multiply)],
            },
            .. (actions.RequestMask is not { } requestMask ? Array.Empty<Command>() :
            [
                new(CommandId.SelectByMask, () => _ = Work.ObserveAsync(MarkByMaskAsync(requestMask, select: true)), HasFolder)
                {
                    DefaultShortcuts = [new(VirtualKey.Add)],
                },
                new(CommandId.UnselectByMask, () => _ = Work.ObserveAsync(MarkByMaskAsync(requestMask, select: false)), HasFolder)
                {
                    DefaultShortcuts = [new(VirtualKey.Subtract)],
                },
            ]),
        ];
        async Task MarkByMaskAsync(Func<bool, Task<NameMask?>> requestMask, bool select)
        {
            if (await requestMask(select) is { } mask)
                commander.ActiveTab.MarkMatching(mask, select);
        }
        async Task FindInPanelAsync(Func<string, Task<string?>> requestText)
        {
            var tab = commander.ActiveTab;
            if (await requestText(tab.Path) is { Length: > 0 } text)
                await tab.FindAsync(text);
        }

        bool HasFocus() => IsCommander() && commander.ActiveTab.Current is not null;
        var selectSameExtension = new Command(CommandId.SelectSameExtension,
            () => commander.ActiveTab.MarkSameExtension(select: true), HasFocus)
        {
            DefaultShortcuts = [new(VirtualKey.Add, VirtualKeyModifiers.Menu)],
        };
        var unselectSameExtension = new Command(CommandId.UnselectSameExtension,
            () => commander.ActiveTab.MarkSameExtension(select: false), HasFocus)
        {
            DefaultShortcuts = [new(VirtualKey.Subtract, VirtualKeyModifiers.Menu)],
        };
        var showOnlyMarked = new Command(CommandId.ShowOnlyMarked, () => commander.ActiveTab.ShowOnlyMarked(),
            () => IsCommander() && commander.ActiveTab is { HasMarks: true, Search: null });
        var hideEqual = new Command(CommandId.HideEqualEntries, () => _ = Work.ObserveAsync(commander.HideEqualEntriesAsync()),
            () => IsCommander() && commander.Left.CanCompare && commander.Right.CanCompare);
        var showAll = new Command(CommandId.ShowAllEntries, () => commander.ActiveTab.ClearFilter(),
            () => IsCommander() && commander.ActiveTab.Filter is not null)
        {
            DefaultShortcuts = [new(VirtualKey.F10, VirtualKeyModifiers.Control)],
        };
        Command[] panelView =
        [
            selectSameExtension,
            unselectSameExtension,
            new(CommandId.RestoreSelection, () => commander.ActiveTab.RestoreMarks(), HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.Divide)],
            },
            new(CommandId.QuickFilter, () => commander.ActiveTab.QuickSearch.StartFilter(), HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.S, VirtualKeyModifiers.Control)],
            },
            .. (actions.RequestFindText is not { } requestFindText ? Array.Empty<Command>() :
            [
                new(CommandId.FindInPanel, () => _ = Work.ObserveAsync(FindInPanelAsync(requestFindText)), HasFolder)
                {
                    DefaultShortcuts = [new(VirtualKey.F, VirtualKeyModifiers.Control)],
                },
            ]),
            showOnlyMarked,
            hideEqual,
            showAll,
            new(CommandId.ShowInLeftPanel, () => _ = Work.ObserveAsync(commander.ShowInPanelAsync(Side.Left)), HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.Left, VirtualKeyModifiers.Control)],
            },
            new(CommandId.ShowInRightPanel, () => _ = Work.ObserveAsync(commander.ShowInPanelAsync(Side.Right)), HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.Right, VirtualKeyModifiers.Control)],
            },
        ];

        // These act on the marked entries, or on the cursor's entry when nothing is marked.
        List<Command> onTargets = [.. transfers];
        Command[] clipboard = [];
        if (actions.Clipboard is { } files)
        {
            clipboard =
            [
                new(CommandId.CutToClipboard, () => _ = Work.ObserveAsync(files.PutFilesAsync(move: true)), HasTargets)
                {
                    DefaultShortcuts = [new(VirtualKey.X, VirtualKeyModifiers.Control)],
                },
                new(CommandId.CopyToClipboard, () => _ = Work.ObserveAsync(files.PutFilesAsync(move: false)), HasTargets)
                {
                    DefaultShortcuts = [new(VirtualKey.C, VirtualKeyModifiers.Control), new(VirtualKey.Insert, VirtualKeyModifiers.Control)],
                },
                new(CommandId.PasteFromClipboard, () => _ = Work.ObserveAsync(files.PasteAsync()), HasFolder)
                {
                    DefaultShortcuts = [new(VirtualKey.V, VirtualKeyModifiers.Control), new(VirtualKey.Insert, VirtualKeyModifiers.Shift)],
                },
                new(CommandId.CopyPaths, () => _ = Work.ObserveAsync(files.PutTextAsync(fullPaths: true)), HasTargets)
                {
                    DefaultShortcuts = [new(VirtualKey.C, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)],
                },
                new(CommandId.CopyNames, () => _ = Work.ObserveAsync(files.PutTextAsync(fullPaths: false)), HasTargets),
            ];
            onTargets.AddRange(clipboard.Where(static command => command.Id != CommandId.PasteFromClipboard));
        }

        Command[] shell = actions.Shell is not { } windows ? [] :
        [
            new(CommandId.ShowInExplorer, () => _ = Work.ObserveAsync(windows.ShowInExplorerAsync()), HasFolder),
            new(CommandId.ShowProperties, () => _ = Work.ObserveAsync(windows.ShowPropertiesAsync()), HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.Enter, VirtualKeyModifiers.Menu)],
            },
            new(CommandId.OpenFolderInExplorer, () => _ = Work.ObserveAsync(windows.OpenFolderInExplorerAsync()), HasFolder),
            new(CommandId.ShowFolderProperties, () => _ = Work.ObserveAsync(windows.ShowFolderPropertiesAsync()), HasFolder),
        ];
        var edit = actions.Shell is not { } editor ? null : new Command(CommandId.Edit,
            () => _ = Work.ObserveAsync(editor.EditAsync()), HasFile)
        {
            DefaultShortcuts = [new(VirtualKey.F4)], RunsInEditor = true,
        };
        var newFile = actions.Shell is not { } fileEditor ? null : new Command(CommandId.NewFile,
            () => _ = Work.ObserveAsync(CreateFileAsync(fileEditor)), () => IsCommander() && commander.ActiveTab.HasFolder)
        {
            DefaultShortcuts = [new(VirtualKey.F4, VirtualKeyModifiers.Shift)], RunsInEditor = true,
        };
        async Task CreateFileAsync(PanelShell opener)
        {
            if (await commander.ActiveTab.EditNameAsync(EntryNameAction.CreateFile, requestName) is { } file)
                await opener.EditAsync(file);
        }
        // No default key: Total Commander gives Change Attributes none.
        var changeAttributes = actions.ChangeAttributes is not { } requestAttributes ? null
            : new Command(CommandId.ChangeAttributes, () => _ = Work.ObserveAsync(requestAttributes(commander.ActiveTab)), HasTargets);
        if (changeAttributes is not null)
            onTargets.Add(changeAttributes);
        Command[] listing = actions.Listing is not { } rows ? [] :
        [
            new(CommandId.CopyDetails, () => _ = Work.ObserveAsync(rows.CopyAsync()), HasFolder),
            new(CommandId.SaveListing, () => _ = Work.ObserveAsync(rows.SaveAsync()), HasFolder),
        ];
        Command[] help =
        [
            .. (actions.ShowSearchSyntax is not { } showSyntax ? Array.Empty<Command>() :
                [new(CommandId.SearchSyntax, () => _ = Work.ObserveAsync(showSyntax()))]),
            .. (actions.ShowAbout is not { } showAbout ? Array.Empty<Command>() :
                [new(CommandId.About, () => _ = Work.ObserveAsync(showAbout()))]),
        ];

        var view = actions.View is not { } showViewer ? null : new Command(CommandId.View, () =>
        {
            if (commander.ActiveTab.Current is { Entry.IsDirectory: false } row)
                showViewer(Path.Join(row.Folder, row.Name));
        }, HasFile)
        {
            DefaultShortcuts = [new(VirtualKey.F3)], RunsInEditor = true,
        };
        var multiRename = actions.MultiRename is not { } openMultiRename ? null : new Command(CommandId.MultiRename,
            () => _ = Work.ObserveAsync(openMultiRename(commander.ActiveTab)), HasTargets)
        {
            DefaultShortcuts = [new(VirtualKey.M, VirtualKeyModifiers.Control)], RunsInEditor = true,
        };
        if (multiRename is not null)
            onTargets.Add(multiRename);
        var synchronize = actions.SynchronizeFolders is not { } showSynchronize ? null
            : new Command(CommandId.SynchronizeFolders, showSynchronize, IsCommander);
        // No default key: Total Commander gives it none, and gozler-ui's Ctrl+Shift+C is Copy path here.
        var compare = actions.CompareByContent is not { } compareFiles ? null
            : new Command(CommandId.CompareByContent, () => _ = Work.ObserveAsync(compareFiles()), HasFolder);
        if (compare is not null)
            onTargets.Add(compare);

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
            .. (view is null ? Array.Empty<Command>() : new[] { view }),
            .. (edit is null ? Array.Empty<Command>() : new[] { edit }),
            rename,
            .. (multiRename is null ? Array.Empty<Command>() : new[] { multiRename }),
            .. transfers,
            new(CommandId.NewFolder, () => EditName(EntryNameAction.CreateFolder),
                () => IsCommander() && commander.ActiveTab.HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.F7)], RunsInEditor = true,
            },
            .. (newFile is null ? Array.Empty<Command>() : new[] { newFile }),
            .. (delete is null ? Array.Empty<Command>() : new[] { delete }),
            .. (changeAttributes is null ? Array.Empty<Command>() : new[] { changeAttributes }),
            .. clipboard,
            .. listing,
            .. selection,
            .. shell,
            calculateSizes,
            calculatePanelSizes,
            markDifferences,
            .. panelView,
            .. (synchronize is null ? Array.Empty<Command>() : new[] { synchronize }),
            .. (compare is null ? Array.Empty<Command>() : new[] { compare }),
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
            .. help,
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
        commander.Left.PropertyChanged += OnPanelViewChanged;
        commander.Right.PropertyChanged += OnPanelViewChanged;

        void OnPanelViewChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
        {
            if (change.PropertyName is nameof(Tab.Rows) or nameof(Tab.CanCompare))
                hideEqual.Refresh();
            if (!ReferenceEquals(sender, commander.ActiveTab))
                return;
            if (change.PropertyName is nameof(Tab.Current) or nameof(Tab.Rows))
            {
                selectSameExtension.Refresh();
                unselectSameExtension.Refresh();
            }
            if (change.PropertyName is nameof(Tab.HasMarks) or nameof(Tab.Rows))
                showOnlyMarked.Refresh();
            if (change.PropertyName is nameof(Tab.Rows))
                showAll.Refresh();
        }

        void OnTabChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
        {
            if (change.PropertyName is nameof(Tab.Rows) or nameof(Tab.CanCompare))
                markDifferences.Refresh();
            if (!ReferenceEquals(sender, commander.ActiveTab))
                return;
            if (change.PropertyName is nameof(Tab.Current) or nameof(Tab.Rows))
            {
                rename.Refresh();
                view?.Refresh();
                edit?.Refresh();
            }
            if (change.PropertyName is nameof(Tab.HasSelection) or nameof(Tab.Rows) or nameof(Tab.CanCompare))
            {
                delete?.Refresh();
                foreach (var command in onTargets)
                    command.Refresh();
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
