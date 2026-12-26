using System.Collections.Immutable;
using Syno.Index;

namespace Syno.SyCo.Models;

/// <summary>What a start of pSyCo asks the main window to do.</summary>
internal abstract record StartAction
{
    private StartAction() { }

    /// <summary>Shows Search. <paramref name="Text"/> null keeps the typed text and only sets the Location
    /// filter. Each null option keeps the current match option or order.</summary>
    internal sealed record Search(string? Text, string? Location = null, QueryMatch? Match = null, bool? MatchCase = null,
        bool? MatchPath = null, SearchSortKey? SortKey = null, bool? Descending = null) : StartAction;
    internal sealed record Reveal(string Path) : StartAction;
    internal sealed record Open(string Path) : StartAction;
    internal sealed record Compare(string Left, string Right) : StartAction;

    /// <summary>Frees items as administrator for another pSyCo process, without a window.</summary>
    internal sealed record Unlock(string File, string Key) : StartAction;

    /// <summary>Does the files of a retry as administrator, for the pSyCo window that started this process.</summary>
    internal sealed record Retry(string Key) : StartAction;
}

/// <summary>Why a start of pSyCo did not use an argument, or part of what it asked.</summary>
internal abstract record StartProblem
{
    private StartProblem() { }

    /// <summary>A second --data-dir, whose folder was not used.</summary>
    internal sealed record DataFolderTwice(string Folder) : StartProblem;

    /// <summary>An argument that starts with a dash and is no option of pSyCo.</summary>
    internal sealed record UnknownOption(string Option) : StartProblem;

    /// <summary>--location beside an action that is not --search; the action is named by its option.</summary>
    internal sealed record LocationUnused(string? Action) : StartProblem;

    /// <summary>A match or sort option without --search.</summary>
    internal sealed record NeedsSearch(string Option) : StartProblem;

    /// <summary>A value that is not one of the option's choices.</summary>
    internal sealed record UnknownChoice(string Option, string Value, ImmutableArray<string> Choices) : StartProblem;

    /// <summary>An option that the command line ends before all of its values.</summary>
    internal sealed record MissingValues(string Option, int Count) : StartProblem;

    /// <summary>A second action, which was not used because the action of an earlier option came first.</summary>
    internal sealed record SecondAction(string Option, string? Action) : StartProblem;

    /// <summary>A path that holds a quote, as cmd leaves one after a last backslash.</summary>
    internal sealed record QuotedPath(string Value) : StartProblem;

    internal sealed record NotAPath(string Value) : StartProblem;

    /// <summary>The data folder could not be locked; the detail is Windows' message.</summary>
    internal sealed record DataFolderUnlocked(string Folder, string Detail) : StartProblem;
}

/// <summary>
/// A command line of pSyCo. Each argument it cannot use becomes one of <see cref="Problems"/>, and the arguments it
/// can use still apply.
/// </summary>
internal sealed record StartRequest(string? DataFolder, StartAction? Action, ImmutableArray<StartProblem> Problems)
{
    /// <summary>
    /// The request asked for a new window. pSyCo has one main window per data folder, so the folder or entry it
    /// opens shows in a new tab of the active side instead, as Total Commander's /T does.
    /// </summary>
    internal bool InNewTab { get; init; }

    /// <summary>The argument of the start that Windows makes at sign-in.</summary>
    internal const string SignInArgument = "--sign-in";

    /// <summary>The argument that pSyCo starts itself with as administrator; the file of orders and its key follow.</summary>
    internal const string UnlockArgument = "--unlock";

    /// <summary>As <see cref="UnlockArgument"/>, for files that Windows denied; the key follows.</summary>
    internal const string RetryArgument = "--retry-as-administrator";

    /// <summary>Windows started pSyCo at sign-in, so nobody waits for its window.</summary>
    internal bool IsSignIn { get; init; }

    // gozler-ui's spellings of the --search options' values.
    private static readonly (string, QueryMatch)[] MatchModes =
    [
        ("start-of-words", QueryMatch.WordStart), ("start-of-name", QueryMatch.NameStart), ("anywhere", QueryMatch.Anywhere),
        ("whole-words", QueryMatch.WholeWords), ("regex", QueryMatch.Regex)
    ];

    private static readonly (string, bool)[] Switches = [("on", true), ("off", false)];

    private static readonly (string, SearchSortKey)[] SortKeys =
    [
        ("name", SearchSortKey.Name), ("path", SearchSortKey.Path), ("extension", SearchSortKey.Extension),
        ("size", SearchSortKey.Size), ("date-modified", SearchSortKey.DateModified), ("date-created", SearchSortKey.DateCreated)
    ];

    private static readonly (string, bool)[] Directions = [("ascending", false), ("descending", true)];

    /// <param name="arguments">The arguments after the program's own path, as Windows split them.</param>
    /// <param name="currentDirectory">The folder that relative paths are relative to.</param>
    internal static StartRequest Parse(IReadOnlyList<string> arguments, string currentDirectory)
    {
        string? dataFolder = null;
        StartAction? action = null;
        string? actionOption = null;
        var inNewTab = false;
        var isSignIn = false;
        string? location = null;
        var searchOptions = new StartAction.Search(null);
        HashSet<string> searchOptionNames = [];
        var problems = ImmutableArray.CreateBuilder<StartProblem>();
        var at = 0;
        while (at < arguments.Count)
        {
            var option = arguments[at++];
            switch (option)
            {
                case "--new-window":
                    inNewTab = true;
                    break;
                case SignInArgument:
                    isSignIn = true;
                    break;
                case "--data-dir":
                    if (Values(option, 1) is [var folder] && FullPath(folder) is { } fullFolder)
                    {
                        if (dataFolder is null)
                            dataFolder = fullFolder;
                        else
                            problems.Add(new StartProblem.DataFolderTwice(folder));
                    }
                    break;
                case "--search":
                    if (Values(option, 1) is [var text])
                        Take(option, new StartAction.Search(text));
                    break;
                case "--location":
                    if (Values(option, 1) is [var located] && FullPath(located) is { } locationPath)
                        location = locationPath;
                    break;
                case "--match-mode":
                    if (Choice(option, MatchModes) is { } match)
                        searchOptions = searchOptions with { Match = match };
                    break;
                case "--match-case":
                    if (Choice(option, Switches) is { } matchCase)
                        searchOptions = searchOptions with { MatchCase = matchCase };
                    break;
                case "--match-path":
                    if (Choice(option, Switches) is { } matchPath)
                        searchOptions = searchOptions with { MatchPath = matchPath };
                    break;
                case "--sort":
                    if (Choice(option, SortKeys) is { } key)
                        searchOptions = searchOptions with { SortKey = key };
                    break;
                case "--sort-direction":
                    if (Choice(option, Directions) is { } descending)
                        searchOptions = searchOptions with { Descending = descending };
                    break;
                case "--reveal":
                    if (Values(option, 1) is [var revealed] && FullPath(revealed) is { } revealPath)
                        Take(option, new StartAction.Reveal(revealPath));
                    break;
                case "--open":
                    if (Values(option, 1) is [var opened] && FullPath(opened) is { } openPath)
                        Take(option, new StartAction.Open(openPath));
                    break;
                case "--compare":
                    if (Values(option, 2) is [var left, var right] && FullPath(left) is { } leftPath && FullPath(right) is { } rightPath)
                        Take(option, new StartAction.Compare(leftPath, rightPath));
                    break;
                case UnlockArgument:
                    if (Values(option, 2) is [var orders, var orderKey] && FullPath(orders) is { } ordersPath)
                        Take(option, new StartAction.Unlock(ordersPath, orderKey));
                    break;
                case RetryArgument:
                    if (Values(option, 1) is [var retryKey])
                        Take(option, new StartAction.Retry(retryKey));
                    break;
                case ['-', _, ..]:
                    problems.Add(new StartProblem.UnknownOption(option));
                    break;
                default:
                    if (FullPath(option) is { } path)
                        Take(option, new StartAction.Open(path));
                    break;
            }
        }
        // As in gozler-ui, --location alone shows Search in that folder; the match and sort options need --search.
        if (action is StartAction.Search search)
            action = searchOptions with { Text = search.Text, Location = location };
        else
        {
            if (location is not null && action is null)
                action = new StartAction.Search(null, location);
            else if (location is not null)
                problems.Add(new StartProblem.LocationUnused(actionOption));
            foreach (var searchOption in searchOptionNames)
                problems.Add(new StartProblem.NeedsSearch(searchOption));
        }
        return new(dataFolder, action, problems.ToImmutable()) { InNewTab = inNewTab, IsSignIn = isSignIn };

        // The value that follows an option, when it is one of the option's choices.
        T? Choice<T>(string option, (string Name, T Value)[] choices) where T : struct
        {
            if (Values(option, 1) is not [var value])
                return null;
            foreach (var (name, chosen) in choices)
            {
                if (string.Equals(name, value, StringComparison.OrdinalIgnoreCase))
                {
                    searchOptionNames.Add(option);
                    return chosen;
                }
            }
            problems.Add(new StartProblem.UnknownChoice(option, value, [.. choices.Select(choice => choice.Name)]));
            return null;
        }

        // Takes the values that follow an option, also when fewer arrived than it needs.
        string[]? Values(string option, int count)
        {
            var values = arguments.Skip(at).Take(count).ToArray();
            at += values.Length;
            if (values.Length == count)
                return values;
            problems.Add(new StartProblem.MissingValues(option, count));
            return null;
        }

        void Take(string option, StartAction requested)
        {
            if (action is null)
            {
                action = requested;
                actionOption = option;
                return;
            }
            problems.Add(new StartProblem.SecondAction(option, actionOption));
        }

        string? FullPath(string value)
        {
            // In cmd, a quoted path that ends in a backslash reaches pSyCo with a quote at its end.
            if (value.Contains('"'))
            {
                problems.Add(new StartProblem.QuotedPath(value));
                return null;
            }
            if (value.Length > 0)
            {
                try
                {
                    return Path.GetFullPath(value, currentDirectory);
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
                {
                }
            }
            problems.Add(new StartProblem.NotAPath(value));
            return null;
        }
    }
}
