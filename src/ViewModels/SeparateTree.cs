using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The folder tree that takes the place of the panel that is not active, Total Commander's separate tree. It is a
/// consumer under the rules of publication and activity, as the inspector is: it follows a panel only while it shows.
/// A new folder in the panel selects that folder in the tree and opens the folders on the way; a folder the person
/// selects in the tree shows in the panel once the selection has rested. An archive or results in the panel select
/// the folder on disk that holds them. Another drive builds another tree, and following no panel closes the tree,
/// which cancels its reads.
/// </summary>
internal sealed class SeparateTree(Folders folders, Func<bool> showHiddenFiles) : INotifyPropertyChanged
{
    // A held arrow key repeats every 33 ms at Windows' default speed and faster than every 250 ms at every speed but
    // the slowest, so the panel reads only the folder where the selection stops.
    internal static readonly TimeSpan RestDelay = TimeSpan.FromMilliseconds(250);

    private Tab? _source;
    private bool _includesHidden;
    // The folder on disk that the tree last selected for the panel, and its node once the tree lists it.
    private string? _folder;
    private FolderNode? _folderNode;
    // The rest and the panel's read for the folder the person selected last; null when none waits.
    private ReadCancellation? _choice;
    private int _reveal;

    /// <summary>The tree of the panel's drive or share; null while the tree follows no panel.</summary>
    internal FolderTree? Tree { get; private set; }

    /// <summary>The folder the tree selects: the panel's folder, or the folder the person moved to.</summary>
    internal FolderNode? Selected { get; private set; }

    /// <summary>The tree still opens the folders on the way to the panel's folder, and selects it after that.</summary>
    internal bool IsRevealing => _folder is not null && _folderNode is null;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Follows the folder of <paramref name="source"/>; null while the tree does not show, which closes it.</summary>
    internal void Follow(Tab? source)
    {
        if (ReferenceEquals(source, _source))
            return;
        if (_source is { } previous)
            previous.PropertyChanged -= OnSourceChanged;
        _source = source;
        CancelChoice();
        _folder = null;
        if (source is null)
        {
            Close();
            return;
        }
        source.PropertyChanged += OnSourceChanged;
        Sync();
    }

    /// <summary>
    /// The person selected <paramref name="node"/> in the tree. The panel shows it after the rest, or at once without
    /// one. The selection of the panel's own folder, which the tree makes as it follows, changes nothing.
    /// </summary>
    internal void Choose(FolderNode node, bool rest)
    {
        if (_source is not { } source)
            return;
        CancelChoice();
        // A selection the tree makes for the panel's folder later than this one would take the person's away.
        _reveal++;
        Selected = node;
        if (string.Equals(node.Path, _folder, StringComparison.OrdinalIgnoreCase))
            return;
        _ = Work.ObserveAsync(ShowAsync(source, node.Path, rest));
    }

    private async Task ShowAsync(Tab source, string folder, bool rest)
    {
        await using var choice = new ReadCancellation();
        _choice = choice;
        var shown = false;
        try
        {
            if (rest)
                await Task.Delay(RestDelay, choice.Token);
            await source.NavigateAsync(folder);
            shown = _choice == choice;
        }
        catch (OperationCanceledException) when (choice.Token.IsCancellationRequested)
        {
        }
        finally
        {
            if (_choice == choice)
                _choice = null;
        }
        // The panel may show another folder than the one asked for, when that one could not be read.
        if (shown)
        {
            _folder = null;
            Sync();
        }
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(Tab.Path) or nameof(Tab.Rows))
            Sync();
    }

    /// <summary>
    /// Selects the panel's folder when it changed, and otherwise gives the folder's node the subfolders the panel
    /// lists, so a folder created or removed there shows in the tree without a read or a watch of its own.
    /// </summary>
    private void Sync()
    {
        // While the person's selection waits, the panel's folder is about to change.
        if (_source is not { HasFolder: true } source || _choice is not null)
            return;
        var folder = source.Archive is { } archive ? Path.GetDirectoryName(archive.DiskPath) : source.Path;
        if (folder is null)
            return;
        if (!string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase) || _includesHidden != showHiddenFiles())
            _ = Work.ObserveAsync(RevealAsync(folder));
        // The comparison's rows are the complete listing of the folder, with the folders that a mask filter hides.
        else if (_folderNode is { } node && source is { Archive: null, Filter: null } && source.CaptureComparison() is { } listing)
            Tree?.Update(node, listing.Visible.Where(row => row.Entry.IsDirectory).Select(row => row.Name));
    }

    private async Task RevealAsync(string folder)
    {
        if (Path.GetPathRoot(folder) is not { Length: > 0 } root)
            return;
        var reveal = ++_reveal;
        _folder = folder;
        _folderNode = null;
        var tree = Tree;
        if (tree is null || _includesHidden != showHiddenFiles() || !string.Equals(tree.Root.Path, root, StringComparison.OrdinalIgnoreCase))
        {
            tree?.Close();
            _includesHidden = showHiddenFiles();
            Tree = tree = new FolderTree(folders, root, _includesHidden);
            Raise(nameof(Tree));
        }
        var node = await tree.ExpandToAsync(folder);
        if (reveal != _reveal)
            return;
        _folderNode = node;
        Selected = node;
        Raise(nameof(Selected));
    }

    private void Close()
    {
        _reveal++;
        _folderNode = null;
        Selected = null;
        if (Tree is not { } tree)
            return;
        tree.Close();
        Tree = null;
        Raise(nameof(Tree));
    }

    private void CancelChoice()
    {
        var previous = _choice;
        _choice = null;
        previous?.Cancel();
    }

    /// <summary>
    /// Follows the ended operations, as a panel does, so a folder that one created, moved or deleted shows or goes in the
    /// tree. The tree lives as long as the window, so it never stops following.
    /// </summary>
    internal void ObserveOperations(Operations operations) => operations.Ended += OnOperationEnded;

    /// <summary>Reads again each folder the tree has read that the operation read from or wrote to.</summary>
    private void OnOperationEnded(OperationFolders ended)
    {
        if (Tree is not { } tree)
            return;
        var destination = ended.Activity.Destination;
        string?[] touched = [.. ended.Sources.Select(static source => source.Path), destination,
            destination is null ? null : Path.GetDirectoryName(destination)];
        foreach (var path in touched.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (tree.Find(path) is not { } node)
                continue;
            string[] taken = [.. (ended.TakenIn(new FolderReference(path)) ?? [])
                .Where(static entry => entry.IsDirectory).Select(static entry => entry.Name)];
            _ = Work.ObserveAsync(RefreshAsync(tree, node, taken));
        }
    }

    /// <param name="taken">The folders the operation took from the node's folder.</param>
    private async Task RefreshAsync(FolderTree tree, FolderNode node, string[] taken)
    {
        // The index can list a folder for a moment after the operation removed it, so the disk decides for these.
        var gone = await Task.Run(() => taken.Where(name => !Directory.Exists(Path.Join(node.Path, name)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase));
        await tree.RefreshAsync(node, gone);
        KeepSelection(tree, node);
    }

    /// <summary>
    /// Rename of a folder of the tree, as F2 or Shift+F6 there asks, with the panel's question. The tree shows the new
    /// name in the folder's place, and a selection in the renamed folder moves to it, so the panel shows it again.
    /// </summary>
    internal async Task RenameAsync(string folder, Func<EntryNamePrompt, Task<string?>> requestName, Func<string, Task> showNotice)
    {
        var path = Path.TrimEndingDirectorySeparator(folder);
        if (Path.GetDirectoryName(path) is not { Length: > 0 } parent)
            return;
        var name = Path.GetFileName(path);
        var preparation = await EntryEdits.PrepareRenameAsync(parent, name);
        if (preparation is RenamePreparation.Failed failed)
        {
            await ReportAsync(EntryNameAction.Rename, failed.Outcome, showNotice);
            return;
        }
        await using var rename = ((RenamePreparation.Ready)preparation).Rename;
        var source = new FolderEntry(name, FileAttributes.Directory, Size: null, Modified: null);
        if (await requestName(new EntryNamePrompt(EntryNameAction.Rename, parent, source)) is not { } typed)
            return;
        var outcome = await rename.ApplyAsync(typed);
        if (outcome is not EntryEditOutcome.Applied { Path: var renamed })
        {
            await ReportAsync(EntryNameAction.Rename, outcome, showNotice);
            return;
        }
        if (Tree is not { } tree || tree.Find(parent) is not { } node)
            return;
        var newName = Path.GetFileName(renamed);
        tree.Update(node, node.Children.Select(static child => child.Name)
            .Where(child => !string.Equals(child, name, StringComparison.OrdinalIgnoreCase)).Append(newName));
        KeepSelection(tree, node, node.Children.FirstOrDefault(child => string.Equals(child.Name, newName, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>New folder inside a folder of the tree, as F7 there asks, with the panel's question. The folder opens in the
    /// tree to show the new one.</summary>
    internal async Task CreateFolderAsync(string folder, Func<EntryNamePrompt, Task<string?>> requestName, Func<string, Task> showNotice)
    {
        if (await requestName(new EntryNamePrompt(EntryNameAction.CreateFolder, folder, Source: null)) is not { } typed)
            return;
        var outcome = await EntryEdits.ApplyAsync(new EntryEdit.CreateFolder(folder, typed));
        if (outcome is not EntryEditOutcome.Applied { Path: var created })
        {
            await ReportAsync(EntryNameAction.CreateFolder, outcome, showNotice);
            return;
        }
        if (Tree is not { } tree || tree.Find(folder) is not { } node)
            return;
        // The index can list the folder a moment after it exists, so the tree adds the name it knows.
        await tree.LoadAsync(node);
        tree.Update(node, node.Children.Select(static child => child.Name).Append(Path.GetFileName(created)));
        tree.Open(node);
    }

    private static async Task ReportAsync(EntryNameAction action, EntryEditOutcome outcome, Func<string, Task> showNotice)
    {
        if (new PanelStatus.EditRefused(action, outcome).Text is { Length: > 0 } text)
            await showNotice(text);
    }

    /// <summary>
    /// When the folder the tree selects is gone from below <paramref name="node"/>, the tree selects
    /// <paramref name="replacement"/>, or else <paramref name="node"/>, and the panel shows it after the rest, as Total
    /// Commander's panel goes to the parent of a folder deleted under it.
    /// </summary>
    private void KeepSelection(FolderTree tree, FolderNode node, FolderNode? replacement = null)
    {
        if (Tree != tree || Selected is not { } selected || ReferenceEquals(tree.Find(selected.Path), selected))
            return;
        var prefix = Path.EndsInDirectorySeparator(node.Path) ? node.Path : node.Path + Path.DirectorySeparatorChar;
        if (!selected.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return;
        Selected = replacement ?? node;
        Raise(nameof(Selected));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new(name));
}
