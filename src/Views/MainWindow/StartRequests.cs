using System.Collections.Immutable;
using Microsoft.UI.Xaml;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.Views;

public sealed partial class MainWindow
{
    private int _startRequest;

    /// <summary>
    /// Comes forward, unless Windows started pSyCo at sign-in, and does what a start of pSyCo asked, this process's own
    /// start or a later one.
    /// </summary>
    /// <returns>False when the window is ending, so a later start waits for the data folder instead.</returns>
    internal bool Accept(StartRequest request)
    {
        if (_isClosing)
            return false;

        if (request.IsSignIn)
            StartSignedIn();
        else
            BringForward();
        if (Root.IsLoaded)
            Apply(request);
        else
            Root.Loaded += ApplyOnLoaded;
        return true;

        // Runs after OnLoaded, so the request's folder replaces the saved folder that OnLoaded opens.
        void ApplyOnLoaded(object sender, RoutedEventArgs args)
        {
            Root.Loaded -= ApplyOnLoaded;
            if (!_isClosing)
                Apply(request);
        }
    }

    private void Apply(StartRequest request)
    {
        var generation = ++_startRequest;
        var problems = request.Problems;
        switch (request.Action)
        {
            case StartAction.Search search:
                _model.Show(PageId.Search);
                _ = Work.ObserveAsync(_search!.TakeRequestAsync(search));
                break;
            case StartAction.Reveal reveal:
                _ = Work.ObserveAsync(request.InNewTab ? ShowInNewTabAsync(reveal.Path) : ShowInCommanderAsync(reveal.Path));
                break;
            case StartAction.Open open:
                _ = Work.ObserveAsync(OpenPathAsync(open.Path, generation, request.InNewTab));
                break;
            case StartAction.Compare compare:
                CompareWindow.Open(new(compare.Left, compare.Right), this);
                break;
        }
        if (!problems.IsEmpty)
            _statusBar.ShowNotice(ProblemNotice(problems));
    }

    /// <summary>What the person reads about the parts of a command line that pSyCo could not use. The option names stay as typed.</summary>
    internal static string ProblemNotice(ImmutableArray<StartProblem> problems) =>
        Strings.Format("start", "notice", string.Join(" ", problems.Select(DescribeStartProblem)));

    private static string DescribeStartProblem(StartProblem problem) => problem switch
    {
        StartProblem.DataFolderTwice twice => Strings.Format("start", "data_folder_twice", twice.Folder),
        StartProblem.UnknownOption unknown => Strings.Format("start", "unknown_option", unknown.Option),
        StartProblem.LocationUnused location => Strings.Format("start", "location_unused", location.Action),
        StartProblem.NeedsSearch needs => Strings.Format("start", "needs_search", needs.Option),
        StartProblem.UnknownChoice choice =>
            Strings.Format("start", "unknown_choice", choice.Option, choice.Value, string.Join(", ", choice.Choices)),
        StartProblem.MissingValues { Count: 1 } missing => Strings.Format("start", "needs_value", missing.Option),
        StartProblem.MissingValues missing => Strings.Format("start", "needs_values", missing.Option, missing.Count),
        StartProblem.SecondAction second => Strings.Format("start", "second_action", second.Option, second.Action),
        StartProblem.QuotedPath quoted => Strings.Format("start", "quoted_path", quoted.Value),
        StartProblem.NotAPath notPath => Strings.Format("start", "not_a_path", notPath.Value),
        StartProblem.DataFolderUnlocked unlocked => Strings.Format("start", "data_folder_unlocked", unlocked.Folder, unlocked.Detail),
        _ => throw new ArgumentOutOfRangeException(nameof(problem))
    };

    /// <summary>Opens a folder in the active panel or a new tab of its side, or a file's folder with the cursor on the file.</summary>
    private async Task OpenPathAsync(string path, int generation, bool inNewTab)
    {
        var isFile = await Task.Run(() => File.Exists(path));
        if (_isClosing || generation != _startRequest)
            return;
        if (isFile)
        {
            await (inNewTab ? ShowInNewTabAsync(path) : ShowInCommanderAsync(path));
            return;
        }
        _model.Show(PageId.Commander);
        var commander = _model.Commander;
        if (inNewTab)
            commander.OpenTab(commander.ActiveSide, path, activate: true);
        else
            await commander.ActiveTab.NavigateAsync(path);
    }

    /// <summary>Opens the folder that holds the entry in a new tab of the active side, with the cursor on the entry.</summary>
    private Task ShowInNewTabAsync(string path)
    {
        if (_isClosing)
            return Task.CompletedTask;
        _model.Show(PageId.Commander);
        var commander = _model.Commander;
        var tab = commander.OpenTab(commander.ActiveSide, Path.GetDirectoryName(path) ?? path, activate: true);
        return tab.ShowEntryAsync(path);
    }
}
