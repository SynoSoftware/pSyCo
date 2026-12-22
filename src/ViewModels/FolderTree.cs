using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Services;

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

    /// <summary>The subfolders in name order. A change puts a new list here, because the tree's table reads the list on a worker.</summary>
    public IReadOnlyList<FolderNode> Children { get; private set; } = [];

    /// <summary>True until the subfolders are read, so the tree offers to expand the folder.</summary>
    public bool HasUnreadChildren { get; private set; } = true;
    public bool IsLoading { get; private set; }

    // Windows' message about the read of the subfolders; null when they were read.
    private string? _failure;

    /// <summary>Why the folder's subfolders could not be read, or could be read only in part; null when they were read.</summary>
    public string? Reason => _failure is null ? null : Strings.Format("folder_tree", "unreadable", _failure);

    /// <summary>The accessible name of the folder's progress ring.</summary>
    public string LoadingName => Strings.Get("folder_tree", "reading");

    public bool IsExpanded { get; internal set; }

    /// <summary>The name that a screen reader gives the folder's row.</summary>
    public override string ToString() => Name;

    /// <summary>The read of the subfolders, started once; null while it has not started.</summary>
    internal Task? Reading { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetLoading(bool loading)
    {
        IsLoading = loading;
        PropertyChanged?.Invoke(this, new(nameof(IsLoading)));
    }

    /// <param name="failure">Windows' message about the read; null when it read every subfolder.</param>
    internal void SetRead(IReadOnlyList<FolderNode> children, string? failure)
    {
        Children = children;
        _failure = failure;
        HasUnreadChildren = false;
        Reading ??= Task.CompletedTask;
        PropertyChanged?.Invoke(this, new(nameof(Reason)));
    }

    /// <summary>Raises the text this node and the nodes below it show, after a change of language.</summary>
    internal void RefreshText()
    {
        PropertyChanged?.Invoke(this, new(nameof(Reason)));
        PropertyChanged?.Invoke(this, new(nameof(LoadingName)));
        foreach (var child in Children)
            child.RefreshText();
    }

    /// <summary>Makes the subfolders match <paramref name="names"/>. A subfolder that stays keeps its node, so it stays open.</summary>
    /// <returns>Whether a subfolder came or went.</returns>
    internal bool SetNames(IEnumerable<string> names)
    {
        var known = Children.ToDictionary(static child => child.Name, StringComparer.Ordinal);
        FolderNode[] next = [.. names.Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase)
            .Select(name => known.GetValueOrDefault(name) ?? new FolderNode(System.IO.Path.Join(Path, name), name))];
        if (next.SequenceEqual(Children))
            return false;
        Children = next;
        return true;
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
    internal IReadOnlyList<FolderNode> Shown { get; private set; } = [];

    /// <summary>A folder got other subfolders, or the tree itself opened it.</summary>
    internal event Action<FolderNode>? Changed;

    /// <summary>The first folder the filter found, for the tree to select; null without a filter or a match.</summary>
    internal FolderNode? FirstMatch { get; private set; }

    private FilterResult? _result;

    /// <summary>One short line about the filter's result; null when there is nothing to say.</summary>
    internal string? Status => _result switch
    {
        FilterResult.Unindexed { Found: false } none => Strings.Format("folder_tree", "unindexed_none", none.Text),
        FilterResult.Unindexed => Strings.Get("folder_tree", "unindexed"),
        FilterResult.NoMatch none => Strings.Format("folder_tree", "no_match", none.Text),
        FilterResult.Partial partial => Strings.Format("folder_tree", "partial", partial.Shown, partial.Total),
        _ => null
    };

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
        node.SetRead([.. read.Names.Select(name => new FolderNode(System.IO.Path.Join(node.Path, name), name))],
            read.Failure?.Message);
        Changed?.Invoke(node);
    }

    /// <summary>The person opened or closed the folder. Opening it reads its subfolders.</summary>
    internal void SetExpanded(FolderNode node, bool expanded)
    {
        node.IsExpanded = expanded;
        if (expanded)
            _ = Work.ObserveAsync(LoadAsync(node));
    }

    internal void Open(FolderNode node)
    {
        SetExpanded(node, true);
        Changed?.Invoke(node);
    }

    /// <summary>
    /// Makes the subfolders read before match <paramref name="names"/>, which the caller already holds, such as the
    /// listing of a panel that shows this folder. A folder whose subfolders were not read yet reads them when it opens.
    /// </summary>
    internal void Update(FolderNode node, IEnumerable<string> names)
    {
        if (!node.HasUnreadChildren && node.SetNames(names))
            Changed?.Invoke(node);
    }

    /// <summary>
    /// Reads the subfolders of a node read before again, so the folders an operation created or removed there show. A
    /// node not read yet reads them when it opens.
    /// </summary>
    /// <param name="gone">Names the disk no longer holds, which the node leaves out even when the read lists them.</param>
    internal async Task RefreshAsync(FolderNode node, IReadOnlySet<string> gone)
    {
        if (node.HasUnreadChildren)
            return;
        Subfolders read;
        try
        {
            read = await folders.ReadSubfoldersAsync(node.Path, includeHidden, _stop.Token);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            return;
        }
        // A read that stopped early lists only part of the subfolders, so the node keeps the ones it shows.
        if (!_stop.IsCancellationRequested && read.Failure is null)
            Update(node, read.Names.Where(name => !gone.Contains(name)));
    }

    /// <summary>The node of <paramref name="folder"/> when the tree has read the folders on the way to it; null otherwise. It reads nothing.</summary>
    internal FolderNode? Find(string folder)
    {
        var below = System.IO.Path.GetRelativePath(root, folder);
        if (System.IO.Path.IsPathFullyQualified(below) || below.StartsWith("..", StringComparison.Ordinal))
            return null;
        string[] names = below == "." ? [] : below.Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        FolderNode? node = Root;
        foreach (var name in names)
            node = node is null ? null : ChildOf(node, name);
        return node;
    }

    private static FolderNode? ChildOf(FolderNode node, string name) =>
        node.Children.FirstOrDefault(child => string.Equals(child.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Shows the root and opens the folders on the way to <paramref name="folder"/>. A folder on the way that the read
    /// leaves out, such as a hidden one, is added, because the panel shows it.
    /// </summary>
    /// <returns>The node of the folder; the node reached so far once the tree is closed.</returns>
    internal async Task<FolderNode> ExpandToAsync(string folder)
    {
        if (Shown.Count == 0)
            Show([Root], null, null);
        var node = Root;
        var below = System.IO.Path.GetRelativePath(root, folder);
        string[] names = below == "." ? [] : below.Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (var name in names)
        {
            await LoadAsync(node);
            if (_stop.IsCancellationRequested)
                return node;
            if (ChildOf(node, name) is null)
                node.SetNames([.. node.Children.Select(static child => child.Name), name]);
            Open(node);
            node = ChildOf(node, name)!;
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
        if (previous is not null)
        {
            await previous.CancelAsync();
            previous.Dispose();
            // The person typed again, or the tree closed.
            if (token.IsCancellationRequested)
                return;
        }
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
            ShowMatches(paths, new FilterResult.Unindexed(text, Found: paths.Count > 0));
            return;
        }
        ShowMatches(matches.Paths, matches.Paths.Count == 0 ? new FilterResult.NoMatch(text)
            : matches.Total > (ulong)matches.Paths.Count ? new FilterResult.Partial(matches.Paths.Count, matches.Total) : null);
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
    private void ShowMatches(IReadOnlyList<string> paths, FilterResult? result)
    {
        var top = new FolderNode(root, root, isRoot: true) { IsExpanded = true };
        var nodes = new Dictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase) { [string.Empty] = top };
        var children = new Dictionary<FolderNode, List<FolderNode>> { [top] = [] };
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
                    children[node] = [];
                    children[parent].Add(node);
                }
                parent = node;
            }
            first ??= parent;
        }
        foreach (var (node, below) in children)
            node.SetRead(below, failure: null);
        Show([top], first, result);
    }

    private void Show(IReadOnlyList<FolderNode> top, FolderNode? first, FilterResult? result)
    {
        Shown = top;
        FirstMatch = first;
        _result = result;
        PropertyChanged?.Invoke(this, new(nameof(Shown)));
        PropertyChanged?.Invoke(this, new(nameof(FirstMatch)));
        PropertyChanged?.Invoke(this, new(nameof(Status)));
    }

    /// <summary>Raises the text the tree shows, after a change of language; nothing is read again.</summary>
    internal void RefreshText()
    {
        foreach (var node in Shown)
            node.RefreshText();
        PropertyChanged?.Invoke(this, new(nameof(Status)));
    }

    /// <summary>What the filter found, which the status line words.</summary>
    private abstract record FilterResult
    {
        /// <summary>Without the index, the filter looked only in the folders opened so far; <paramref name="Found"/> when it found any.</summary>
        internal sealed record Unindexed(string Text, bool Found) : FilterResult;

        internal sealed record NoMatch(string Text) : FilterResult;

        /// <summary>The index found more folders than the tree shows.</summary>
        internal sealed record Partial(int Shown, ulong Total) : FilterResult;
    }
}
