using System.Collections.Immutable;
using System.Globalization;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>What the title bar search can do with the person's text: run a command, open a folder or search for files.</summary>
public abstract record TitleSearchChoice
{
    private protected TitleSearchChoice()
    {
    }

    internal sealed record Run(Command Command, bool IsAvailable) : TitleSearchChoice;

    internal sealed record OpenFolder(string Path) : TitleSearchChoice;

    internal sealed record SearchFiles(string Text) : TitleSearchChoice;
}

/// <summary>The choices the title bar search shows for a text. A part with nothing to show is empty.</summary>
internal sealed record TitleSearchAnswer(ImmutableArray<TitleSearchChoice.Run> Commands,
    ImmutableArray<TitleSearchChoice.OpenFolder> Folders, TitleSearchChoice.SearchFiles? Files);

/// <summary>
/// The title bar search: it finds every command of the window by its caption, and the folders the person used, and
/// hands a text to the Search page. Without a text it offers what was used last.
/// </summary>
internal sealed class TitleSearch(CommandTable commands, Commander commander, ImmutableArray<CommandId> recent)
{
    internal const int RecentLimit = 4;
    private const int CommandLimit = 6;
    private const int FolderLimit = 3;

    /// <summary>The commands last chosen here, newest first.</summary>
    internal ImmutableArray<CommandId> Recent { get; private set; } = recent;

    internal void Remember(CommandId command)
    {
        var next = Recent.Remove(command).Insert(0, command);
        Recent = next.Length > RecentLimit ? next.RemoveRange(RecentLimit, next.Length - RecentLimit) : next;
    }

    /// <param name="target">The folder of the folder tree that has the keyboard; null for the active panel.</param>
    internal TitleSearchAnswer Find(string text, CommandTarget? target)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
            return new([.. Recent.Select(id => commands.All.FirstOrDefault(command => command.Id == id)).OfType<Command>().Select(Choice)],
                [.. UsedFolders().Take(RecentLimit).Select(static path => new TitleSearchChoice.OpenFolder(path))], null);

        var typed = text.Trim();
        // A command that cannot run now still shows, after the others, so the person learns that it exists.
        var found = commands.All.Where(static command => command.Id != CommandId.TitleSearch)
            .Select(command => (Command: command, Rank: Rank(Strings.Caption(command.Id), typed, words)))
            .Where(static match => match.Rank is not null)
            .Select(match => (Choice: Choice(match.Command), match.Rank))
            .OrderBy(static match => !match.Choice.IsAvailable).ThenBy(static match => match.Rank)
            .ThenBy(match => Strings.Caption(match.Choice.Command.Id).Length)
            .Take(CommandLimit).Select(static match => match.Choice);

        IEnumerable<string> folders = UsedFolders().Concat(FavoriteFolders(commander.Favorites))
            .Where(path => words.All(word => Position(path, word) >= 0))
            .OrderBy(path => Position(FavoriteTree.TitleFor(path), typed) < 0);
        if (Path.IsPathFullyQualified(typed))
            folders = folders.Prepend(typed);
        var paths = folders.DistinctBy(Path.TrimEndingDirectorySeparator, StringComparer.OrdinalIgnoreCase).Take(FolderLimit);
        return new([.. found], [.. paths.Select(static path => new TitleSearchChoice.OpenFolder(path))], new(typed));

        TitleSearchChoice.Run Choice(Command command) => new(command, command.CanExecute(target));
    }

    /// <returns>0 for a caption that starts with the text, 1 when each word starts a word of it, 2 when it holds them; null for no match.</returns>
    private static int? Rank(string caption, string typed, string[] words)
    {
        if (!words.All(word => Position(caption, word) >= 0))
            return null;
        return Position(caption, typed) == 0 ? 0 : words.All(word => Position(" " + caption, " " + word) >= 0) ? 1 : 2;
    }

    // "arbol" finds "Árbol".
    private static int Position(string text, string part) => CultureInfo.CurrentCulture.CompareInfo.IndexOf(text, part,
        CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace);

    /// <summary>The recent folders of the active panel, then of the other, without the folder the active panel shows.</summary>
    private IEnumerable<string> UsedFolders() => commander.ActiveTab.Recent.Concat(commander.OtherTab.Recent)
        .Where(path => !FavoriteTree.IsSameFolder(path, commander.ActiveTab.Path)).Distinct(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> FavoriteFolders(ImmutableArray<FavoriteNode> nodes) => nodes.SelectMany(static node => node switch
    {
        Favorite favorite => [favorite.Folder],
        FavoriteGroup group => FavoriteFolders(group.Children),
        _ => Enumerable.Empty<string>()
    });
}
