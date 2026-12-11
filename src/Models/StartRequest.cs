using System.Collections.Immutable;

namespace Syno.SyCo.Models;

/// <summary>What a start of pSyCo asks the main window to do.</summary>
internal abstract record StartAction
{
    private StartAction() { }

    internal sealed record Search(string Text) : StartAction;
    internal sealed record Reveal(string Path) : StartAction;
    internal sealed record Open(string Path) : StartAction;
    internal sealed record Compare(string Left, string Right) : StartAction;
}

/// <summary>
/// A command line of pSyCo. Each argument it cannot use becomes a sentence in
/// <see cref="Problems"/>, and the arguments it can use still apply.
/// </summary>
internal sealed record StartRequest(string? DataFolder, StartAction? Action, ImmutableArray<string> Problems)
{
    /// <summary>
    /// The request asked for a new window. pSyCo has one main window per data folder, so the folder or entry it
    /// opens shows in a new tab of the active side instead, as Total Commander's /T does.
    /// </summary>
    internal bool InNewTab { get; init; }

    /// <param name="arguments">The arguments after the program's own path, as Windows split them.</param>
    /// <param name="currentDirectory">The folder that relative paths are relative to.</param>
    internal static StartRequest Parse(IReadOnlyList<string> arguments, string currentDirectory)
    {
        string? dataFolder = null;
        StartAction? action = null;
        string? actionOption = null;
        var inNewTab = false;
        var problems = ImmutableArray.CreateBuilder<string>();
        var at = 0;
        while (at < arguments.Count)
        {
            var option = arguments[at++];
            switch (option)
            {
                case "--new-window":
                    inNewTab = true;
                    break;
                case "--data-dir":
                    if (Values(option, 1) is [var folder] && FullPath(folder) is { } fullFolder)
                    {
                        if (dataFolder is null)
                            dataFolder = fullFolder;
                        else
                            problems.Add($"“--data-dir {folder}” was not used, because the command line names a data folder twice.");
                    }
                    break;
                case "--search":
                    if (Values(option, 1) is [var text])
                        Take(option, new StartAction.Search(text));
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
                case ['-', _, ..]:
                    problems.Add($"“{option}” is not a pSyCo option.");
                    break;
                default:
                    if (FullPath(option) is { } path)
                        Take(option, new StartAction.Open(path));
                    break;
            }
        }
        return new(dataFolder, action, problems.ToImmutable()) { InNewTab = inNewTab };

        // Takes the values that follow an option, also when fewer arrived than it needs.
        string[]? Values(string option, int count)
        {
            var values = arguments.Skip(at).Take(count).ToArray();
            at += values.Length;
            if (values.Length == count)
                return values;
            problems.Add(count == 1 ? $"“{option}” needs a value after it." : $"“{option}” needs {count} values after it.");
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
            problems.Add($"“{option}” was not used, because the command line already asks for “{actionOption}”. " +
                "pSyCo does one of --search, --reveal, --open and --compare at a time.");
        }

        string? FullPath(string value)
        {
            // In cmd, a quoted path that ends in a backslash reaches pSyCo with a quote at its end.
            if (value.Contains('"'))
            {
                problems.Add($"“{value}” holds a quote, so it was not used. Type a folder without its last backslash, as \"C:\\my folder\".");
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
            problems.Add($"“{value}” is not a path, so it was not used.");
            return null;
        }
    }
}
