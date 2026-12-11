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
        var folder = source.Archive is { } archive ? Path.GetDirectoryName(archive.Path) : source.Path;
        if (folder is null)
            return;
        if (!string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase) || _includesHidden != showHiddenFiles())
            _ = Work.ObserveAsync(RevealAsync(folder));
        // CanCompare: the listing is complete and shows the folder, not results.
        else if (_folderNode is { } node && source is { Archive: null, Filter: null, CanCompare: true })
            node.Update(source.Rows.Where(row => row.Entry.IsDirectory).Select(row => row.Name));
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

    private void Raise(string name) => PropertyChanged?.Invoke(this, new(name));
}
