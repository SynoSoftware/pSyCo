using Syno.SyCo.Models;

namespace Syno.SyCo.Views;

public sealed partial class MainWindow
{
    /// <summary>Opens a Compare window for the two files the panels' selections give, or says in the status bar why they give none.</summary>
    private async Task CompareByContentAsync()
    {
        var targets = await _model.Commander.CaptureCompareTargetsAsync();
        if (_isClosing)
            return;
        switch (targets)
        {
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
}
