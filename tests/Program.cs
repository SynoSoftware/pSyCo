using System.Text.Json.Nodes;
using Syno.Files;
using Syno.Index;
using Syno.SyCo;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;
using Windows.System;

var exits = 0;
var openedMenu = false;
var window = new MainViewModel(() => exits++, new Commander(new ViewState { ActiveSide = Side.Right },
    new Engine(new Folders(index: null))),
    (side, menu) => openedMenu = side == Side.Right && menu == FolderMenu.Drives, _ => Task.FromResult<string?>(null));
var home = window.Commands.All.Single(command => command.Id == CommandId.ShowCommander);
var search = window.Commands.All.Single(command => command.Id == CommandId.ShowSearch);
var back = window.Commands.All.Single(command => command.Id == CommandId.Back);
var searchKey = new Shortcut(VirtualKey.F7, VirtualKeyModifiers.Menu);
var backKey = new Shortcut(VirtualKey.Left, VirtualKeyModifiers.Menu);

Check(window.Page == PageId.Commander && !window.CanGoBack && !back.CanExecute(null),
    "Startup offered Back on the Commander page.");
Check(window.Commander.ActiveSide == Side.Right, "Startup lost the restored active side.");
Check(window.Commands.Resolve(backKey, editingText: false) is null, "The shell took the panel's Back key.");

window.Commands.Resolve(new(VirtualKey.F2, VirtualKeyModifiers.Menu), editingText: false)?.Execute(null);
Check(openedMenu, "The right drive accelerator did not address the right panel.");
window.Commander.SwitchSide();
Check(window.Commander.ActiveSide == Side.Left, "Switching panels did not activate the other side.");
var backChanged = 0;
back.CanExecuteChanged += (_, _) => backChanged++;

Check(ReferenceEquals(window.Commands.Resolve(searchKey, editingText: true), search),
    "The Search accelerator did not resolve to the menu's command while editing text.");
search.Execute(null);
search.Execute(null);
Check(window.Page == PageId.Search && window.CanGoBack && back.CanExecute(null) && backChanged == 1,
    "Showing Search twice duplicated its history entry or published stale command availability.");
Check(ReferenceEquals(window.Commands.Resolve(backKey, editingText: false), back),
    "The Back accelerator did not resolve to the caption's command.");
Check(ReferenceEquals(window.Commands.Resolve(backKey, editingText: true), back),
    "The Back accelerator was unavailable from the Search editor.");
Check(ReferenceEquals(window.Commands.Resolve(new(VirtualKey.Right, VirtualKeyModifiers.Menu), editingText: true), back),
    "Alt+Right on Search did not resolve to page Back.");
Check(window.Commands.Resolve(new(VirtualKey.Left), editingText: true) is null,
    "The shell took the editor's plain Left key.");
back.Execute(null);
Check(window.Page == PageId.Commander && !window.CanGoBack && backChanged == 2,
    "Back did not restore the Commander page in one step.");
Check(window.Commander.ActiveSide == Side.Left, "Returning from Search changed the active side.");

search.Execute(null);
home.Execute(null);
Check(window.Page == PageId.Commander && !window.CanGoBack, "Showing Commander left Search in page history.");
window.Commands.All.Single(command => command.Id == CommandId.Exit).Execute(null);
Check(exits == 1, "Exit did not reach the host once.");

Console.WriteLine("PASS: page history, active side, and shell commands.");
PreferencesChecks.CheckShortcutTable(window.Commands);
Console.WriteLine("PASS: changed shortcuts, editor keys, and restoration of defaults.");
await ErrorLogChecks.CheckAsync();
Console.WriteLine("PASS: a failed background task is in the error log, a routine message is not, and a full log starts again.");
await PreferencesChecks.CheckAsync();
Console.WriteLine("PASS: settings file from an earlier version, a changed shortcut after a restart, and a refused conflict.");
ListFormatsChecks.Check();
Console.WriteLine("PASS: relative dates name today, yesterday and tomorrow by the calendar day, and other days by their date.");
ListFormatsChecks.CheckShortDates();
Console.WriteLine("PASS: a narrow date column shows Now, minutes, hours, Yesterday, Tomorrow or the short date, at their borders.");
await VerifyDefaultChecks.CheckAsync();
UnlockChecks.Check();
Console.WriteLine("PASS: items are freed without a question only from programs that lose nothing, and a service waits for the person.");
Console.WriteLine("PASS: the Verify default is off in an earlier settings file, falls back alone, and survives a restart.");
ProblemsChecks.Check();
Console.WriteLine("PASS: the files a Copy did not do are listed by reason and folder, and Retry, Skip, Undo and Replace settle only their own.");
CheckSortKeys(window);
Console.WriteLine("PASS: sort keys reverse on the second press, as the column header does.");
await CheckViewStateAsync();
Console.WriteLine("PASS: view state, save ordering, and partial recovery.");
await FavoritesChecks.CheckAsync();
Console.WriteLine("PASS: favorites from an earlier state file, groups after a restart, limits on a hand-written file, and moves in the editor.");
await RenameRulesChecks.CheckAsync();
Console.WriteLine("PASS: Multi-Rename's saved renames from an earlier file, a damaged saved rename alone, and histories after a restart.");
var tabScheduler = new ConcurrentExclusiveSchedulerPair();
await Task.Factory.StartNew(CheckLiveFoldersAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: independent folder sizes, live refresh, stale replies, and folder history.");
await Task.Factory.StartNew(CheckFolderCommandsAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: folder visibility, refresh, panel swap, and comparison marks.");
await Task.Factory.StartNew(IndexColumnChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: index columns ask nothing while hidden, fill in place, count missing values, and drop a late answer.");
await Task.Factory.StartNew(CheckPanelFiltersAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: panel filters, Show only selected, hidden marks, quick search order, restored marks, the copied listing and saved sort.");
await Task.Factory.StartNew(MarkListChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: marks by list, by the cursor's name and folder, saved marks, steps between marks, and refused lists.");
await Task.Factory.StartNew(PanelSearchChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: search in a panel, operations on results in their own folders, the branch view, leaving them, and saved panel columns.");
await Task.Factory.StartNew(TabChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: folder tabs from an older state file, saved tabs, Swap, closing, a closed tab's late listing, both locks, moving and copying a tab to the other side, and tab files.");
await Task.Factory.StartNew(TitleSearchChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: the title bar search finds commands and folders, puts what can run first, and keeps the last commands after a restart.");
await Task.Factory.StartNew(ArchiveFolderChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: an archive opens as a read-only folder, leaves to its folder, opens from a path inside it, and names Pack and Unpack outputs.");
await Task.Factory.StartNew(CommandAvailabilityChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: menus and keys follow every command's answer and check through a folder, a file, marks, an archive, hidden files, Quick View, a branch view, a lock and the Search page, and an unchanged answer announces nothing.");
await Task.Factory.StartNew(PathBarChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: path bar segments of a drive, a share, a long path and an archive, the folder each opens, and a segment's subfolders.");
await Task.Factory.StartNew(SearchChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: search paging, stale replies, query errors, match options, refresh, selection totals and the inspector below the results.");
await Task.Factory.StartNew(SearchSettingsChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: search as you type, the empty box, Select by mask and folders, and an earlier settings file keeps today's behaviour.");
await Task.Factory.StartNew(SynchronizeChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: Synchronize folders compares, filters, drops late replies, stops and starts Sync or Mirror.");
await Task.Factory.StartNew(ViewerWindowChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: viewer pages, navigation, Find, Copy, open failure and release, pictures and PDF pages by file, and their copies from an archive.");
await Task.Factory.StartNew(InspectorChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: Quick View reads nothing while hidden, drops the read of an entry the cursor left, and explains an unreadable file.");
await Task.Factory.StartNew(InspectorChecks.CheckMarksAndCodecAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: Quick View lists the first marked names without a reading flash, counts the rest, leaves the Search inspector's totals, and offers the Store only for a missing HEIF codec.");
await Task.Factory.StartNew(InspectorChecks.CheckPdfPagesAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: a PDF opens on its first page, steps within its pages, keeps at most three rendered pages at a capped size, closes when the cursor leaves, and a broken one shows why.");
await InspectorChecks.CheckSavedPaneAsync();
Console.WriteLine("PASS: the Search inspector shows by Ctrl+Q on Search only, keeps its visibility and height across a save, and loads hidden from an earlier file.");
await Task.Factory.StartNew(SeparateTreeChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: one cover at a time, the covered panel stays inactive, the tree follows the active panel, and closing it ends its reads.");
await Task.Factory.StartNew(SeparateTreeChecks.CheckFolderCommandsAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: the tree renames and creates its folders in place, F8 there deletes the tree's folder, and panel-only commands stay off there.");
await Task.Factory.StartNew(PanelViewChecks.CheckFollowAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: the other panel follows into a folder of the same name and up, stays where it lacks one, and follows again later.");
await PanelViewChecks.CheckSavedAsync();
Console.WriteLine("PASS: the panels' arrangement and a panel without a sort survive a restart, and an earlier file opens side by side.");
PanelViewChecks.CheckNetworkPaths();
Console.WriteLine("PASS: network paths of mapped drives, with the local paths kept and counted.");
await PanelViewChecks.CheckShortcutsAsync();
Console.WriteLine("PASS: shortcut files keep an earlier one unless replaced, number a repeated name, and report a missing folder.");
await Task.Factory.StartNew(CheckCompareTargetsAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: Compare by content captures marked files and probes same-name counterparts.");
await Task.Factory.StartNew(CheckCompareSessionAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: Compare accepts saves and edits in order and preserves literal external arguments.");
await Task.Factory.StartNew(CompareDocumentChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: Compare window opens on the first difference, moves with Next and Previous, merges, undoes, and saves without writing over a changed file.");
await Task.Factory.StartNew(CheckRenameCaptureAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: Multi-Rename captures marked rows and known names without waiting for operations startup.");
await Task.Factory.StartNew(MultiRenameChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: Multi-Rename's Edit names count, a loaded names file, a moved row's counter, Next step with Undo, and a removed history text.");
await Task.Factory.StartNew(CheckNewFolderAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: New folder command, captured parent, and reveal after refresh.");
await Task.Factory.StartNew(CheckRenameAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: Rename shortcuts, captured source, and reveal after refresh.");
await Task.Factory.StartNew(CheckDeleteCommandAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: Delete command, captured marks, confirmation during startup, and operation report.");
await Task.Factory.StartNew(CheckTransferCommandsAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: Copy and Move commands, destination capture, and progress while a question waits.");
await Task.Factory.StartNew(CheckSynchronizationCommandsAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: Sync from Copy, Mirror scope, and nonblocking deletion consent.");
await Task.Factory.StartNew(CheckOperationRecoveryAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: restore before submit, Continue and Dismiss, and close during engine startup.");
await Task.Factory.StartNew(CheckOperationQueuePresentationAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: queue order, pause and resume, and lane-specific cancellation.");
TransferPlanChecks.CheckText();
await Task.Factory.StartNew(TransferPlanChecks.CheckAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: what a Copy costs is worded by what is known, and an older answer or an entry that cannot go changes nothing.");
CheckOperationRate();
Console.WriteLine("PASS: operation rate sampling and reset after a pause.");
CheckTaskbarProgress();
Console.WriteLine("PASS: weighted taskbar progress, mixed units, and unknown totals.");
OperationStateChecks.Check();
Console.WriteLine("PASS: one order of precedence for an operation's state, and the ended state of an Unpack and a Pack of several archives.");
ResultSelectionChecks.Check();
Console.WriteLine("PASS: result grouping counts the same files, sizes and attributes for every Delete question.");
StartRequestChecks.Check();
Console.WriteLine("PASS: start arguments, named problems, handoff message, and one instance per user and data folder.");
await PresenceChecks.CheckAsync();
Console.WriteLine("PASS: notification tooltip, keys for shortcuts from any program, the sign-in entry, and keep-running across a restart.");
await UpdateCheckChecks.CheckAsync();
Console.WriteLine("PASS: update check offers only a newer release on pSyCo's page, compares versions by number, and names each failure.");
FileDropChecks.Check();
Console.WriteLine("PASS: drop effect by volume and keys, own-folder and into-itself refusals, and items without paths.");
TypedPathChecks.Check();
Console.WriteLine("PASS: a typed path means the same in every dialog: quotes, variables, relative paths and refused names.");
ChecksumDraftChecks.Check();
Console.WriteLine("PASS: a checksum file is replaced only when the dialog said that this file exists.");
ChecksumResultsChecks.Check();
Console.WriteLine("PASS: Verify checksums lists each outcome as it arrives, filters problems and keeps partial results.");
DuplicateSelectionChecks.Check();
Console.WriteLine("PASS: Select duplicates keeps the newest or the copies in a folder and never marks a whole group.");
LanguageChecks.Check();
Console.WriteLine("PASS: the catalogue parses without repeated keys, holds every key the source asks for and no other, counted pairs agree, and the language falls back from the saved choice to its parent, Windows, then English.");
FileIconChecks.Check();
Console.WriteLine("PASS: one icon per extension in any case, own icons for folders and files without one, one per display scale, and a bounded cache.");
await WriteWarningsChecks.CheckAsync();
Console.WriteLine("PASS: one thing warns once about writing, also after a restart, and a drive again only after it was under its limit.");
await IndexHealthChecks.CheckAsync();
Console.WriteLine("PASS: each index service state shows its words and its fix, a fix runs only on a click, and a partial drive list names the drives it lacks.");
await DriveListChecks.CheckAsync();
Console.WriteLine("PASS: a drive row shows its label and space or says which is missing, and a drive that does not answer delays only its own row.");
await Task.Factory.StartNew(CheckFolderMeasurementAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: on-demand folder sizes, captured marks, indexed totals, and Stop.");
await Task.Factory.StartNew(CheckCommandLineAsync, CancellationToken.None,
    TaskCreationOptions.DenyChildAttach, tabScheduler.ExclusiveScheduler).Unwrap();
Console.WriteLine("PASS: command line navigation, launch capture, and draft recall.");

// The panel's table applies a requested sort and reports it back to the tab; this stands in for it.
static void CheckSortKeys(MainViewModel window)
{
    var tab = window.Commander.ActiveTab;
    var previous = tab.Sort;
    EventHandler<EntrySort?> applySort = (_, sort) => tab.Sort = sort;
    tab.SortRequested += applySort;
    try
    {
        void Press(VirtualKey key) => window.Commands.Resolve(new(key, VirtualKeyModifiers.Control), editingText: false)?.Execute(null);

        tab.Sort = null;
        Press(VirtualKey.F6);
        Check(tab.Sort == new EntrySort(EntryColumn.Size), "Ctrl+F6 did not sort by size, smallest first.");
        Press(VirtualKey.F6);
        Check(tab.Sort == new EntrySort(EntryColumn.Size, Descending: true), "Ctrl+F6 again did not reverse the size order.");
        Press(VirtualKey.F6);
        Check(tab.Sort == new EntrySort(EntryColumn.Size), "A third Ctrl+F6 did not return to smallest first.");
        Press(VirtualKey.F5);
        Check(tab.Sort == new EntrySort(EntryColumn.Modified), "Ctrl+F5 after a size sort did not sort by date, oldest first.");
        Press(VirtualKey.F4);
        Press(VirtualKey.F3);
        Check(tab.Sort == new EntrySort(EntryColumn.Name), "Ctrl+F3 did not sort by name.");
        Press(VirtualKey.F7);
        Check(tab.Sort is null, "Ctrl+F7 did not show the listing's own order.");
    }
    finally
    {
        tab.SortRequested -= applySort;
        tab.Sort = previous;
    }
}

static async Task CheckDeleteCommandAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-DeleteCommand-");
    var left = root.CreateSubdirectory("left").FullName;
    var right = root.CreateSubdirectory("right").FullName;
    var marked = Path.Join(left, "marked.txt");
    var focused = Path.Join(left, "focused.txt");
    File.WriteAllText(marked, "marked");
    File.WriteAllText(focused, "focused");
    const FileAttributes markedAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden;
    File.SetAttributes(marked, markedAttributes);
    File.SetAttributes(focused, FileAttributes.System);
    File.WriteAllText(Path.Join(right, "marked.txt"), "other panel");
    var commander = new Commander(TabChecks.Opened(left, right),
        new Engine(new Folders(index: null)));
    var startup = new TaskCompletionSource<OpenedFileOperations>(TaskCreationOptions.RunContinuationsAsynchronously);
    var asked = new TaskCompletionSource<DeletePrompt>(TaskCreationOptions.RunContinuationsAsynchronously);
    var answer = new TaskCompletionSource<DeleteChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
    var operations = new Operations(commander, startup.Task, prompt =>
    {
        asked.SetResult(prompt);
        return answer.Task;
    }, message => throw new InvalidOperationException(message));
    commander.ObserveOperations(operations);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        Task? submitted = null;
        var model = new MainViewModel(() => { }, commander, (_, _) => { }, _ => Task.FromResult<string?>(null),
            tab => submitted = operations.DeleteAsync(tab));
        var command = model.Commands.All.Single(command => command.Id == CommandId.Delete);
        Check(!command.CanExecute(null) && await commander.Left.NavigateAsync(left) && await commander.Right.NavigateAsync(right),
            "Delete was available before a listing or the fixture folders did not open.");
        commander.Left.SetMarksAndFocus([commander.Left.Rows.Single(static row => row.Name == "marked.txt")],
            commander.Left.Rows.Single(static row => row.Name == "focused.txt"));
        Check(ReferenceEquals(model.Commands.Resolve(new(VirtualKey.F8), editingText: false), command) &&
              ReferenceEquals(model.Commands.Resolve(new(VirtualKey.Delete), editingText: false), command) &&
              model.Commands.Resolve(new(VirtualKey.Delete), editingText: true) is null,
            "Delete did not share its command or took the text editor's key.");

        command.Execute(null);
        var prompt = await asked.Task.WaitAsync(deadline.Token);
        Check(prompt.Folder.Path == left && prompt.Entries is [{ Name: "marked.txt" }] && !prompt.HasFolders &&
            prompt.ProtectedAttributes == markedAttributes && !startup.Task.IsCompleted && File.Exists(marked),
            "Delete delayed confirmation for startup, used the focused row, or ran before consent.");
        commander.Activate(Side.Right);
        answer.SetResult(DeleteChoice.Delete);
        startup.SetResult(await FileOperations.OpenAsync(Path.Join(root.FullName, "recovery"), cancellationToken: deadline.Token));
        await (submitted ?? throw new InvalidOperationException("Delete was not submitted.")).WaitAsync(deadline.Token);
        Check(operations.Items is [DeleteActivity { HasEnded: true, OverallFraction: null, Progress.EstimatedItems: 1,
                Report: { Items: 1, Stopped: false, Issues.Count: 0 } }] &&
              !File.Exists(marked) && File.Exists(focused) && File.Exists(Path.Join(right, "marked.txt")) &&
              model.Page == PageId.Commander && commander.ActiveSide == Side.Right,
            "Delete changed the wrong selection, lost the report, or moved the person after consent.");
    }
    finally
    {
        startup.TrySetCanceled();
        try
        {
            await operations.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            commander.Left.Close();
            commander.Right.Close();
            if (File.Exists(marked))
                File.SetAttributes(marked, FileAttributes.Normal);
            root.Delete(recursive: true);
        }
    }
}

static async Task CheckTransferCommandsAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-TransferCommands-");
    var left = root.CreateSubdirectory("left").FullName;
    var right = root.CreateSubdirectory("right").FullName;
    var target = root.CreateSubdirectory("target").FullName;
    File.WriteAllText(Path.Join(left, "conflict.txt"), "source");
    File.WriteAllText(Path.Join(target, "conflict.txt"), "existing destination");
    File.WriteAllText(Path.Join(left, "ready.txt"), "ready");
    File.WriteAllText(Path.Join(left, "focused.txt"), "focused");
    File.WriteAllText(Path.Join(right, "move.txt"), "move");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var commander = new Commander(TabChecks.Opened(left, right),
        new Engine(new Folders(index: null)));
    var copyPrompt = new TaskCompletionSource<TransferPrompt>(TaskCreationOptions.RunContinuationsAsynchronously);
    var copyAnswer = new TaskCompletionSource<TransferOptions?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var pending = new TaskCompletionSource<TransferActivity>(TaskCreationOptions.RunContinuationsAsynchronously);
    var moveConflict = new TaskCompletionSource<TransferActivity>(TaskCreationOptions.RunContinuationsAsynchronously);
    var opening = FileOperations.OpenAsync(Path.Join(root.FullName, "recovery"), cancellationToken: deadline.Token);
    var operations = new Operations(commander, opening, _ => Task.FromResult(DeleteChoice.Cancel),
        message => throw new InvalidOperationException(message), prompt =>
        {
            if (prompt.Kind == FileOperationKind.Copy)
            {
                copyPrompt.SetResult(prompt);
                return copyAnswer.Task;
            }
            Check(prompt.Folder.Path == right && prompt.Destination == left && prompt.Entries is [{ Name: "move.txt" }],
                "Move did not use the active side and opposite destination.");
            return Task.FromResult<TransferOptions?>(new TransferOptions.Items(prompt.InitialDestination, ExistingFiles.Ask));
        });
    commander.ObserveOperations(operations);
    operations.Items.CollectionChanged += (_, change) =>
    {
        if (change.NewItems?[0] is TransferActivity { Kind: FileOperationKind.Move } move)
            move.PropertyChanged += (_, property) =>
            {
                if (property.PropertyName == nameof(TransferActivity.Progress) && move.Questions.Count == 1)
                    moveConflict.TrySetResult(move);
            };
        if (change.NewItems?[0] is TransferActivity { Kind: FileOperationKind.Copy } copy)
            copy.PropertyChanged += (_, property) =>
            {
                if (property.PropertyName == nameof(TransferActivity.Progress) &&
                    copy.Progress is { Counts.Completed: 1, Estimate: not null } && copy.Questions.Count == 1)
                    pending.TrySetResult(copy);
            };
    };
    Task? submitted = null;
    try
    {
        var model = new MainViewModel(() => { }, commander, (_, _) => { }, _ => Task.FromResult<string?>(null),
            requestTransfer: (tab, kind) => submitted = operations.TransferAsync(tab, kind));
        Check(await commander.Left.NavigateAsync(left) && await commander.Right.NavigateAsync(right),
            "The transfer fixture folders did not open.");
        commander.Left.SetMarksAndFocus([commander.Left.Rows.Single(row => row.Name == "conflict.txt"),
            commander.Left.Rows.Single(row => row.Name == "ready.txt")], commander.Left.Rows.Single(row => row.Name == "focused.txt"));
        var copy = model.Commands.Resolve(new(VirtualKey.F5), editingText: false);
        Check(copy?.Id == CommandId.Copy, "F5 did not resolve to Copy.");
        copy?.Execute(null);
        var prompt = await copyPrompt.Task.WaitAsync(deadline.Token);
        Check(prompt.Folder.Path == left && prompt.InitialDestination == right + Path.DirectorySeparatorChar &&
            prompt.Entries is [{ Name: "conflict.txt" }, { Name: "ready.txt" }],
            "Copy did not capture the marks and opposite destination before asking.");
        commander.Activate(Side.Right);
        copyAnswer.SetResult(new TransferOptions.Items(target, ExistingFiles.Ask));
        var waiting = await pending.Task.WaitAsync(deadline.Token);
        Check(!waiting.HasEnded && File.ReadAllText(Path.Join(target, "ready.txt")) == "ready" &&
            !File.Exists(Path.Join(target, "focused.txt")), "Copy blocked a ready file or copied the focused row instead of the marks.");
        Check(waiting.OverallFraction == 5d / 11 &&
            waiting.Progress is { BytesSettled: 5, BytesTransferred: 5, CurrentFile: null },
            "A pending conflict distorted progress from the file that already copied.");
        var question = waiting.Questions.Keys.Single();
        Check(await waiting.AnswerAsync(question, TransferDecision.Skip), "The Copy question could not be answered.");
        await (submitted ?? throw new InvalidOperationException("Copy was not submitted.")).WaitAsync(deadline.Token);
        Check(waiting is { HasEnded: true, OverallFraction: null, Progress: { BytesSettled: 11, BytesTransferred: 5 },
                Report: { Stopped: false, Counts: { Completed: 1, Skipped: 1 } } } &&
            waiting.Questions.IsEmpty && !await waiting.AnswerAsync(question, TransferDecision.Replace) &&
            File.ReadAllText(Path.Join(target, "conflict.txt")) == "existing destination" && File.Exists(Path.Join(left, "ready.txt")),
            "Copy lost the result, accepted a stale answer, overwrote the skipped file, or removed the source.");

        commander.Right.SetMarksAndFocus([], commander.Right.Rows.Single(row => row.Name == "move.txt"));
        var move = model.Commands.Resolve(new(VirtualKey.F6), editingText: false);
        Check(move?.Id == CommandId.Move, "F6 did not resolve to Move.");
        submitted = null;
        move?.Execute(null);
        await (submitted ?? throw new InvalidOperationException("Move was not submitted.")).WaitAsync(deadline.Token);
        Check(operations.Items[^1] is TransferActivity { Kind: FileOperationKind.Move, HasEnded: true,
            Report: { Stopped: false, Counts.Completed: 1 } } && File.ReadAllText(Path.Join(left, "move.txt")) == "move" &&
            !File.Exists(Path.Join(right, "move.txt")), "Move did not transfer the file or report completion.");

        File.WriteAllText(Path.Join(right, "move.txt"), "keep this source");
        Check(await commander.Right.NavigateAsync(right), "The replacement source did not open.");
        commander.Right.SetMarksAndFocus([], commander.Right.Rows.Single(row => row.Name == "move.txt"));
        submitted = null;
        move?.Execute(null);
        var conflict = await moveConflict.Task.WaitAsync(deadline.Token);
        await WaitForRowsAsync(commander.Right, deadline.Token);
        Check(File.Exists(Path.Join(right, "move.txt")) && commander.Right.Current is null,
            "Move left its waiting source selectable or removed it before an answer.");
        Check(await conflict.AnswerAsync(conflict.Questions.Keys.Single(), TransferDecision.Skip), "The Move question could not be skipped.");
        await (submitted ?? throw new InvalidOperationException("The conflicting Move was not submitted.")).WaitAsync(deadline.Token);
        await WaitForRowsAsync(commander.Right, deadline.Token, "move.txt");
        Check(conflict.Report is { Counts.Skipped: 1 } && File.ReadAllText(Path.Join(right, "move.txt")) == "keep this source",
            "Skipping the Move did not preserve and restore the source row.");
    }
    finally
    {
        copyAnswer.TrySetResult(null);
        try
        {
            await operations.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            commander.Left.Close();
            commander.Right.Close();
            root.Delete(recursive: true);
        }
    }
}

static async Task CheckSynchronizationCommandsAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-SynchronizationCommands-");
    var left = root.CreateSubdirectory("left");
    var right = root.CreateSubdirectory("right");
    var source = left.CreateSubdirectory("reports").FullName;
    var container = right.CreateSubdirectory("backup");
    var destination = container.CreateSubdirectory("reports").FullName;
    var extra = Path.Join(destination, "extra.bin");
    var sibling = Path.Join(container.FullName, "outside-mirror.bin");
    File.WriteAllBytes(extra, [1, 2]);
    File.WriteAllBytes(sibling, [3]);
    Directory.CreateDirectory(Path.Join(destination, "extra-folder"));
    File.WriteAllBytes(Path.Join(source, "first.bin"), [4]);

    var commander = new Commander(TabChecks.Opened(left.FullName, right.FullName),
        new Engine(new Folders(index: null)));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var pending = new TaskCompletionSource<TransferActivity>(TaskCreationOptions.RunContinuationsAsynchronously);
    var opening = FileOperations.OpenAsync(Path.Join(root.FullName, "recovery"), cancellationToken: deadline.Token);
    TransferOptions options = new TransferOptions.Sync(destination);
    var operations = new Operations(commander, opening, _ => Task.FromResult(DeleteChoice.Cancel),
        message => throw new InvalidOperationException(message), prompt =>
        {
            Check(prompt.SynchronizationSource?.Path == source && prompt.Destination == right.FullName,
                "Copy did not expose the selected folder and other panel for synchronization.");
            return Task.FromResult<TransferOptions?>(options);
        });
    commander.ObserveOperations(operations);
    operations.Items.CollectionChanged += (_, change) =>
    {
        if (change.NewItems?[0] is TransferActivity { Kind: FileOperationKind.Mirror } mirror)
            mirror.PropertyChanged += (_, property) =>
            {
                if (property.PropertyName == nameof(TransferActivity.Progress) &&
                    mirror.Progress.Counts.Completed == 1 && mirror.MirrorQuestion is not null)
                    pending.TrySetResult(mirror);
            };
    };
    try
    {
        Check(await commander.Left.NavigateAsync(left.FullName) && await commander.Right.NavigateAsync(right.FullName),
            "The synchronization fixture folders did not open.");
        commander.Left.SetMarksAndFocus([], commander.Left.Rows.Single());
        await operations.TransferAsync(commander.Left, FileOperationKind.Copy).WaitAsync(deadline.Token);
        Check(operations.Items is [TransferActivity { Kind: FileOperationKind.Sync, HasEnded: true,
            Report: { Counts.Completed: 1, Mirror: null } }] && File.Exists(extra) && File.Exists(Path.Join(destination, "first.bin")),
            "Sync did not copy the selected folder's contents and keep destination-only files.");

        File.WriteAllBytes(Path.Join(source, "second.bin"), [5]);
        options = new TransferOptions.Mirror(container.FullName);
        commander.Left.SetMarksAndFocus([], commander.Left.Rows.Single());
        var submitted = operations.TransferAsync(commander.Left, FileOperationKind.Copy);
        var waiting = await pending.Task.WaitAsync(deadline.Token);
        Check(!waiting.HasEnded && waiting.MirrorQuestion == new MirrorQuestion(source, destination, new(1, 1, 2)) &&
            waiting.OverallFraction is null && waiting.Progress.MirrorCleanup is null &&
            File.Exists(extra) && File.Exists(sibling) && File.Exists(Path.Join(destination, "second.bin")),
            "Mirror presented the wrong deletion scope or held a ready copy for consent.");
        Check(await waiting.AnswerAsync(MirrorDecision.KeepThem), "Mirror did not accept Keep them.");
        await submitted.WaitAsync(deadline.Token);
        Check(waiting is { HasEnded: true, MirrorQuestion: null, Progress.MirrorCleanup: null,
                Report: { Stopped: false, Mirror: { Removed: 0, Failure: null } } } &&
            File.Exists(extra) && File.Exists(sibling) && !await waiting.AnswerAsync(MirrorDecision.DeleteThem),
            "Mirror lost its report, deleted an extra after Keep them, or accepted a late answer.");
    }
    finally
    {
        try
        {
            await operations.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            commander.Left.Close();
            commander.Right.Close();
            root.Delete(recursive: true);
        }
    }
}

static async Task CheckOperationRecoveryAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-OperationRecovery-");
    var left = root.CreateSubdirectory("left").FullName;
    var right = root.CreateSubdirectory("right").FullName;
    var storage = Path.Join(root.FullName, "recovery");
    File.WriteAllBytes(Path.Join(left, "ready.bin"), [7]);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var previous = (await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token)).Operations;
    var commander = new Commander(TabChecks.Opened(left, right), new Engine(new Folders(index: null)));
    var startup = new TaskCompletionSource<OpenedFileOperations>(TaskCreationOptions.RunContinuationsAsynchronously);
    var operations = new Operations(commander, startup.Task, _ => Task.FromResult(DeleteChoice.Cancel),
        message => throw new InvalidOperationException(message), prompt =>
            Task.FromResult<TransferOptions?>(new TransferOptions.Items(prompt.InitialDestination, ExistingFiles.Ask)));
    commander.ObserveOperations(operations);
    try
    {
        var keep = "continue.bin";
        var dismiss = "dismiss.bin";
        await SaveInterruptedAsync(keep);
        await SaveInterruptedAsync(dismiss);
        Check(await previous.ShutdownAsync().WaitAsync(deadline.Token), "The fixture's previous session did not close.");
        var restoring = operations.RestoreAsync();
        var opened = await FileOperations.OpenAsync(storage, cancellationToken: deadline.Token);
        startup.SetResult(opened);
        await restoring.WaitAsync(deadline.Token);
        Check(operations.Recovery is { Operations.Length: 2, Issues.IsEmpty: true } && operations.Items.Count == 0,
            "Startup ran saved work or did not publish its interrupted records.");
        var first = opened.Interrupted.Operations.Single(record => record.Destination == Path.Join(right, keep));
        var second = opened.Interrupted.Operations.Single(record => record.Destination == Path.Join(right, dismiss));

        Check(await commander.Left.NavigateAsync(left) && await commander.Right.NavigateAsync(right),
            "Browsing could not open the fixture while recovery waited for decisions.");
        var ready = commander.Left.Rows.Single(static row => row.Name == "ready.bin");
        commander.Left.SetMarksAndFocus([], ready);
        await operations.TransferAsync(commander.Left, FileOperationKind.Copy).WaitAsync(deadline.Token);
        Check(File.ReadAllBytes(Path.Join(right, "ready.bin")) is [7] && operations.Recovery is { Operations.Length: 2 },
            "Interrupted operations that wait for a decision blocked an unrelated Copy.");
        // The later check copies the same file again, so it must not meet this copy.
        File.Delete(Path.Join(right, "ready.bin"));

        var pending = new TaskCompletionSource<TransferActivity>(TaskCreationOptions.RunContinuationsAsynchronously);
        operations.Items.CollectionChanged += (_, change) =>
        {
            if (change.NewItems?[0] is TransferActivity activity)
                activity.PropertyChanged += (_, property) =>
                {
                    if (property.PropertyName == nameof(TransferActivity.Questions) && activity.Questions.Count == 1)
                        pending.TrySetResult(activity);
                };
        };
        var continuing = operations.ContinueAsync(first.Id);
        var waiting = await pending.Task.WaitAsync(deadline.Token);
        Check(await operations.ReadExitAsync().WaitAsync(deadline.Token) is
              [{ Id: var continuingId, Source: var from, Destination: var target, HasRecoveryRecord: true }] &&
            continuingId == waiting.Id && from == left && target == Path.Join(right, keep),
            "Exit lost the continued Copy's verified destination or classified it as unrecorded.");
        await operations.DismissAsync(first.Id).WaitAsync(deadline.Token);
        Check(!waiting.HasEnded && operations.Recovery is { Operations: [var undismissed] } && undismissed.Id == second.Id,
            "Continue left a duplicate interrupted row or an action on it interrupted the accepted Copy.");
        await operations.DismissAsync(second.Id).WaitAsync(deadline.Token);
        Check(operations.Recovery is { Operations.IsEmpty: true } && File.ReadAllBytes(Path.Join(right, dismiss)) is [9] &&
            File.ReadAllBytes(Path.Join(left, dismiss)) is [1, 2], "Dismiss changed files or left the decision pending.");

        commander.Left.SetMarksAndFocus([], commander.Left.Rows.Single(static row => row.Name == "ready.bin"));
        await operations.TransferAsync(commander.Left, FileOperationKind.Copy).WaitAsync(deadline.Token);
        Check(!waiting.HasEnded && File.ReadAllBytes(Path.Join(right, "ready.bin")) is [7],
            "A resumed Copy's unanswered question blocked unrelated ready work.");
        Check(await waiting.AnswerAsync(waiting.Questions.Keys.Single(), TransferDecision.KeepBoth), "Continue lost its conflict.");
        await continuing.WaitAsync(deadline.Token);
        Check(waiting.Report is { Counts.Completed: 1 } && File.ReadAllBytes(Path.Join(right, "continue (2).bin")) is [1, 2] &&
            (await opened.Operations.ReadInterruptedOperationsAsync(deadline.Token)).Operations.IsEmpty,
            "The continued operation lost its report or did not retire the saved record.");

        var stalledStartup = new TaskCompletionSource<OpenedFileOperations>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new Operations(commander, stalledStartup.Task, _ => Task.FromResult(DeleteChoice.Cancel),
            message => throw new InvalidOperationException(message));
        var pendingRestore = closing.RestoreAsync();
        Check((await closing.ReadExitAsync().WaitAsync(deadline.Token)).IsEmpty && !stalledStartup.Task.IsCompleted,
            "Opening the Exit question waited for recovery startup.");
        await closing.CloseAsync().WaitAsync(deadline.Token);
        try
        {
            await pendingRestore.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (pendingRestore.IsCanceled)
        {
        }
        Check(pendingRestore.IsCanceled && !stalledStartup.Task.IsCompleted && closing.Recovery is null,
            "Close waited for unfinished startup or delivered recovery to the closed window.");
        stalledStartup.SetCanceled();
    }
    finally
    {
        startup.TrySetCanceled();
        try
        {
            await operations.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await previous.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            commander.Left.Close();
            commander.Right.Close();
            root.Delete(recursive: true);
        }
    }

    async Task SaveInterruptedAsync(string name)
    {
        File.WriteAllBytes(Path.Join(left, name), [1, 2]);
        File.WriteAllBytes(Path.Join(right, name), [9]);
        var copy = previous.StartCopy(new(left, new TransferDestination.Typed(Path.Join(right, name)),
            [new FolderEntry(name, FileAttributes.Normal, null, null)], ExistingFiles.Ask), deadline.Token);
        var snapshot = copy.ReadProgress();
        while (snapshot.Progress.Questions.IsEmpty && !snapshot.Ended)
        {
            await copy.WaitForProgressAsync(snapshot, deadline.Token);
            snapshot = copy.ReadProgress();
        }
        Check(!snapshot.Progress.Questions.IsEmpty, "The fixture did not save an interrupted Copy.");
        await copy.StopAsync();
        Check((await copy.Completion.WaitAsync(deadline.Token)).Stopped, "The fixture did not interrupt its Copy.");
    }
}

static async Task CheckOperationQueuePresentationAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-QueuePresentation-");
    var left = root.CreateSubdirectory("left").FullName;
    var right = root.CreateSubdirectory("right").FullName;
    var names = new[] { "first.bin", "second.bin" };
    foreach (var name in names)
    {
        File.WriteAllBytes(Path.Join(left, name), [1, 2]);
        File.WriteAllBytes(Path.Join(right, name), [3]);
    }
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var commander = new Commander(TabChecks.Opened(left, right),
        new Engine(new Folders(index: null)));
    var opening = FileOperations.OpenAsync(Path.Join(root.FullName, "recovery"), cancellationToken: deadline.Token);
    var operations = new Operations(commander, opening, prompt =>
    {
        Check(prompt.Overlaps is { CanQueue: true }, "The fixture could not hold a Delete behind its Copy.");
        return Task.FromResult(DeleteChoice.Queue);
    }, message => throw new InvalidOperationException(message), prompt =>
        Task.FromResult<TransferOptions?>(new TransferOptions.Items(prompt.InitialDestination, ExistingFiles.Ask)));
    commander.ObserveOperations(operations);
    try
    {
        Check(await commander.Left.NavigateAsync(left) && await commander.Right.NavigateAsync(right),
            "The queue fixture folders did not open.");
        Focus(names[0]);
        var first = operations.TransferAsync(commander.Left, FileOperationKind.Copy);
        await WaitForQueueAsync(queue => queue.Turns is [{ Mode: TurnMode.SetAside, CanOrder: true }]);
        var firstId = operations.Queue.Turns[0].Id;
        var firstActivity = operations.Items.Single(item => item.Id == firstId);
        Check(firstActivity.Message.StartsWith("Waiting for your answer", StringComparison.Ordinal),
            "A transfer waiting for an answer did not say what would let it proceed.");

        Focus(names[1]);
        var second = operations.TransferAsync(commander.Left, FileOperationKind.Copy);
        await WaitForQueueAsync(queue => queue.Turns is [{ Mode: TurnMode.SetAside }, { Mode: TurnMode.SetAside }]);
        var secondId = operations.Queue.Turns.Single(turn => turn.Id != firstId).Id;

        Check(await operations.SetPausedAsync(firstId, paused: true), "The operation model could not pause a queued transfer.");
        await WaitForQueueAsync(queue => queue.Turns.Any(turn => turn.Id == firstId && turn.IsPaused));
        Check(firstActivity.Turn is { IsPaused: true }, "The status row did not publish the engine's manual pause.");
        Check(await operations.MoveBeforeAsync(secondId, firstId), "The operation model could not reorder the transfers.");
        await WaitForQueueAsync(queue => queue.Turns.Select(turn => turn.Id).SequenceEqual([secondId, firstId]));
        Check(await operations.SetPausedAsync(firstId, paused: false), "The operation model could not resume the paused transfer.");
        await WaitForQueueAsync(queue => queue.Turns.Any(turn => turn.Id == firstId && !turn.IsPaused));

        Check(await commander.Right.NavigateAsync(left), "The second panel could not open the Delete source.");
        Focus(names[0]);
        var target = commander.Left.Current ?? throw new InvalidOperationException("The Delete target was not focused.");
        var delete = operations.DeleteAsync(commander.Left);
        await WaitForQueueAsync(queue => queue.Turns.Any(turn => turn.Lane == OperationLane.Deletes && turn.Mode == TurnMode.WaitingForTransfer));
        await WaitForRowsAsync(commander.Left, deadline.Token, names[1]);
        await WaitForRowsAsync(commander.Right, deadline.Token, names[1]);
        Check(commander.Left.Current is null && commander.Left.CaptureSelection()?.Contains(target) == false &&
            File.Exists(Path.Join(left, names[0])), "A queued Delete left a selectable row or deleted it while held.");
        Check(await commander.Right.NavigateAsync(right) && await commander.Right.NavigateAsync(left),
            "The second panel could not leave and reopen the Delete source.");
        Check(commander.Right.Rows is [var remaining] && remaining.Name == names[1],
            "Navigating back exposed the entry while its Delete was held.");
        var deleteTurn = operations.Queue.Turns.Single(turn => turn.Lane == OperationLane.Deletes);
        Check(deleteTurn.BlockingTransfer == firstId && !await operations.MoveBeforeAsync(deleteTurn.Id, firstId),
            "The queue published the wrong blocker or accepted ordering across lanes.");
        Check(operations.Taskbar is null, "Questions and a held Delete were counted as running on the taskbar.");

        await operations.StopLaneAsync(OperationLane.Deletes).WaitAsync(deadline.Token);
        await delete.WaitAsync(deadline.Token);
        await WaitForRowsAsync(commander.Left, deadline.Token, names);
        await WaitForRowsAsync(commander.Right, deadline.Token, names);
        Check(!first.IsCompleted && !second.IsCompleted &&
            operations.Items.OfType<DeleteActivity>().Single().Report is { Stopped: true, Items: 0 } &&
            File.ReadAllBytes(Path.Join(left, names[0])) is [1, 2], "Cancel all deletes affected a transfer or removed held files.");

        await operations.StopLaneAsync(OperationLane.Transfers).WaitAsync(deadline.Token);
        await Task.WhenAll(first, second).WaitAsync(deadline.Token);
        Check(operations.Items.OfType<TransferActivity>().All(activity => activity is
            { Turn: null, Questions.IsEmpty: true, Report.Stopped: true }), "Cancel all copies did not end both activities and withdraw their questions.");
    }
    finally
    {
        try
        {
            await operations.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            commander.Left.Close();
            commander.Right.Close();
            root.Delete(recursive: true);
        }
    }

    void Focus(string name) => commander.Left.SetMarksAndFocus([], commander.Left.Rows.Single(row => row.Name == name));

    async Task WaitForQueueAsync(Func<OperationQueueSnapshot, bool> predicate)
    {
        if (predicate(operations.Queue))
            return;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        operations.PropertyChanged += Observe;
        try
        {
            await ready.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            operations.PropertyChanged -= Observe;
        }

        void Observe(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
        {
            if (change.PropertyName == nameof(Operations.Queue) && predicate(operations.Queue))
                ready.TrySetResult();
        }
    }
}

static async Task CheckNewFolderAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-NewFolder-");
    var leftPath = root.CreateSubdirectory("left").FullName;
    var rightPath = root.CreateSubdirectory("right").FullName;
    var commander = new Commander(TabChecks.Opened(leftPath, rightPath),
        new Engine(new Folders(index: null)));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var prompt = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var revealed = new TaskCompletionSource<EntryRow>(TaskCreationOptions.RunContinuationsAsynchronously);
    var model = new MainViewModel(() => { }, commander, (_, _) => { }, request =>
    {
        prompt.TrySetResult(request.Parent);
        return answer.Task;
    });
    var shortcut = new Shortcut(VirtualKey.F7);
    var create = model.Commands.All.Single(command => command.Id == CommandId.NewFolder);
    commander.Left.RevealRequested += (_, row) => revealed.TrySetResult(row);
    try
    {
        Check(!create.CanExecute(null), "New folder was available without an accepted parent.");
        await Task.WhenAll(commander.Left.NavigateAsync(leftPath), commander.Right.NavigateAsync(rightPath))
            .WaitAsync(deadline.Token);
        Check(ReferenceEquals(model.Commands.Resolve(shortcut, editingText: true), create),
            "F7 did not use the New folder command while editing text.");
        create.Execute(null);
        Check(await prompt.Task.WaitAsync(deadline.Token) == leftPath, "The New folder prompt captured the wrong parent.");

        commander.Activate(Side.Right);
        answer.SetResult("reports");
        var created = await revealed.Task.WaitAsync(deadline.Token);
        Check(created.Name == "reports" && commander.Left.Rows.Contains(created) &&
              Directory.Exists(Path.Combine(leftPath, "reports")) && !Directory.Exists(Path.Combine(rightPath, "reports")),
            "The created folder changed panels, stayed out of the listing, or was revealed before publication.");

        await commander.Left.EditNameAsync(EntryNameAction.CreateFolder, _ => Task.FromResult<string?>("reports"))
            .WaitAsync(deadline.Token);
        Check(commander.Left.Message?.Contains("already exists", StringComparison.Ordinal) == true,
            "New folder did not explain a name collision.");
    }
    finally
    {
        answer.TrySetResult(null);
        commander.Left.Close();
        commander.Right.Close();
        root.Delete(recursive: true);
    }
}

static async Task CheckRenameAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-Rename-");
    var leftPath = root.CreateSubdirectory("left").FullName;
    var rightPath = root.CreateSubdirectory("right").FullName;
    var commander = new Commander(TabChecks.Opened(leftPath, rightPath),
        new Engine(new Folders(index: null)));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var prompt = new TaskCompletionSource<EntryNamePrompt>(TaskCreationOptions.RunContinuationsAsynchronously);
    var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var revealed = new TaskCompletionSource<EntryRow>(TaskCreationOptions.RunContinuationsAsynchronously);
    var model = new MainViewModel(() => { }, commander, (_, _) => { }, request =>
    {
        prompt.TrySetResult(request);
        return answer.Task;
    });
    var rename = model.Commands.All.Single(command => command.Id == CommandId.Rename);
    commander.Left.RevealRequested += (_, row) => revealed.TrySetResult(row);
    try
    {
        await File.WriteAllTextAsync(Path.Combine(leftPath, "old.txt"), "left");
        await File.WriteAllTextAsync(Path.Combine(rightPath, "old.txt"), "right");
        await Task.WhenAll(commander.Left.NavigateAsync(leftPath), commander.Right.NavigateAsync(rightPath))
            .WaitAsync(deadline.Token);
        Check(!rename.CanExecute(null), "Rename was available without a current row.");
        commander.Left.SetMarksAndFocus([], commander.Left.Rows.Single(row => row.Name == "old.txt"));
        Check(rename.CanExecute(null) &&
              ReferenceEquals(model.Commands.Resolve(new(VirtualKey.F2), editingText: false), rename) &&
              ReferenceEquals(model.Commands.Resolve(new(VirtualKey.F6, VirtualKeyModifiers.Shift), editingText: false), rename),
            "The Rename shortcuts did not address the same available command.");
        rename.Execute(null);
        var captured = await prompt.Task.WaitAsync(deadline.Token);
        Check(captured.Parent == leftPath && captured.Source?.Name == "old.txt", "Rename prompted for the wrong entry.");

        commander.Activate(Side.Right);
        answer.SetResult("new.txt");
        var row = await revealed.Task.WaitAsync(deadline.Token);
        Check(row.Name == "new.txt" && commander.Left.Rows.Contains(row) &&
              await File.ReadAllTextAsync(Path.Combine(leftPath, "new.txt")) == "left" &&
              await File.ReadAllTextAsync(Path.Combine(rightPath, "old.txt")) == "right",
            "Rename changed panels or missed the refreshed listing.");
    }
    finally
    {
        answer.TrySetResult(null);
        commander.Left.Close();
        commander.Right.Close();
        root.Delete(recursive: true);
    }
}

// An index whose folder-size answers come from read; a null answer is an index that does not answer.
static Engine.ReadSizes Answering(Func<string, IReadOnlyList<string>?, CancellationToken, Task<IndexedFolderSizes?>> read) =>
    async (folder, names, _, token) => await read(folder, names, token) is { } sizes
        ? new IndexOutcome<IndexedFolderSizes>.Available(sizes)
        : (IndexOutcome<IndexedFolderSizes>)new IndexOutcome<IndexedFolderSizes>.Failed(new(IndexFailureKind.Unavailable, "No index."));

static async Task CheckFolderMeasurementAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-Measure-");
    root.CreateSubdirectory("focused");
    root.CreateSubdirectory("indexed");
    var marked = root.CreateSubdirectory("marked").CreateSubdirectory("nested");
    var unread = root.CreateSubdirectory("unread");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var engine = new Engine(new Folders(index: null), Answering((_, _, _) => Task.FromResult<IndexedFolderSizes?>(
        new([new("indexed", 90, 1, 0)], 1, true, false))));
    var commander = new Commander(new ViewState(), engine);
    var tab = commander.Left;
    var model = new MainViewModel(() => { }, commander, (_, _) => { }, _ => Task.FromResult<string?>(null));
    var selected = model.Commands.All.Single(command => command.Id == CommandId.CalculateFolderSizes);
    var all = model.Commands.All.Single(command => command.Id == CommandId.CalculatePanelSizes);
    var indexedReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    tab.SizesChanged += (_, _) => indexedReady.TrySetResult();
    try
    {
        await File.WriteAllBytesAsync(Path.Combine(marked.FullName, "data.bin"), [1, 2, 3], deadline.Token);
        await File.WriteAllBytesAsync(Path.Combine(unread.FullName, "data.bin"), [4, 5], deadline.Token);
        await tab.NavigateAsync(root.FullName).WaitAsync(deadline.Token);
        await indexedReady.Task.WaitAsync(deadline.Token);
        var rows = tab.Rows.ToDictionary(row => row.Name);
        var key = new Shortcut(VirtualKey.Enter, VirtualKeyModifiers.Menu | VirtualKeyModifiers.Shift);
        Check(ReferenceEquals(model.Commands.Resolve(key, editingText: false), all) &&
            model.Commands.Resolve(key, editingText: true) is null, "Calculate all did not use the panel shortcut.");

        tab.SetMarksAndFocus([rows["marked"], rows["indexed"]], rows["focused"]);
        await ExecuteAsync(selected);
        Check(rows["marked"].Size == 3 && rows["indexed"].Size == 90 && rows["focused"].Size is null,
            "Calculate folder sizes ignored marks or replaced an indexed value.");

        tab.SizesChanged += StopAfterFirstResult;
        try
        {
            await tab.MeasureSizesAsync(FolderSizeScope.Panel).WaitAsync(deadline.Token);
        }
        finally
        {
            tab.SizesChanged -= StopAfterFirstResult;
        }
        Check(rows["focused"].Size == 0 && rows["unread"].Size is null && !tab.IsMeasuring,
            "Stop discarded an accepted size or let the remaining folders update.");

        await ExecuteAsync(all);
        Check(rows["unread"].Size == 2 && rows["indexed"].Size == 90,
            "Calculating all sizes after Stop missed a folder or replaced an indexed value.");
    }
    finally
    {
        tab.Close();
        commander.Right.Close();
        root.Delete(recursive: true);
    }

    void StopAfterFirstResult(object? sender, IReadOnlyList<EntryRow> rows)
    {
        if (rows.Any(row => row.Name == "focused"))
            tab.StopMeasuring();
    }

    async Task ExecuteAsync(Command command)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
        {
            if (change.PropertyName == nameof(Tab.IsMeasuring) && !tab.IsMeasuring)
                finished.TrySetResult();
        }
        tab.PropertyChanged += OnChanged;
        try
        {
            command.Execute(null);
            await finished.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            tab.PropertyChanged -= OnChanged;
        }
    }
}

static async Task CheckLiveFoldersAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-Panels-");
    var first = root.CreateSubdirectory("first");
    var second = root.CreateSubdirectory("second");
    first.CreateSubdirectory("documents");
    var removed = first.CreateSubdirectory("removed");
    var nested = second.CreateSubdirectory("other").CreateSubdirectory("nested");
    var nestedFile = Path.Combine(nested.FullName, "data.bin");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var firstSizes = new TaskCompletionSource<IndexedFolderSizes?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var late = new TaskCompletionSource<IndexedFolderSizes?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var lateRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var holdNext = false;
    using var registration = deadline.Token.Register(() => late.TrySetCanceled(deadline.Token));
    var engine = new Engine(new Folders(index: null), Answering((path, names, token) =>
    {
        if (path == first.FullName)
        {
            if (names is not null)
            {
                List<IndexedFolderSize> sizes = [];
                if (names.Contains("fresh"))
                    sizes.Add(new("fresh", 7, 1, 0));
                if (names.Contains("documents"))
                    sizes.Add(new("documents", 15, 1, 0));
                return Task.FromResult<IndexedFolderSizes?>(new(sizes, (ulong)sizes.Count, true, false));
            }
            if (holdNext)
            {
                token.Register(() => cancellation.TrySetResult());
                lateRequested.TrySetResult();
                return late.Task;
            }
            requested.TrySetResult();
            return firstSizes.Task;
        }
        var otherSize = names?.Contains("other") == true && File.Exists(nestedFile) ? 12UL : 9UL;
        return Task.FromResult<IndexedFolderSizes?>(new([new("other", otherSize, 1, 1)], 1, true, false));
    }));
    var commander = new Commander(TabChecks.Opened(first.FullName, second.FullName), engine);
    var window = new MainViewModel(() => { }, commander, (_, _) => { }, _ => Task.FromResult<string?>(null));
    var left = commander.Left;
    var right = commander.Right;
    try
    {
        var rightSized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        right.SizesChanged += (_, _) => rightSized.TrySetResult();

        await Task.WhenAll(left.NavigateAsync(first.FullName), right.NavigateAsync(second.FullName))
            .WaitAsync(deadline.Token);
        await requested.Task.WaitAsync(deadline.Token);
        var documents = left.Rows.Single(row => row.Name == "documents");
        var removedRow = left.Rows.Single(row => row.Name == "removed");
        Check(documents.Size is null && !firstSizes.Task.IsCompleted,
            "The left listing waited for its indexed folder totals.");
        await rightSized.Task.WaitAsync(deadline.Token);
        Check(right.Rows.Single().Size == 9, "A slow left size reply blocked the right panel.");

        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rightChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        left.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(Tab.Rows) && left.Rows.Any(row => row.Name == "new.txt") &&
                !left.Rows.Contains(removedRow))
                changed.TrySetResult();
        };
        right.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(Tab.Rows) && right.Rows.Any(row => row.Name == "present.txt"))
                rightChanged.TrySetResult();
        };
        removed.Delete();
        await Task.WhenAll(File.WriteAllTextAsync(Path.Combine(first.FullName, "new.txt"), "new", deadline.Token),
            File.WriteAllTextAsync(Path.Combine(second.FullName, "present.txt"), "present", deadline.Token));
        await Task.WhenAll(changed.Task, rightChanged.Task).WaitAsync(deadline.Token);
        Check(documents.Size is null && right.Rows.Single(row => row.Name == "other").Size == 9,
            "Live refresh waited for the pending sizes or discarded a known size.");

        var leftSized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        left.SizesChanged += (_, _) => leftSized.TrySetResult();
        firstSizes.SetResult(new([new("DOCUMENTS", 0, 0, 0), new("removed", 12, 1, 0)], 2, true, false));
        await leftSized.Task.WaitAsync(deadline.Token);
        Check(ReferenceEquals(documents, left.Rows.Single(row => row.Name == "documents")) && documents.Size == 0,
            "A live refresh prevented a pending size from updating an unchanged row.");
        Check(removedRow.Size is null, "A late size reply updated a row that live refresh had removed.");

        var freshSized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        left.SizesChanged += (_, rows) =>
        {
            if (rows.Any(row => row is { Name: "fresh", Size: 7 }))
                freshSized.TrySetResult();
        };
        first.CreateSubdirectory("fresh");
        await freshSized.Task.WaitAsync(deadline.Token);

        var leftResized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rightResized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        left.SizesChanged += (_, rows) =>
        {
            if (rows.Any(row => row is { Name: "documents", Size: 15 }))
                leftResized.TrySetResult();
        };
        right.SizesChanged += (_, rows) =>
        {
            if (rows.Any(row => row is { Name: "other", Size: 12 }))
                rightResized.TrySetResult();
        };
        right.SetVisibleFolders(["other"]);
        await File.WriteAllBytesAsync(nestedFile, [1, 2, 3], deadline.Token);
        var documentsPath = Path.Combine(first.FullName, "documents");
        Directory.SetLastWriteTimeUtc(documentsPath, Directory.GetLastWriteTimeUtc(documentsPath).AddMinutes(1));
        await Task.WhenAll(leftResized.Task, rightResized.Task).WaitAsync(deadline.Token);

        holdNext = true;
        await left.NavigateAsync(first.FullName).WaitAsync(deadline.Token);
        var leftRowsBeforeNavigation = left.Rows;
        await lateRequested.Task.WaitAsync(deadline.Token);
        holdNext = false;
        await left.NavigateAsync(second.FullName).WaitAsync(deadline.Token);
        await cancellation.Task.WaitAsync(deadline.Token);
        late.SetResult(new([new("other", 900, 1, 0)], 1, true, false));
        Check(left.Path == second.FullName && !ReferenceEquals(leftRowsBeforeNavigation, left.Rows) &&
            left.Rows.Single(row => row.Name == "other").Size != 900,
            "A late size request retained authority after navigation.");

        var back = new Shortcut(VirtualKey.Left, VirtualKeyModifiers.Menu);
        Check(window.Commands.Resolve(back, editingText: true)?.Id == CommandId.FolderBack &&
            !right.CanGoBack && left.History.Length == 2,
            "Folder Back was missing or a refresh or repeat visit added a history entry.");
        await left.GoToHistoryAsync(0).WaitAsync(deadline.Token);
        await left.NavigateAsync(Path.Combine(first.FullName, "missing")).WaitAsync(deadline.Token);
        Check(left.Path == first.FullName && left.CanGoForward && !left.CanGoBack && left.Message is not null,
            "An unavailable folder changed the accepted location or cleared Forward.");
        EntryRow? revealedAfterUp = null;
        left.RevealRequested += (_, row) => revealedAfterUp = row;
        await left.UpAsync().WaitAsync(deadline.Token);
        Check(left.Path == root.FullName && !left.CanGoForward && left.CanGoBack && right.Path == second.FullName &&
            left.Recent.Contains(second.FullName), "Branching from Back lost the other panel or its recent visit.");
        Check(revealedAfterUp?.Name == first.Name, "Going up did not put the cursor on the folder that was left.");
        commander.ToggleFavorite(first.FullName);
        Check(commander.Favorites is [Favorite added] && added == new Favorite(first.Name, first.FullName),
            "The accepted folder was not added to Favorites.");
        commander.ToggleFavorite(first.FullName);
        Check(commander.Favorites.IsEmpty, "Removing a favorite left a saved entry.");
    }
    finally
    {
        left.Close();
        right.Close();
        root.Delete(recursive: true);
    }
}

static async Task CheckFolderCommandsAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-FolderCommands-");
    var first = root.CreateSubdirectory("left");
    var second = root.CreateSubdirectory("right");
    first.CreateSubdirectory("visible");
    second.CreateSubdirectory("visible");
    var hidden = first.CreateSubdirectory("hidden");
    hidden.Attributes |= FileAttributes.Hidden;
    var system = second.CreateSubdirectory("system");
    system.Attributes |= FileAttributes.System;
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var leftRequests = 0;
    var rightRequests = 0;
    var engine = new Engine(new Folders(index: null), Answering((folder, names, _) =>
    {
        if (names is not null)
            return Task.FromResult<IndexedFolderSizes?>(null);
        var bytes = folder == first.FullName ? Interlocked.Increment(ref leftRequests) : Interlocked.Increment(ref rightRequests);
        return Task.FromResult<IndexedFolderSizes?>(new([new("visible", (ulong)bytes, 1, 0)], 1, true, false));
    }));
    var commander = new Commander(new ViewState(), engine);
    var left = commander.Left;
    var right = commander.Right;
    var model = new MainViewModel(() => { }, commander, (_, _) => { }, _ => Task.FromResult<string?>(null));
    var toggle = model.Commands.All.Single(command => command.Id == CommandId.ToggleHiddenFiles);
    var refresh = model.Commands.All.Single(command => command.Id == CommandId.RefreshFolder);
    var leftSized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var rightSized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var leftRefreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    left.SizesChanged += (_, rows) =>
    {
        leftSized.TrySetResult();
        if (rows.Any(row => row is { Name: "visible", Size: 2 }))
            leftRefreshed.TrySetResult();
    };
    right.SizesChanged += (_, _) => rightSized.TrySetResult();
    try
    {
        await Task.WhenAll(left.NavigateAsync(first.FullName), right.NavigateAsync(second.FullName))
            .WaitAsync(deadline.Token);
        await Task.WhenAll(leftSized.Task, rightSized.Task).WaitAsync(deadline.Token);
        var allLeft = left.Rows;
        var allRight = right.Rows;
        var hiddenRow = allLeft.Single(row => row.Name == "hidden");
        var visibleRow = allLeft.Single(row => row.Name == "visible");
        var folder = (left.CaptureSelection() as FolderSnapshot)?.Folder ?? throw new InvalidOperationException("The left listing was unavailable.");
        var hiddenTaken = FolderView.Exclude(folder, [hiddenRow.Entry, hiddenRow.Entry], deadline.Token);
        var visibleTaken = FolderView.Exclude(folder, [visibleRow.Entry], deadline.Token);
        Check(hiddenTaken.Rows(true) is [var ordinary] && ReferenceEquals(ordinary, visibleRow) &&
            ReferenceEquals(hiddenTaken.Rows(false), folder.OrdinaryEntries) &&
            visibleTaken.Rows(true) is [var remainingHidden] && ReferenceEquals(remainingHidden, hiddenRow) &&
            visibleTaken.Rows(false).Count == 0,
            "Taken entries produced different visible rows when hidden files were shown or repeated in a selection.");
        left.SetMarksAndFocus([hiddenRow], hiddenRow);
        toggle.Execute(null);
        Check(left.Rows.SequenceEqual([visibleRow]) && right.Rows.Single().Name == "visible" &&
            left.Current is null && left.ChildPath(hiddenRow) is null,
            "Hiding entries missed a panel or left a hidden row addressable.");
        toggle.Execute(null);
        Check(ReferenceEquals(left.Rows, allLeft) && ReferenceEquals(right.Rows, allRight),
            "Showing hidden entries discarded the accepted snapshots.");

        var shortcut = new Shortcut(VirtualKey.R, VirtualKeyModifiers.Control);
        Check(ReferenceEquals(model.Commands.Resolve(shortcut, editingText: false), refresh),
            "Ctrl+R did not resolve to the View menu command.");
        left.SetMarksAndFocus([visibleRow], visibleRow);
        refresh.Execute(null);
        commander.Activate(Side.Right);
        await leftRefreshed.Task.WaitAsync(deadline.Token);
        Check(left.History.Length == 1 && ReferenceEquals(left.Current, visibleRow) && visibleRow.Size == 2 &&
            rightRequests == 1 && ReferenceEquals(right.Rows, allRight),
            "Refresh redirected to the other panel, lost the focused row, or changed history.");

        var leftBeforeSwap = left.Rows;
        var swap = model.Commands.Resolve(new Shortcut(VirtualKey.U, VirtualKeyModifiers.Control), editingText: false);
        Check(swap?.Id == CommandId.SwapPanels, "Ctrl+U did not resolve to Swap panels.");
        swap?.Execute(null);
        Check(commander.Left == right && commander.Right == left && commander.ActiveSide == Side.Left &&
            commander.ActiveTab == right && ReferenceEquals(left.Rows, leftBeforeSwap) &&
            ReferenceEquals(right.Rows, allRight) && ReferenceEquals(left.Current, visibleRow),
            "Swap panels changed the active tab, replaced a listing, or lost focus.");

        await Task.WhenAll(File.WriteAllTextAsync(Path.Combine(first.FullName, "first.txt"), "left", deadline.Token),
            File.WriteAllTextAsync(Path.Combine(second.FullName, "second.txt"), "right", deadline.Token));
        await Task.WhenAll(left.NavigateAsync(first.FullName), right.NavigateAsync(second.FullName))
            .WaitAsync(deadline.Token);
        var firstMarks = new TaskCompletionSource<IReadOnlyList<EntryRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondMarks = new TaskCompletionSource<IReadOnlyList<EntryRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        left.MarksRequested += (_, marks) => firstMarks.TrySetResult(marks);
        right.MarksRequested += (_, marks) => secondMarks.TrySetResult(marks);
        var compare = model.Commands.Resolve(new Shortcut(VirtualKey.F2, VirtualKeyModifiers.Shift), editingText: false);
        Check(compare?.Id == CommandId.MarkDifferences, "Shift+F2 did not resolve to Mark differences.");
        compare?.Execute(null);
        var marks = await Task.WhenAll(firstMarks.Task, secondMarks.Task).WaitAsync(deadline.Token);
        Check(marks[0].Single().Name == "first.txt" && marks[1].Single().Name == "second.txt" &&
            ReferenceEquals(left.Current, visibleRow), "Comparison marks went to the wrong tab or took focus.");

        // The left file of older.txt is older, so it is not marked, yet it differs and stays shown.
        var stamp = DateTime.UtcNow.AddDays(-2);
        foreach (var (folderPath, name, text, days) in new[] { (first.FullName, "equal.txt", "same", 0),
            (second.FullName, "equal.txt", "same", 0), (first.FullName, "older.txt", "old", 0), (second.FullName, "older.txt", "new", 1) })
        {
            var path = Path.Join(folderPath, name);
            await File.WriteAllTextAsync(path, text, deadline.Token);
            File.SetLastWriteTimeUtc(path, stamp.AddDays(days));
        }
        await Task.WhenAll(left.NavigateAsync(first.FullName), right.NavigateAsync(second.FullName))
            .WaitAsync(deadline.Token);
        await commander.HideEqualEntriesAsync().WaitAsync(deadline.Token);
        static string[] Names(Tab tab) => [.. tab.Rows.Select(row => row.Name).Order(StringComparer.Ordinal)];
        Check(Names(left).SequenceEqual(["first.txt", "hidden", "older.txt", "visible"]) &&
            Names(right).SequenceEqual(["older.txt", "second.txt", "system", "visible"]) &&
            left.Filter is RowFilter.Equal && right.Filter is RowFilter.Equal,
            "Hide equal entries hid an entry that differs or showed an equal file.");
        left.ClearFilter();
        Check(left.Rows.Any(row => row.Name == "equal.txt") && right.Rows.All(row => row.Name != "equal.txt"),
            "Showing all entries in one panel did not show its equal file or cleared the other panel's filter.");
    }
    finally
    {
        commander.CancelComparison();
        left.Close();
        right.Close();
        root.Delete(recursive: true);
    }
}

static async Task CheckCompareTargetsAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-CompareTargets-");
    var first = root.CreateSubdirectory("left");
    var second = root.CreateSubdirectory("right");
    first.CreateSubdirectory("folder");
    var common = Path.Join(first.FullName, "same.txt");
    var marked = Path.Join(first.FullName, "marked.txt");
    var counterpart = Path.Join(second.FullName, "same.txt");
    var other = Path.Join(second.FullName, "other.txt");
    await Task.WhenAll(File.WriteAllTextAsync(common, "a"), File.WriteAllTextAsync(marked, "b"),
        File.WriteAllTextAsync(counterpart, "c"), File.WriteAllTextAsync(other, "d"));
    var commander = new Commander(new ViewState { ActiveSide = Side.Left }, new Engine(new Folders(index: null)));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        await Task.WhenAll(commander.Left.NavigateAsync(first.FullName), commander.Right.NavigateAsync(second.FullName))
            .WaitAsync(deadline.Token);
        var left = commander.Left;
        var right = commander.Right;
        var focus = left.Rows.Single(row => row.Name == "same.txt");
        var mark = left.Rows.Single(row => row.Name == "marked.txt");
        var directory = left.Rows.Single(row => row.Name == "folder");
        var opposite = right.Rows.Single(row => row.Name == "other.txt");
        right.SetMarksAndFocus([opposite], opposite);

        left.SetMarksAndFocus([directory, mark, focus], focus);
        var pending = commander.CaptureCompareTargetsAsync(deadline.Token);
        commander.Activate(Side.Right);
        left.SetMarksAndFocus([], focus);
        Check(await pending is CompareTargets.Pair active && active.Left == marked && active.Right == common,
            "Compare must keep the first two marked files captured before the active panel or marks change.");

        commander.Activate(Side.Left);
        left.SetMarksAndFocus([mark], focus);
        Check(await commander.CaptureCompareTargetsAsync(deadline.Token) is CompareTargets.Pair panels &&
            panels.Left == marked && panels.Right == other, "With one marked file, Compare must use the opposite panel's first marked file.");
        left.SetMarksAndFocus([], focus);
        Check(await commander.CaptureCompareTargetsAsync(deadline.Token) is CompareTargets.Pair names &&
            names.Left == common && names.Right == counterpart, "With focus only, Compare must prefer the same name over an opposite mark.");

        File.Delete(counterpart);
        Check(await commander.CaptureCompareTargetsAsync(deadline.Token) is CompareTargets.First missing && missing.Path == common,
            "A stale same-name row must leave the first file ready for the user to choose a counterpart.");
        left.SetMarksAndFocus([directory], focus);
        Check(await commander.CaptureCompareTargetsAsync(deadline.Token) is CompareTargets.None,
            "Compare must not replace a deliberate folder-only selection with the focused file.");
    }
    finally
    {
        commander.Left.Close();
        commander.Right.Close();
        root.Delete(recursive: true);
    }
}

static async Task CheckCompareSessionAsync()
{
    var tool = new ComparisonTool(@"C:\Program Files\Compare\Compare.exe", ["--left=%1", "%2", "%%1"]);
    var leftArg = @"C:\Work & source\%2 plan.txt";
    var rightArg = @"D:\Backups\latest & old.txt";
    var command = tool.Prepare(new(leftArg, rightArg));
    Check(!command.UseShellExecute && command.ArgumentList.SequenceEqual([$"--left={leftArg}", rightArg, "%1"]),
        "Comparison arguments must remain literal after one placeholder expansion.");
    Check(new ComparisonTool(tool.Program, ["--wait"]).Prepare(new(leftArg, rightArg)).ArgumentList.SequenceEqual(["--wait", leftArg, rightArg]),
        "Comparison settings with no placeholders must still pass the captured pair.");
    try
    {
        _ = (tool with { Program = @"C:\Program Files\Compare\bad""name.exe" }).Prepare(new(leftArg, rightArg));
        throw new InvalidOperationException("A comparison program containing a quote must be refused.");
    }
    catch (ArgumentException error) when (error.ParamName == nameof(ComparisonTool.Program))
    {
    }

    var root = Directory.CreateTempSubdirectory("pSyCo-CompareSession-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var left = Path.Join(root.FullName, "left.txt");
    var right = Path.Join(root.FullName, "right.txt");
    var copy = Path.Join(root.FullName, "copy.txt");
    try
    {
        await Task.WhenAll(File.WriteAllTextAsync(left, "left"), File.WriteAllTextAsync(right, "right"));
        await using var session = await CompareSession.OpenAsync(new(left, right), cancellationToken: deadline.Token);
        var edit = session.EditAsync(CompareSide.Left, "captured");
        var saving = session.SaveAsync(new ComparisonSaveTarget.NewFile(copy), null);
        var later = session.EditAsync(CompareSide.Left, "later");
        await Task.WhenAll(edit, saving, later).WaitAsync(deadline.Token);
        Check(!session.IsSaving && session.HasChanges &&
            session.Result is ContentComparison.Text { Result.Left: { Text: "later", Path: var savedPath } } && savedPath == copy &&
            await File.ReadAllTextAsync(copy, deadline.Token) == "captured" && await File.ReadAllTextAsync(left, deadline.Token) == "left",
            "Save As must use the earlier edit, keep the later edit, and advance the document to the new path.");

        await session.UndoAsync().WaitAsync(deadline.Token);
        Check(!session.HasChanges && session.Result is ContentComparison.Text { Result.Left.Text: "captured" },
            "Undo must reach the saved revision after accepting a later edit.");
        var displayed = ((ContentComparison.Text)session.Result).Result;
        var changed = session.EditAsync(CompareSide.Right, "more lines\r\nadded");
        var staleMerge = session.MergeAsync(displayed, CompareSide.Left, new TextRowRange(0, 1));
        var closeCheck = session.CheckUnsavedChangesAsync();
        await changed.WaitAsync(deadline.Token);
        Check(!await staleMerge.WaitAsync(deadline.Token) &&
            session.Result is ContentComparison.Text { Result.Right.Text: "more lines\r\nadded" },
            "A merge queued against rows changed by an earlier edit must leave the new alignment and text intact.");
        var current = ((ContentComparison.Text)session.Result).Result;
        var caret = new ComparisonCaret(CompareSide.Right, 0, 0);
        var query = new TextFindQuery("added");
        Check(await session.FindAsync(current, query, caret, ViewerFindDirection.Forward).WaitAsync(deadline.Token) ==
            new ComparisonTextMatch(CompareSide.Right, 1, new(0, 5)), "Compare Find must use the current revision.");
        var staleFind = session.FindAsync(displayed, query, caret, ViewerFindDirection.Forward);
        await ((Task)staleFind).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        Check(staleFind.IsCanceled, "Compare Find must discard a request based on the old alignment.");
        Check(await closeCheck.WaitAsync(deadline.Token), "A close check must see an edit accepted before it was requested.");
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckRenameCaptureAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-RenameCapture-");
    var left = root.CreateSubdirectory("left");
    var right = root.CreateSubdirectory("right");
    left.CreateSubdirectory("marked");
    await Task.WhenAll(File.WriteAllTextAsync(Path.Join(left.FullName, "input.txt"), "source"),
        File.WriteAllTextAsync(Path.Join(right.FullName, "RESULT.TXT"), "occupied"));
    var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
    var startup = new TaskCompletionSource<OpenedFileOperations>(TaskCreationOptions.RunContinuationsAsynchronously);
    var operations = new Operations(commander, startup.Task, _ => Task.FromResult(DeleteChoice.Cancel),
        message => throw new InvalidOperationException(message));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        await Task.WhenAll(commander.Left.NavigateAsync(left.FullName), commander.Right.NavigateAsync(right.FullName))
            .WaitAsync(deadline.Token);
        var directory = commander.Left.Rows.Single(row => row.Name == "marked");
        var input = commander.Left.Rows.Single(row => row.Name == "input.txt");
        commander.Left.SetMarksAndFocus([directory, input], input);
        var pending = operations.CaptureRenameAsync(commander.Left);
        commander.Left.SetMarksAndFocus([], input);
        var draft = await pending.WaitAsync(deadline.Token) ?? throw new InvalidOperationException("Rename draft was not captured.");
        Check(!startup.Task.IsCompleted && draft.Rows is [{ Entry.Name: "marked" }, { Entry.Name: "input.txt" }],
            "Multi-Rename must keep the marked order and open before operations recovery finishes.");

        commander.Left.Close();
        commander.Right.Close();
        Check(draft.Known(left.FullName, "MARKED") && draft.Known(left.FullName, "INPUT.txt") &&
            !draft.Known(left.FullName, "RESULT.txt"), "The captured lookup must distinguish folders and find either entry kind.");
        var rule = (RenameRuleParse.Ready)await RenameRule.ParseAsync(new(@"..\right\result", "[E]"), cancellationToken: deadline.Token);
        var now = DateTimeOffset.Now;
        var preview = await rule.Rule.PreviewAsync(draft.Rows, new(now, now, System.Globalization.CultureInfo.InvariantCulture),
            draft.Known, deadline.Token);
        Check(preview is [RenameName.Changed { RelativePath: @"..\right\result" },
            RenameName.Numbered { RelativePath: @"..\right\result (2).txt" }],
            "Multi-Rename must probe the captured opposite listing after the tab closes, without rereading the disk.");
    }
    finally
    {
        startup.TrySetCanceled();
        await operations.CloseAsync();
        commander.Left.Close();
        commander.Right.Close();
        root.Delete(recursive: true);
    }
}

static async Task CheckCommandLineAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-CommandLine-");
    var leftFolder = root.CreateSubdirectory("left folder");
    var rightFolder = root.CreateSubdirectory("right folder");
    var child = leftFolder.CreateSubdirectory("child & documents");
    var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var launches = new List<PromptRequest>();
    var pending = new TaskCompletionSource<PromptLaunch>(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<PromptLaunch> reply = pending.Task;
    var line = new CommandLine(commander, request =>
    {
        launches.Add(request);
        return reply;
    });
    try
    {
        await Task.WhenAll(commander.Left.NavigateAsync(leftFolder.FullName), commander.Right.NavigateAsync(rightFolder.FullName))
            .WaitAsync(deadline.Token);
        line.Edit("chdir /d \"child & documents\"");
        await line.SubmitAsync().WaitAsync(deadline.Token);
        Check(line.Draft.Length == 0 && launches.Count == 0 && commander.Left.Path == child.FullName &&
            commander.Right.Path == rightFolder.FullName, "A standalone chdir did not navigate the captured panel.");

        line.Edit("cd missing");
        await line.SubmitAsync().WaitAsync(deadline.Token);
        Check(line.Draft == "cd missing" && launches.Count == 0 && commander.Left.Path == child.FullName,
            "A refused change of folder cleared the draft or launched the shell.");
        line.Edit("cd..");
        await line.SubmitAsync().WaitAsync(deadline.Token);
        Check(commander.Left.Path == leftFolder.FullName && launches.Count == 0, "cd.. did not open the parent folder.");

        const string compound = "  cd \"child & documents\" && echo done  ";
        line.Edit(compound);
        var submitted = line.SubmitAsync();
        Check(launches.Single() == new PromptRequest(leftFolder.FullName, compound),
            "A compound command lost its working folder or changed before launch.");
        commander.Activate(Side.Right);
        line.Edit("next draft");
        pending.SetResult(new PromptLaunch.Started());
        await submitted.WaitAsync(deadline.Token);
        Check(line.Draft == "next draft", "A late launch cleared a newer draft.");
        line.Recall(older: true);
        Check(line.Draft == compound, "History did not recall the last command.");
        line.Recall(older: false);
        Check(line.Draft == "next draft", "Leaving history did not restore the original draft.");

        await line.OpenTerminalAsync().WaitAsync(deadline.Token);
        Check(launches[^1] == new PromptRequest(rightFolder.FullName, null) && line.Draft == "next draft",
            "Open terminal used the wrong panel or changed the draft.");

        reply = Task.FromResult<PromptLaunch>(new PromptLaunch.Failed(5));
        await line.SubmitAsync().WaitAsync(deadline.Token);
        Check(line.Draft == "next draft" && line.Message is not null, "A failed launch discarded the draft or stayed silent.");
        line.Clear();
        var count = launches.Count;
        await line.SubmitAsync().WaitAsync(deadline.Token);
        Check(line.Draft.Length == 0 && line.Message is null && launches.Count == count,
            "Clearing the command line left a launchable draft.");

        Check(CommandLine.Inserted("copy", 4, 0, "a.txt") == ("copy a.txt ", 11) &&
            CommandLine.Inserted("", 0, 0, "a.txt") == ("a.txt ", 6),
            "An inserted name ran into the word before the caret, or left the caret before its space.");
        Check(CommandLine.Inserted("copy  b", 5, 0, "a") == ("copy a b", 7) &&
            CommandLine.Inserted("x old y", 2, 3, "new") == ("x new y", 6),
            "An insertion doubled a space or kept the selected text it replaces.");
        Check(CommandLine.Argument("a.txt") == "a.txt" && CommandLine.Argument(@"C:\a b") == "\"C:\\a b\"",
            "A path with a space would run as two arguments, or a plain name gained quotes.");
        var odd = rightFolder.CreateSubdirectory("odd & (name) ^;x");
        line.Edit("cd /d");
        line.Select(5, 0);
        line.Insert(odd.FullName);
        Check(line.Caret == line.Draft.Length, "The caret did not follow the inserted path.");
        await line.SubmitAsync().WaitAsync(deadline.Token);
        Check(commander.Right.Path == odd.FullName && launches.Count == count,
            "An inserted path with shell punctuation did not read back as the same folder.");
    }
    finally
    {
        line.Close();
        pending.TrySetResult(new PromptLaunch.Failed(5));
        commander.Left.Close();
        commander.Right.Close();
        root.Delete(recursive: true);
    }
}

static async Task CheckViewStateAsync()
{
    var directory = Directory.CreateTempSubdirectory("pSyCo-");
    try
    {
        var file = new ViewStateFile(directory.FullName);
        var missing = await file.LoadAsync();
        Check(missing == new ViewStateLoad(new ViewState()), "A missing view-state file did not use defaults.");

        var leftFolder = @"C:\files";
        var rightFolder = @"D:\files\" + '\uD800';
        var saved = new ViewState
        {
            Placement = new WindowPlacement { X = -1200, Y = 50, Width = 900, Height = 600, Maximized = true },
            ActiveSide = Side.Right,
            Left = new SavedSide(new SideTabs([new(leftFolder, null, null)], 0), []),
            Right = new SavedSide(new SideTabs([new(rightFolder, null, null)], 0), []),
            ShowHiddenFiles = false,
            Splitter = 0.7
        };
        var earlier = file.SaveAsync(saved with { ActiveSide = Side.Left, Splitter = 0.3 });
        var latest = file.SaveAsync(saved);
        await Task.WhenAll(earlier, latest);
        var loaded = await file.LoadAsync();
        Check(loaded.Error is null && TabChecks.Same(loaded.State, saved), "The latest view state did not round-trip exactly.");
        var restored = new MainViewModel(() => { }, new Commander(loaded.State, new Engine(new Folders(index: null))),
            (_, _) => { }, _ => Task.FromResult<string?>(null));
        Check(restored.Page == PageId.Commander && restored.Commander.ActiveSide == Side.Right &&
            !restored.Commander.ShowHiddenFiles, "Startup did not restore the side and hidden-file preference.");

        try
        {
            await file.SaveAsync(saved with { Splitter = double.NaN });
            throw new InvalidOperationException("An invalid splitter should make the save fail.");
        }
        catch (ArgumentException)
        {
        }
        Check(TabChecks.Same((await file.LoadAsync()).State, loaded.State), "A failed save replaced the last good state.");
        await file.SaveAsync(saved with { Splitter = 0.4 });
        Check((await file.LoadAsync()).State.Splitter == 0.4, "A failed save blocked the next save.");

        var path = Path.Combine(directory.FullName, "view-state.json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        json["leftFolder"] = "!";
        await File.WriteAllTextAsync(path, json.ToJsonString());
        var recovered = await file.LoadAsync();
        Check(TabChecks.Same(recovered.State, saved with { Left = SavedSide.Empty, Splitter = 0.4 }),
            "One unreadable field discarded other saved values.");

        var places = saved with { Left = saved.Left with { Recent = [leftFolder] }, Right = saved.Right with { Recent = [rightFolder] },
            Favorites = [new Favorite("Work", rightFolder), new Favorite("Files", leftFolder)] };
        await file.SaveAsync(places);
        json = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        ((JsonArray)json["favorites"]!).Insert(1, "!");
        json.Remove("showHiddenFiles");
        await File.WriteAllTextAsync(path, json.ToJsonString());
        var loadedPlaces = (await file.LoadAsync()).State;
        Check(loadedPlaces.Left.Recent.SequenceEqual(places.Left.Recent) &&
            loadedPlaces.Right.Recent.SequenceEqual(places.Right.Recent) && loadedPlaces.Favorites.SequenceEqual(places.Favorites),
            "One unreadable favorite discarded another place or altered its path.");
        Check(loadedPlaces.ShowHiddenFiles, "An older view state hid hidden and system files by default.");

        await File.WriteAllTextAsync(path, "{");
        var invalid = await file.LoadAsync();
        Check(invalid.State == new ViewState() && invalid.Error is not null,
            "An unreadable document did not report the failure or use defaults.");

        // Another program holds the file at start and lets it go before the defaults are saved.
        await File.WriteAllTextAsync(path, json.ToJsonString());
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Check((await file.LoadAsync()).Error is IOException, "A view-state file held by another program gave no error.");
        await file.SaveAsync(new ViewState());
        await file.SaveAsync(new ViewState { Splitter = 0.6 });
        Check(Directory.GetFiles(directory.FullName, "view-state unread *.json") is [var aside] &&
            await File.ReadAllTextAsync(aside) == json.ToJsonString() && (await file.LoadAsync()).State.Splitter == 0.6,
            "A save after a failed read overwrote the saved favorites and tabs, or later saves did not replace the file.");

        // The window saves at intervals, so a state that did not change must not write the file again.
        await file.SaveAsync(places);
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, stamp);
        await file.SaveAsync(places with { Splitter = places.Splitter });
        Check(File.GetLastWriteTimeUtc(path) == stamp, "Saving an unchanged view state wrote the file again.");
        await file.SaveAsync(places with { Favorites = [] });
        Check((await file.LoadAsync()).State is { Favorites.IsEmpty: true, Splitter: 0.7 }, "A changed view state was not saved.");
    }
    finally
    {
        directory.Delete(recursive: true);
    }
}

static async Task CheckPanelFiltersAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-PanelFilters-");
    string[] names = ["alpha.txt", "Alpha2.md", "beta.txt", "gamma.log"];
    foreach (var name in names)
        File.WriteAllText(Path.Join(root.FullName, name), name);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
    var tab = commander.Left;
    IReadOnlyList<EntryRow> requested = [];
    tab.MarksRequested += (_, marks) => requested = marks;
    try
    {
        await tab.NavigateAsync(root.FullName).WaitAsync(deadline.Token);
        await WaitForRowsAsync(tab, deadline.Token, [.. names.Order(StringComparer.Ordinal)]);
        EntryRow Row(string name) => tab.Rows.Single(row => row.Name == name);
        var alpha = Row("alpha.txt");
        var gamma = Row("gamma.log");

        tab.SetMarksAndFocus([alpha, gamma], alpha);
        var search = tab.QuickSearch;
        search.StartFilter();
        foreach (var character in "txt")
            search.Type(character);
        Check(search.Type('z') is null && search.Text == "txt",
            "The quick filter took a character after which no name matched.");
        Check(tab.Rows.Select(row => row.Name).Order(StringComparer.Ordinal).SequenceEqual(["alpha.txt", "beta.txt"]) &&
            tab.HiddenCount == 2 && tab.Message?.Contains("hidden", StringComparison.Ordinal) == true,
            "The quick filter showed the wrong entries or did not say that it hid a marked entry.");
        Check(tab.CaptureSelection() is { } snapshot && snapshot.SelectedPaths(deadline.Token) is [var target] &&
            target == Path.Join(root.FullName, "alpha.txt"),
            "An operation would act on a marked entry that the filter hides.");

        search.Cancel();
        Check(tab.Filter is null && tab.Rows.Count == names.Length && search.Mode == QuickSearchMode.Closed,
            "Esc left the quick filter applied.");
        tab.RestoreMarks();
        Check(requested.Select(row => row.Name).Order(StringComparer.Ordinal).SequenceEqual(["alpha.txt", "gamma.log"]),
            "Restore selection did not mark again the entries the filter hid.");

        tab.Sort = new EntrySort(EntryColumn.Name, Descending: true);
        Check(search.Type('a')?.Name == "Alpha2.md" && search.Step(Row("Alpha2.md"), forward: true)?.Name == "alpha.txt" &&
            search.Step(Row("alpha.txt"), forward: true) is null,
            "Quick search did not follow the order the panel shows.");
        search.Close();

        tab.SetMarksAndFocus([gamma], gamma);
        tab.ToggleOnlyMarked();
        var summary = new PanelSummary();
        summary.SetRows(tab.Rows, tab.HiddenCount, tab.Filter);
        Check(tab.Rows.Single() == gamma && tab.CaptureSelection() is { } only && !only.Contains(alpha) &&
            summary.Text.Contains("Only selected, 3 hidden · Esc ends this filter", StringComparison.Ordinal),
            "Show only selected left another entry addressable, or the status line did not say that it hides entries.");
        tab.SetMarksAndFocus([], gamma);
        Check(tab.Rows.Single() == gamma, "Show only selected hid an entry whose mark was taken off.");
        tab.SetMarksAndFocus([gamma], gamma);
        tab.ToggleOnlyMarked();
        summary.SetRows(tab.Rows, tab.HiddenCount, tab.Filter);
        Check(tab.Filter is null && tab.Rows.Count == names.Length && tab.Marks.SequenceEqual([gamma]) &&
            !summary.Text.Contains("hidden", StringComparison.Ordinal),
            "Show only selected a second time did not show every entry again with the marks kept.");

        var file = tab.Rows.Single(row => row.Name == "beta.txt");
        var folder = new EntryRow(new FolderEntry("docs", FileAttributes.Directory, null,
            new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero)), root.FullName);
        var shownColumns = PanelListing.ColumnsOf(new PanelColumns(["Name", "Modified", "Attributes", "Extension", "Size"],
            System.Collections.Immutable.ImmutableDictionary<string, bool>.Empty.Add("Attributes", true).Add("Writes", true)));
        var copied = PanelListing.Text([folder, file], shownColumns, fullPaths: false).Split("\r\n");
        static string Stamp(EntryRow row) =>
            row.Modified!.Value.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        Check(copied[0] == "Date Modified\tAttributes\tExtension\tSize\tWrites\tFilename" &&
            copied[1] == $"{Stamp(folder)}\t{(uint)FileAttributes.Directory}\t\t\t\tdocs" &&
            copied[2] == $"{Stamp(file)}\t{(uint)file.Entry.Attributes}\ttxt\t{file.Size}\t\tbeta.txt",
            "Copy name with details did not give the panel's shown columns in its order for a folder and a file.");
        Check(PanelListing.Text([file], PanelListing.ColumnsOf(null), fullPaths: true).Split("\r\n")[1].EndsWith("\t" + Path.Join(root.FullName, "beta.txt"), StringComparison.Ordinal),
            "Copy path with details did not end the line with the entry's full path.");

        var store = new ViewStateFile(root.CreateSubdirectory("state").FullName);
        var sorted = TabChecks.Opened(root.FullName, root.FullName);
        await store.SaveAsync(sorted with
        {
            Right = new SavedSide(new SideTabs([new(root.FullName, new EntrySort(EntryColumn.Size, Descending: true), null)], 0), [])
        });
        var loaded = (await store.LoadAsync()).State;
        Check(loaded.Left.Tabs.Tabs[0].Sort is null && loaded.Right.Tabs.Tabs[0].Sort == new EntrySort(EntryColumn.Size, Descending: true),
            "A panel's sort did not survive a restart.");
    }
    finally
    {
        tab.Close();
        commander.Right.Close();
        root.Delete(recursive: true);
    }
}

static async Task WaitForRowsAsync(Tab tab, CancellationToken token, params string[] expected)
{
    bool Matches() => tab.Rows.Select(row => row.Name).Order(StringComparer.Ordinal).SequenceEqual(expected);
    if (Matches())
        return;

    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    tab.PropertyChanged += Observe;
    try
    {
        await ready.Task.WaitAsync(token);
    }
    finally
    {
        tab.PropertyChanged -= Observe;
    }

    void Observe(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(Tab.Rows) && Matches())
            ready.TrySetResult();
    }
}

static void CheckOperationRate()
{
    var clock = new ProgressClock();
    var rate = new OperationRate(clock);
    rate.Observe(100);
    clock.Advance(TimeSpan.FromMilliseconds(500));
    rate.Observe(400);
    Check(rate.PerSecond is null, "One partial sampling interval reported a rate.");

    clock.Advance(TimeSpan.FromMilliseconds(500));
    rate.Observe(1124);
    Check(rate.PerSecond == 1024, "Transfer rate included bytes counted before the sampling interval.");

    rate.Reset();
    clock.Advance(TimeSpan.FromMinutes(10));
    rate.Observe(1200);
    Check(rate.PerSecond is null, "The previous rate survived a pause.");
    clock.Advance(TimeSpan.FromSeconds(2));
    rate.Observe(2224);
    Check(rate.PerSecond == 512, "The resumed rate included time or bytes from before the pause.");
}

static void CheckTaskbarProgress()
{
    var small = OperationAmount.Read(ProgressUnit.Bytes, 1, 2);
    var large = OperationAmount.Read(ProgressUnit.Bytes, 200, 1000);
    var items = OperationAmount.Read(ProgressUnit.Items, 2, 10);
    Check(TaskbarProgress.Combine([]) is null, "The taskbar stayed busy after the last operation stopped running.");
    Check(TaskbarProgress.Combine([small, large]) is { Fraction: var fraction } && fraction == 201d / 1002,
        "The taskbar averaged percentages instead of adding the work and totals.");
    Check(TaskbarProgress.Combine([small, items]) is { Fraction: null } &&
          TaskbarProgress.Combine([small, null]) is { Fraction: null },
        "The taskbar published a percentage from mixed units or an incomplete total.");
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed class ProgressClock : TimeProvider
{
    private long _timestamp;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _timestamp;

    internal void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
}
