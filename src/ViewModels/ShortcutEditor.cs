using System.Collections.Immutable;
using System.ComponentModel;
using Syno.SyCo.Commands;
using Syno.SyCo.Services.Storage;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// One command in the shortcut editor's list: its caption, its keys now and its default keys. The texts are made when
/// read, so a list shown after a change of language shows them in that language.
/// </summary>
public sealed class ShortcutRow : INotifyPropertyChanged
{
    private readonly Func<CommandId, string> _caption;
    private readonly Func<IEnumerable<Shortcut>, string> _join;
    private IReadOnlyList<Shortcut> _keys = [];

    internal ShortcutRow(Command command, Func<CommandId, string> caption, Func<IEnumerable<Shortcut>, string> join)
    {
        Command = command;
        _caption = caption;
        _join = join;
    }

    public Command Command { get; }
    public string Caption => _caption(Command.Id);
    public string Keys => _join(_keys);
    public string Defaults => _join(Command.DefaultShortcuts);

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void ShowKeys(IReadOnlyList<Shortcut> keys)
    {
        if (_keys.SequenceEqual(keys))
            return;
        _keys = keys;
        PropertyChanged?.Invoke(this, new(nameof(Keys)));
    }
}

/// <summary>
/// The Keyboard page's editor: every command with its keys, the command the person chose and the key the person
/// pressed for it. <see cref="CommandTable"/> decides whether the key may go to the command; a change applies
/// once the settings file holds it, when the window gives the table the saved keys.
/// </summary>
internal sealed class ShortcutEditor : INotifyPropertyChanged
{
    private readonly CommandTable _commands;
    private readonly PreferencesFile _preferences;
    private readonly Func<Shortcut, string> _keyText;
    private bool _saving;
    private string _filter = string.Empty;

    internal ShortcutEditor(CommandTable commands, PreferencesFile preferences, Func<CommandId, string> caption,
        Func<Shortcut, string> keyText)
    {
        _commands = commands;
        _preferences = preferences;
        _keyText = keyText;
        Rows = [.. commands.All.Select(command => new ShortcutRow(command, caption, Join))];
        Shown = Rows;
        commands.ShortcutsChanged += OnShortcutsChanged;
        OnShortcutsChanged();
    }

    public ImmutableArray<ShortcutRow> Rows { get; }

    /// <summary>
    /// The rows whose caption or one of whose keys holds <see cref="Filter"/>, such as "copy" or "ctrl+t". The rows
    /// stay until the filter changes, so a key the person just removed does not take its row away.
    /// </summary>
    public ImmutableArray<ShortcutRow> Shown { get; private set; }

    public string Filter
    {
        get => _filter;
        set
        {
            if (_filter == value)
                return;
            _filter = value;
            var text = value.Trim();
            Shown = text.Length == 0 ? Rows : [.. Rows.Where(row => Matches(row, text))];
            PropertyChanged?.Invoke(this, new(nameof(Filter)));
            PropertyChanged?.Invoke(this, new(nameof(Shown)));
            // Assign and Remove act on the selected command, so it never stays selected out of sight.
            if (Selected is { } row && !Shown.Contains(row))
                Select(null);
        }
    }

    public ShortcutRow? Selected { get; private set; }
    public Shortcut? Key { get; private set; }
    public string KeyText => Key is { } key ? _keyText(key) : string.Empty;

    /// <summary>What giving <see cref="Key"/> to the selected command would do; null without both.</summary>
    internal ShortcutEdit? Proposal { get; private set; }

    public bool CanAssign => Proposal is ShortcutEdit.Accepted or ShortcutEdit.Taken && !HasKey;

    /// <summary>Another command has the key, so Assign takes it from that command.</summary>
    public bool IsTaken => Proposal is ShortcutEdit.Taken;
    public bool CanRemove => HasKey;
    public bool CanReset => Selected is { } row && _commands.Changes.ContainsKey(row.Command.Id);
    public bool CanResetAll => !_commands.Changes.IsEmpty;

    /// <summary>Why the last change was not saved, as Windows gave it; null when it was saved.</summary>
    internal string? SaveError { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool HasKey => Selected is { } row && Key is { } key && _commands.ShortcutsOf(row.Command).Contains(key);

    /// <summary>Chooses the command to edit, with its first key ready for Remove.</summary>
    internal void Select(ShortcutRow? row)
    {
        if (Selected == row)
            return;
        Selected = row;
        Key = row is null ? null : _commands.PrimaryShortcut(row.Command);
        SaveError = null;
        Update();
    }

    internal void Capture(Shortcut key)
    {
        Key = key;
        SaveError = null;
        Update();
    }

    internal Task AssignAsync() => Selected is { } row && Key is { } key && CanAssign
        ? SaveAsync(changes => _commands.Assign(changes, row.Command, key, replace: true) is ShortcutEdit.Accepted accepted
            ? accepted.Changes : changes)
        : Task.CompletedTask;

    internal Task RemoveAsync() => Selected is { } row && Key is { } key && CanRemove
        ? SaveAsync(changes => CommandTable.Remove(changes, row.Command, key))
        : Task.CompletedTask;

    internal Task ResetAsync() => Selected is { } row
        ? SaveAsync(changes => changes.Remove(row.Command.Id))
        : Task.CompletedTask;

    internal Task ResetAllAsync() => SaveAsync(changes => changes.Clear());

    private async Task SaveAsync(Func<ImmutableDictionary<CommandId, ImmutableArray<Shortcut>>,
        ImmutableDictionary<CommandId, ImmutableArray<Shortcut>>> edit)
    {
        if (_saving)
            return;
        _saving = true;
        try
        {
            await _preferences.UpdateAsync(preferences => preferences with { Shortcuts = edit(preferences.Shortcuts) });
            SaveError = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SaveError = error.Message;
        }
        finally
        {
            _saving = false;
        }
        Update();
    }

    private void OnShortcutsChanged()
    {
        foreach (var row in Rows)
            row.ShowKeys(_commands.ShortcutsOf(row.Command));
        Update();
    }

    private void Update()
    {
        Proposal = Selected is { } row && Key is { } key ? _commands.Assign(_commands.Changes, row.Command, key, replace: false) : null;
        foreach (var name in EditState)
            PropertyChanged?.Invoke(this, new(name));
    }

    private static readonly string[] EditState = [nameof(Selected), nameof(Key), nameof(KeyText), nameof(CanAssign),
        nameof(IsTaken), nameof(CanRemove), nameof(CanReset), nameof(CanResetAll), nameof(Proposal), nameof(SaveError)];

    private bool Matches(ShortcutRow row, string text) =>
        row.Caption.Contains(text, StringComparison.CurrentCultureIgnoreCase) ||
        _commands.ShortcutsOf(row.Command).Any(key => _keyText(key).Contains(text, StringComparison.OrdinalIgnoreCase));

    private string Join(IEnumerable<Shortcut> keys) => string.Join(", ", keys.Select(_keyText));
}
