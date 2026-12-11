using System.Collections.ObjectModel;
using System.ComponentModel;
using Syno.Files;

namespace Syno.SyCo.ViewModels;

/// <summary>One folder of the folder tree. Its subfolders are read when it first expands.</summary>
public sealed class FolderNode : INotifyPropertyChanged
{
    internal FolderNode(string path, string name, bool isRoot = false)
    {
        Path = path;
        Name = name;
        IsRoot = isRoot;
    }

    public string Path { get; }
    public string Name { get; }
    public bool IsRoot { get; }
    public ObservableCollection<FolderNode> Children { get; } = [];

    /// <summary>True until the subfolders are read, so the tree offers to expand the folder.</summary>
    public bool HasUnreadChildren { get; private set; } = true;
    public bool IsLoading { get; private set; }

    /// <summary>Why the folder's subfolders could not be read, or could be read only in part; null when they were read.</summary>
    public string? Reason { get; private set; }

    public bool IsExpanded
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
        }
    }

    /// <summary>The read of the subfolders, started once; null while it has not started.</summary>
    internal Task? Reading { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetLoading(bool loading)
    {
        IsLoading = loading;
        PropertyChanged?.Invoke(this, new(nameof(IsLoading)));
    }

    internal void SetRead(IEnumerable<FolderNode> children, string? reason)
    {
        foreach (var child in children)
            Children.Add(child);
        Reason = reason;
        HasUnreadChildren = false;
        Reading ??= Task.CompletedTask;
        PropertyChanged?.Invoke(this, new(nameof(Reason)));
        PropertyChanged?.Invoke(this, new(nameof(HasUnreadChildren)));
    }

    /// <summary>Adds a subfolder at its place in name order, the order of the read.</summary>
    internal FolderNode Add(string name)
    {
        var child = new FolderNode(System.IO.Path.Join(Path, name), name);
        var index = 0;
        while (index < Children.Count && StringComparer.OrdinalIgnoreCase.Compare(Children[index].Name, name) < 0)
            index++;
        Children.Insert(index, child);
        return child;
    }

    /// <summary>
    /// Makes the subfolders read before match <paramref name="names"/>, which the caller already holds, such as the
    /// listing of a panel that shows this folder. A folder whose subfolders were not read yet reads them when it opens.
    /// </summary>
    internal void Update(IEnumerable<string> names)
    {
        if (HasUnreadChildren)
            return;
        var added = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        for (var index = Children.Count - 1; index >= 0; index--)
        {
            if (!added.Remove(Children[index].Name))
                Children.RemoveAt(index);
        }
        foreach (var name in added)
            Add(name);
    }
}

/// <summary>
/// The folders of one drive or share for the folder tree dialog, Total Commander's Alt+F10. Each folder's subfolders
/// come from the index when it lists the folder and from one folder read otherwise, off the window thread. Close
/// cancels every read, and a read that ends after it changes nothing.
/// </summary>
internal sealed class FolderTree(Folders folders, string root, bool includeHidden) : INotifyPropertyChanged
{
    private static readonly TimeSpan TypingDelay = TimeSpan.FromMilliseconds(150);
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _filter;

    internal FolderNode Root { get; } = new(root, root, isRoot: true);

    /// <summary>The folders the tree shows at its top: the root, or with a filter, a root that holds only the matches and their parents.</summary>
    internal ObservableCollection<FolderNode> Shown { get; } = [];

    /// <summary>The first folder the filter found, for the tree to select; null without a filter or a match.</summary>
    internal FolderNode? FirstMatch { get; private set; }

    /// <summary>One short line about the filter's result; null when there is nothing to say.</summary>
    internal string? Status { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Close()
    {
        _filter?.Cancel();
        _stop.Cancel();
    }

    /// <summary>Reads the node's subfolders once; a second call waits for the same read.</summary>
    internal Task LoadAsync(FolderNode node) => node.Reading ??= ReadAsync(node);

    private async Task ReadAsync(FolderNode node)
    {
        node.SetLoading(true);
        Subfolders read;
        try
        {
            read = await folders.ReadSubfoldersAsync(node.Path, includeHidden, _stop.Token);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            return;
        }
        if (_stop.IsCancellationRequested)
            return;
        node.SetLoading(false);
        node.SetRead(read.Names.Select(name => new FolderNode(System.IO.Path.Join(node.Path, name), name)),
            read.Failure is { } failure ? $"Couldn’t read every folder here: {failure.Message}" : null);
    }

    /// <summary>
    /// Shows the root and opens the folders on the way to <paramref name="folder"/>. A folder on the way that the read
    /// leaves out, such as a hidden one, is added, because the panel shows it.
    /// </summary>
    /// <returns>The node of the folder; the node reached so far once the tree is closed.</returns>
    internal async Task<FolderNode> ExpandToAsync(string folder)
    {
        if (Shown.Count == 0)
            Shown.Add(Root);
        var node = Root;
        var below = System.IO.Path.GetRelativePath(root, folder);
        string[] names = below == "." ? [] : below.Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (var name in names)
        {
            await LoadAsync(node);
            if (_stop.IsCancellationRequested)
                return node;
            node.IsExpanded = true;
            node = node.Children.FirstOrDefault(child => string.Equals(child.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? node.Add(name);
        }
        return node;
    }

    /// <summary>
    /// Narrows the tree to the folders whose names contain <paramref name="text"/>: all of them from the index when it
    /// covers the drive, and otherwise only the folders read so far, which the status line says.
    /// </summary>
    internal async Task FilterAsync(string text)
    {
        var previous = _filter;
        _filter = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var token = _filter.Token;
        previous?.Cancel();
        previous?.Dispose();
        text = text.Trim();
        if (text.Length == 0)
        {
            Show([Root], null, null);
            return;
        }

        FolderMatches? matches;
        try
        {
            await Task.Delay(TypingDelay, token);
            matches = await folders.FindFoldersAsync(root, text, includeHidden, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        if (token.IsCancellationRequested)
            return;

        if (matches is null)
        {
            var paths = new List<string>();
            CollectRead(Root, text, paths);
            ShowMatches(paths, paths.Count == 0
                ? $"No folder opened so far has “{text}” in its name. Without the index, the filter looks only there."
                : "Without the index, the filter looks only in the folders opened so far.");
            return;
        }
        ShowMatches(matches.Paths, matches.Paths.Count == 0 ? $"No folder name contains “{text}”."
            : matches.Total > (ulong)matches.Paths.Count
                ? $"Showing {matches.Paths.Count:N0} of {matches.Total:N0} folders. Type more to narrow them." : null);
    }

    private static void CollectRead(FolderNode node, string text, List<string> paths)
    {
        foreach (var child in node.Children)
        {
            if (child.Name.Contains(text, StringComparison.OrdinalIgnoreCase))
                paths.Add(child.Path);
            CollectRead(child, text, paths);
        }
    }

    /// <summary>Builds a tree of the matches and the folders on the way to them, all open, so each match shows in its place.</summary>
    private void ShowMatches(IReadOnlyList<string> paths, string? status)
    {
        var top = new FolderNode(root, root, isRoot: true) { IsExpanded = true };
        var nodes = new Dictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase) { [string.Empty] = top };
        FolderNode? first = null;
        foreach (var path in paths)
        {
            var below = System.IO.Path.GetRelativePath(root, path);
            if (below == "." || System.IO.Path.IsPathFullyQualified(below) || below.StartsWith("..", StringComparison.Ordinal))
                continue;
            var parent = top;
            var key = string.Empty;
            foreach (var name in below.Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                key = System.IO.Path.Join(key, name);
                if (!nodes.TryGetValue(key, out var node))
                {
                    node = new FolderNode(System.IO.Path.Join(root, key), name) { IsExpanded = true };
                    nodes[key] = node;
                    parent.Children.Add(node);
                }
                parent = node;
            }
            first ??= parent;
        }
        foreach (var node in nodes.Values)
            node.SetRead([], reason: null);
        Show([top], first, status);
    }

    private void Show(IReadOnlyList<FolderNode> top, FolderNode? first, string? status)
    {
        Shown.Clear();
        foreach (var node in top)
            Shown.Add(node);
        FirstMatch = first;
        Status = status;
        PropertyChanged?.Invoke(this, new(nameof(FirstMatch)));
        PropertyChanged?.Invoke(this, new(nameof(Status)));
    }
}
