using System.Collections.Immutable;
using System.ComponentModel;
using System.Text;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;

/// <summary>
/// Folder tabs: saved tabs, closing, a closed tab's late listing, the two locks, moving and copying a tab to the other
/// side, and tab files, on real temporary folders without the index.
/// </summary>
static class TabChecks
{
    internal static async Task CheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Tabs-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var first = root.CreateSubdirectory("first").FullName;
            var second = root.CreateSubdirectory("second").FullName;
            var third = root.CreateSubdirectory("third").FullName;
            await CheckSavedTabsAsync(root.CreateSubdirectory("state").FullName, first, second, third);
            await CheckClosingAsync(first, second, third, deadline.Token);
            await CheckLockNameOrderAsync(root.CreateSubdirectory("extras").FullName, first, second, third);
            await CheckLockReturnAsync(first, second, third, deadline.Token);
            CheckMoveAndCopy(first, second, third);
            await CheckTabFileAsync(root.CreateSubdirectory("files").FullName, first, second, third);
            await CheckParentFolderAsync(first, deadline.Token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckSavedTabsAsync(string directory, string first, string second, string third)
    {
        var store = new ViewStateFile(directory);
        var path = Path.Join(directory, "view-state.json");
        await File.WriteAllTextAsync(path, $$"""{"leftFolder":"{{Encoded(first)}}","rightFolder":"{{Encoded(second)}}"}""");
        var older = await store.LoadAsync();
        var commander = new Commander(older.State, NewEngine());
        Check(older.Error is null && commander.Tabs(Side.Left).All.Length == 1 && commander.Tabs(Side.Right).All.Length == 1 &&
            commander.Left.Path == first && commander.Right.Path == second && commander.InactiveTabs(Side.Left).IsEmpty,
            "A view state saved before tabs did not load as one tab per side.");
        commander.Close();

        var sort = new EntrySort(EntryColumn.Size, Descending: true);
        await store.SaveAsync(new ViewState
        {
            LeftFolder = second,
            LeftInactiveTabs = [new(first, sort, null), new(third, null, null)],
            LeftActiveTabIndex = 1
        });
        commander = new Commander((await store.LoadAsync()).State, NewEngine());
        var left = commander.Tabs(Side.Left).All;
        Check(left.Select(tab => tab.Path).SequenceEqual([first, second, third]) && commander.Left.Path == second &&
            left[0].Sort == sort && !left[0].IsActive && commander.Left.IsActive,
            "A side's tabs, their order, the shown tab or a tab's sort did not survive a restart.");
        commander.SwapPanels();
        Check(commander.Tabs(Side.Right).All.SequenceEqual(left) && commander.Tabs(Side.Left).All.Length == 1,
            "Swap panels did not exchange the sides' complete tab lists.");
        commander.Close();

        await File.WriteAllTextAsync(path, $$"""
            {"leftFolder":"{{Encoded(second)}}","leftActiveTabIndex":2,
             "leftInactiveTabs":[{"folder":"{{Encoded(first)}}"},{"folder":7},{"folder":"{{Encoded(third)}}"}]}
            """);
        var damaged = (await store.LoadAsync()).State;
        Check(damaged.LeftInactiveTabs.Select(tab => tab.Folder).SequenceEqual([first, third]) && damaged.LeftActiveTabIndex == 1,
            "One unreadable saved tab discarded the other tabs or moved the shown tab.");

        await File.WriteAllTextAsync(path, $$"""
            {"leftFolder":"{{Encoded(second)}}","leftTabLocked":true,
             "leftInactiveTabs":[{"folder":"{{Encoded(first)}}","locked":true}]}
            """);
        var earlierLocks = (await store.LoadAsync()).State;
        Check(earlierLocks.LeftTabLock == TabLock.Locked && earlierLocks.LeftInactiveTabs[0].Lock == TabLock.Locked,
            "A lock saved before tabs had two lock kinds did not load as the lock that keeps the folder.");
    }

    /// <summary>
    /// Total Commander's "Locked, but directory changes allowed": the tab changes folders in place, is saved at its locked
    /// folder, and returns there when it shows again after another tab.
    /// </summary>
    private static async Task CheckLockReturnAsync(string first, string second, string third, CancellationToken token)
    {
        var commander = new Commander(new ViewState { LeftFolder = first, RightFolder = first }, NewEngine());
        try
        {
            var project = commander.Left;
            Check(await project.NavigateAsync(first), "A tab did not open its folder.");
            var other = commander.OpenTab(Side.Left, second, activate: false);
            commander.ToggleLock(project, TabLock.FolderChangesAllowed);
            Check(await project.NavigateAsync(third) && project.Path == third && commander.Tabs(Side.Left).All.Length == 2,
                "A tab locked with folder changes allowed did not change its folder in place.");
            Check(commander.LeftFolder == first && Saved(commander).LeftTabLock == TabLock.FolderChangesAllowed,
                "A tab locked with folder changes allowed was not saved at its locked folder.");

            commander.ShowTab(other);
            var returned = WaitForPathAsync(project, first, token);
            commander.ShowTab(project);
            await returned;
            Check(commander.Left == project && commander.Tabs(Side.Left).All.Length == 2,
                "A tab locked with folder changes allowed did not return to its locked folder when it showed again.");

            commander.ToggleLock(project, TabLock.Locked);
            Check(project is { Lock: TabLock.Locked, LockedFolder: null }, "Choosing the other lock did not replace the first.");
            commander.ToggleLock(project, TabLock.Locked);
            Check(project.Lock == TabLock.None, "Choosing the tab's own lock again did not unlock it.");
        }
        finally
        {
            commander.Close();
        }
    }

    /// <summary>Move and Copy tab to other panel, which a drag of a tab to the other strip also runs.</summary>
    private static void CheckMoveAndCopy(string first, string second, string third)
    {
        var commander = new Commander(new ViewState { LeftFolder = first, RightFolder = third }, NewEngine());
        try
        {
            var shown = commander.Left;
            var rightFirst = commander.Right;
            var moved = commander.OpenTab(Side.Left, second, activate: false);
            var sort = new EntrySort(EntryColumn.Size, Descending: true);
            var columns = new PanelColumns(["Name", "Size"], ImmutableDictionary<string, bool>.Empty.Add("Size", false));
            moved.Sort = sort;
            moved.Columns = columns;
            commander.RenameTab(moved, "Work");
            commander.ToggleLock(moved, TabLock.FolderChangesAllowed);
            commander.MoveTabToOtherSide(moved, 0);
            Check(commander.Tabs(Side.Right).All.SequenceEqual([moved, rightFirst]) && commander.Right == moved &&
                commander.ActiveSide == Side.Right && commander.Tabs(Side.Left).All.SequenceEqual([shown]),
                "A moved tab did not show at its place in the other side, or the active side did not follow it.");
            Check(moved.Path == second && moved.Name == "Work" && moved.Lock == TabLock.FolderChangesAllowed &&
                moved.LockedFolder == second && moved.Sort == sort && moved.Columns == columns,
                "A moved tab lost its folder, name, lock, sort or columns.");

            Check(!commander.CanMoveTabToOtherSide(shown), "A side's last tab offered Move tab to other panel.");
            commander.MoveTabToOtherSide(shown);
            Check(commander.Tabs(Side.Left).All.SequenceEqual([shown]) && commander.Left == shown, "A side's last tab moved away.");

            commander.Activate(Side.Left);
            commander.CopyTabToOtherSide(shown, 1);
            var right = commander.Tabs(Side.Right).All;
            Check(right.Length == 3 && right[1] != shown && right[1].Path == shown.Path && commander.Right == right[1] &&
                commander.ActiveSide == Side.Left && commander.Tabs(Side.Left).All.SequenceEqual([shown]),
                "Copy tab to other panel did not show a copy at its place, or changed the active side.");

            commander.MoveTabToOtherSide(right[1]);
            Check(commander.Right == right[2] && commander.Tabs(Side.Left).All.SequenceEqual([shown, right[1]]) &&
                commander.Left == right[1], "Moving a side's shown tab did not show the tab after it.");
        }
        finally
        {
            commander.Close();
        }
    }

    /// <summary>Save tabs to file and Load tabs from file, and files that change no tab.</summary>
    private static async Task CheckTabFileAsync(string directory, string first, string second, string third)
    {
        var gone = Path.Join(directory, "gone");
        var file = Path.Join(directory, "tabs.json");
        var notices = new List<string>();
        var commander = new Commander(new ViewState { LeftFolder = first, RightFolder = second }, NewEngine());
        try
        {
            var project = commander.OpenTab(Side.Left, third, activate: true);
            commander.RenameTab(project, "Project");
            commander.ToggleLock(project, TabLock.FolderChangesAllowed);
            commander.ToggleLock(commander.OpenTab(Side.Right, gone, activate: false), TabLock.Locked);
            await TabFileOf(commander).SaveAsync();
            Check(notices.Count == 0 && File.Exists(file), "Save tabs to file did not write the file.");
        }
        finally
        {
            commander.Close();
        }

        commander = new Commander(new ViewState { LeftFolder = second, RightFolder = second }, NewEngine());
        try
        {
            var tabFile = TabFileOf(commander);
            await tabFile.LoadAsync();
            var left = commander.Tabs(Side.Left).All;
            var right = commander.Tabs(Side.Right).All;
            Check(notices.Count == 0 && left.Select(tab => tab.Path).SequenceEqual([first, third]) && commander.Left == left[1] &&
                left[1] is { Name: "Project", Lock: TabLock.FolderChangesAllowed } &&
                right.Select(tab => tab.Path).SequenceEqual([second, gone]) && commander.Right == right[0] &&
                right[1].Lock == TabLock.Locked && commander.CanReopenTab,
                "Load tabs from file did not replace both sides' tabs with their folders, names, locks and shown tabs.");

            await File.WriteAllTextAsync(file, """{"left":{"tabs":[{"folder":7}""");
            await tabFile.LoadAsync();
            Check(notices.Count == 1 && commander.Tabs(Side.Left).All.SequenceEqual(left) && commander.Tabs(Side.Right).All.SequenceEqual(right),
                "A damaged tab file changed the tabs, or said nothing.");

            await using (var large = new FileStream(file, FileMode.Create))
                large.SetLength(TabSetFile.MaxFileBytes + 1L);
            await tabFile.LoadAsync();
            Check(notices.Count == 2 && commander.Tabs(Side.Left).All.SequenceEqual(left),
                "A tab file over the size limit changed the tabs, or said nothing.");

            await File.WriteAllTextAsync(file, $$"""
                {"left":{"tabs":[{"folder":"{{Encoded(first)}}","later":1},{"folder":7}],"activeTabIndex":1},"later":true}
                """);
            await tabFile.LoadAsync();
            Check(notices.Count == 3 && commander.Tabs(Side.Left).All.Select(tab => tab.Path).SequenceEqual([first]) &&
                commander.Tabs(Side.Right).All.SequenceEqual(right),
                "A tab file with one unreadable tab did not load the others, keep the side it has no tabs for, and say what it left out.");
        }
        finally
        {
            commander.Close();
        }

        TabFile TabFileOf(Commander owner) => new(owner, notice =>
        {
            notices.Add(notice);
            return Task.CompletedTask;
        }, _ => Task.FromResult<string?>(file));
    }

    private static async Task WaitForPathAsync(Tab tab, string path, CancellationToken token)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (tab.Path == path)
                reached.TrySetResult();
        }
        tab.PropertyChanged += OnChanged;
        try
        {
            await reached.Task.WaitAsync(token);
        }
        finally
        {
            tab.PropertyChanged -= OnChanged;
        }
    }

    private static async Task CheckClosingAsync(string first, string second, string third, CancellationToken token)
    {
        var commander = new Commander(new ViewState { LeftFolder = first, RightFolder = first }, NewEngine());
        try
        {
            var shown = commander.Left;
            var middle = commander.OpenTab(Side.Left, second, activate: true);
            var last = commander.OpenTab(Side.Left, third, activate: false);
            Check(commander.Left == middle && middle.IsActive && !shown.IsActive && !last.IsActive,
                "New tab did not show its tab, or Open in new tab showed it.");

            commander.CloseTab(middle);
            Check(commander.Left == last && last.IsActive && commander.Tabs(Side.Left).All.SequenceEqual(new[] { shown, last }),
                "Closing the shown tab did not show the tab after it.");
            commander.CloseTab(last);
            Check(commander.Left == shown && shown.IsActive, "Closing the shown last tab did not show the tab before it.");
            commander.CloseTab(shown);
            Check(commander.Left == shown && commander.Tabs(Side.Left).All.Length == 1 && shown.IsActive,
                "A side's last tab closed.");

            var closing = commander.OpenTab(Side.Left, first, activate: false);
            var changes = 0;
            closing.PropertyChanged += (_, _) => changes++;
            var reading = closing.NavigateAsync(second);
            commander.CloseTab(closing);
            Check(!await reading.WaitAsync(token) && changes == 0 && closing.Rows.Count == 0 && !closing.HasFolder &&
                closing.Path == first, "A closed tab accepted its late folder listing.");
        }
        finally
        {
            commander.Close();
        }
    }

    private static async Task CheckLockNameOrderAsync(string directory, string first, string second, string third)
    {
        var commander = new Commander(new ViewState { LeftFolder = first, RightFolder = first }, NewEngine());
        var shown = commander.Left;
        var locked = commander.OpenTab(Side.Left, second, activate: false);
        var other = commander.OpenTab(Side.Left, third, activate: false);
        commander.ToggleLock(locked, TabLock.Locked);
        commander.CloseTab(locked);
        commander.CloseOtherTabs(shown);
        Check(commander.Tabs(Side.Left).All.SequenceEqual([shown, locked]) && commander.Left == shown && locked.IsLocked,
            "A locked tab closed, or Close other tabs closed it.");

        commander.ReopenClosedTab();
        var reopened = commander.Left;
        Check(reopened != other && reopened.Path == third && commander.Tabs(Side.Left).All.SequenceEqual([shown, locked, reopened]),
            "Reopen closed tab did not bring back the closed tab's folder at its place.");
        Check(!commander.CanReopenTab, "Reopen closed tab kept a tab it had reopened.");

        commander.MoveTab(reopened, 0);
        commander.RenameTab(locked, "  Project  ");
        commander.RenameTab(shown, "Home");
        Check(commander.Tabs(Side.Left).All.SequenceEqual([reopened, shown, locked]) && locked.Name == "Project",
            "A tab did not move to its new place, or a given name kept its spaces.");
        commander.ShowTab(locked);
        var store = new ViewStateFile(directory);
        await store.SaveAsync(Saved(commander));
        commander.Close();

        commander = new Commander((await store.LoadAsync()).State, NewEngine());
        try
        {
            var left = commander.Tabs(Side.Left).All;
            Check(left.Select(tab => tab.Path).SequenceEqual([third, first, second]) && commander.Left == left[2],
                "A reordered side's tabs did not keep their order after a restart.");
            Check(left[2] is { Name: "Project", Lock: TabLock.Locked } && left[1] is { Name: "Home", IsLocked: false } && left[0].Name is null,
                "A tab's given name or lock did not survive a restart.");
            commander.RenameTab(left[1], "");
            Check(left[1].Name is null, "An empty name did not give the tab its folder's name again.");
        }
        finally
        {
            commander.Close();
        }
    }

    /// <summary>The tab part of the view state, as the window saves it at Exit.</summary>
    private static ViewState Saved(Commander commander) => new()
    {
        LeftFolder = commander.LeftFolder,
        RightFolder = commander.RightFolder,
        LeftInactiveTabs = commander.InactiveTabs(Side.Left),
        RightInactiveTabs = commander.InactiveTabs(Side.Right),
        LeftActiveTabIndex = commander.ActiveTabIndex(Side.Left),
        RightActiveTabIndex = commander.ActiveTabIndex(Side.Right),
        LeftTabName = commander.Left.Name,
        RightTabName = commander.Right.Name,
        LeftTabLock = commander.Left.Lock,
        RightTabLock = commander.Right.Lock,
    };

    /// <summary>
    /// The `..` line shows where Backspace goes up: in a folder, not at a drive's root, and not over results, whose
    /// Backspace shows the folder again. A `..` at a root would go nowhere; over results it would leave them silently.
    /// </summary>
    private static async Task CheckParentFolderAsync(string folder, CancellationToken token)
    {
        var tab = new Tab(NewEngine(), folder, [], () => false);
        try
        {
            Check(!tab.HasParentFolder, "A tab that has read no folder showed `..`.");
            await tab.NavigateAsync(folder).WaitAsync(token);
            Check(tab.HasParentFolder, "A folder below a drive's root showed no `..`.");
            await tab.FindAsync("no such name").WaitAsync(token);
            Check(tab.Search is not null && !tab.HasParentFolder, "Find results showed `..`.");
            tab.EndSearch();
            await tab.NavigateAsync(Path.GetPathRoot(folder)!).WaitAsync(token);
            Check(tab.Path == Path.GetPathRoot(folder) && !tab.HasParentFolder, "A drive's root showed `..`.");
        }
        finally
        {
            tab.Close();
        }
    }

    private static Engine NewEngine() => new(new Folders(index: null));

    // The view-state file keeps a folder as the Base64 of its UTF-16 code units.
    private static string Encoded(string folder) => Convert.ToBase64String(Encoding.Unicode.GetBytes(folder));

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
