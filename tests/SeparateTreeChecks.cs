using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

/// <summary>The folder tree in place of a panel, on real temporary folders: one cover at a time, the covered panel stays
/// inactive, the tree follows the active panel, and closing the tree ends its reads and the panel move it waited for.</summary>
static class SeparateTreeChecks
{
    internal static async Task CheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-SeparateTree-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var commander = new Commander(new ViewState { ActiveSide = Side.Left }, new Engine(new Folders(index: null)));
        var separate = new SeparateTree(new Folders(index: null), () => commander.ShowHiddenFiles);
        try
        {
            var first = Directory.CreateDirectory(Path.Join(root.FullName, "first")).FullName;
            var deep = Directory.CreateDirectory(Path.Join(root.FullName, "second", "deep")).FullName;
            var tab = commander.ActiveTab;
            var other = commander.Right;
            await tab.NavigateAsync(root.FullName).WaitAsync(token);

            commander.ToggleSeparateTree();
            Check(commander.Cover == PanelCover.FolderTree, "The folder tree did not open.");
            commander.ToggleQuickView();
            Check(commander.Cover == PanelCover.QuickView, "Quick View did not take the tree's place.");
            commander.ToggleSeparateTree();
            Check(commander.Cover == PanelCover.FolderTree, "The tree did not take Quick View's place.");

            commander.SetShown(false);
            commander.SetShown(true);
            Check(tab.IsActive && !other.IsActive, "The panel the tree covers became active again when the page showed.");
            commander.SwapPanels();
            Check(tab.IsActive && !other.IsActive && commander.CoveredSide != commander.ActiveSide,
                "Swap panels left the tree over the active panel.");
            commander.ToggleTreeInPanel();
            Check(commander.Cover == PanelCover.None && commander.ActiveTab == other && other.IsActive && tab.IsActive,
                "Folder tree in this panel did not close the tree and make the returned panel active.");
            commander.ToggleTreeInPanel();
            Check(commander.Cover == PanelCover.FolderTree && commander.ActiveTab == tab && !other.IsActive,
                "Folder tree in this panel did not cover the active panel and make the other one active.");

            separate.Follow(tab);
            await WaitUntilAsync(() => SamePath(separate.Selected?.Path, root.FullName), token);
            await tab.NavigateAsync(deep).WaitAsync(token);
            await WaitUntilAsync(() => SamePath(separate.Selected?.Path, deep), token);
            Check(separate.Tree is { } shown && shown.Root.Path == Path.GetPathRoot(deep),
                "The tree does not show the drive of the panel's folder.");

            // The person moves to another folder; the tree closes before the rest ends, so the panel stays.
            var tree = separate.Tree!;
            var firstNode = await FindAsync(tree, first, token);
            separate.Choose(firstNode, rest: true);
            separate.Follow(null);
            await Task.Delay(SeparateTree.RestDelay * 3, token);
            Check(SamePath(tab.Path, deep) && separate.Tree is null,
                "Closing the tree did not cancel the panel move the person's selection waited for.");
            await tree.LoadAsync(firstNode).WaitAsync(token);
            Check(firstNode.HasUnreadChildren, "A closed tree still read a folder.");
        }
        finally
        {
            separate.Follow(null);
            commander.Close();
            root.Delete(recursive: true);
        }
    }

    private static async Task<FolderNode> FindAsync(FolderTree tree, string folder, CancellationToken token) =>
        await tree.ExpandToAsync(folder).WaitAsync(token);

    private static bool SamePath(string? path, string expected) =>
        path is not null && string.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(expected),
            StringComparison.OrdinalIgnoreCase);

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
