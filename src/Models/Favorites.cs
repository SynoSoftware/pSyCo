using System.Collections.Immutable;

namespace Syno.SyCo.Models;

/// <summary>
/// One entry of the favorites, Total Commander's folder hotlist: a <see cref="Favorite"/>, a <see cref="FavoriteGroup"/>
/// or a <see cref="FavoriteSeparator"/>. No other kind exists.
/// </summary>
public abstract record FavoriteNode
{
    private protected FavoriteNode()
    {
    }
}

/// <summary>A folder the favorites menu opens, under the title the person gave it.</summary>
public sealed record Favorite(string Title, string Folder) : FavoriteNode;

/// <summary>A submenu of the favorites menu.</summary>
public sealed record FavoriteGroup(string Title, ImmutableArray<FavoriteNode> Children) : FavoriteNode
{
    // Two groups are equal when their titles and children are, as the other favorites compare by value.
    public bool Equals(FavoriteGroup? other) =>
        other is not null && Title == other.Title && Children.SequenceEqual(other.Children);

    public override int GetHashCode() => HashCode.Combine(Title, Children.Length);
}

/// <summary>A line between entries of the favorites menu.</summary>
public sealed record FavoriteSeparator : FavoriteNode;

/// <summary>The rules every favorites tree keeps, wherever it comes from: its limits and the current folder's entry.</summary>
internal static class FavoriteTree
{
    /// <summary>The most entries the tree holds, groups and separators included, so the menu opens at once.</summary>
    internal const int NodeLimit = 500;

    /// <summary>The most groups inside one another, so a submenu stays reachable.</summary>
    internal const int DepthLimit = 8;

    internal const int TitleLimit = 256;

    /// <returns>The last part of <paramref name="folder"/>, or the whole path of a drive's root.</returns>
    internal static string TitleFor(string folder) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder;

    internal static bool IsSameFolder(string first, string second) => string.Equals(
        Path.TrimEndingDirectorySeparator(first), Path.TrimEndingDirectorySeparator(second), StringComparison.OrdinalIgnoreCase);

    internal static int Count(ImmutableArray<FavoriteNode> nodes)
    {
        var count = nodes.Length;
        foreach (var node in nodes)
        {
            if (node is FavoriteGroup group)
                count += Count(group.Children);
        }
        return count;
    }

    /// <summary>Whether a favorite in any group opens <paramref name="folder"/>.</summary>
    internal static bool Contains(ImmutableArray<FavoriteNode> nodes, string folder) => nodes.Any(node => node switch
    {
        Favorite favorite => IsSameFolder(favorite.Folder, folder),
        FavoriteGroup group => Contains(group.Children, folder),
        _ => false
    });

    /// <summary>
    /// "Add current folder" and "Remove current folder" of the favorites menu. A folder no favorite opens is added at
    /// the end of the top level, titled with its name, unless the tree is full. Otherwise every favorite that opens it is
    /// removed, in any group, so the folder is no longer a favorite; the groups stay.
    /// </summary>
    internal static ImmutableArray<FavoriteNode> Toggle(ImmutableArray<FavoriteNode> nodes, string folder)
    {
        if (Contains(nodes, folder))
            return Without(nodes, folder);
        return Count(nodes) < NodeLimit ? nodes.Add(new Favorite(TitleFor(folder), folder)) : nodes;
    }

    private static ImmutableArray<FavoriteNode> Without(ImmutableArray<FavoriteNode> nodes, string folder)
    {
        var kept = ImmutableArray.CreateBuilder<FavoriteNode>(nodes.Length);
        foreach (var node in nodes)
        {
            if (node is Favorite favorite && IsSameFolder(favorite.Folder, folder))
                continue;
            kept.Add(node is FavoriteGroup group ? group with { Children = Without(group.Children, folder) } : node);
        }
        return kept.ToImmutable();
    }
}
