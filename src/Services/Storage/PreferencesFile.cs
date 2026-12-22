using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Syno.Files;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;
using Windows.System;

namespace Syno.SyCo.Services.Storage;

/// <summary>
/// The settings file in the data folder and the settings it holds. A change applies once the file holds it. The
/// members of a file that this version does not know, such as a later version's settings, are written back unchanged.
/// </summary>
internal sealed class PreferencesFile
{
    private const int MaxFileBytes = 1024 * 1024;
    private const int MaxTextChars = 32_767;
    private const int MaxShortcutsPerCommand = 16;
    private const int MaxWarnedWrites = 256;
    private readonly SavedFile _file;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly JsonObject _unknown;
    private readonly JsonObject _unknownShortcuts;
    private readonly JsonObject _unknownSearchMenu;

    private PreferencesFile(SavedFile file, Read read, Exception? error)
    {
        _file = file;
        Current = read.Preferences;
        _unknown = read.Unknown;
        _unknownShortcuts = read.UnknownShortcuts;
        _unknownSearchMenu = read.UnknownSearchMenu;
        LoadError = error;
    }

    internal Preferences Current { get; private set; }

    /// <summary>Why the file could not be read; its settings then have their defaults.</summary>
    internal Exception? LoadError { get; }

    /// <summary>Raised after the file holds a change, on the thread that asked for the change.</summary>
    internal event Action? Changed;

    /// <summary>Reads the file off the calling thread. A value that is not valid keeps its default, and the others still load.</summary>
    internal static Task<PreferencesFile> OpenAsync(string directory) => Task.Run(() =>
    {
        var file = new SavedFile(Path.Combine(directory, "settings.json"), MaxFileBytes);
        var (read, error) = file.Read(Parse);
        return new PreferencesFile(file, read ?? Read.Defaults, error);
    });

    /// <summary>
    /// Saves the settings that <paramref name="change"/> makes of the current ones, one change after another, and
    /// returns the settings that now apply. When the save fails, the current settings stay and the error is thrown.
    /// </summary>
    internal async Task<Preferences> UpdateAsync(Func<Preferences, Preferences> change)
    {
        await _writing.WaitAsync();
        try
        {
            var next = change(Current);
            if (next == Current)
                return next;
            var bytes = Serialize(next);
            await Task.Run(() => _file.Write(stream => stream.Write(bytes)));
            Current = next;
            Changed?.Invoke();
            return next;
        }
        finally
        {
            _writing.Release();
        }
    }

    private sealed record Read(Preferences Preferences, JsonObject Unknown, JsonObject UnknownShortcuts,
        JsonObject UnknownSearchMenu)
    {
        internal static Read Defaults => new(new Preferences(), new JsonObject(), new JsonObject(), new JsonObject());
    }

    private static Read Parse(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject root)
            throw new InvalidDataException("The settings file must contain an object.");

        var preferences = new Preferences();
        var unknown = new JsonObject();
        var unknownShortcuts = new JsonObject();
        var unknownSearchMenu = new JsonObject();
        foreach (var (name, value) in root)
        {
            switch (name)
            {
                case "theme":
                    preferences = preferences with { Theme = ReadEnum(value, preferences.Theme) };
                    break;
                case "language":
                    preferences = preferences with { Language = ReadLanguage(value) };
                    break;
                case "editor":
                    preferences = preferences with { Editor = ReadText(value) ?? preferences.Editor };
                    break;
                case "viewer":
                    preferences = preferences with { Viewer = ReadText(value) ?? preferences.Viewer };
                    break;
                case "comparisonTool" when value is JsonObject tool:
                    preferences = preferences with
                    {
                        Comparison = new(ReadText(tool["program"]) ?? "", ReadText(tool["arguments"]) ?? "")
                    };
                    break;
                case "existingFiles":
                    preferences = preferences with { ExistingFiles = ReadEnum(value, preferences.ExistingFiles) };
                    break;
                case "verifyCopies" when value is JsonValue verify && verify.TryGetValue(out bool verifyCopies):
                    preferences = preferences with { VerifyCopies = verifyCopies };
                    break;
                case "transfersPerDevice":
                    preferences = preferences with { TransfersPerDevice = ReadPerDevice(value) ?? preferences.TransfersPerDevice };
                    break;
                case "deletesPerDevice":
                    preferences = preferences with { DeletesPerDevice = ReadPerDevice(value) ?? preferences.DeletesPerDevice };
                    break;
                case "shortcuts" when value is JsonObject commands:
                    preferences = preferences with { Shortcuts = ReadShortcuts(commands, unknownShortcuts) };
                    break;
                case "keepRunning" when value is JsonValue flag && flag.TryGetValue(out bool keepRunning):
                    preferences = preferences with { KeepRunning = keepRunning };
                    break;
                case "showCommanderShortcut":
                    preferences = preferences with { ShowCommanderShortcut = ReadGlobalShortcut(value) };
                    break;
                case "showSearchShortcut":
                    preferences = preferences with { ShowSearchShortcut = ReadGlobalShortcut(value) };
                    break;
                case "sizeFormat":
                    preferences = preferences with { SizeFormat = ReadEnum(value, preferences.SizeFormat) };
                    break;
                case "dateFormat":
                    preferences = preferences with { DateFormat = ReadEnum(value, preferences.DateFormat) };
                    break;
                case "showKeyBar" when value is JsonValue shown && shown.TryGetValue(out bool showKeyBar):
                    preferences = preferences with { ShowKeyBar = showKeyBar };
                    break;
                case "showKeyBar":
                    break;
                case "showIcons" when value is JsonValue iconsShown && iconsShown.TryGetValue(out bool showIcons):
                    preferences = preferences with { ShowIcons = showIcons };
                    break;
                case "showIcons":
                    break;
                case "checkForUpdates" when value is JsonValue flag && flag.TryGetValue(out bool checkForUpdates):
                    preferences = preferences with { CheckForUpdates = checkForUpdates };
                    break;
                case "lastUpdateCheck" when ReadTime(value) is { } checkedAt:
                    preferences = preferences with { LastUpdateCheck = checkedAt };
                    break;
                case "hasShownRunningNotice" when value is JsonValue flag && flag.TryGetValue(out bool hasShownNotice):
                    preferences = preferences with { HasShownRunningNotice = hasShownNotice };
                    break;
                case "checkForUpdates" or "lastUpdateCheck" or "hasShownRunningNotice":
                    break;
                case "warnings" when value is JsonObject limits:
                    preferences = preferences with { Warnings = ReadWarnings(limits, preferences.Warnings) };
                    break;
                case "warnedWrites" when value is JsonObject warned:
                    preferences = preferences with { WarnedWrites = ReadWarnedWrites(warned) };
                    break;
                case "warnings" or "warnedWrites":
                    break;
                case "searchAsYouType" when value is JsonValue typing && typing.TryGetValue(out bool searchAsYouType):
                    preferences = preferences with { SearchAsYouType = searchAsYouType };
                    break;
                case "showEverythingWhenEmpty" when value is JsonValue empty && empty.TryGetValue(out bool showEverything):
                    preferences = preferences with { ShowEverythingWhenEmpty = showEverything };
                    break;
                case "selectQueryOnClick" when value is JsonValue click && click.TryGetValue(out bool selectOnClick):
                    preferences = preferences with { SelectQueryOnClick = selectOnClick };
                    break;
                case "selectQueryOnActivation" when value is JsonValue activation && activation.TryGetValue(out bool selectOnActivation):
                    preferences = preferences with { SelectQueryOnActivation = selectOnActivation };
                    break;
                case "maskSelectsFolders" when value is JsonValue folders && folders.TryGetValue(out bool maskSelectsFolders):
                    preferences = preferences with { MaskSelectsFolders = maskSelectsFolders };
                    break;
                case "searchAsYouType" or "showEverythingWhenEmpty" or "selectQueryOnClick" or "selectQueryOnActivation"
                    or "maskSelectsFolders":
                    break;
                case "searchMenu" when value is JsonObject items:
                    preferences = preferences with { SearchMenu = ReadSearchMenu(items, unknownSearchMenu) };
                    break;
                case "searchMenu":
                    break;
                case "theme" or "editor" or "viewer" or "comparisonTool" or "existingFiles" or "verifyCopies" or "transfersPerDevice"
                    or "deletesPerDevice" or "shortcuts" or "keepRunning":
                    break;
                default:
                    unknown[name] = value?.DeepClone();
                    break;
            }
        }
        return new(preferences, unknown, unknownShortcuts, unknownSearchMenu);
    }

    /// <summary>An item this version does not know keeps its value in the file; a value that cannot be read leaves its
    /// item shown.</summary>
    private static ImmutableDictionary<SearchMenuItem, MenuItemVisibility> ReadSearchMenu(JsonObject items,
        JsonObject unknownSearchMenu)
    {
        var visibilities = ImmutableDictionary.CreateBuilder<SearchMenuItem, MenuItemVisibility>();
        foreach (var (name, value) in items)
        {
            if (!Enum.TryParse<SearchMenuItem>(name, ignoreCase: false, out var item) || !Enum.IsDefined(item) ||
                char.IsAsciiDigit(name[0]))
                unknownSearchMenu[name] = value?.DeepClone();
            else
                visibilities[item] = ReadEnum(value, MenuItemVisibility.Shown);
        }
        return visibilities.ToImmutable();
    }

    /// <summary>A limit that cannot be read keeps its default, and the others still load.</summary>
    private static WarningLimits ReadWarnings(JsonObject limits, WarningLimits defaults)
    {
        return new()
        {
            DriveWeeks = Limit("driveWeeks", defaults.DriveWeeks, WarningLimits.MostWeeks),
            FileWrites = Limit("fileWrites", defaults.FileWrites, WarningLimits.MostWrites),
            CopiedIntoItself = ReadBoolean(limits["copiedIntoItself"]) ?? defaults.CopiedIntoItself,
            ProgramGibibytes = Limit("programGibibytes", defaults.ProgramGibibytes, WarningLimits.MostGibibytes),
            FolderGibibytes = Limit("folderGibibytes", defaults.FolderGibibytes, WarningLimits.MostGibibytes),
            FileGibibytes = Limit("fileGibibytes", defaults.FileGibibytes, WarningLimits.MostGibibytes)
        };

        WarningLimit Limit(string name, WarningLimit fallback, int most) => limits[name] is JsonObject limit
            ? new(ReadBoolean(limit["on"]) ?? fallback.IsOn,
                limit["value"] is JsonValue number && number.TryGetValue(out int value) && value >= 1 && value <= most ? value : fallback.Value)
            : fallback;
    }

    private static ImmutableDictionary<string, DateTimeOffset> ReadWarnedWrites(JsonObject warned) =>
        Preferences.NoWarnedWrites.SetItems(warned.Take(MaxWarnedWrites)
            .Select(static entry => (Subject: entry.Key, Time: ReadTime(entry.Value)))
            .Where(static entry => entry.Time is not null)
            .Select(static entry => KeyValuePair.Create(entry.Subject, entry.Time!.Value)));

    private static bool? ReadBoolean(JsonNode? value) =>
        value is JsonValue flag && flag.TryGetValue(out bool read) ? read : null;

    private static DateTimeOffset? ReadTime(JsonNode? value) =>
        ReadText(value) is { } text && DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var time) ? time : null;

    private static T ReadEnum<T>(JsonNode? value, T fallback) where T : struct, Enum =>
        value is JsonValue text && text.TryGetValue(out string? name) &&
        Enum.TryParse<T>(name, ignoreCase: false, out var parsed) && Enum.IsDefined(parsed) && !char.IsAsciiDigit(name[0])
            ? parsed : fallback;

    private static string? ReadText(JsonNode? value) =>
        value is JsonValue text && text.TryGetValue(out string? read) && read.Length <= MaxTextChars ? read : null;

    // Any well-formed tag stays, so a language a later version saved survives this version's saves; the window
    // chooses Windows default for a tag it does not ship.
    private static string? ReadLanguage(JsonNode? value) =>
        ReadText(value) is { Length: > 0 and <= 35 } tag && tag.All(static letter => char.IsAsciiLetterOrDigit(letter) || letter == '-')
            ? tag : null;

    private static Shortcut? ReadGlobalShortcut(JsonNode? value) =>
        ReadText(value) is { } text && ParseShortcut(text) is { } key && GlobalShortcuts.Accepts(key) ? key : null;

    private static int? ReadPerDevice(JsonNode? value) =>
        value is JsonValue number && number.TryGetValue(out int count) && count is >= 1 and <= FileOperations.MaximumPerDevice
            ? count : null;

    /// <summary>A command this version does not know keeps its keys in the file; a key that cannot be read is left out.</summary>
    private static ImmutableDictionary<CommandId, ImmutableArray<Shortcut>> ReadShortcuts(JsonObject commands,
        JsonObject unknownShortcuts)
    {
        var shortcuts = ImmutableDictionary.CreateBuilder<CommandId, ImmutableArray<Shortcut>>();
        foreach (var (name, value) in commands)
        {
            if (!Enum.TryParse<CommandId>(name, ignoreCase: false, out var id) || !Enum.IsDefined(id) ||
                char.IsAsciiDigit(name[0]))
            {
                unknownShortcuts[name] = value?.DeepClone();
                continue;
            }
            if (value is not JsonArray keys)
                continue;
            var read = ImmutableArray.CreateBuilder<Shortcut>();
            foreach (var key in keys)
            {
                if (ReadText(key) is { } text && ParseShortcut(text) is { } shortcut && !read.Contains(shortcut))
                    read.Add(shortcut);
                if (read.Count == MaxShortcutsPerCommand)
                    break;
            }
            shortcuts[id] = read.ToImmutable();
        }
        return shortcuts.ToImmutable();
    }

    // A shortcut is written as its modifiers and the key's name, such as "Ctrl+Shift+F5". A key without a name
    // is written as its number.
    private static readonly (string Name, VirtualKeyModifiers Modifier)[] Modifiers =
    [
        ("Ctrl", VirtualKeyModifiers.Control),
        ("Alt", VirtualKeyModifiers.Menu),
        ("Shift", VirtualKeyModifiers.Shift),
        ("Win", VirtualKeyModifiers.Windows),
    ];

    private static string FormatShortcut(Shortcut shortcut) => string.Concat(
        string.Concat(Modifiers.Where(item => shortcut.Modifiers.HasFlag(item.Modifier)).Select(item => item.Name + "+")),
        shortcut.Key.ToString());

    private static Shortcut? ParseShortcut(string text)
    {
        var parts = text.Split('+');
        var modifiers = VirtualKeyModifiers.None;
        foreach (var part in parts[..^1])
        {
            var index = Array.FindIndex(Modifiers, item => item.Name == part);
            if (index < 0)
                return null;
            modifiers |= Modifiers[index].Modifier;
        }
        if (!Enum.TryParse<VirtualKey>(parts[^1], ignoreCase: false, out var key) || (int)key is <= 0 or > 254)
            return null;
        return new Shortcut(key, modifiers);
    }

    private byte[] Serialize(Preferences preferences)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("theme", preferences.Theme.ToString());
            if (preferences.Language is { } language)
                writer.WriteString("language", language);
            writer.WriteString("editor", preferences.Editor);
            writer.WriteString("viewer", preferences.Viewer);
            writer.WriteStartObject("comparisonTool");
            writer.WriteString("program", preferences.Comparison.Program);
            writer.WriteString("arguments", preferences.Comparison.Arguments);
            writer.WriteEndObject();
            writer.WriteString("existingFiles", preferences.ExistingFiles.ToString());
            writer.WriteBoolean("verifyCopies", preferences.VerifyCopies);
            writer.WriteNumber("transfersPerDevice", preferences.TransfersPerDevice);
            writer.WriteNumber("deletesPerDevice", preferences.DeletesPerDevice);
            writer.WriteStartObject("shortcuts");
            foreach (var (id, keys) in preferences.Shortcuts.OrderBy(static pair => pair.Key.ToString(), StringComparer.Ordinal))
            {
                writer.WriteStartArray(id.ToString());
                foreach (var key in keys)
                    writer.WriteStringValue(FormatShortcut(key));
                writer.WriteEndArray();
            }
            WriteMembers(writer, _unknownShortcuts);
            writer.WriteEndObject();
            writer.WriteBoolean("keepRunning", preferences.KeepRunning);
            if (preferences.ShowCommanderShortcut is { } commanderKey)
                writer.WriteString("showCommanderShortcut", FormatShortcut(commanderKey));
            if (preferences.ShowSearchShortcut is { } searchKey)
                writer.WriteString("showSearchShortcut", FormatShortcut(searchKey));
            writer.WriteString("sizeFormat", preferences.SizeFormat.ToString());
            writer.WriteString("dateFormat", preferences.DateFormat.ToString());
            writer.WriteBoolean("showKeyBar", preferences.ShowKeyBar);
            writer.WriteBoolean("showIcons", preferences.ShowIcons);
            writer.WriteBoolean("checkForUpdates", preferences.CheckForUpdates);
            if (preferences.LastUpdateCheck is { } checkedAt)
                writer.WriteString("lastUpdateCheck", checkedAt.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteBoolean("hasShownRunningNotice", preferences.HasShownRunningNotice);
            WriteWarnings(writer, preferences.Warnings);
            writer.WriteStartObject("warnedWrites");
            foreach (var (subject, time) in preferences.WarnedWrites)
                writer.WriteString(subject, time.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
            writer.WriteBoolean("searchAsYouType", preferences.SearchAsYouType);
            writer.WriteBoolean("showEverythingWhenEmpty", preferences.ShowEverythingWhenEmpty);
            writer.WriteBoolean("selectQueryOnClick", preferences.SelectQueryOnClick);
            writer.WriteBoolean("selectQueryOnActivation", preferences.SelectQueryOnActivation);
            writer.WriteBoolean("maskSelectsFolders", preferences.MaskSelectsFolders);
            writer.WriteStartObject("searchMenu");
            foreach (var item in Enum.GetValues<SearchMenuItem>())
                writer.WriteString(item.ToString(), preferences.SearchMenu.GetValueOrDefault(item).ToString());
            WriteMembers(writer, _unknownSearchMenu);
            writer.WriteEndObject();
            WriteMembers(writer, _unknown);
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteWarnings(Utf8JsonWriter writer, WarningLimits warnings)
    {
        writer.WriteStartObject("warnings");
        Write("driveWeeks", warnings.DriveWeeks);
        Write("fileWrites", warnings.FileWrites);
        writer.WriteBoolean("copiedIntoItself", warnings.CopiedIntoItself);
        Write("programGibibytes", warnings.ProgramGibibytes);
        Write("folderGibibytes", warnings.FolderGibibytes);
        Write("fileGibibytes", warnings.FileGibibytes);
        writer.WriteEndObject();

        void Write(string name, WarningLimit limit)
        {
            writer.WriteStartObject(name);
            writer.WriteBoolean("on", limit.IsOn);
            writer.WriteNumber("value", limit.Value);
            writer.WriteEndObject();
        }
    }

    private static void WriteMembers(Utf8JsonWriter writer, JsonObject members)
    {
        foreach (var (name, value) in members)
        {
            writer.WritePropertyName(name);
            if (value is null)
                writer.WriteNullValue();
            else
                value.WriteTo(writer);
        }
    }
}
