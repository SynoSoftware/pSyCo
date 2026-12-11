using System.ComponentModel;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.Views;

public sealed partial class MainWindow
{
    /// <summary>
    /// Compares the two files the panels' selections give, in the comparison tool that Settings names or else in a
    /// Compare window, or says in the status bar why they give none.
    /// </summary>
    private async Task CompareByContentAsync()
    {
        var targets = await _model.Commander.CaptureCompareTargetsAsync();
        if (_isClosing)
            return;
        switch (targets)
        {
            case CompareTargets.Pair pair when _preferences.Current.Comparison is { Program.Length: > 0 } setting:
                await StartComparisonToolAsync(ComparisonTool.From(setting), pair);
                break;
            case CompareTargets.Pair pair:
                CompareWindow.Open(pair, this);
                break;
            case CompareTargets.First first:
                _status.ShowNotice($"{Path.GetFileName(first.Path)} has no file of the same name in the other panel. " +
                    "Select the second file in the other panel, or select both files in one panel.");
                break;
            default:
                _status.ShowNotice("Compare by content needs two files. Select two files, or put the cursor on a file " +
                    "that the other panel's folder also holds.");
                break;
        }
    }

    /// <summary>Starts the comparison tool that Settings names, or says in the status bar why it did not start.</summary>
    private async Task StartComparisonToolAsync(ComparisonTool tool, CompareTargets.Pair pair)
    {
        try
        {
            await tool.LaunchAsync(pair, CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception)
        {
            if (!_isClosing)
                _status.ShowNotice($"Couldn’t start the comparison tool “{tool.Program}”. {error.Message}");
        }
    }
}
