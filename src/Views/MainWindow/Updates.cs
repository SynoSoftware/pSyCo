using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>
/// Check for updates, on request from the Help menu and by <see cref="DailyUpdateCheck"/>. pSyCo downloads and installs
/// nothing itself; Download opens the release's page in the browser.
/// </summary>
public sealed partial class MainWindow
{
    private readonly UpdateCheck _updates = new(ReleaseFeed.ReadLatestAsync, ReleaseVersion.Running, UpdateCheck.DefaultTimeout);
    private readonly DailyUpdateCheck _dailyUpdates;

    private async Task CheckForUpdatesAsync()
    {
        if (_isClosing || await _dialogs.CheckForUpdatesAsync(new UpdateInquiry(_updates)) is not { } page || _isClosing)
            return;
        if (ShellOpen.Describe(await ShellOpen.OpenPageAsync(page), page.AbsoluteUri) is { } problem)
            _statusBar.ShowNotice(problem);
    }
}
