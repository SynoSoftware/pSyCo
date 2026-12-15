using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;

/// <summary>The title bar search: which commands and folders a text finds, their order, and what a restart keeps.</summary>
static class TitleSearchChecks
{
    internal static async Task CheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TitleSearch-");
        try
        {
            var reports = root.CreateSubdirectory("Reports").FullName;
            var photos = root.CreateSubdirectory("Photos").FullName;
            var backup = root.CreateSubdirectory("Backup").FullName;
            var commander = new Commander(new ViewState
            {
                Left = new SavedSide(new SideTabs([new(reports, null, null)], 0), [reports, photos]),
                Right = new SavedSide(new SideTabs([new(reports, null, null)], 0), []),
                Favorites = [new FavoriteGroup("Work", [new Favorite("Copies", backup)])]
            }, new Engine(new Folders(index: null)));
            var window = new MainViewModel(() => { }, commander, (_, _) => { }, _ => Task.FromResult<string?>(null));
            var search = new TitleSearch(window.Commands, commander, []);

            var start = search.Find(" ", null);
            Check(start.Commands.IsEmpty && start.Files is null && start.Folders.Select(static folder => folder.Path).SequenceEqual([photos]),
                "Without a text the search did not offer the recent folders, or it offered the folder the panel shows.");

            var tree = search.Find("TREE fold", null);
            Check(tree.Commands.Any(static choice => choice.Command.Id == CommandId.TreeInPanel) && tree.Files?.Text == "TREE fold",
                "The words of a command in another order and case did not find it.");
            var swap = search.Find("sw", null).Commands;
            Check(swap is [{ Command.Id: CommandId.SwapPanels, IsAvailable: true }, ..],
                "A command whose caption starts with the text did not come first.");
            var select = search.Find("sel", null).Commands;
            Check(select.Length > 1 && select.SkipWhile(static choice => choice.IsAvailable).All(static choice => !choice.IsAvailable),
                "A command that cannot run came before one that can.");

            Check(search.Find("back", null).Folders.Select(static folder => folder.Path).SequenceEqual([backup]),
                "A favorite in a group was not found by its folder.");
            Check(search.Find(@"C:\Some where", null).Folders is [{ Path: @"C:\Some where" }, ..], "A typed path was not offered as a folder.");

            foreach (var id in new[] { CommandId.SwapPanels, CommandId.QuickView, CommandId.BranchView, CommandId.SwapPanels,
                CommandId.ShowSearch, CommandId.ShowSettings })
                search.Remember(id);
            CommandId[] kept = [CommandId.ShowSettings, CommandId.ShowSearch, CommandId.SwapPanels, CommandId.BranchView];
            Check(search.Recent.SequenceEqual(kept), "The last commands were not kept newest first, each once.");

            var store = new ViewStateFile(root.CreateSubdirectory("state").FullName);
            await store.SaveAsync(new ViewState { RecentCommands = search.Recent });
            Check((await store.LoadAsync()).State.RecentCommands.SequenceEqual(kept), "The last commands did not survive a restart.");
            await File.WriteAllTextAsync(Path.Join(root.FullName, "state", "view-state.json"),
                """{"recentCommands":["NoSuchCommand","3",7,"QuickView","QuickView"]}""");
            Check((await store.LoadAsync()).State.RecentCommands.SequenceEqual([CommandId.QuickView]),
                "A saved command this version does not have took the others with it.");
            commander.Close();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
