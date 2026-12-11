using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;
using Windows.System;

/// <summary>
/// The settings file and the keys of the commands: a file from an earlier version still loads, a changed shortcut
/// survives a restart, and a key another command has is refused until the person replaces it.
/// </summary>
static class PreferencesChecks
{
    private static readonly Shortcut SearchKey = new(VirtualKey.F7, VirtualKeyModifiers.Menu);
    private static readonly Shortcut NewKey = new(VirtualKey.F11);

    internal static async Task CheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Preferences-");
        try
        {
            await CheckEarlierFileAsync(root.CreateSubdirectory("earlier").FullName);
            await CheckShortcutRestartAsync(root.CreateSubdirectory("restart").FullName);
            await CheckShortcutFilterAsync(root.CreateSubdirectory("filter").FullName);
            CheckConflict();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>The keys a table gives its commands follow the settings, and an empty change list restores the defaults.</summary>
    internal static void CheckShortcutTable(CommandTable commands)
    {
        var search = Find(commands, CommandId.ShowSearch);
        var drives = Find(commands, CommandId.RightDrives);
        var exit = Find(commands, CommandId.Exit);
        var copy = new Shortcut(VirtualKey.C, VirtualKeyModifiers.Control);
        var windowsKey = new Shortcut(VirtualKey.F12, VirtualKeyModifiers.Windows);
        var changes = 0;
        commands.ShortcutsChanged += () => changes++;

        commands.SetShortcuts(ImmutableDictionary<CommandId, ImmutableArray<Shortcut>>.Empty
            .Add(search.Id, [NewKey])
            .Add(drives.Id, [.. drives.DefaultShortcuts, SearchKey, copy])
            .Add(exit.Id, [windowsKey]));
        Check(changes == 1 && commands.PrimaryShortcut(search) == NewKey &&
            ReferenceEquals(commands.Resolve(NewKey, editingText: true), search) &&
            ReferenceEquals(commands.Resolve(SearchKey, editingText: false), drives),
            "Changed keys did not update the displayed shortcut and resolution together.");
        Check(ReferenceEquals(commands.Resolve(copy, editingText: false), drives) &&
            commands.Resolve(copy, editingText: true) is null,
            "A changed key took Ctrl+C from the text editor.");
        Check(commands.Shortcuts.Contains(windowsKey) && ReferenceEquals(commands.Resolve(windowsKey, editingText: false), exit),
            "The command table lost a saved Windows modifier.");

        commands.SetShortcuts(ImmutableDictionary<CommandId, ImmutableArray<Shortcut>>.Empty
            .Add(search.Id, []).Add(CommandId.Back, [SearchKey]));
        Check(commands.Resolve(SearchKey, editingText: false) is null && search.CanExecute(null),
            "An unavailable command's key fell through to the old command or disabled the menu command.");

        commands.SetShortcuts(ImmutableDictionary<CommandId, ImmutableArray<Shortcut>>.Empty);
        Check(changes == 3 && commands.PrimaryShortcut(search) == SearchKey &&
            ReferenceEquals(commands.Resolve(SearchKey, editingText: true), search) &&
            !commands.Shortcuts.Contains(NewKey) && commands.Resolve(NewKey, editingText: false) is null,
            "Restoring defaults kept a stale shortcut or failed to restore Search.");
    }

    // A file written before most settings existed names only the theme; it also holds a member and a command that
    // this version does not know, and one value of the wrong kind.
    private static async Task CheckEarlierFileAsync(string folder)
    {
        var path = Path.Join(folder, "settings.json");
        await File.WriteAllTextAsync(path, """
            {
              "theme": "Dark",
              "transfersPerDevice": "two",
              "later": { "kept": true },
              "shortcuts": { "LaterCommand": ["Ctrl+F9"], "Rename": ["F9", "Nonsense+F2"] }
            }
            """);
        var file = await PreferencesFile.OpenAsync(folder);
        var defaults = new Preferences();
        var loaded = file.Current;
        Check(file.LoadError is null && loaded.Theme == Theme.Dark &&
            loaded.TransfersPerDevice == defaults.TransfersPerDevice && loaded.Editor == defaults.Editor &&
            loaded.ExistingFiles == defaults.ExistingFiles &&
            loaded.Shortcuts.TryGetValue(CommandId.Rename, out var rename) && rename is [var only] &&
            only == new Shortcut(VirtualKey.F9),
            "A settings file from an earlier version lost a value it holds or a default for a value it lacks.");

        await file.UpdateAsync(current => current with { DeletesPerDevice = 2 });
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        Check(saved["later"]?["kept"]?.GetValue<bool>() == true &&
            saved["shortcuts"]?["LaterCommand"]?[0]?.GetValue<string>() == "Ctrl+F9" &&
            saved["theme"]?.GetValue<string>() == "Dark" && saved["deletesPerDevice"]?.GetValue<int>() == 2,
            "Saving a setting dropped what a later version wrote or another setting.");
    }

    private static async Task CheckShortcutRestartAsync(string folder)
    {
        var file = await PreferencesFile.OpenAsync(folder);
        var first = Window();
        file.Changed += () => first.Commands.SetShortcuts(file.Current.Shortcuts);
        var editor = new ShortcutEditor(first.Commands, file, id => id.ToString(), key => key.ToString());
        editor.Select(editor.Rows.Single(row => row.Command.Id == CommandId.ShowSearch));
        Check(editor.Key == SearchKey && editor.CanRemove, "Choosing a command did not offer its key for Remove.");
        await editor.RemoveAsync();
        editor.Capture(NewKey);
        Check(editor.CanAssign && !editor.IsTaken && editor.Message.Length == 0, "A free key could not be assigned.");
        await editor.AssignAsync();
        Check(first.Commands.Resolve(NewKey, editingText: false)?.Id == CommandId.ShowSearch &&
            first.Commands.Resolve(SearchKey, editingText: false) is null,
            "The changed key did not apply at once.");

        var restarted = await PreferencesFile.OpenAsync(folder);
        var second = Window();
        second.Commands.SetShortcuts(restarted.Current.Shortcuts);
        var search = Find(second.Commands, CommandId.ShowSearch);
        Check(restarted.Current.Shortcuts.Count == 1 &&
            ReferenceEquals(second.Commands.Resolve(NewKey, editingText: false), search) &&
            second.Commands.Resolve(SearchKey, editingText: false) is null &&
            second.Commands.PrimaryShortcut(search) == NewKey,
            "A changed shortcut did not survive a restart, or its old key still ran the command.");

        await new ShortcutEditor(second.Commands, restarted, id => id.ToString(), key => key.ToString()).ResetAllAsync();
        Check((await PreferencesFile.OpenAsync(folder)).Current.Shortcuts.IsEmpty, "Reset all kept a changed shortcut.");
    }

    /// <summary>The filter above the shortcut list finds a command by its name or by the text of one of its keys.</summary>
    private static async Task CheckShortcutFilterAsync(string folder)
    {
        static string KeyText(Shortcut key) => string.Concat(
            key.Modifiers.HasFlag(VirtualKeyModifiers.Control) ? "Ctrl+" : "",
            key.Modifiers.HasFlag(VirtualKeyModifiers.Menu) ? "Alt+" : "",
            key.Modifiers.HasFlag(VirtualKeyModifiers.Shift) ? "Shift+" : "",
            key.Key.ToString());
        var editor = new ShortcutEditor(Window().Commands, await PreferencesFile.OpenAsync(folder), id => id.ToString(), KeyText);
        var search = editor.Rows.Single(row => row.Command.Id == CommandId.ShowSearch);
        editor.Select(search);

        editor.Filter = "showsearch";
        Check(editor.Shown is [var named] && named == search && editor.Selected == search,
            "The filter did not find a command by its name, or lost the selection that it still shows.");

        editor.Filter = "ctrl+t";
        Check(editor.Shown.Any(row => row.Command.Id == CommandId.NewTab) && !editor.Shown.Contains(search) &&
            editor.Selected is null,
            "The filter did not find a command by the text of its key, or kept a hidden command selected.");

        editor.Filter = "no such command";
        Check(editor.Shown.IsEmpty, "A filter that matches nothing still showed commands.");
        editor.Filter = string.Empty;
        Check(editor.Shown.Length == editor.Rows.Length, "Clearing the filter did not show every command again.");
    }

    private static void CheckConflict()
    {
        var commands = Window().Commands;
        var search = Find(commands, CommandId.ShowSearch);
        var newFolder = Find(commands, CommandId.NewFolder);
        var none = ImmutableDictionary<CommandId, ImmutableArray<Shortcut>>.Empty;
        var f7 = new Shortcut(VirtualKey.F7);

        Check(commands.Assign(none, search, f7, replace: false) is ShortcutEdit.Taken { Owners: [var owner] } &&
            ReferenceEquals(owner, newFolder),
            "A key another command has was not refused with its owner.");
        Check(commands.Assign(none, search, f7, replace: true) is ShortcutEdit.Accepted { Changes: var replaced } &&
            replaced[search.Id].Contains(f7) && replaced.TryGetValue(newFolder.Id, out var left) && left.IsEmpty,
            "Replacing a key did not move it from its owner.");
        Check(commands.Assign(none, search, new Shortcut(VirtualKey.A), replace: true) is ShortcutEdit.Refused &&
            commands.Assign(none, search, new Shortcut(VirtualKey.E, VirtualKeyModifiers.Windows), replace: true) is ShortcutEdit.Refused,
            "A key that a panel or Windows owns was not refused.");
        var folderBack = Find(commands, CommandId.FolderBack);
        var altLeft = new Shortcut(VirtualKey.Left, VirtualKeyModifiers.Menu);
        Check(commands.Assign(CommandTable.Remove(none, folderBack, altLeft), folderBack, altLeft, replace: false)
            is ShortcutEdit.Accepted { Changes.IsEmpty: true },
            "Folder back could not take back the key it shares with Back by default.");
    }

    private static MainViewModel Window() => new(() => { },
        new Commander(new ViewState(), new Engine(new Folders(index: null))), (_, _) => { }, _ => Task.FromResult<string?>(null));

    private static Command Find(CommandTable commands, CommandId id) => commands.All.Single(command => command.Id == id);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
