using System.Text;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;

/// <summary>Folder tabs: saved tabs, closing, and a closed tab's late listing, on real temporary folders without the index.</summary>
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
        commander.ToggleLock(locked);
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
            Check(left[2] is { Name: "Project", IsLocked: true } && left[1] is { Name: "Home", IsLocked: false } && left[0].Name is null,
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
        LeftTabLocked = commander.Left.IsLocked,
        RightTabLocked = commander.Right.IsLocked,
    };

    private static Engine NewEngine() => new(new Folders(index: null));

    // The view-state file keeps a folder as the Base64 of its UTF-16 code units.
    private static string Encoded(string folder) => Convert.ToBase64String(Encoding.Unicode.GetBytes(folder));

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
