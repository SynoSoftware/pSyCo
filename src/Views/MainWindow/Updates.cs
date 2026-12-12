using System.Diagnostics;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>
/// Check for updates: on request from the Help menu, and at most once a day while the setting is on, after start and
/// when the person turns the setting on. pSyCo downloads and installs nothing itself; Download opens the release's page
/// in the browser.
/// </summary>
public sealed partial class MainWindow
{
    private readonly UpdateCheck _updates = new(ReleaseFeed.ReadLatestAsync, ReleaseVersion.Running, UpdateCheck.DefaultTimeout);

    /// <summary>The setting as the window last applied it; null before the first time.</summary>
    private bool? _checksForUpdates;

    private bool _isCheckingAutomatically;

    private async Task CheckForUpdatesAsync()
    {
        if (_isClosing || await _dialogs.CheckForUpdatesAsync(_updates) is not { } page || _isClosing)
            return;
        if (ShellOpen.Describe(await ShellOpen.OpenPageAsync(page), page.AbsoluteUri) is { } problem)
            _status.ShowNotice(problem);
    }

    /// <summary>The start's own check runs when the window loads; turning the setting on later checks then.</summary>
    private void ApplyUpdateSetting(Preferences preferences)
    {
        var turnedOn = _checksForUpdates == false && preferences.CheckForUpdates;
        _checksForUpdates = preferences.CheckForUpdates;
        if (turnedOn)
            _ = Work.ObserveAsync(CheckForUpdatesWhenDueAsync());
    }

    /// <summary>
    /// The automatic check. A newer release shows as a quiet item in the status bar. A failure shows nothing, because
    /// the person did not ask; Help > Check for updates states the reason.
    /// </summary>
    private async Task CheckForUpdatesWhenDueAsync()
    {
        var now = DateTimeOffset.UtcNow;
        if (_isCheckingAutomatically || !_preferences.Current.CheckForUpdates ||
            !UpdateCheck.IsDue(_preferences.Current.LastUpdateCheck, now))
            return;
        _isCheckingAutomatically = true;
        try
        {
            var outcome = await _updates.CheckAsync(CancellationToken.None);
            if (_isClosing)
                return;
            try
            {
                await _preferences.UpdateAsync(current => current with { LastUpdateCheck = now });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The next start checks again; nothing else depends on the saved time.
                Trace.TraceWarning("Unable to save the time of the update check: {0}", error);
            }
            if (outcome is UpdateOutcome.Available available && !_isClosing)
                _status.ShowUpdate(available.Latest.ToString(), CommandFor(CommandId.CheckForUpdates));
        }
        finally
        {
            _isCheckingAutomatically = false;
        }
    }
}
