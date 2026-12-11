using System.ComponentModel;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.Services.Storage;

namespace Syno.SyCo.ViewModels;

/// <summary>One shortcut from any program in Settings: its saved key and why it does not work, if it does not.</summary>
public sealed class GlobalShortcutRow : INotifyPropertyChanged
{
    internal GlobalShortcutRow(GlobalShortcut shortcut, string label)
    {
        Shortcut = shortcut;
        Label = label;
    }

    internal GlobalShortcut Shortcut { get; }
    public string Label { get; }
    public string KeyText { get; private set; } = string.Empty;
    public bool CanClear { get; private set; }

    /// <summary>Why the key was not taken or does not work; empty when it works.</summary>
    public string Message { get; private set; } = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Show(string keyText, string message)
    {
        if (KeyText != keyText)
        {
            KeyText = keyText;
            CanClear = keyText.Length != 0;
            PropertyChanged?.Invoke(this, new(nameof(KeyText)));
            PropertyChanged?.Invoke(this, new(nameof(CanClear)));
        }
        if (Message != message)
        {
            Message = message;
            PropertyChanged?.Invoke(this, new(nameof(Message)));
        }
    }
}

/// <summary>
/// The keys that show Commander and Search from any program. A pressed key saves to the settings file; the window
/// then gives it to Windows, and each row shows whether Windows let pSyCo have it.
/// </summary>
internal sealed class GlobalShortcutEditor
{
    private readonly PreferencesFile _preferences;
    private readonly GlobalShortcuts _registrations;
    private readonly Func<Shortcut, string> _keyText;
    private readonly Dictionary<GlobalShortcut, string> _refusals = [];

    internal GlobalShortcutEditor(PreferencesFile preferences, GlobalShortcuts registrations, Func<Shortcut, string> keyText)
    {
        _preferences = preferences;
        _registrations = registrations;
        _keyText = keyText;
        Commander = new(GlobalShortcut.ShowCommander, "Show Commander");
        Search = new(GlobalShortcut.ShowSearch, "Show Search");
        registrations.Changed += Refresh;
        preferences.Changed += Refresh;
        Refresh();
    }

    public GlobalShortcutRow Commander { get; }
    public GlobalShortcutRow Search { get; }

    internal Task CaptureAsync(GlobalShortcutRow row, Shortcut key)
    {
        var other = row == Commander ? Search : Commander;
        var refusal = !GlobalShortcuts.Accepts(key)
            ? $"{_keyText(key)} needs the Windows key or two of Ctrl, Alt and Shift."
            : KeyOf(_preferences.Current, other.Shortcut) == key ? $"{other.Label} has {_keyText(key)}." : null;
        if (refusal is not null)
        {
            _refusals[row.Shortcut] = refusal;
            Refresh();
            return Task.CompletedTask;
        }
        return SaveAsync(row, key);
    }

    internal Task ClearAsync(GlobalShortcutRow row) => SaveAsync(row, null);

    private async Task SaveAsync(GlobalShortcutRow row, Shortcut? key)
    {
        _refusals.Remove(row.Shortcut);
        try
        {
            await _preferences.UpdateAsync(current => row.Shortcut == GlobalShortcut.ShowCommander
                ? current with { ShowCommanderShortcut = key }
                : current with { ShowSearchShortcut = key });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _refusals[row.Shortcut] = $"Couldn’t save the shortcut. {error.Message}";
        }
        Refresh();
    }

    private void Refresh()
    {
        foreach (var row in new[] { Commander, Search })
        {
            var key = KeyOf(_preferences.Current, row.Shortcut);
            row.Show(key is { } saved ? _keyText(saved) : string.Empty, _refusals.GetValueOrDefault(row.Shortcut)
                ?? _registrations.StateOf(row.Shortcut) switch
                {
                    GlobalShortcutState.InUse => "In use by another program",
                    GlobalShortcutState.Refused => "Windows refused this shortcut",
                    _ => string.Empty
                });
        }
    }

    private static Shortcut? KeyOf(Preferences preferences, GlobalShortcut shortcut) => shortcut switch
    {
        GlobalShortcut.ShowCommander => preferences.ShowCommanderShortcut,
        _ => preferences.ShowSearchShortcut
    };
}
