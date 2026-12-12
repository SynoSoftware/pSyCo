using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>One entry of the favorites editor's tree, as the person edits it.</summary>
public sealed class FavoriteItem : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs TitleChanged = new(nameof(Title));
    private static readonly PropertyChangedEventArgs FolderChanged = new(nameof(Folder));
    private static readonly PropertyChangedEventArgs ExpandedChanged = new(nameof(IsExpanded));

    internal FavoriteItem(FavoriteKind kind, string title = "", string folder = "")
    {
        Kind = kind;
        Title = title;
        Folder = folder;
    }

    internal FavoriteKind Kind { get; }
    public bool IsGroup => Kind == FavoriteKind.Group;
    public bool IsSeparator => Kind == FavoriteKind.Separator;
    public string Title { get; private set; }

    /// <summary>The folder a favorite opens; empty for a group or a separator.</summary>
    public string Folder { get; private set; }

    /// <summary>A group's entries; always empty for the other kinds.</summary>
    public ObservableCollection<FavoriteItem> Children { get; } = [];

    public bool IsExpanded
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            PropertyChanged?.Invoke(this, ExpandedChanged);
        }
    }

    internal FavoriteItem? Parent { get; set; }

    /// <summary>Whether Save can keep the entry: a favorite and a group need a title, and a favorite a full path.</summary>
    internal bool IsComplete => Kind switch
    {
        FavoriteKind.Favorite => Title.Length > 0 && Path.IsPathFullyQualified(Folder),
        FavoriteKind.Group => Title.Length > 0,
        _ => true
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetTitle(string title)
    {
        if (Title == title)
            return;
        Title = title;
        PropertyChanged?.Invoke(this, TitleChanged);
    }

    internal void SetFolder(string folder)
    {
        if (Folder == folder)
            return;
        Folder = folder;
        PropertyChanged?.Invoke(this, FolderChanged);
    }
}

/// <summary>
/// The favorites as the edit dialog changes them. Every edit keeps <see cref="FavoriteTree"/>'s limits, and
/// <see cref="ToTree"/> gives the result that Save keeps as one change; Cancel drops the draft.
/// </summary>
internal sealed class FavoritesDraft
{
    internal FavoritesDraft(ImmutableArray<FavoriteNode> favorites)
    {
        foreach (var node in favorites)
            Insert(Items, Items.Count, ItemFor(node), parent: null);
    }

    /// <summary>The top level, in its order.</summary>
    internal ObservableCollection<FavoriteItem> Items { get; } = [];

    /// <summary>An entry, its title or its folder changed, or entries moved.</summary>
    internal event Action? Changed;

    internal int Count => CountOf(Items);

    /// <summary>The first entry Save cannot keep yet, in menu order; null when every entry is complete.</summary>
    internal FavoriteItem? Incomplete => FirstIncomplete(Items);

    internal bool CanAdd => Count < FavoriteTree.NodeLimit;

    /// <summary>Whether a group can stand after <paramref name="after"/>, the selected entry, or at the end of the top level.</summary>
    internal bool CanAddGroup(FavoriteItem? after) => CanAdd && Depth(after?.Parent) < FavoriteTree.DepthLimit;

    /// <summary>Adds an entry after <paramref name="after"/> in its group, or at the end of the top level when nothing is selected.</summary>
    /// <returns>The new entry; null when the limits refuse it.</returns>
    internal FavoriteItem? Add(FavoriteKind kind, FavoriteItem? after, string title = "", string folder = "")
    {
        if (kind == FavoriteKind.Group ? !CanAddGroup(after) : !CanAdd)
            return null;
        var item = new FavoriteItem(kind, title, folder);
        var siblings = SiblingsOf(after);
        Insert(siblings, after is null ? siblings.Count : siblings.IndexOf(after) + 1, item, after?.Parent);
        Changed?.Invoke();
        return item;
    }

    /// <summary>Gives the entry the title the person typed, without the spaces at its ends.</summary>
    internal void Rename(FavoriteItem item, string text)
    {
        item.SetTitle(text.Trim());
        Changed?.Invoke();
    }

    /// <summary>
    /// Gives a favorite the folder the person typed, without the spaces and quotes around it. A title that was the old
    /// folder's name follows the new folder.
    /// </summary>
    internal void ChangeFolder(FavoriteItem item, string text)
    {
        var folder = text.Trim().Trim('"');
        if (item.Title == FavoriteTree.TitleFor(item.Folder))
            item.SetTitle(FavoriteTree.TitleFor(folder));
        item.SetFolder(folder);
        Changed?.Invoke();
    }

    /// <summary>Removes the entry, with a group's entries.</summary>
    /// <returns>The entry to select next: the one after it, else the one before it, else its group.</returns>
    internal FavoriteItem? Delete(FavoriteItem item)
    {
        var parent = item.Parent;
        var siblings = SiblingsOf(item);
        var index = siblings.IndexOf(item);
        siblings.RemoveAt(index);
        item.Parent = null;
        Changed?.Invoke();
        return index < siblings.Count ? siblings[index] : index > 0 ? siblings[index - 1] : parent;
    }

    internal bool CanMoveUp(FavoriteItem item) => SiblingsOf(item).IndexOf(item) > 0;

    internal bool CanMoveDown(FavoriteItem item) => SiblingsOf(item) is var siblings && siblings.IndexOf(item) < siblings.Count - 1;

    internal void MoveUp(FavoriteItem item) => Step(item, -1);

    internal void MoveDown(FavoriteItem item) => Step(item, 1);

    /// <summary>Whether the entry can go into the group just above it, with its own groups inside the depth limit.</summary>
    internal bool CanMoveIn(FavoriteItem item) =>
        GroupAbove(item) is { } group && Depth(group) + GroupHeight(item) <= FavoriteTree.DepthLimit;

    /// <summary>Puts the entry at the end of the group just above it, and opens that group so the entry stays in sight.</summary>
    internal void MoveIn(FavoriteItem item)
    {
        if (!CanMoveIn(item) || GroupAbove(item) is not { } group)
            return;
        SiblingsOf(item).Remove(item);
        Insert(group.Children, group.Children.Count, item, group);
        group.IsExpanded = true;
        Changed?.Invoke();
    }

    internal static bool CanMoveOut(FavoriteItem item) => item.Parent is not null;

    /// <summary>Puts the entry just after the group it is in.</summary>
    internal void MoveOut(FavoriteItem item)
    {
        if (item.Parent is not { } group)
            return;
        group.Children.Remove(item);
        var siblings = SiblingsOf(group);
        Insert(siblings, siblings.IndexOf(group) + 1, item, group.Parent);
        Changed?.Invoke();
    }

    /// <summary>The favorites as Save keeps them.</summary>
    internal ImmutableArray<FavoriteNode> ToTree() => NodesOf(Items);

    private static ImmutableArray<FavoriteNode> NodesOf(IEnumerable<FavoriteItem> items) =>
    [
        .. items.Select<FavoriteItem, FavoriteNode>(item => item.Kind switch
        {
            FavoriteKind.Favorite => new Favorite(item.Title, item.Folder),
            FavoriteKind.Group => new FavoriteGroup(item.Title, NodesOf(item.Children)),
            _ => new FavoriteSeparator()
        })
    ];

    private static FavoriteItem ItemFor(FavoriteNode node)
    {
        switch (node)
        {
            case Favorite favorite:
                return new FavoriteItem(FavoriteKind.Favorite, favorite.Title, favorite.Folder);
            case FavoriteGroup group:
                var item = new FavoriteItem(FavoriteKind.Group, group.Title);
                foreach (var child in group.Children)
                    Insert(item.Children, item.Children.Count, ItemFor(child), item);
                return item;
            default:
                return new FavoriteItem(FavoriteKind.Separator);
        }
    }

    private static void Insert(ObservableCollection<FavoriteItem> siblings, int index, FavoriteItem item, FavoriteItem? parent)
    {
        item.Parent = parent;
        siblings.Insert(index, item);
    }

    private void Step(FavoriteItem item, int step)
    {
        var siblings = SiblingsOf(item);
        var index = siblings.IndexOf(item);
        if (index + step < 0 || index + step >= siblings.Count)
            return;
        siblings.RemoveAt(index);
        siblings.Insert(index + step, item);
        Changed?.Invoke();
    }

    private ObservableCollection<FavoriteItem> SiblingsOf(FavoriteItem? item) => item?.Parent?.Children ?? Items;

    private FavoriteItem? GroupAbove(FavoriteItem item)
    {
        var siblings = SiblingsOf(item);
        var index = siblings.IndexOf(item);
        return index > 0 && siblings[index - 1] is { IsGroup: true } group ? group : null;
    }

    /// <summary>How many groups hold the entries of <paramref name="group"/>: 0 for the top level.</summary>
    private static int Depth(FavoriteItem? group)
    {
        var depth = 0;
        for (var level = group; level is not null; level = level.Parent)
            depth++;
        return depth;
    }

    /// <summary>How many groups stand inside one another in the entry, itself included: 0 for a favorite or a separator.</summary>
    private static int GroupHeight(FavoriteItem item) =>
        item.IsGroup ? 1 + item.Children.Select(GroupHeight).DefaultIfEmpty(0).Max() : 0;

    private static int CountOf(IEnumerable<FavoriteItem> items) => items.Sum(item => 1 + CountOf(item.Children));

    private static FavoriteItem? FirstIncomplete(IEnumerable<FavoriteItem> items)
    {
        foreach (var item in items)
        {
            if (!item.IsComplete)
                return item;
            if (FirstIncomplete(item.Children) is { } inner)
                return inner;
        }
        return null;
    }
}
