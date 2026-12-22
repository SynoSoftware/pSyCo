using System.Diagnostics;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The automatic check for updates: at most once a day while the setting is on, after start and when the person turns the
/// setting on. A failure says nothing, because the person did not ask; Help > Check for updates states the reason.
/// </summary>
internal sealed class DailyUpdateCheck
{
    private readonly UpdateCheck _check;
    private readonly PreferencesFile _preferences;
    private bool _isOn;
    private bool _isChecking;
    private bool _isClosed;

    internal DailyUpdateCheck(UpdateCheck check, PreferencesFile preferences)
    {
        _check = check;
        _preferences = preferences;
        _isOn = preferences.Current.CheckForUpdates;
        preferences.Changed += OnPreferencesChanged;
    }

    /// <summary>Raised with the newer release that a check found.</summary>
    internal event Action<ReleaseVersion>? Found;

    internal async Task CheckWhenDueAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var preferences = _preferences.Current;
        if (_isClosed || _isChecking || !preferences.CheckForUpdates || !UpdateCheck.IsDue(preferences.LastUpdateCheck, now))
            return;
        _isChecking = true;
        try
        {
            var outcome = await _check.CheckAsync(CancellationToken.None);
            if (_isClosed)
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
            if (outcome is UpdateOutcome.Available available && !_isClosed)
                Found?.Invoke(available.Latest);
        }
        finally
        {
            _isChecking = false;
        }
    }

    internal void Close()
    {
        _isClosed = true;
        _preferences.Changed -= OnPreferencesChanged;
    }

    private void OnPreferencesChanged()
    {
        var wasOn = _isOn;
        _isOn = _preferences.Current.CheckForUpdates;
        if (_isOn && !wasOn)
            _ = Work.ObserveAsync(CheckWhenDueAsync());
    }
}
