using System.Collections.Immutable;
using System.ComponentModel;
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

public sealed class Command : ICommand, INotifyPropertyChanged
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;
    private readonly Func<bool>? _isOn;

    /// <param name="isOn">Whether the state the command switches is on; null for a command that switches no state.</param>
    internal Command(CommandId id, Action execute, Func<bool>? canExecute = null, Func<bool>? isOn = null)
    {
        Id = id;
        _execute = execute;
        _canExecute = canExecute;
        _isOn = isOn;
        LastAnswer = canExecute?.Invoke() ?? true;
        IsOn = ReadIsOn();
    }

    /// <summary>The command's identity, which also names its caption (<see cref="Strings.Caption"/>).</summary>
    public CommandId Id { get; }
    internal IReadOnlyList<Shortcut> DefaultShortcuts { get; init; } = [];
    public bool RunsInEditor { get; init; }

    /// <summary>The command's act on a <see cref="CommandTarget"/> in place of the active panel; null when it has none.</summary>
    internal Action<CommandTarget>? ForTarget { get; init; }

    /// <summary>Whether <see cref="ForTarget"/> takes this target; null when it takes every target.</summary>
    internal Func<CommandTarget, bool>? CanTarget { get; init; }

    /// <summary>
    /// The command reads the active panel's selection or cursor. Without a <see cref="ForTarget"/> it stays off for a
    /// target, so a key pressed in the folder tree never acts on panel entries the person is not working in.
    /// </summary>
    internal bool ActsOnSelection { get; set; }

    public event EventHandler? CanExecuteChanged;

    /// <summary>
    /// <see cref="CanExecute"/> for the active panel as the last <see cref="Refresh"/> found it.
    /// <see cref="CanExecuteChanged"/> is raised only when a refresh changes it. <see cref="CanExecute"/> asks the
    /// predicate each time, so a change that no refresh saw delays only how a menu item looks, never what a key does.
    /// </summary>
    internal bool LastAnswer { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Whether the state the command switches is on, as the last <see cref="Refresh"/> found it; null for a command that
    /// switches no state. A menu shows it as the item's check.
    /// </summary>
    public bool? IsOn { get; private set; }

    /// <returns>Whether the state the command switches is on now; null for a command that switches no state.</returns>
    internal bool? ReadIsOn() => _isOn?.Invoke();

    /// <param name="parameter">A <see cref="CommandTarget"/>, or null for the active panel.</param>
    public bool CanExecute(object? parameter) => parameter is CommandTarget target
        ? ForTarget is not null ? target.HasFolder && (CanTarget?.Invoke(target) ?? true) : !ActsOnSelection && (_canExecute?.Invoke() ?? true)
        : _canExecute?.Invoke() ?? true;

    /// <param name="parameter">A <see cref="CommandTarget"/>, or null for the active panel.</param>
    public void Execute(object? parameter)
    {
        if (!CanExecute(parameter))
            return;
        if (parameter is CommandTarget target && ForTarget is { } act)
            act(target);
        else
            _execute();
    }

    internal void Refresh()
    {
        if (_canExecute?.Invoke() is { } answer && answer != LastAnswer)
        {
            LastAnswer = answer;
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }
        if (ReadIsOn() is { } isOn && isOn != IsOn)
        {
            IsOn = isOn;
            PropertyChanged?.Invoke(this, new(nameof(IsOn)));
        }
    }
}

/// <summary>
/// One entry, named by its full path, that a command acts on in place of the active panel's selection: a folder of the
/// folder tree. A menu passes it as the command's parameter, and so does a key pressed there.
/// </summary>
internal sealed record CommandTarget(string Path)
{
    /// <summary>
    /// The folder tree has the keyboard but no folder to act on. Every command that acts on a selection is off, so a key
    /// pressed there never falls through to the panel's selection.
    /// </summary>
    internal static CommandTarget NoFolder { get; } = new(string.Empty);

    internal bool HasFolder => Path.Length > 0;

    /// <summary>False for a drive's or a share's root, which no folder holds, so Copy, Move, Rename and Delete leave it.</summary>
    internal bool HasParent => System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(Path)) is { Length: > 0 };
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

    /// <summary>Asks for a panel's filter by mask, starting from the mask it has; null when the person cancels.</summary>
    internal Func<string?, Task<NameMask?>>? RequestFilterMask { get; init; }

    /// <summary>Opens a Viewer window on the file at the index in the files, which N and P move through.</summary>
    internal Action<ImmutableArray<string>, int>? View { get; init; }
    internal Func<Tab, Task>? MultiRename { get; init; }
    internal Action? SynchronizeFolders { get; init; }

    /// <summary>Compares the two files the panels' selections give, or says why they give none.</summary>
    internal Func<Task>? CompareByContent { get; init; }

    /// <summary>Asks for the names to find below this folder; null when the person cancels.</summary>
    internal Func<string, Task<string?>>? RequestFindText { get; init; }
    internal PanelListing? Listing { get; init; }
    internal Func<Task>? ShowSearchSyntax { get; init; }
    internal Func<Task>? ShowAbout { get; init; }

    /// <summary>Asks GitHub for a newer release of pSyCo and shows what it found.</summary>
    internal Func<Task>? CheckForUpdates { get; init; }

    /// <summary>Asks how the marked entries' attributes and date change, then starts the change.</summary>
    internal Func<Tab, Task>? ChangeAttributes { get; init; }

    /// <summary>Lists the programs that use the marked entries and frees the ones the person chooses.</summary>
    internal Func<Tab, Task>? Unlock { get; init; }

    /// <summary>Asks how to write the checksums of the marked entries, then starts the Create.</summary>
    internal Func<Tab, Task>? CreateChecksums { get; init; }

    /// <summary>Verifies the marked checksum files and shows their outcomes.</summary>
    internal Func<Tab, Task>? VerifyChecksums { get; init; }

    /// <summary>Checks the one marked file against the checksum on the clipboard and shows the outcome.</summary>
    internal Func<Tab, Task>? VerifyClipboardChecksum { get; init; }

    /// <summary>Asks for the new name or folder of a copy of the marked entries into their own folder, then starts it.</summary>
    internal Func<Tab, Task>? CopyToSameFolder { get; init; }

    /// <summary>Asks for a folder, then writes a shortcut file to each marked entry there.</summary>
    internal Func<Tab, Task>? CreateShortcuts { get; init; }

    /// <summary>Opens the file at this path inside the archive in a Viewer window.</summary>
    internal Action<OpenedArchive, ImmutableArray<string>, int>? ViewArchiveFiles { get; init; }

    /// <summary>Asks where the marked archives go, then starts one Unpack for each.</summary>
    internal Func<Tab, Task>? Unpack { get; init; }

    /// <summary>Asks for the new archive's name and format, then starts the Pack of the marked entries.</summary>
    internal Func<Tab, Task>? Pack { get; init; }

    /// <summary>Starts one Test for each marked archive: every file is read and checked, and nothing is written.</summary>
    internal Func<Tab, Task>? TestArchives { get; init; }

    /// <summary>Puts the keyboard focus on the current folder in the path bar of the side's panel.</summary>
    internal Action<Side>? FocusPathBar { get; init; }

    /// <summary>Puts the keyboard in the title bar search.</summary>
    internal Action? ShowTitleSearch { get; init; }

    /// <summary>Asks for a tab's name, given its folder and its present name; null when the person cancels.</summary>
    internal Func<string, string?, Task<string?>>? RequestTabName { get; init; }

    /// <summary>Shows the tabs of both sides as a menu, to show one of them.</summary>
    internal Action? ShowTabList { get; init; }

    /// <summary>Save tabs to file and Load tabs from file.</summary>
    internal TabFile? TabFile { get; init; }

    /// <summary>Save selection to file, and Load selection from a file or the clipboard.</summary>
    internal MarkList? MarkList { get; init; }

    /// <summary>Shows the folder tree of the active panel's drive, to open a folder of it in the panel.</summary>
    internal Func<Task>? ShowFolderTree { get; init; }

    /// <summary>Asks where to look and what copies share, then shows the duplicate files in the panel.</summary>
    internal Func<Tab, Task>? FindDuplicates { get; init; }

    /// <summary>Asks which copy of each group of duplicates stays unmarked, offering this folder; null when the person cancels.</summary>
    internal Func<string, Task<DuplicateKeep?>>? RequestDuplicateKeep { get; init; }

    /// <summary>Copy or Move of a <see cref="CommandTarget"/>'s entry: the panel's question, then the operation.</summary>
    internal Func<string, FileOperationKind, Task>? TransferTarget { get; init; }

    /// <summary>Delete of a <see cref="CommandTarget"/>'s entry: the panel's question, then the operation.</summary>
    internal Func<string, Task>? DeleteTarget { get; init; }

    /// <summary>Asks for a new name of a <see cref="CommandTarget"/>'s folder, then renames it.</summary>
    internal Func<string, Task>? RenameTarget { get; init; }

    /// <summary>Asks for a name, then creates a folder inside a <see cref="CommandTarget"/>'s folder.</summary>
    internal Func<string, Task>? CreateFolderInTarget { get; init; }
}

public sealed class CommandTable
{
    internal const VirtualKey BackslashKey = (VirtualKey)220;
    internal const VirtualKey CommaKey = (VirtualKey)188;
    private readonly Dictionary<Shortcut, Command[]> _defaults;
    private Dictionary<Shortcut, Command[]> _shortcuts;
    private ImmutableDictionary<CommandId, ImmutableArray<Shortcut>> _changes =
        ImmutableDictionary<CommandId, ImmutableArray<Shortcut>>.Empty;

    internal CommandTable(MainViewModel window, Action exit, Action<Side, FolderMenu> showMenu,
        Func<EntryNamePrompt, Task<string?>> requestName, Func<Tab, Task>? requestDelete,
        Func<Tab, FileOperationKind, Task>? requestTransfer, Action<Side>? editPath, CommandActions? actions = null)
    {
        var commander = window.Commander;
        actions ??= new();
        // Every change the window, Commander or a shown tab publishes runs every predicate and every isOn (see the
        // subscriptions below), so these read fields and the tab lists only and never enumerate rows or marks.
        bool IsCommander() => window.Page == PageId.Commander;
        bool HasFolder() => IsCommander() && commander.ActiveTab.HasFolder;
        // An archive folder is read only: there only View, Copy and the commands that read names act. Its status line says so.
        bool OnDisk() => commander.ActiveTab.Archive is null;
        bool HasDiskFolder() => HasFolder() && OnDisk();
        bool HasAnyFile() => IsCommander() && commander.ActiveTab.Current is { Entry.IsDirectory: false };
        bool HasFile() => HasAnyFile() && OnDisk();
        bool CanOpenRoot() => IsCommander() && commander.ActiveTab.Root is { } root && commander.ActiveTab.Path != root;
        bool CanMeasure() => IsCommander() && commander.ActiveTab is { HasFolder: true, IsMeasuring: false, Archive: null };
        bool HasAnyTargets() => IsCommander() && commander.ActiveTab.HasSelection;
        bool HasTargets() => HasAnyTargets() && OnDisk();
        // Results of Find in folder and Branch view lie in many folders; Pack takes the entries of one.
        bool HasFolderTargets() => HasTargets() && commander.ActiveTab.Search is null;
        // On the Search page, the commands made with these two act on the selected results.
        Search? Results() => window.Page == PageId.Search ? window.Results : null;
        Action OnActiveList(Func<Task> onTab, Func<Search, Task> onResults) =>
            () => _ = Work.ObserveAsync(Results() is { } results ? onResults(results) : onTab());
        Func<bool> CanOnActiveList(Func<bool> onTab, Func<Search, bool> onResults) =>
            () => Results() is { } results ? onResults(results) : onTab();
        void Go(int step)
        {
            var tab = commander.ActiveTab;
            _ = Work.ObserveAsync(tab.GoToHistoryAsync(tab.HistoryIndex + step));
        }
        void EditName(EntryNameAction action) => _ = Work.ObserveAsync(commander.ActiveTab.EditNameAsync(action, requestName));
        void Measure(FolderSizeScope scope) => _ = Work.ObserveAsync(commander.ActiveTab.MeasureSizesAsync(scope));
        // A command's act on a folder of the folder tree, from the window's act on a path; null when the window gives none.
        static Action<CommandTarget>? OnTarget(Func<string, Task>? act) =>
            act is null ? null : (CommandTarget target) => _ = Work.ObserveAsync(act(target.Path));
        static bool HasParent(CommandTarget target) => target.HasParent;
        Func<string, Task>? TransferTarget(FileOperationKind kind) =>
            actions.TransferTarget is { } transfer ? (string path) => transfer(path, kind) : null;
        var rename = new Command(CommandId.Rename, () => EditName(EntryNameAction.Rename),
            () => IsCommander() && commander.ActiveTab.Current is not null && OnDisk())
        {
            DefaultShortcuts = [new(VirtualKey.F2), new(VirtualKey.F6, VirtualKeyModifiers.Shift)], RunsInEditor = true,
            ForTarget = OnTarget(actions.RenameTarget), CanTarget = HasParent,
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
            OnActiveList(() => requestDelete(commander.ActiveTab), static results => results.DeleteAsync()),
            CanOnActiveList(HasTargets, static results => results.CanOperate))
        {
            DefaultShortcuts = [new(VirtualKey.F8), new(VirtualKey.Delete)], RunsInEditor = true,
            ForTarget = OnTarget(actions.DeleteTarget), CanTarget = HasParent,
        };
        Command[] transfers = requestTransfer is null ? [] :
        [
            new(CommandId.Copy,
                OnActiveList(() => requestTransfer(commander.ActiveTab, FileOperationKind.Copy), static results => results.CopyToFolderAsync()),
                CanOnActiveList(HasAnyTargets, static results => results.CanOperate))
            {
                DefaultShortcuts = [new(VirtualKey.F5)], RunsInEditor = true,
                ForTarget = OnTarget(TransferTarget(FileOperationKind.Copy)),
                CanTarget = HasParent,
            },
            new(CommandId.Move,
                OnActiveList(() => requestTransfer(commander.ActiveTab, FileOperationKind.Move), static results => results.MoveToFolderAsync()),
                CanOnActiveList(HasTargets, static results => results.CanOperate))
            {
                DefaultShortcuts = [new(VirtualKey.F6)], RunsInEditor = true,
                ForTarget = OnTarget(TransferTarget(FileOperationKind.Move)),
                CanTarget = HasParent,
            },
        ];

        // Total Commander's Ctrl+Num − for Unselect all; it gives the others no default key.
        bool HasMarks() => IsCommander() && commander.ActiveTab.HasMarks;
        // Restore selection, which brings saved marks back, acts only on a folder.
        bool HasFolderMarks() => HasMarks() && commander.ActiveTab.Search is null;
        bool HasResultFocus() => HasFocus() && commander.ActiveTab.Search is not null;
        Command MarkSame(CommandId id, SameAs same, bool select, Func<bool> canExecute) =>
            new(id, () => commander.ActiveTab.MarkSame(same, select), canExecute);
        var clearSelection = new Command(CommandId.ClearSelection, () => commander.ActiveTab.ClearMarks(), HasMarks)
        {
            DefaultShortcuts = [new(VirtualKey.Subtract, VirtualKeyModifiers.Control)],
        };
        Command[] sameEntries =
        [
            MarkSame(CommandId.SelectSameName, SameAs.Name, select: true, HasFocus),
            MarkSame(CommandId.UnselectSameName, SameAs.Name, select: false, HasFocus),
            MarkSame(CommandId.SelectSameNameAndExtension, SameAs.NameAndExtension, select: true, HasFocus),
            MarkSame(CommandId.UnselectSameNameAndExtension, SameAs.NameAndExtension, select: false, HasFocus),
            MarkSame(CommandId.SelectSameFolder, SameAs.Folder, select: true, HasResultFocus),
            MarkSame(CommandId.UnselectSameFolder, SameAs.Folder, select: false, HasResultFocus),
        ];
        Command[] savedMarks =
        [
            new(CommandId.SaveSelection, () => commander.ActiveTab.SaveMarks(), HasFolderMarks),
            .. (actions.MarkList is not { } markList ? Array.Empty<Command>() :
            [
                new(CommandId.SaveSelectionToFile, () => _ = Work.ObserveAsync(markList.SaveAsync()), HasMarks),
                new(CommandId.LoadSelectionFromFile, () => _ = Work.ObserveAsync(markList.LoadFileAsync()), HasFolder),
                new(CommandId.LoadSelectionFromClipboard, () => _ = Work.ObserveAsync(markList.LoadClipboardAsync()), HasFolder),
            ]),
        ];
        Command[] markSteps =
        [
            new(CommandId.GoToNextSelected, () => commander.ActiveTab.GoToMark(forward: true), HasMarks),
            new(CommandId.GoToPreviousSelected, () => commander.ActiveTab.GoToMark(forward: false), HasMarks),
        ];
        Command[] onMarks = [clearSelection, .. sameEntries, .. savedMarks, .. markSteps];

        Command[] selection =
        [
            new(CommandId.SelectAll, () => commander.ActiveTab.MarkAll(), HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.A, VirtualKeyModifiers.Control)],
            },
            clearSelection,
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
        // Total Commander offers Select duplicate files on the list a duplicate search fed, once the search ends.
        bool HasDuplicates() => IsCommander() &&
            commander.ActiveTab.Search is { Kind: PanelSearchKind.Duplicates, State: not PanelSearchState.Searching };
        async Task SelectDuplicatesAsync(Func<string, Task<DuplicateKeep?>> requestKeep)
        {
            var tab = commander.ActiveTab;
            if (tab.Search is not { } search)
                return;
            if (await requestKeep(tab.Current?.Folder ?? search.Folder) is { } keep && ReferenceEquals(tab.Search, search))
                tab.MarkDuplicates(keep);
        }
        var selectDuplicates = actions.RequestDuplicateKeep is not { } requestKeep ? null
            : new Command(CommandId.SelectDuplicates, () => _ = Work.ObserveAsync(SelectDuplicatesAsync(requestKeep)), HasDuplicates);

        bool HasFocus() => IsCommander() && commander.ActiveTab.Current is not null;
        var selectSameExtension = new Command(CommandId.SelectSameExtension,
            () => commander.ActiveTab.MarkSame(SameAs.Extension, select: true), HasFocus)
        {
            DefaultShortcuts = [new(VirtualKey.Add, VirtualKeyModifiers.Menu)],
        };
        var unselectSameExtension = new Command(CommandId.UnselectSameExtension,
            () => commander.ActiveTab.MarkSame(SameAs.Extension, select: false), HasFocus)
        {
            DefaultShortcuts = [new(VirtualKey.Subtract, VirtualKeyModifiers.Menu)],
        };
        // No default key: Total Commander gives Only selected files none. The same command shows all entries again.
        var showOnlyMarked = new Command(CommandId.ShowOnlyMarked, () => commander.ActiveTab.ToggleOnlyMarked(),
            () => IsCommander() && commander.ActiveTab.Search is null &&
                (commander.ActiveTab.HasMarks || commander.ActiveTab.Filter is RowFilter.Marked));
        var showInLeftPanel = new Command(CommandId.ShowInLeftPanel,
            () => _ = Work.ObserveAsync(commander.ShowInPanelAsync(Side.Left)), HasFolder)
        {
            DefaultShortcuts = [new(VirtualKey.Left, VirtualKeyModifiers.Control)],
        };
        var showInRightPanel = new Command(CommandId.ShowInRightPanel,
            () => _ = Work.ObserveAsync(commander.ShowInPanelAsync(Side.Right)), HasFolder)
        {
            DefaultShortcuts = [new(VirtualKey.Right, VirtualKeyModifiers.Control)],
        };
        var hideEqual = new Command(CommandId.HideEqualEntries, () => _ = Work.ObserveAsync(commander.HideEqualEntriesAsync()),
            () => IsCommander() && commander.Left.CanCompare && commander.Right.CanCompare);
        var showAll = new Command(CommandId.ShowAllEntries, () => commander.ActiveTab.ShowAll(),
            () => IsCommander() && (commander.ActiveTab.Filter is not null || commander.ActiveTab.MaskFilter is not null))
        {
            DefaultShortcuts = [new(VirtualKey.F10, VirtualKeyModifiers.Control)],
        };
        // Total Commander's keys. The filter by mask leaves search results whole, so both act while the folder shows.
        bool ShowsFolder() => HasFolder() && commander.ActiveTab.Search is null;
        // Filter by mask is no switch, because a second press asks for a new mask; its check says that the panel has a
        // mask other than Show only programs' own.
        var filterByMask = actions.RequestFilterMask is not { } requestFilterMask ? null
            : new Command(CommandId.FilterByMask, () => _ = Work.ObserveAsync(FilterByMaskAsync(requestFilterMask)), ShowsFolder,
                isOn: () => commander.ActiveTab is { MaskFilter: not null, ShowsOnlyPrograms: false })
            {
                DefaultShortcuts = [new(VirtualKey.F12, VirtualKeyModifiers.Control)],
            };
        var showOnlyPrograms = new Command(CommandId.ShowOnlyPrograms, () => commander.ActiveTab.ToggleOnlyPrograms(), ShowsFolder)
        {
            DefaultShortcuts = [new(VirtualKey.F11, VirtualKeyModifiers.Control)],
        };
        async Task FilterByMaskAsync(Func<string?, Task<NameMask?>> requestFilterMask)
        {
            var tab = commander.ActiveTab;
            if (await requestFilterMask(tab.MaskFilter?.Text) is { } mask)
                tab.SetMaskFilter(mask);
        }
        bool IsTreeShown() => commander.Cover == PanelCover.FolderTree;
        Command[] panelView =
        [
            selectSameExtension,
            unselectSameExtension,
            .. sameEntries,
            new(CommandId.RestoreSelection, () => commander.ActiveTab.RestoreMarks(), HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.Divide)],
            },
            .. savedMarks,
            .. markSteps,
            new(CommandId.QuickFilter, () => commander.ActiveTab.QuickSearch.StartFilter(), HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.S, VirtualKeyModifiers.Control)],
            },
            .. (actions.RequestFindText is not { } requestFindText ? Array.Empty<Command>() :
            [
                new(CommandId.FindInPanel, () => _ = Work.ObserveAsync(FindInPanelAsync(requestFindText)), HasDiskFolder)
                {
                    DefaultShortcuts = [new(VirtualKey.F, VirtualKeyModifiers.Control)],
                },
            ]),
            // No default keys: Total Commander reaches both through Find Files and the selection key there.
            .. (actions.FindDuplicates is not { } findDuplicates ? Array.Empty<Command>() :
                [new(CommandId.FindDuplicates, () => _ = Work.ObserveAsync(findDuplicates(commander.ActiveTab)), HasDiskFolder)]),
            .. (selectDuplicates is null ? Array.Empty<Command>() : [selectDuplicates]),
            new(CommandId.BranchView, () => _ = Work.ObserveAsync(commander.ActiveTab.ToggleBranchAsync()), HasDiskFolder,
                isOn: () => commander.ActiveTab.Search is { IsBranch: true })
            {
                DefaultShortcuts = [new(VirtualKey.B, VirtualKeyModifiers.Control)],
            },
            new(CommandId.QuickView, commander.ToggleQuickView, IsCommander, isOn: () => commander.Cover == PanelCover.QuickView)
            {
                DefaultShortcuts = [new(VirtualKey.Q, VirtualKeyModifiers.Control)],
            },
            // Total Commander's keys. Both show the folder tree in place of the panel that is not active.
            new(CommandId.SeparateTree, commander.ToggleSeparateTree, IsCommander)
            {
                DefaultShortcuts = [new(VirtualKey.F8, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)],
            },
            new(CommandId.TreeInPanel, commander.ToggleTreeInPanel, IsCommander, isOn: IsTreeShown)
            {
                DefaultShortcuts = [new(VirtualKey.F8, VirtualKeyModifiers.Control)],
            },
            // Quick View's key on the Search page, where the same pane shows below the results; gozler-ui gives it none.
            new(CommandId.Inspector, window.ToggleSearchInspector, () => window.Page == PageId.Search)
            {
                DefaultShortcuts = [new(VirtualKey.Q, VirtualKeyModifiers.Control)], RunsInEditor = true,
            },
            showOnlyMarked,
            hideEqual,
            .. (filterByMask is null ? Array.Empty<Command>() : [filterByMask]),
            showOnlyPrograms,
            showAll,
            showInLeftPanel,
            showInRightPanel,
            // Total Commander's Target = Source; it has no default key there either.
            new(CommandId.ShowFolderInOtherPanel, () =>
            {
                var source = commander.ActiveTab;
                commander.CloseCover();
                _ = Work.ObserveAsync(commander.OtherTab.NavigateAsync(source.Path));
            }, HasFolder),
        ];
        // Total Commander's keys; the same key again reverses the order, as a second click on the header does.
        Command SortBy(CommandId id, EntryColumn column, VirtualKey key) =>
            new(id, () => commander.ActiveTab.SortBy(column), IsCommander)
            {
                DefaultShortcuts = [new(key, VirtualKeyModifiers.Control)],
            };
        Command[] sorting =
        [
            SortBy(CommandId.SortByName, EntryColumn.Name, VirtualKey.F3),
            SortBy(CommandId.SortByExtension, EntryColumn.Extension, VirtualKey.F4),
            SortBy(CommandId.SortByDate, EntryColumn.Modified, VirtualKey.F5),
            SortBy(CommandId.SortBySize, EntryColumn.Size, VirtualKey.F6),
            new(CommandId.ClearSort, () => commander.ActiveTab.ClearSort(), IsCommander)
            {
                DefaultShortcuts = [new(VirtualKey.F7, VirtualKeyModifiers.Control)],
            },
        ];
        // No default keys: Total Commander gives Vertical arrangement and synchronous folder changing none.
        Command[] panels =
        [
            new(CommandId.VerticalArrangement, commander.ToggleArrangement, IsCommander,
                isOn: () => commander.Arrangement == PanelArrangement.Stacked),
            new(CommandId.SynchronousNavigation, commander.ToggleFollowFolderChanges, IsCommander),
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
                    ForTarget = target => _ = Work.ObserveAsync(files.PutFilesAsync([target.Path], move: true)), CanTarget = HasParent,
                },
                new(CommandId.CopyToClipboard, () => _ = Work.ObserveAsync(files.PutFilesAsync(move: false)), HasTargets)
                {
                    DefaultShortcuts = [new(VirtualKey.C, VirtualKeyModifiers.Control), new(VirtualKey.Insert, VirtualKeyModifiers.Control)],
                    ForTarget = target => _ = Work.ObserveAsync(files.PutFilesAsync([target.Path], move: false)), CanTarget = HasParent,
                },
                new(CommandId.PasteFromClipboard, () => _ = Work.ObserveAsync(files.PasteAsync()), HasDiskFolder)
                {
                    DefaultShortcuts = [new(VirtualKey.V, VirtualKeyModifiers.Control), new(VirtualKey.Insert, VirtualKeyModifiers.Shift)],
                },
                new(CommandId.CopyPaths, OnActiveList(() => files.PutTextAsync(fullPaths: true), static results => results.CopyPathsAsync()),
                    CanOnActiveList(HasAnyTargets, static results => results.CanCopy))
                {
                    DefaultShortcuts = [new(VirtualKey.C, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)],
                    ForTarget = target => _ = Work.ObserveAsync(files.PutTextAsync([target.Path], fullPaths: true)),
                },
                new(CommandId.CopyNames, OnActiveList(() => files.PutTextAsync(fullPaths: false), static results => results.CopyNamesAsync()),
                    CanOnActiveList(HasAnyTargets, static results => results.CanCopy)),
                // No default keys: Total Commander gives these two none.
                new(CommandId.CopyNetworkPaths, () => _ = Work.ObserveAsync(files.PutNetworkPathsAsync()), HasAnyTargets),
                new(CommandId.CopyOtherPanelPath, () => _ = Work.ObserveAsync(files.PutOtherPathAsync()),
                    () => IsCommander() && commander.OtherTab.HasFolder),
            ];
            onTargets.AddRange(clipboard.Where(static command =>
                command.Id is not (CommandId.PasteFromClipboard or CommandId.CopyOtherPanelPath)));
        }

        Command[] shell = actions.Shell is not { } windows ? [] :
        [
            new(CommandId.ShowInExplorer, () => _ = Work.ObserveAsync(windows.ShowInExplorerAsync()), HasDiskFolder),
            new(CommandId.ShowProperties, OnActiveList(() => windows.ShowPropertiesAsync(), static results => results.ShowPropertiesAsync()),
                CanOnActiveList(HasDiskFolder, static results => results.CanShowProperties))
            {
                DefaultShortcuts = [new(VirtualKey.Enter, VirtualKeyModifiers.Menu)],
                ForTarget = target => _ = Work.ObserveAsync(windows.ShowPropertiesAsync([target.Path])),
            },
            new(CommandId.OpenFolderInExplorer, () => _ = Work.ObserveAsync(windows.OpenFolderInExplorerAsync()), HasDiskFolder),
            new(CommandId.ShowFolderProperties, () => _ = Work.ObserveAsync(windows.ShowFolderPropertiesAsync()), HasDiskFolder),
        ];
        var edit = actions.Shell is not { } editor ? null : new Command(CommandId.Edit,
            () => _ = Work.ObserveAsync(editor.EditAsync()), HasFile)
        {
            DefaultShortcuts = [new(VirtualKey.F4)], RunsInEditor = true,
        };
        var newFile = actions.Shell is not { } fileEditor ? null : new Command(CommandId.NewFile,
            () => _ = Work.ObserveAsync(CreateFileAsync(fileEditor)), HasDiskFolder)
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
        var unlock = actions.Unlock is not { } requestUnlock ? null
            : new Command(CommandId.Unlock, () => _ = Work.ObserveAsync(requestUnlock(commander.ActiveTab)), HasTargets)
            {
                DefaultShortcuts = [new(VirtualKey.U, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)],
            };
        if (unlock is not null)
            onTargets.Add(unlock);
        // No default keys: Total Commander gives Create Checksum Files and Verify Checksums none.
        Command[] checksums =
        [
            .. (actions.CreateChecksums is not { } createChecksums ? Array.Empty<Command>() :
                [new(CommandId.CreateChecksums, () => _ = Work.ObserveAsync(createChecksums(commander.ActiveTab)), HasTargets)]),
            .. (actions.VerifyChecksums is not { } verifyChecksums ? Array.Empty<Command>() :
                [new(CommandId.VerifyChecksums, () => _ = Work.ObserveAsync(verifyChecksums(commander.ActiveTab)), HasTargets)]),
            .. (actions.VerifyClipboardChecksum is not { } verifyClipboard ? Array.Empty<Command>() :
                [new(CommandId.VerifyClipboardChecksum, () => _ = Work.ObserveAsync(verifyClipboard(commander.ActiveTab)), HasTargets)]),
        ];
        onTargets.AddRange(checksums);
        var copyToSameFolder = actions.CopyToSameFolder is not { } copyHere ? null
            : new Command(CommandId.CopyToSameFolder, () => _ = Work.ObserveAsync(copyHere(commander.ActiveTab)), HasTargets)
            {
                DefaultShortcuts = [new(VirtualKey.F5, VirtualKeyModifiers.Shift)], RunsInEditor = true,
            };
        if (copyToSameFolder is not null)
            onTargets.Add(copyToSameFolder);
        // Total Commander's key.
        var createShortcut = actions.CreateShortcuts is not { } createShortcuts ? null
            : new Command(CommandId.CreateShortcut, () => _ = Work.ObserveAsync(createShortcuts(commander.ActiveTab)), HasTargets)
            {
                DefaultShortcuts = [new(VirtualKey.F5, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)], RunsInEditor = true,
            };
        if (createShortcut is not null)
            onTargets.Add(createShortcut);
        // No default key: Total Commander gives Open with none.
        var openWith = actions.Shell is not { } chooser ? null
            : new Command(CommandId.OpenWith, () => _ = Work.ObserveAsync(chooser.OpenWithAsync()), HasFile);
        // Total Commander's key for its external viewer.
        var viewExternally = actions.Shell is not { } viewer ? null
            : new Command(CommandId.ViewExternally, () => _ = Work.ObserveAsync(viewer.ViewExternallyAsync()), HasFile)
            {
                DefaultShortcuts = [new(VirtualKey.F3, VirtualKeyModifiers.Menu)], RunsInEditor = true,
            };
        Command[] listing = actions.Listing is not { } rows ? [] :
        [
            new(CommandId.CopyDetails, () => _ = Work.ObserveAsync(rows.CopyAsync(fullPaths: true)), HasAnyTargets),
            new(CommandId.CopyNamesWithDetails, () => _ = Work.ObserveAsync(rows.CopyAsync(fullPaths: false)), HasAnyTargets),
            new(CommandId.SaveListing, () => _ = Work.ObserveAsync(rows.SaveAsync()), HasAnyTargets),
        ];
        onTargets.AddRange(listing);
        // Total Commander's keys. A side's last tab does not close, so the other tab commands need a second tab.
        bool HasOtherTabs() => IsCommander() && commander.Tabs(commander.ActiveSide).All.Length > 1;
        var openInOtherPanel = new Command(CommandId.OpenInNewTabOfOtherPanel, commander.OpenInNewTabOfOtherPanel,
            () => IsCommander() && commander.ActiveTab.HasFolder)
        {
            DefaultShortcuts = [new(VirtualKey.Up, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)],
        };
        // Total Commander's "Activate tab" 1 to 10 have no default keys; Ctrl with a digit shows a tab in the browsers.
        Command ShowTabAt(CommandId id, int index, VirtualKey? digit) =>
            new(id, () => commander.ShowTab(index), () => IsCommander() && commander.CanShowTab(index))
            {
                DefaultShortcuts = digit is { } key ? [new Shortcut(key, VirtualKeyModifiers.Control)] : Array.Empty<Shortcut>(),
            };
        Command[] tabs =
        [
            new(CommandId.NewTab, () => commander.OpenTab(commander.ActiveSide, commander.ActiveTab.Path, activate: true),
                () => IsCommander() && commander.ActiveTab.HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.T, VirtualKeyModifiers.Control)],
            },
            // No default key: Total Commander's Ctrl+Shift+T is Reopen closed tab here.
            new(CommandId.NewBackgroundTab, () => commander.OpenTab(commander.ActiveSide, commander.ActiveTab.Path, activate: false),
                () => IsCommander() && commander.ActiveTab.HasFolder),
            new(CommandId.OpenInNewTab, commander.OpenInNewTab, () => IsCommander() && commander.ActiveTab.HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.Up, VirtualKeyModifiers.Control)],
                ForTarget = target => commander.OpenTab(commander.ActiveSide, target.Path, activate: false),
            },
            openInOtherPanel,
            new(CommandId.NextTab, () => commander.ShowNextTab(1), HasOtherTabs)
            {
                DefaultShortcuts = [new(VirtualKey.Tab, VirtualKeyModifiers.Control)],
            },
            new(CommandId.PreviousTab, () => commander.ShowNextTab(-1), HasOtherTabs)
            {
                DefaultShortcuts = [new(VirtualKey.Tab, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)],
            },
            new(CommandId.CloseTab, () => commander.CloseTab(commander.ActiveTab),
                () => IsCommander() && commander.CanCloseTab(commander.ActiveTab))
            {
                DefaultShortcuts = [new(VirtualKey.W, VirtualKeyModifiers.Control)],
            },
            // Total Commander's Close all tabs is this command: both close every tab of the side but the shown and the locked ones.
            new(CommandId.CloseOtherTabs, () => commander.CloseOtherTabs(commander.ActiveTab),
                () => IsCommander() && commander.CanCloseOtherTabs(commander.ActiveTab)),
            // No default keys: Total Commander gives Close duplicate tabs, Lock, Go to locked folder, Rename, Copy to other
            // panel and the tab files none.
            new(CommandId.CloseDuplicateTabs, () => commander.CloseDuplicateTabs(commander.ActiveSide),
                () => IsCommander() && commander.HasDuplicateTabs(commander.ActiveSide)),
            new(CommandId.LockTab, () => commander.ToggleLock(commander.ActiveTab, TabLock.Locked), IsCommander,
                isOn: () => commander.ActiveTab.Lock == TabLock.Locked),
            new(CommandId.LockTabAllowingFolderChanges,
                () => commander.ToggleLock(commander.ActiveTab, TabLock.FolderChangesAllowed), IsCommander,
                isOn: () => commander.ActiveTab.Lock == TabLock.FolderChangesAllowed),
            new(CommandId.GoToLockedFolder, () => _ = Work.ObserveAsync(commander.ActiveTab.GoToLockedFolderAsync()),
                () => IsCommander() && commander.ActiveTab.IsAwayFromLockedFolder),
            .. (actions.RequestTabName is not { } requestTabName ? Array.Empty<Command>() :
                [new(CommandId.RenameTab, () => _ = Work.ObserveAsync(RenameTabAsync(requestTabName)), IsCommander)]),
            // The drag of a tab to the other strip runs the same two acts; Ctrl during the drop copies.
            new(CommandId.MoveTabToOtherPanel, () => commander.MoveTabToOtherSide(commander.ActiveTab),
                () => IsCommander() && commander.CanMoveTabToOtherSide(commander.ActiveTab))
            {
                DefaultShortcuts = [new(VirtualKey.M, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)],
            },
            new(CommandId.CopyTabToOtherPanel, () => commander.CopyTabToOtherSide(commander.ActiveTab), IsCommander),
            .. (actions.TabFile is not { } tabFile ? Array.Empty<Command>() :
            [
                new(CommandId.SaveTabs, () => _ = Work.ObserveAsync(tabFile.SaveAsync()), IsCommander),
                new(CommandId.LoadTabs, () => _ = Work.ObserveAsync(tabFile.LoadAsync(keepCurrent: false)), IsCommander),
                new(CommandId.AddTabsFromFile, () => _ = Work.ObserveAsync(tabFile.LoadAsync(keepCurrent: true)), IsCommander),
            ]),
            // Ctrl+Shift+T as in the browsers; Total Commander uses it for New tab in background, which has no key here.
            new(CommandId.ReopenClosedTab, commander.ReopenClosedTab, () => IsCommander() && commander.CanReopenTab)
            {
                DefaultShortcuts = [new(VirtualKey.T, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)],
            },
            ShowTabAt(CommandId.ShowTab1, 0, VirtualKey.Number1),
            ShowTabAt(CommandId.ShowTab2, 1, VirtualKey.Number2),
            ShowTabAt(CommandId.ShowTab3, 2, VirtualKey.Number3),
            ShowTabAt(CommandId.ShowTab4, 3, VirtualKey.Number4),
            ShowTabAt(CommandId.ShowTab5, 4, VirtualKey.Number5),
            ShowTabAt(CommandId.ShowTab6, 5, VirtualKey.Number6),
            ShowTabAt(CommandId.ShowTab7, 6, VirtualKey.Number7),
            ShowTabAt(CommandId.ShowTab8, 7, VirtualKey.Number8),
            ShowTabAt(CommandId.ShowTab9, 8, VirtualKey.Number9),
            ShowTabAt(CommandId.ShowTab10, 9, null),
            .. (actions.ShowTabList is not { } showTabList ? Array.Empty<Command>() :
            [
                new(CommandId.TabList, showTabList, IsCommander)
                {
                    DefaultShortcuts = [new(VirtualKey.A, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)],
                },
            ]),
            .. (actions.ShowFolderTree is not { } showFolderTree ? Array.Empty<Command>() :
            [
                new(CommandId.FolderTree, () => _ = Work.ObserveAsync(showFolderTree()), HasDiskFolder)
                {
                    DefaultShortcuts = [new(VirtualKey.F10, VirtualKeyModifiers.Menu)],
                },
            ]),
        ];
        async Task RenameTabAsync(Func<string, string?, Task<string?>> requestTabName)
        {
            var tab = commander.ActiveTab;
            if (await requestTabName(tab.Path, tab.Name) is { } name)
                commander.RenameTab(tab, name);
        }
        Command[] help =
        [
            .. (actions.ShowSearchSyntax is not { } showSyntax ? Array.Empty<Command>() :
                [new(CommandId.SearchSyntax, () => _ = Work.ObserveAsync(showSyntax()))]),
            .. (actions.CheckForUpdates is not { } checkForUpdates ? Array.Empty<Command>() :
                [new(CommandId.CheckForUpdates, () => _ = Work.ObserveAsync(checkForUpdates()))]),
            .. (actions.ShowAbout is not { } showAbout ? Array.Empty<Command>() :
                [new(CommandId.About, () => _ = Work.ObserveAsync(showAbout()))]),
        ];

        // With files marked, the Viewer gets them in the panel's order, and N and P move between them, as Total
        // Commander's Lister does; it opens at the cursor's file when that is one of them.
        var view = actions.View is not { } showViewer ? null : new Command(CommandId.View, () =>
        {
            var tab = commander.ActiveTab;
            if (tab.Current is not { Entry.IsDirectory: false } row)
                return;
            var cursor = Path.Join(row.Folder, row.Name);
            ImmutableArray<string> files = tab.HasMarks && tab.CaptureSelection() is { } snapshot
                ? [.. snapshot.SelectedRows(CancellationToken.None).Where(static marked => !marked.Entry.IsDirectory)
                    .Select(static marked => Path.Join(marked.Folder, marked.Name))]
                : [];
            if (files.IsEmpty)
                files = [cursor];
            var index = Math.Max(0, files.IndexOf(cursor));
            if (tab.Archive is { } archive)
                actions.ViewArchiveFiles?.Invoke(archive, files, index);
            else
                showViewer(files, index);
        }, HasAnyFile)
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
            : new Command(CommandId.CompareByContent, () => _ = Work.ObserveAsync(compareFiles()), HasDiskFolder);
        if (compare is not null)
            onTargets.Add(compare);
        // Total Commander's keys. Pack takes the marked entries of one folder on disk; Unpack and Test take each marked
        // archive in its own folder, so they also act on search results.
        Command[] archives =
        [
            .. (actions.Pack is not { } pack ? Array.Empty<Command>() :
            [
                new(CommandId.Pack, () => _ = Work.ObserveAsync(pack(commander.ActiveTab)), HasFolderTargets)
                {
                    DefaultShortcuts = [new(VirtualKey.F5, VirtualKeyModifiers.Menu)],
                },
            ]),
            .. (actions.Unpack is not { } unpack ? Array.Empty<Command>() :
            [
                new(CommandId.Unpack, () => _ = Work.ObserveAsync(unpack(commander.ActiveTab)), HasTargets)
                {
                    DefaultShortcuts = [new(VirtualKey.F9, VirtualKeyModifiers.Menu)],
                },
            ]),
            .. (actions.TestArchives is not { } test ? Array.Empty<Command>() :
            [
                new(CommandId.TestArchive, () => _ = Work.ObserveAsync(test(commander.ActiveTab)), HasTargets)
                {
                    DefaultShortcuts = [new(VirtualKey.F9, VirtualKeyModifiers.Menu | VirtualKeyModifiers.Shift)],
                },
            ]),
        ];
        onTargets.AddRange(archives);
        // Total Commander's Ctrl+PgDn: the file opens as an archive by its content, whatever its extension, also inside an archive.
        // A folder or a result opens as Enter opens it.
        var openAsArchive = new Command(CommandId.OpenAsArchive, () =>
        {
            if (commander.ActiveTab.Current is { } row)
                _ = Work.ObserveAsync(commander.ActiveTab.OpenAsArchiveAsync(row));
        }, HasFocus)
        {
            DefaultShortcuts = [new(VirtualKey.PageDown, VirtualKeyModifiers.Control)],
        };
        // Total Commander's keys. A command runs in a folder on disk, so inside an archive the three are off. The name of
        // a result row, which lies in another folder, goes in as its full path. The keyboard stays where it was.
        bool HasDiskEntry() => IsCommander() && commander.ActiveTab.Current is not null && OnDisk();
        void InsertCurrent(bool fullPath)
        {
            var tab = commander.ActiveTab;
            if (tab.Current is not { } row)
                return;
            var inFolder = string.Equals(row.Folder, tab.Path, StringComparison.OrdinalIgnoreCase);
            window.CommandLine.Insert(fullPath || !inFolder ? Path.Join(row.Folder, row.Name) : row.Name);
        }
        var nameToCommandLine = new Command(CommandId.NameToCommandLine, () => InsertCurrent(fullPath: false), HasDiskEntry)
        {
            DefaultShortcuts = [new(VirtualKey.Enter, VirtualKeyModifiers.Control)], RunsInEditor = true,
        };
        var pathToCommandLine = new Command(CommandId.PathToCommandLine, () => InsertCurrent(fullPath: true), HasDiskEntry)
        {
            DefaultShortcuts = [new(VirtualKey.Enter, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)],
            RunsInEditor = true, ForTarget = target => window.CommandLine.Insert(target.Path),
        };
        var folderToCommandLine = new Command(CommandId.FolderToCommandLine,
            () => window.CommandLine.Insert(commander.ActiveTab.Path), HasDiskFolder)
        {
            DefaultShortcuts = [new(VirtualKey.P, VirtualKeyModifiers.Control)],
            RunsInEditor = true, ForTarget = target => window.CommandLine.Insert(target.Path),
        };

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
            new(CommandId.ShowProblems, () => window.ShowNotDone()),
            new(CommandId.ShowSettings, () => window.Show(PageId.Settings), () => window.Page != PageId.Settings)
            {
                // Ctrl+comma opens the settings of most Windows programs: VK_OEM_COMMA.
                DefaultShortcuts = [new(CommaKey, VirtualKeyModifiers.Control)], RunsInEditor = true,
            },
            // Ctrl+E reaches the search box of File Explorer and the browsers.
            .. (actions.ShowTitleSearch is not { } showTitleSearch ? Array.Empty<Command>() :
            [
                new(CommandId.TitleSearch, showTitleSearch)
                {
                    DefaultShortcuts = [new(VirtualKey.E, VirtualKeyModifiers.Control)], RunsInEditor = true,
                },
            ]),
            .. (view is null ? Array.Empty<Command>() : new[] { view }),
            .. (edit is null ? Array.Empty<Command>() : new[] { edit }),
            .. (openWith is null ? Array.Empty<Command>() : new[] { openWith }),
            .. (viewExternally is null ? Array.Empty<Command>() : new[] { viewExternally }),
            rename,
            .. (multiRename is null ? Array.Empty<Command>() : new[] { multiRename }),
            .. transfers,
            .. (copyToSameFolder is null ? Array.Empty<Command>() : new[] { copyToSameFolder }),
            .. (createShortcut is null ? Array.Empty<Command>() : new[] { createShortcut }),
            new(CommandId.NewFolder, () => EditName(EntryNameAction.CreateFolder), HasDiskFolder)
            {
                DefaultShortcuts = [new(VirtualKey.F7)], RunsInEditor = true,
                ForTarget = OnTarget(actions.CreateFolderInTarget),
            },
            .. (newFile is null ? Array.Empty<Command>() : new[] { newFile }),
            .. (delete is null ? Array.Empty<Command>() : new[] { delete }),
            .. (changeAttributes is null ? Array.Empty<Command>() : new[] { changeAttributes }),
            .. (unlock is null ? Array.Empty<Command>() : new[] { unlock }),
            .. checksums,
            .. clipboard,
            .. listing,
            .. selection,
            .. shell,
            calculateSizes,
            calculatePanelSizes,
            markDifferences,
            .. panelView,
            .. sorting,
            .. panels,
            .. (synchronize is null ? Array.Empty<Command>() : new[] { synchronize }),
            .. (compare is null ? Array.Empty<Command>() : new[] { compare }),
            .. archives,
            openAsArchive,
            new(CommandId.RefreshFolder, () => commander.ActiveTab.Refresh(),
                () => IsCommander() && commander.ActiveTab.HasFolder)
            {
                DefaultShortcuts = [new(VirtualKey.R, VirtualKeyModifiers.Control)], RunsInEditor = true,
            },
            new(CommandId.ToggleHiddenFiles, commander.ToggleHiddenFiles, IsCommander, isOn: () => commander.ShowHiddenFiles),
            new(CommandId.SwapPanels, commander.SwapPanels, IsCommander)
            {
                DefaultShortcuts = [new(VirtualKey.U, VirtualKeyModifiers.Control)], RunsInEditor = true,
            },
            new(CommandId.OpenTerminal, () => _ = Work.ObserveAsync(window.CommandLine.OpenTerminalAsync()), HasDiskFolder),
            nameToCommandLine,
            pathToCommandLine,
            folderToCommandLine,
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
                () => IsCommander() && commander.ActiveTab.CanGoUp)
            {
                DefaultShortcuts = [new(VirtualKey.PageUp, VirtualKeyModifiers.Control)],
                RunsInEditor = true,
            },
            new(CommandId.DriveRoot, () =>
            {
                var tab = commander.ActiveTab;
                if (tab.Root is { } root)
                    _ = Work.ObserveAsync(tab.NavigateAsync(root));
            }, CanOpenRoot)
            {
                // Ctrl+\, as in Total Commander: VK_OEM_5, the backslash key of the US layout.
                DefaultShortcuts = [new(BackslashKey, VirtualKeyModifiers.Control)],
            },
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
            .. (actions.FocusPathBar is not { } focusPathBar ? Array.Empty<Command>() :
            [
                new(CommandId.LeftPathBar, () => focusPathBar(Side.Left), IsCommander)
                {
                    DefaultShortcuts = [new(VirtualKey.F11, VirtualKeyModifiers.Menu)], RunsInEditor = true,
                },
                new(CommandId.RightPathBar, () => focusPathBar(Side.Right), IsCommander)
                {
                    DefaultShortcuts = [new(VirtualKey.F12, VirtualKeyModifiers.Menu)], RunsInEditor = true,
                },
            ]),
            .. tabs,
            .. help,
        ]);
        Command?[] onSelection = [delete, rename, view, edit, openWith, viewExternally, openAsArchive, selectSameExtension,
            unselectSameExtension, calculateSizes, nameToCommandLine, pathToCommandLine, openInOtherPanel, showInLeftPanel,
            showInRightPanel, showOnlyMarked, Array.Find(shell, static command => command.Id == CommandId.ShowInExplorer),
            .. onMarks];
        foreach (var reader in onTargets.Concat(onSelection.OfType<Command>()))
            reader.ActsOnSelection = true;
        _defaults = All.SelectMany(command => command.DefaultShortcuts.Select(shortcut => (shortcut, command)))
            .GroupBy(binding => binding.shortcut, binding => binding.command)
            .ToDictionary(group => group.Key, group => group.ToArray());
        _shortcuts = _defaults;

        // Any change that a predicate may read runs every predicate, so no list of which fact refreshes which command can
        // fall out of step with the predicates; each command announces only an answer or a state that changed. A tab that
        // no side shows is ignored, because its Find still publishes results that no predicate reads.
        window.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.Results) && window.Results is { } results)
                results.PropertyChanged += (_, _) => RefreshResults();
            Refresh();
        };
        commander.PropertyChanged += (_, _) => Refresh();
        commander.TabsChanged += (_, _) => Refresh();
        foreach (var tab in commander.Tabs(Side.Left).All.Concat(commander.Tabs(Side.Right).All))
            Observe(tab);
        commander.TabOpened += (_, tab) => Observe(tab);

        void Observe(Tab tab)
        {
            tab.PropertyChanged += (_, _) => RefreshShown(tab);
            tab.HistoryChanged += (_, _) => RefreshShown(tab);
        }

        void RefreshResults()
        {
            if (Results() is not null)
                Refresh();
        }

        void RefreshShown(Tab tab)
        {
            if (ReferenceEquals(tab, commander.Left) || ReferenceEquals(tab, commander.Right))
                Refresh();
        }
    }

    public IReadOnlyList<Command> All { get; }
    internal IEnumerable<Shortcut> Shortcuts => _shortcuts.Keys;
    internal event Action? ShortcutsChanged;

    /// <summary>The keys of each command whose keys differ from its defaults, as the settings hold them.</summary>
    internal ImmutableDictionary<CommandId, ImmutableArray<Shortcut>> Changes => _changes;

    /// <summary>
    /// Gives each command that <paramref name="changes"/> names those keys instead of its defaults. Call it on the
    /// window thread, because observers install the keys again.
    /// </summary>
    internal void SetShortcuts(ImmutableDictionary<CommandId, ImmutableArray<Shortcut>> changes)
    {
        _changes = changes;
        _shortcuts = All.SelectMany(command => KeysOf(changes, command).Select(shortcut => (shortcut, command)))
            .GroupBy(binding => binding.shortcut, binding => binding.command)
            .ToDictionary(group => group.Key, group => group.ToArray());
        ShortcutsChanged?.Invoke();
    }

    internal IReadOnlyList<Shortcut> ShortcutsOf(Command command) => KeysOf(_changes, command);

    internal Shortcut? PrimaryShortcut(Command command) => ShortcutsOf(command) is [var first, ..] ? first : null;

    /// <summary>
    /// The keys after <paramref name="shortcut"/> is added to <paramref name="command"/>'s keys in
    /// <paramref name="changes"/>. A key another command has is refused unless <paramref name="replace"/> says to
    /// take it from that command. Two commands keep a key that both have by default, as Back and Folder back do,
    /// because only one of them can run at a time.
    /// </summary>
    internal ShortcutEdit Assign(ImmutableDictionary<CommandId, ImmutableArray<Shortcut>> changes, Command command,
        Shortcut shortcut, bool replace)
    {
        if (Refusal(shortcut) is { } reason)
            return new ShortcutEdit.Refused(reason);
        var keys = KeysOf(changes, command);
        if (keys.Contains(shortcut))
            return new ShortcutEdit.Accepted(changes);
        var owners = All.Where(other => other != command && KeysOf(changes, other).Contains(shortcut) &&
            !(other.DefaultShortcuts.Contains(shortcut) && command.DefaultShortcuts.Contains(shortcut))).ToImmutableArray();
        if (!owners.IsEmpty && !replace)
            return new ShortcutEdit.Taken(owners);
        var next = With(changes, command, [.. keys, shortcut]);
        foreach (var owner in owners)
            next = With(next, owner, [.. KeysOf(next, owner).Where(key => key != shortcut)]);
        return new ShortcutEdit.Accepted(next);
    }

    internal static ImmutableDictionary<CommandId, ImmutableArray<Shortcut>> Remove(
        ImmutableDictionary<CommandId, ImmutableArray<Shortcut>> changes, Command command, Shortcut shortcut) =>
        With(changes, command, [.. KeysOf(changes, command).Where(key => key != shortcut)]);

    private static ImmutableDictionary<CommandId, ImmutableArray<Shortcut>> With(
        ImmutableDictionary<CommandId, ImmutableArray<Shortcut>> changes, Command command, ImmutableArray<Shortcut> keys) =>
        keys.SequenceEqual(command.DefaultShortcuts) ? changes.Remove(command.Id) : changes.SetItem(command.Id, keys);

    private static IReadOnlyList<Shortcut> KeysOf(IReadOnlyDictionary<CommandId, ImmutableArray<Shortcut>> changes,
        Command command) => changes.TryGetValue(command.Id, out var keys) ? keys : command.DefaultShortcuts;

    /// <returns>Why a command cannot have <paramref name="shortcut"/>, because Windows, a panel, a text box or a page owns it; null when it can.</returns>
    private ShortcutRefusal? Refusal(Shortcut shortcut)
    {
        if (shortcut.Modifiers.HasFlag(VirtualKeyModifiers.Windows))
            return ShortcutRefusal.WindowsKey;
        if (shortcut.Key == VirtualKey.Escape)
            return ShortcutRefusal.Escape;
        if (_defaults.ContainsKey(shortcut))
            return null;
        var modifiers = shortcut.Modifiers & ~VirtualKeyModifiers.Shift;
        if (modifiers == VirtualKeyModifiers.None && (int)shortcut.Key is < (int)VirtualKey.F1 or > (int)VirtualKey.F24)
            return ShortcutRefusal.PanelKey;
        if (modifiers == VirtualKeyModifiers.Menu && shortcut.Key is >= VirtualKey.A and <= VirtualKey.Z)
            return ShortcutRefusal.AltLetter;
        return PageKeys.Contains(shortcut) ? ShortcutRefusal.PageKey : null;
    }

    // Keys that a page takes before the commands see them, so a command with one would not run there. A page's other
    // keys, such as Ctrl+R on Search, are a command's default keys.
    private static readonly HashSet<Shortcut> PageKeys =
    [
        // Search and Multi-Rename show and hide their filters and rules.
        new(VirtualKey.F, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift),
        // Multi-Rename opens its names menu.
        new(VirtualKey.F10),
        // File operations clears the list and moves an operation up.
        new(VirtualKey.Delete, VirtualKeyModifiers.Control),
        new(VirtualKey.Up, VirtualKeyModifiers.Menu),
    ];

    /// <param name="target">The folder of the folder tree that has the keyboard; null for the active panel.</param>
    internal Command? Resolve(Shortcut shortcut, bool editingText, CommandTarget? target = null)
    {
        if (!_shortcuts.TryGetValue(shortcut, out var commands) || (editingText && shortcut.IsReservedInEditor))
            return null;

        foreach (var command in commands)
        {
            if ((!editingText || command.RunsInEditor) && command.CanExecute(target))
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

/// <summary>What <see cref="CommandTable.Assign"/> decided about a key.</summary>
internal abstract record ShortcutEdit
{
    internal sealed record Accepted(ImmutableDictionary<CommandId, ImmutableArray<Shortcut>> Changes) : ShortcutEdit;

    /// <summary>Other commands have the key; it moves only when the person replaces it.</summary>
    internal sealed record Taken(ImmutableArray<Command> Owners) : ShortcutEdit;

    internal sealed record Refused(ShortcutRefusal Reason) : ShortcutEdit;
}
