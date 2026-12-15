using System.Text.Json.Nodes;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;

/// <summary>Both panels following folder changes, the saved arrangement and sort, network paths and shortcut files.</summary>
static class PanelViewChecks
{
    internal static async Task CheckFollowAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Follow-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var first = root.CreateSubdirectory("first").FullName;
        var second = root.CreateSubdirectory("second").FullName;
        var firstShared = Directory.CreateDirectory(Path.Join(first, "shared")).FullName;
        var secondShared = Directory.CreateDirectory(Path.Join(second, "shared")).FullName;
        var missing = Directory.CreateDirectory(Path.Join(first, "only")).FullName;
        var deep = Directory.CreateDirectory(Path.Join(missing, "deep")).FullName;
        var commander = new Commander(new ViewState { ActiveSide = Side.Left }, new Engine(new Folders(index: null)));
        var left = commander.Left;
        var right = commander.Right;
        try
        {
            await left.NavigateAsync(first).WaitAsync(token);
            await right.NavigateAsync(second).WaitAsync(token);
            commander.ToggleFollowFolderChanges();

            await left.NavigateAsync(firstShared).WaitAsync(token);
            await WaitUntilAsync(() => IsAt(right, secondShared), token);
            await left.UpAsync().WaitAsync(token);
            await WaitUntilAsync(() => IsAt(right, second), token);

            await left.NavigateAsync(missing).WaitAsync(token);
            await WaitUntilAsync(() => right.Message?.Contains("only", StringComparison.Ordinal) == true, token);
            await left.NavigateAsync(deep).WaitAsync(token);
            await left.UpAsync().WaitAsync(token);
            Check(IsAt(right, second) && !right.IsNavigating && commander.FollowsFolderChanges,
                "The other panel moved, or stopped following for good, while the active panel was below a folder it lacks.");
            await left.UpAsync().WaitAsync(token);
            await WaitUntilAsync(() => right.Message is null && !right.IsNavigating, token);
            Check(IsAt(right, second), "Going back up took the other panel above the folder it had stayed in.");
            await left.NavigateAsync(firstShared).WaitAsync(token);
            await WaitUntilAsync(() => IsAt(right, secondShared), token);

            commander.ToggleFollowFolderChanges();
            await left.UpAsync().WaitAsync(token);
            Check(IsAt(right, secondShared) && !right.IsNavigating, "The other panel still followed after the mode was switched off.");
        }
        finally
        {
            commander.Close();
            root.Delete(recursive: true);
        }
    }

    internal static async Task CheckSavedAsync()
    {
        var directory = Directory.CreateTempSubdirectory("pSyCo-Arrangement-");
        try
        {
            var file = new ViewStateFile(directory.FullName);
            await file.SaveAsync(new ViewState
            {
                Arrangement = PanelArrangement.Stacked, Splitter = 0.3,
                Left = new SavedSide(new SideTabs([new(@"C:\files", null, null)], 0), []),
                Right = new SavedSide(new SideTabs([new(@"C:\files", new EntrySort(EntryColumn.Name), null)], 0), [])
            });
            var loaded = (await file.LoadAsync()).State;
            Check(loaded.Arrangement == PanelArrangement.Stacked && loaded.Splitter == 0.3 && loaded.Left.Tabs.Tabs[0].Sort is null &&
                loaded.Right.Tabs.Tabs[0].Sort == new EntrySort(EntryColumn.Name),
                "A restart lost the panels' arrangement or the divider's place, or gave a panel without a sort one.");

            var path = Path.Join(directory.FullName, "view-state.json");
            var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            json.Remove("arrangement");
            await File.WriteAllTextAsync(path, json.ToJsonString());
            var earlier = (await file.LoadAsync()).State;
            Check(earlier.Arrangement == PanelArrangement.SideBySide && earlier.Splitter == 0.3,
                "A file saved before the arrangement existed did not open side by side with its divider.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    internal static void CheckNetworkPaths()
    {
        List<string> asked = [];
        var resolved = NetworkPath.Resolve([@"Z:\docs\a.txt", @"C:\b.txt", @"z:\c.txt", @"\\other\share\d.txt"], drive =>
        {
            asked.Add(drive);
            return drive.StartsWith('Z') ? @"\\server\share" : null;
        });
        string[] expected = [@"\\server\share\docs\a.txt", @"C:\b.txt", @"\\server\share\c.txt", @"\\other\share\d.txt"];
        Check(resolved.Local == 1 && resolved.Paths.AsEnumerable().SequenceEqual(expected),
            "Copy network paths dropped an entry on a local disk, did not count it, or changed the order.");
        Check(asked.SequenceEqual(["Z:", "C:"]), "Copy network paths asked Windows about the same drive for each entry.");
    }

    internal static async Task CheckShortcutsAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Shortcuts-");
        try
        {
            string[] targets = [Path.Join(root.CreateSubdirectory("a").FullName, "x.txt"), Path.Join(root.CreateSubdirectory("b").FullName, "x.txt")];
            foreach (var target in targets)
                File.WriteAllText(target, "target");
            var links = root.CreateSubdirectory("links").FullName;
            var existing = Path.Join(links, "x.txt.lnk");
            File.WriteAllText(existing, "mine");

            var kept = await ShellLink.CreateAsync(targets, links, replace: false);
            Check(kept.All(static outcome => outcome.Exists) && File.ReadAllText(existing) == "mine",
                "Create shortcut wrote over a shortcut the person had not agreed to replace.");
            var written = await ShellLink.CreateAsync(targets, links, replace: true);
            Check(written.All(static outcome => outcome.IsWritten) && new FileInfo(existing).Length > "mine".Length &&
                File.Exists(Path.Join(links, "x.txt (2).lnk")),
                "Two entries of the same name did not both get a shortcut.");
            var refused = await ShellLink.CreateAsync(targets, Path.Join(root.FullName, "absent"), replace: false);
            Check(refused.Length == 2 && refused.All(static outcome => outcome.Error != 0),
                "Create shortcut reported success for a folder that does not exist.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static bool IsAt(Tab tab, string folder) => string.Equals(tab.Path, folder, StringComparison.OrdinalIgnoreCase);

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition())
            await Task.Delay(10, token);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
