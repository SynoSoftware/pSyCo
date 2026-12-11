using System.ComponentModel;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.Services.Storage;

namespace Syno.SyCo.ViewModels;

/// <summary>Why a key the person pressed for a shortcut from any program was not saved.</summary>
internal abstract record GlobalShortcutRefusal
{
    private GlobalShortcutRefusal() { }

    /// <summary>The key has neither the Windows key nor two of Ctrl, Alt and Shift.</summary>
    internal sealed record NeedsModifiers(Shortcut Key) : GlobalShortcutRefusal;

    /// <summary>The other shortcut from any program has the key.</summary>
    internal sealed record HeldByOther(GlobalShortcut Other, Shortcut Key) : GlobalShortcutRefusal;

    /// <summary>The settings file could not be written; the detail is Windows' message.</summary>
    internal sealed record NotSaved(string Detail) : GlobalShortcutRefusal;
}

/// <summary>
/// One shortcut from any program in Settings: its saved key and why it does not work, if it does not. The texts are
/// made when read, so a page shown after a change of language shows them in that language.
/// </summary>
public sealed class GlobalShortcutRow : INotifyPropertyChanged
{
    private readonly Func<Shortcut, string> _keyText;
    private Shortcut? _key;
    private GlobalShortcutRefusal? _refusal;
    private GlobalShortcutState _state;

    internal GlobalShortcutRow(GlobalShortcut shortcut, Func<Shortcut, string> keyText)
    {
        Shortcut = shortcut;
        _keyText = keyText;
    }

    internal GlobalShortcut Shortcut { get; }
    public string Label => LabelOf(Shortcut);
    public string KeyText => _key is { } key ? _keyText(key) : string.Empty;
    public bool CanClear => _key is not null;

    /// <summary>Why the key was not taken or does not work; empty when it works.</summary>
    public string Message => _refusal switch
    {
        GlobalShortcutRefusal.NeedsModifiers needs => Strings.Format("presence", "needs_modifiers", _keyText(needs.Key)),
        GlobalShortcutRefusal.HeldByOther held => Strings.Format("presence", "held_by_another", LabelOf(held.Other), _keyText(held.Key)),
        GlobalShortcutRefusal.NotSaved failed => Strings.Format("presence", "not_saved", failed.Detail),
        _ => _state switch
        {
            GlobalShortcutState.InUse => Strings.Get("presence", "in_use"),
            GlobalShortcutState.Refused => Strings.Get("presence", "refused"),
            _ => string.Empty
        }
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    internal static string LabelOf(GlobalShortcut shortcut) => shortcut switch
    {
        GlobalShortcut.ShowCommander => Strings.Get("presence", "show_commander"),
        _ => Strings.Get("presence", "show_search")
    };

    internal void Show(Shortcut? key, GlobalShortcutRefusal? refusal, GlobalShortcutState state)
    {
        if (_key != key)
        {
            _key = key;
            PropertyChanged?.Invoke(this, new(nameof(KeyText)));
            PropertyChanged?.Invoke(this, new(nameof(CanClear)));
        }
        if (_refusal != refusal || _state != state)
        {
            _refusal = refusal;
            _state = state;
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
    private readonly Dictionary<GlobalShortcut, GlobalShortcutRefusal> _refusals = [];

    internal GlobalShortcutEditor(PreferencesFile preferences, GlobalShortcuts registrations, Func<Shortcut, string> keyText)
    {
        _preferences = preferences;
        _registrations = registrations;
        Commander = new(GlobalShortcut.ShowCommander, keyText);
        Search = new(GlobalShortcut.ShowSearch, keyText);
        registrations.Changed += Refresh;
        preferences.Changed += Refresh;
        Refresh();
    }

    public GlobalShortcutRow Commander { get; }
    public GlobalShortcutRow Search { get; }

    internal Task CaptureAsync(GlobalShortcutRow row, Shortcut key)
    {
        var other = row == Commander ? Search : Commander;
        GlobalShortcutRefusal? refusal = !GlobalShortcuts.Accepts(key)
            ? new GlobalShortcutRefusal.NeedsModifiers(key)
            : KeyOf(_preferences.Current, other.Shortcut) == key ? new GlobalShortcutRefusal.HeldByOther(other.Shortcut, key) : null;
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
            _refusals[row.Shortcut] = new GlobalShortcutRefusal.NotSaved(error.Message);
        }
        Refresh();
    }

    private void Refresh()
    {
        foreach (var row in new[] { Commander, Search })
        {
            row.Show(KeyOf(_preferences.Current, row.Shortcut), _refusals.GetValueOrDefault(row.Shortcut),
                _registrations.StateOf(row.Shortcut));
        }
    }

    private static Shortcut? KeyOf(Preferences preferences, GlobalShortcut shortcut) => shortcut switch
    {
        GlobalShortcut.ShowCommander => preferences.ShowCommanderShortcut,
        _ => preferences.ShowSearchShortcut
    };
}
