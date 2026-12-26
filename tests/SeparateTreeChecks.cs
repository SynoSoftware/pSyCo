using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Windows.System;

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
        var separate = commander.FolderTree;
        try
        {
            var first = Directory.CreateDirectory(Path.Join(root.FullName, "first")).FullName;
            var deep = Directory.CreateDirectory(Path.Join(root.FullName, "second", "deep")).FullName;
            var tab = commander.ActiveTab;
            var other = commander.Right;
            await tab.NavigateAsync(root.FullName).WaitAsync(token);

            commander.ToggleSeparateTree();
            Check(commander.Cover == PanelCover.FolderTree, "The folder tree did not open.");
            await WaitUntilAsync(() => SamePath(separate.Selected?.Path, root.FullName), token);
            commander.ToggleQuickView();
            Check(separate.Tree is null, "The folder tree kept following the panel after Quick View took its place.");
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

            // Ctrl+F8 made the tab active again, so the tree follows it.
            await WaitUntilAsync(() => SamePath(separate.Selected?.Path, root.FullName), token);
            await tab.NavigateAsync(deep).WaitAsync(token);
            await WaitUntilAsync(() => SamePath(separate.Selected?.Path, deep), token);
            Check(separate.Tree is { } shown && shown.Root.Path == Path.GetPathRoot(deep),
                "The tree does not show the drive of the panel's folder.");

            // The person moves to another folder; the tree closes before the rest ends, so the panel stays.
            var tree = separate.Tree!;
            var firstNode = await FindAsync(tree, first, token);
            separate.Choose(firstNode, rest: true);
            commander.CloseCover();
            await Task.Delay(SeparateTree.RestDelay * 3, token);
            Check(SamePath(tab.Path, deep) && separate.Tree is null,
                "Closing the tree did not cancel the panel move the person's selection waited for.");
            await tree.LoadAsync(firstNode).WaitAsync(token);
            Check(firstNode.HasUnreadChildren, "A closed tree still read a folder.");
        }
        finally
        {
            commander.Close();
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// The tree's own commands, on real temporary folders: a folder renamed from the tree shows its new name at once and
    /// keeps the selection when the panel showed it; a folder created inside one shows at once; F8 in the tree runs the
    /// panel's Delete command on the tree's folder, never on a drive's root; and a command that reads the panel's cursor
    /// stays off while the tree has the keyboard.
    /// </summary>
    internal static async Task CheckFolderCommandsAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-TreeCommands-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var commander = new Commander(new ViewState { ActiveSide = Side.Left }, new Engine(new Folders(index: null)));
        var separate = commander.FolderTree;
        Task Refuse(string message) => throw new InvalidOperationException(message);
        try
        {
            var old = Directory.CreateDirectory(Path.Join(root.FullName, "old")).FullName;
            var renamed = Path.Join(root.FullName, "new");
            var tab = commander.ActiveTab;
            Check(await tab.NavigateAsync(old).WaitAsync(token), "The fixture folder did not open.");
            commander.ToggleSeparateTree();
            await WaitUntilAsync(() => SamePath(separate.Selected?.Path, old), token);

            string? offered = null;
            await separate.RenameAsync(old, prompt =>
            {
                offered = prompt.Source?.Name;
                return Task.FromResult<string?>("new");
            }, Refuse).WaitAsync(token);
            var tree = separate.Tree!;
            Check(offered == "old" && Directory.Exists(renamed) && tree.Find(old) is null && tree.Find(renamed) is not null &&
                SamePath(separate.Selected?.Path, renamed),
                "A folder renamed from the tree kept its old name there, or the tree lost the folder the panel showed.");

            await separate.CreateFolderAsync(renamed, _ => Task.FromResult<string?>("inner"), Refuse).WaitAsync(token);
            Check(tree.Find(Path.Join(renamed, "inner")) is not null, "A folder created from the tree did not show in it.");

            Check(await tab.NavigateAsync(root.FullName).WaitAsync(token), "The fixture's root did not open.");
            await WaitUntilAsync(() => SamePath(separate.Selected?.Path, root.FullName), token);
            tab.SetMaskFilter(NameMask.Parse(@"*.*|new\"));
            Check(tab.Rows.All(static row => row.Name != "new") && tree.Find(renamed) is not null,
                "A mask filter that hides a folder in the panel took the folder out of the tree.");
            tab.SetMaskFilter(null);

            tab.SetMarksAndFocus([], tab.Rows.Single(static row => row.Name == "new"));
            string? deleted = null;
            var model = new MainViewModel(() => { }, commander, (_, _) => { }, _ => Task.FromResult<string?>(null),
                requestDelete: _ => throw new InvalidOperationException("F8 in the tree acted on the panel."),
                actions: new CommandActions
                {
                    DeleteTarget = path =>
                    {
                        deleted = path;
                        return Task.CompletedTask;
                    },
                });
            var target = new CommandTarget(renamed);
            var delete = model.Commands.Resolve(new(VirtualKey.F8), editingText: false, target);
            delete?.Execute(target);
            Check(delete?.Id == CommandId.Delete && deleted == renamed,
                "F8 in the folder tree did not run Delete on the tree's folder.");
            Check(model.Commands.Resolve(new(VirtualKey.F8), editingText: false) is { Id: CommandId.Delete } &&
                model.Commands.Resolve(new(VirtualKey.F8), editingText: false, CommandTarget.NoFolder) is null &&
                model.Commands.Resolve(new(VirtualKey.F2), editingText: false, CommandTarget.NoFolder) is null,
                "F8 in the tree deletes the panel's files: the keyboard was in the tree on no folder.");
            Check(model.Commands.Resolve(new(VirtualKey.F8), editingText: false, new CommandTarget(Path.GetPathRoot(renamed)!)) is null,
                "F8 on a drive in the folder tree offered to delete the drive or acted on the panel.");
            Check(model.Commands.Resolve(new(VirtualKey.F2), editingText: false) is { Id: CommandId.Rename } &&
                model.Commands.Resolve(new(VirtualKey.F2), editingText: false, target) is null,
                "A command without an act for the tree's folder acted on the panel's cursor while the tree had the keyboard.");
            Check(model.Commands.Resolve(new(VirtualKey.Left, VirtualKeyModifiers.Control), editingText: false, target) is null,
                "Ctrl+Left in the folder tree showed the panel's folder instead of leaving the panels alone.");
        }
        finally
        {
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
