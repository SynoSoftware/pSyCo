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
            CheckDuplicatesAndNumbers(first, second, third);
            await CheckGoToLockedFolderAsync(first, third, deadline.Token);
            await CheckTabFileAsync(root.CreateSubdirectory("files").FullName, first, second, third);
            await CheckParentFolderAsync(first, deadline.Token);
            await CheckMaskFilterAsync(root.CreateSubdirectory("mask"), deadline.Token);
            await CheckSavedMaskFilterAsync(root.CreateSubdirectory("maskState").FullName, first, second);
            await CheckRoundTripAsync(root.CreateSubdirectory("roundTrip").FullName, first, second, third);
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
            commander.Left.Path == first && commander.Right.Path == second,
            "A view state saved before tabs did not load as one tab per side.");
        commander.Close();

        var sort = new EntrySort(EntryColumn.Size, Descending: true);
        await store.SaveAsync(new ViewState
        {
            Left = new SavedSide(new SideTabs([new(first, sort, null), new(second, null, null), new(third, null, null)], 1), [])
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
        var damaged = (await store.LoadAsync()).State.Left.Tabs;
        Check(damaged.Tabs.Select(tab => tab.Folder).SequenceEqual([first, second, third]) && damaged.ActiveIndex == 1,
            "One unreadable saved tab discarded the other tabs or moved the shown tab.");

        await File.WriteAllTextAsync(path, $$"""
            {"leftFolder":7,"leftActiveTabIndex":1,
             "leftInactiveTabs":[{"folder":"{{Encoded(first)}}"},{"folder":"{{Encoded(third)}}"}]}
            """);
        var unreadableShown = (await store.LoadAsync()).State.Left.Tabs;
        Check(unreadableShown.Tabs.Select(tab => tab.Folder).SequenceEqual([first, third]) && unreadableShown.ActiveIndex == 1,
            "An unreadable shown folder discarded the other tabs, or the side did not show its neighbouring tab.");

        await File.WriteAllTextAsync(path, $$"""
            {"leftFolder":"{{Encoded(second)}}","leftTabLocked":true,
             "leftInactiveTabs":[{"folder":"{{Encoded(first)}}","locked":true}]}
            """);
        var earlierLocks = (await store.LoadAsync()).State.Left.Tabs.Tabs;
        Check(earlierLocks is [{ Lock: TabLock.Locked }, { Lock: TabLock.Locked }],
            "A lock saved before tabs had two lock kinds did not load as the lock that keeps the folder.");
    }

    /// <summary>
    /// Total Commander's "Locked, but directory changes allowed": the tab changes folders in place, is saved at its locked
    /// folder, and returns there when it shows again after another tab.
    /// </summary>
    private static async Task CheckLockReturnAsync(string first, string second, string third, CancellationToken token)
    {
        var commander = new Commander(Opened(first, first), NewEngine());
        try
        {
            var project = commander.Left;
            Check(await project.NavigateAsync(first), "A tab did not open its folder.");
            var other = commander.OpenTab(Side.Left, second, activate: false);
            commander.ToggleLock(project, TabLock.FolderChangesAllowed);
            Check(await project.NavigateAsync(third) && project.Path == third && commander.Tabs(Side.Left).All.Length == 2,
                "A tab locked with folder changes allowed did not change its folder in place.");
            Check(commander.Left.SavedFolder == first && Shown(commander.Save(new ViewState()).Left).Lock == TabLock.FolderChangesAllowed,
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
        var commander = new Commander(Opened(first, third), NewEngine());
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

    /// <summary>
    /// Close duplicate tabs keeps the tab of each folder that the person would least expect to lose: the shown one, a
    /// locked one, or else the first; Show tab n beyond the last tab changes nothing.
    /// </summary>
    private static void CheckDuplicatesAndNumbers(string first, string second, string third)
    {
        var commander = new Commander(Opened(first, first), NewEngine());
        try
        {
            var shown = commander.Left;
            var earlierCopy = commander.OpenTab(Side.Left, first + Path.DirectorySeparatorChar, activate: false);
            commander.MoveTab(earlierCopy, 0);
            var firstOfSecond = commander.OpenTab(Side.Left, second, activate: false);
            var unlockedThird = commander.OpenTab(Side.Left, third, activate: false);
            var lockedThird = commander.OpenTab(Side.Left, third, activate: false);
            commander.ToggleLock(lockedThird, TabLock.Locked);
            var laterSecond = commander.OpenTab(Side.Left, second.ToUpperInvariant(), activate: false);
            commander.Activate(Side.Right);
            Check(commander.HasDuplicateTabs(Side.Left) && !commander.HasDuplicateTabs(Side.Right),
                "Close duplicate tabs was off for a side with two tabs of one folder, or on for a side with one tab.");

            commander.CloseDuplicateTabs(Side.Left);
            Check(commander.Tabs(Side.Left).All.SequenceEqual([shown, firstOfSecond, lockedThird]) &&
                commander.Left == shown && shown.IsActive && commander.ActiveSide == Side.Right &&
                !commander.HasDuplicateTabs(Side.Left),
                "Close duplicate tabs closed the shown tab, a locked tab or the first tab of a folder, kept a duplicate, " +
                "or changed the shown tab or the active side.");
            commander.ReopenClosedTab();
            Check(commander.Left.Path == laterSecond.Path && commander.Left != laterSecond && commander.CanReopenTab &&
                !unlockedThird.IsActive && !earlierCopy.IsActive,
                "Close duplicate tabs did not offer its closed tabs to Reopen closed tab, last closed first.");
            commander.CloseTab(commander.Left);
            commander.ShowTab(shown);

            Check(!commander.CanShowTab(3), "Show tab 4 was on for a side with three tabs.");
            commander.ShowTab(3);
            Check(commander.Left == shown && shown.IsActive, "Show tab 4 changed the shown tab of a side with three tabs.");
            commander.ShowTab(2);
            Check(commander.Left == lockedThird && lockedThird.IsActive && !shown.IsActive && commander.ActiveSide == Side.Left,
                "Show tab 3 did not show the side's third tab.");
        }
        finally
        {
            commander.Close();
        }
    }

    /// <summary>Go to locked folder brings a tab locked with folder changes allowed home, and is off while it is home.</summary>
    private static async Task CheckGoToLockedFolderAsync(string first, string third, CancellationToken token)
    {
        var commander = new Commander(Opened(first, first), NewEngine());
        try
        {
            var project = commander.Left;
            Check(await project.NavigateAsync(first), "A tab did not open its folder.");
            Check(!project.IsAwayFromLockedFolder, "Go to locked folder was on for a tab that is not locked.");
            commander.ToggleLock(project, TabLock.FolderChangesAllowed);
            Check(!project.IsAwayFromLockedFolder, "Go to locked folder was on for a tab at its locked folder.");
            Check(await project.NavigateAsync(third) && project.IsAwayFromLockedFolder,
                "Go to locked folder was off for a tab away from its locked folder.");
            await project.GoToLockedFolderAsync().WaitAsync(token);
            Check(project.Path == first && !project.IsAwayFromLockedFolder && commander.Tabs(Side.Left).All.Length == 1,
                "Go to locked folder did not bring the tab back to its locked folder in place.");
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
        var commander = new Commander(Opened(first, second), NewEngine());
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

        commander = new Commander(Opened(second, second), NewEngine());
        try
        {
            var tabFile = TabFileOf(commander);
            await tabFile.LoadAsync(keepCurrent: false);
            var left = commander.Tabs(Side.Left).All;
            var right = commander.Tabs(Side.Right).All;
            Check(notices.Count == 0 && left.Select(tab => tab.Path).SequenceEqual([first, third]) && commander.Left == left[1] &&
                left[1] is { Name: "Project", Lock: TabLock.FolderChangesAllowed } &&
                right.Select(tab => tab.Path).SequenceEqual([second, gone]) && commander.Right == right[0] &&
                right[1].Lock == TabLock.Locked && commander.CanReopenTab,
                "Load tabs from file did not replace both sides' tabs with their folders, names, locks and shown tabs.");

            await File.WriteAllTextAsync(file, """{"left":{"tabs":[{"folder":7}""");
            await tabFile.LoadAsync(keepCurrent: false);
            Check(notices.Count == 1 && commander.Tabs(Side.Left).All.SequenceEqual(left) && commander.Tabs(Side.Right).All.SequenceEqual(right),
                "A damaged tab file changed the tabs, or said nothing.");

            await using (var large = new FileStream(file, FileMode.Create))
                large.SetLength(TabSetFile.MaxFileBytes + 1L);
            await tabFile.LoadAsync(keepCurrent: true);
            Check(notices.Count == 2 && commander.Tabs(Side.Left).All.SequenceEqual(left),
                "A tab file over the size limit changed the tabs, or said nothing.");

            await File.WriteAllTextAsync(file, $$"""
                {"left":{"tabs":[{"folder":"{{Encoded(first)}}","later":1},{"folder":7}],"activeTabIndex":1},"later":true}
                """);
            await tabFile.LoadAsync(keepCurrent: false);
            Check(notices.Count == 3 && commander.Tabs(Side.Left).All.Select(tab => tab.Path).SequenceEqual([first]) &&
                commander.Tabs(Side.Right).All.SequenceEqual(right),
                "A tab file with one unreadable tab did not load the others, keep the side it has no tabs for, and say what it left out.");

            var kept = commander.Left;
            var activeSide = commander.ActiveSide;
            await File.WriteAllTextAsync(file, $$"""
                {"left":{"tabs":[{"folder":"{{Encoded(second)}}"},{"folder":"{{Encoded(third)}}"}],"activeTabIndex":1} }
                """);
            await tabFile.LoadAsync(keepCurrent: true);
            var added = commander.Tabs(Side.Left).All;
            Check(notices.Count == 3 && added.Select(tab => tab.Path).SequenceEqual([first, second, third]) && added[0] == kept &&
                commander.Left == kept && kept.IsActive && !added[2].IsActive && commander.ActiveSide == activeSide &&
                commander.Tabs(Side.Right).All.SequenceEqual(right),
                "Load tabs from file, keep current, lost a tab, did not add the file's tabs after them, or changed the shown tab or side.");

            // Encoding.UTF8 writes the byte-order mark that an editor can add.
            await File.WriteAllTextAsync(file, $$"""
                {"left":{"tabs":[{"folder":"{{Encoded(first)}}"}]} }
                """, Encoding.UTF8);
            await tabFile.LoadAsync(keepCurrent: false);
            Check(notices.Count == 3 && commander.Tabs(Side.Left).All.Select(tab => tab.Path).SequenceEqual([first]),
                "A tab file with a byte-order mark was refused.");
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
        var commander = new Commander(Opened(first, first), NewEngine());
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
        var commander = new Commander(Opened(first, first), NewEngine());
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
        await store.SaveAsync(commander.Save(new ViewState()));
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

    /// <summary>A view state with one tab per side, at the given folders.</summary>
    internal static ViewState Opened(string left, string right) => new()
    {
        Left = new SavedSide(new SideTabs([new(left, null, null)], 0), []),
        Right = new SavedSide(new SideTabs([new(right, null, null)], 0), [])
    };

    private static SavedTab Shown(SavedSide side) => side.Tabs.Tabs[side.Tabs.ActiveIndex];

    /// <summary>
    /// Commander, the view-state file and Commander again: every tab, its name, lock, mask, sort and columns, the shown
    /// tab and the history come back as they were saved at Exit.
    /// </summary>
    private static async Task CheckRoundTripAsync(string directory, string first, string second, string third)
    {
        var columns = new PanelColumns(["Size", "Name"], ImmutableDictionary<string, bool>.Empty.Add("Size", false).Add("Name", true));
        var left = new SavedSide(new SideTabs(
            [new(first, new EntrySort(EntryColumn.Size, Descending: true), columns, "Work", TabLock.Locked, NameMask.Parse("*.txt|old*")),
             new(second, null, null, null, TabLock.FolderChangesAllowed),
             new(third, new EntrySort(EntryColumn.Name), null)], 1), [third, first]);
        var right = new SavedSide(new SideTabs([new(second, null, columns, "Other"), new(third, null, null, MaskFilter: NameMask.Parse("*.log"))], 0), [first]);
        var commander = new Commander(new ViewState { Left = left, Right = right, ActiveSide = Side.Right }, NewEngine());
        var store = new ViewStateFile(directory);
        await store.SaveAsync(commander.Save(new ViewState()));
        commander.Close();

        commander = new Commander((await store.LoadAsync()).State, NewEngine());
        var saved = commander.Save(new ViewState());
        commander.Close();
        Check(saved.ActiveSide == Side.Right && Same(saved.Left, left) && Same(saved.Right, right),
            "A tab, its name, lock, mask, sort, columns or history was lost or changed between Exit and the next start.");
    }

    /// <summary>Whether two view states hold the same values; the sides compare tab by tab, the rest by value.</summary>
    internal static bool Same(ViewState a, ViewState b) =>
        a with { Left = SavedSide.Empty, Right = SavedSide.Empty } == b with { Left = SavedSide.Empty, Right = SavedSide.Empty } &&
        Same(a.Left, b.Left) && Same(a.Right, b.Right);

    // Immutable arrays and dictionaries compare by reference, so the sides compare tab by tab.
    private static bool Same(SavedSide a, SavedSide b) =>
        a.Tabs.ActiveIndex == b.Tabs.ActiveIndex && a.Recent.SequenceEqual(b.Recent) &&
        a.Tabs.Tabs.Length == b.Tabs.Tabs.Length && a.Tabs.Tabs.Zip(b.Tabs.Tabs, (x, y) => Same(x, y)).All(same => same);

    private static bool Same(SavedTab a, SavedTab b) =>
        a.Folder == b.Folder && a.Sort == b.Sort && a.Name == b.Name && a.Lock == b.Lock &&
        a.MaskFilter?.Text == b.MaskFilter?.Text && Same(a.Columns, b.Columns);

    private static bool Same(PanelColumns? a, PanelColumns? b) => a is null || b is null
        ? a is null && b is null
        : a.Order.SequenceEqual(b.Order) && a.Shown.Count == b.Shown.Count && a.Shown.All(pair => b.Shown.TryGetValue(pair.Key, out var shown) && shown == pair.Value);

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
            Check(tab.DropFolder == tab.Path, "A panel that shows a folder refused dropped files.");
            await tab.FindAsync("no such name").WaitAsync(token);
            Check(tab.Search is not null && !tab.HasParentFolder, "Find results showed `..`.");
            Check(tab.DropFolder is null && tab.DropInto(folder) == folder,
                "Results took dropped files in their empty space, or a folder among them refused files.");
            tab.EndSearch();
            await tab.NavigateAsync(Path.GetPathRoot(folder)!).WaitAsync(token);
            Check(tab.Path == Path.GetPathRoot(folder) && !tab.HasParentFolder, "A drive's root showed `..`.");
        }
        finally
        {
            tab.Close();
        }
    }

    /// <summary>The filter by mask: what it shows, what ends it, and that no command reaches an entry it hides.</summary>
    private static async Task CheckMaskFilterAsync(DirectoryInfo root, CancellationToken token)
    {
        var sub = root.CreateSubdirectory("sub");
        foreach (var name in new[] { "keep.txt", "other.log", "tool.exe" })
            File.WriteAllText(Path.Join(root.FullName, name), name);
        foreach (var name in new[] { "deep.txt", "deep.log" })
            File.WriteAllText(Path.Join(sub.FullName, name), name);
        var tab = new Tab(NewEngine(), root.FullName, [], () => false);
        // The panel's table does this with the marks it is asked for.
        tab.MarksRequested += (_, marks) => tab.SetMarksAndFocus([.. marks], tab.Current);
        try
        {
            await tab.NavigateAsync(root.FullName).WaitAsync(token);
            tab.MarkAll();
            tab.SetMaskFilter(NameMask.Parse("*.txt"));
            Check(Shows("keep.txt", "sub") && tab.MaskHiddenCount == 2,
                "The filter by mask hid a folder, showed a file that does not match, or gave a wrong count of hidden entries.");
            Check(Selected() is ["keep.txt", "sub"], "Delete would remove marked files that the filter by mask hid.");
            tab.MarkAll();
            Check(Selected() is ["keep.txt", "sub"], "Delete after Select all would remove files that the filter by mask hides.");
            tab.SetMarksAndFocus([], null);
            tab.MarkMatching(NameMask.Parse("*")!, select: true);
            Check(Selected() is ["keep.txt", "sub"], "Delete after Select by mask would remove files that the filter by mask hides.");

            tab.SetFilter(new RowFilter.Text("keep"));
            Check(Shows("keep.txt") && tab.HiddenCount == 1 && tab.MaskHiddenCount == 2,
                "The quick filter replaced the filter by mask, or counted the entries that the mask hides.");
            tab.ClearFilter();
            Check(Shows("keep.txt", "sub"), "Esc ended the filter by mask with the quick filter.");

            await tab.NavigateAsync(sub.FullName).WaitAsync(token);
            Check(Shows("deep.txt") && tab.MaskHiddenCount == 1, "The filter by mask ended when the folder changed.");
            await tab.ToggleBranchAsync().WaitAsync(token);
            Check(tab.Search is not null && tab.Rows.Any(static row => row.Name == "deep.log") && tab.MaskHiddenCount == 0,
                "The filter by mask hid rows of the branch view.");
            tab.EndSearch();
            Check(Shows("deep.txt"), "The folder showed without its filter by mask after the branch view.");
            tab.ShowAll();
            Check(tab.MaskFilter is null && Shows("deep.log", "deep.txt"), "Show all entries left entries hidden by the filter by mask.");

            await tab.NavigateAsync(root.FullName).WaitAsync(token);
            tab.ToggleOnlyPrograms();
            Check(Shows("sub", "tool.exe"), "Show only programs hid a program or a folder, or showed another file.");
            tab.ToggleOnlyPrograms();
            Check(tab.MaskFilter is null && tab.Rows.Count == 4, "Show only programs a second time did not show every entry again.");
        }
        finally
        {
            tab.Close();
        }

        bool Shows(params string[] names) => tab.Rows.Select(static row => row.Name).Order(StringComparer.Ordinal).SequenceEqual(names);
        string[] Selected() => [.. tab.CaptureSelection()!.SelectedPaths(token).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];
    }

    private static async Task CheckSavedMaskFilterAsync(string directory, string first, string second)
    {
        var commander = new Commander(Opened(first, first), NewEngine());
        commander.Left.SetMaskFilter(NameMask.Parse("*.txt|old*"));
        commander.OpenTab(Side.Left, second, activate: false).ToggleOnlyPrograms();
        var store = new ViewStateFile(directory);
        await store.SaveAsync(commander.Save(new ViewState()));
        commander.Close();

        commander = new Commander((await store.LoadAsync()).State, NewEngine());
        Check(commander.Left.MaskFilter?.Text == "*.txt|old*" && commander.Tabs(Side.Left).All[1].ShowsOnlyPrograms &&
            commander.Right.MaskFilter is null, "A tab's filter by mask did not survive a restart, or went to another tab.");
        commander.Close();

        await File.WriteAllTextAsync(Path.Join(directory, "view-state.json"), $$"""
            {"leftFolder":"{{Encoded(first)}}","leftMaskFilter":"{{Encoded(";")}}",
             "leftInactiveTabs":[{"folder":"{{Encoded(second)}}","name":"{{Encoded("Work")}}","maskFilter":"{{Encoded(@"a\b")}}"}]}
            """);
        var damaged = (await store.LoadAsync()).State.Left.Tabs.Tabs;
        Check(damaged is [{ MaskFilter: null } shown, { Name: "Work", MaskFilter: null } kept] && shown.Folder == first && kept.Folder == second,
            "A saved mask that does not parse took its tab with it.");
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
