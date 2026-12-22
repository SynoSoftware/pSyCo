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
            case CompareTargets.Pair pair:
                await CompareAsync(pair);
                break;
            case CompareTargets.First first:
                _statusBar.ShowNotice(Strings.Format("panel", "compare_no_counterpart", Path.GetFileName(first.Path)));
                break;
            default:
                _statusBar.ShowNotice(Strings.Get("panel", "compare_needs_two"));
                break;
        }
    }

    /// <summary>Compares two files in the comparison tool that Settings names, or else in a Compare window.</summary>
    private async Task CompareAsync(CompareTargets.Pair pair)
    {
        if (_preferences.Current.Comparison is { Program.Length: > 0 } setting)
            await StartComparisonToolAsync(ComparisonTool.From(setting), pair);
        else
            CompareWindow.Open(pair, this);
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
                _statusBar.ShowNotice(Strings.Format("panel", "compare_tool_failed", tool.Program, error.Message));
        }
    }
}
