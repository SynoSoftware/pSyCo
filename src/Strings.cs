using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Syno.SyCo.Commands;
using Windows.System;

namespace Syno.SyCo;

/// <summary>
/// The window's text in its language: the one source of every caption, read from the catalogues embedded from
/// <c>Resources/&lt;tag&gt;.json</c>. A key is a group and a name, such as <c>menu.file</c>. Numbers and dates in a
/// message follow the Windows regional format, which the language does not change. Any thread may read a message: a
/// loaded language never changes, and <see cref="Apply"/>, which runs on the window thread, replaces it whole.
/// </summary>
internal static partial class Strings
{
    internal const string English = "en";
#if DEBUG
    /// <summary>The tag Windows gives its long-text pseudo-locale: English made longer, to find clipped controls.</summary>
    internal const string Pseudo = "qps-ploc";
#endif

    /// <summary>The languages the window ships, in the order the language lists show them, English first, as gozler-ui's.</summary>
    internal static ImmutableArray<string> Languages { get; } =
#if DEBUG
        [English, "es", "nl", "tr", Pseudo];
#else
        [English, "es", "nl", "tr"];
#endif

    /// <summary>The choices of every language list, in order: null for Windows default, then each shipped language.</summary>
    internal static ImmutableArray<string?> LanguageChoices { get; } = [null, .. Languages];

    private static readonly Messages _english = Messages.Load(English);
    private static Messages _current = _english;
    private static Syno.TableView.Strings? _table;
    private static Syno.Settings.Strings? _settings;

    [ThreadStatic]
    private static bool t_inEnglish;

    // English while this thread runs InEnglish; otherwise the window's language.
    private static Messages Current => t_inEnglish ? _english : _current;

    /// <summary>The tag of the language the text is in.</summary>
    internal static string Language => _current.Language;

    /// <summary>The TableView library's own text in the same language; a view gives it to each <c>Table.Strings</c>.</summary>
    internal static Syno.TableView.Strings Table => _table ??= LoadTable();

    // The library names its languages by culture; a tag .NET does not know, as the pseudo-language may be, reads English.
    private static Syno.TableView.Strings LoadTable()
    {
        try
        {
            return Syno.TableView.Strings.Load(Language);
        }
        catch (CultureNotFoundException)
        {
            return Syno.TableView.Strings.Load(English);
        }
    }

    /// <summary>The Settings component's own text, such as Save and Cancel, in the same language; the Settings page takes it.</summary>
    internal static Syno.Settings.Strings Settings => _settings ??= LoadSettings();

    // As for the table: a tag .NET does not know reads English.
    private static Syno.Settings.Strings LoadSettings()
    {
        try
        {
            return Syno.Settings.Strings.Load(Language);
        }
        catch (CultureNotFoundException)
        {
            return Syno.Settings.Strings.Load(English);
        }
    }

    /// <summary>
    /// Raised after the language changed. <see cref="Catalogue"/> announces it to XAML's bindings; a view sets again the
    /// text that its code builds.
    /// </summary>
    internal static event Action? Changed;

    /// <summary>
    /// The language that <paramref name="saved"/>, the person's choice, gives: the saved language or its parent,
    /// else the first Windows display language the window ships or its parent, else English. A saved tag the
    /// window does not ship, such as one a later version saved, chooses as Windows default does.
    /// </summary>
    internal static string Choose(string? saved, IEnumerable<string> windowsLanguages) =>
        Match(saved) ?? windowsLanguages.Select(Match).FirstOrDefault(match => match is not null) ?? English;

    /// <summary>The shipped language for <paramref name="tag"/>, the tag itself or its nearest parent, as pt for pt-BR; null for none.</summary>
    internal static string? Match(string? tag)
    {
        for (var candidate = tag; !string.IsNullOrEmpty(candidate); candidate = Parent(candidate))
        {
            foreach (var language in Languages)
            {
                if (string.Equals(language, candidate, StringComparison.OrdinalIgnoreCase))
                    return language;
            }
        }
        return null;
    }

    private static bool _hasChoice;
    private static string? _choice;

    /// <summary>
    /// Shows the text in the language that <paramref name="saved"/>, the setting, chooses. Nothing runs when the setting
    /// is the one already applied, so a change of another setting costs nothing.
    /// </summary>
    internal static void Apply(string? saved)
    {
        if (_hasChoice && saved == _choice)
            return;
        _hasChoice = true;
        _choice = saved;
        var language = Choose(saved, WindowsLanguages());
        if (language == Language)
            return;
        _current = Messages.Load(language);
        _table = null;
        _settings = null;
        Changed?.Invoke();
    }

    // Enumerated only when no saved language decides.
    private static IEnumerable<string> WindowsLanguages()
    {
        foreach (var tag in Windows.System.UserProfile.GlobalizationPreferences.Languages)
            yield return tag;
    }

    /// <summary>The message, or its dotted key, such as <c>menu.file</c>, when the language lacks it.</summary>
    internal static string Get(string group, string key) => Current.Find(group, key)?.Format ?? group + "." + key;

    /// <summary>The message with its numbered placeholders filled, formatted for the Windows region.</summary>
    internal static string Format(string group, string key, params object?[] values) =>
        Current.Find(group, key) is { } format ? string.Format(CultureInfo.CurrentCulture, format, values) : group + "." + key;

    /// <summary>
    /// The text that <paramref name="word"/> builds, with every message it reads in English whatever the language: for
    /// text that a bug report quotes, such as the index service report. Only the calling thread reads English meanwhile.
    /// </summary>
    internal static string InEnglish(Func<string> word)
    {
        var outer = t_inEnglish;
        t_inEnglish = true;
        try
        {
            return word();
        }
        finally
        {
            t_inEnglish = outer;
        }
    }

    /// <summary>
    /// A counted message: <c>key_one</c> for a count of 1 and <c>key_other</c> otherwise, with the count as
    /// <c>{0}</c> and <paramref name="values"/> after it. The rule holds for English, Dutch, Spanish and Turkish; a
    /// language with other plural forms needs its rule first.
    /// </summary>
    internal static string FormatCount(string group, string key, long count, params object?[] values) =>
        Format(group, key + (count == 1 ? "_one" : "_other"), [count, .. values]);

    /// <summary>A command's caption, the message <c>commands.&lt;its name in snake_case&gt;</c>.</summary>
    internal static string Caption(CommandId id) => Get("commands", KeyOf(id));

    /// <summary>A command's caption as a menu and the title bar search show it: an ellipsis marks one that asks something before it acts.</summary>
    internal static string MenuText(CommandId id) => id is CommandId.Rename or CommandId.Copy or CommandId.Move
        or CommandId.NewFolder or CommandId.Delete
        or CommandId.SelectByMask or CommandId.UnselectByMask or CommandId.MultiRename or CommandId.SynchronizeFolders
        or CommandId.SaveListing or CommandId.NewFile or CommandId.ChangeAttributes or CommandId.Unlock
        or CommandId.OpenWith or CommandId.CopyToSameFolder or CommandId.CreateShortcut
        or CommandId.CreateChecksums
        or CommandId.Pack or CommandId.Unpack
        or CommandId.RenameTab or CommandId.SaveTabs or CommandId.LoadTabs or CommandId.AddTabsFromFile
        or CommandId.FindDuplicates or CommandId.SelectDuplicates or CommandId.FilterByMask
        or CommandId.SaveSelectionToFile or CommandId.LoadSelectionFromFile
        ? Caption(id) + "…" : Caption(id);

    internal static string KeyOf(CommandId id)
    {
        var name = id.ToString();
        var key = new StringBuilder(name.Length + 8);
        foreach (var letter in name)
        {
            if (char.IsUpper(letter) && key.Length > 0)
                key.Append('_');
            key.Append(char.ToLowerInvariant(letter));
        }
        return key.ToString();
    }

    /// <summary>
    /// A choice of <see cref="LanguageChoices"/> as the language lists name it: a language in the current language, with
    /// its own name in brackets when that differs, so a person who chose a language they cannot read still finds their
    /// own. The own name comes from Windows, so listing the languages reads no other catalogue.
    /// </summary>
    internal static string LanguageName(string? choice)
    {
        if (choice is not { } tag)
            return Get("languages", "windows_default");
#if DEBUG
        if (tag == Pseudo)
            return tag;
#endif
        var name = Get("languages", tag.Replace('-', '_').ToLowerInvariant());
        var own = CultureInfo.GetCultureInfo(tag).NativeName;
        // Invariant casing keeps .NET from opening a collator for each language, which it would then hold.
        own = char.ToUpperInvariant(own[0]) + own[1..];
        return name == own ? name : Format("languages", "choice", name, own);
    }

    /// <summary>
    /// A key combination as menus, tooltips and the shortcut editor show it, such as Ctrl+Shift+F5; empty for none.
    /// A key whose name Windows translates, such as Delete or Home, takes it from the <c>keys</c> group.
    /// </summary>
    internal static string ShortcutText(Shortcut? shortcut) => shortcut switch
    {
        { } key => string.Concat(
            key.Modifiers.HasFlag(VirtualKeyModifiers.Control) ? Get("keys", "ctrl") : "",
            key.Modifiers.HasFlag(VirtualKeyModifiers.Menu) ? Get("keys", "alt") : "",
            key.Modifiers.HasFlag(VirtualKeyModifiers.Shift) ? Get("keys", "shift") : "",
            key.Modifiers.HasFlag(VirtualKeyModifiers.Windows) ? Get("keys", "win") : "",
            key.Key switch
            {
                VirtualKey.Back => Get("keys", "backspace"),
                VirtualKey.Enter => Get("keys", "enter"),
                VirtualKey.Escape => Get("keys", "escape"),
                VirtualKey.Space => Get("keys", "space"),
                VirtualKey.Insert => Get("keys", "insert"),
                VirtualKey.Delete => Get("keys", "delete"),
                VirtualKey.Home => Get("keys", "home"),
                VirtualKey.End => Get("keys", "end"),
                VirtualKey.PageUp => Get("keys", "page_up"),
                VirtualKey.PageDown => Get("keys", "page_down"),
                VirtualKey.Up => Get("keys", "up"),
                VirtualKey.Down => Get("keys", "down"),
                VirtualKey.Left => Get("keys", "left"),
                VirtualKey.Right => Get("keys", "right"),
                VirtualKey.Add => Get("keys", "num_add"),
                VirtualKey.Subtract => Get("keys", "num_subtract"),
                VirtualKey.Multiply => Get("keys", "num_multiply"),
                VirtualKey.Divide => Get("keys", "num_divide"),
                >= VirtualKey.Number0 and <= VirtualKey.Number9 => (key.Key - VirtualKey.Number0).ToString(CultureInfo.InvariantCulture),
                >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 => Format("keys", "num_digit", key.Key - VirtualKey.NumberPad0),
                CommandTable.BackslashKey => "\\",
                // The other punctuation keys, named as on the US layout, which the shortcut editor can give a command.
                (VirtualKey)186 => ";",
                (VirtualKey)187 => "=",
                CommandTable.CommaKey => ",",
                (VirtualKey)189 => "-",
                (VirtualKey)190 => ".",
                (VirtualKey)191 => "/",
                (VirtualKey)192 => "`",
                (VirtualKey)219 => "[",
                (VirtualKey)221 => "]",
                (VirtualKey)222 => "'",
                _ => key.Key.ToString()
            }),
        null => string.Empty
    };

    /// <summary>A key with its modifiers as menus and tooltips show it, such as Shift+F3.</summary>
    internal static string ShortcutText(VirtualKey key, VirtualKeyModifiers modifiers = VirtualKeyModifiers.None) =>
        ShortcutText(new Shortcut(key, modifiers));

    /// <summary>A caption with the keys that run it, as a tooltip shows them, such as "Close Find (Esc)"; the caption alone for no keys.</summary>
    internal static string WithShortcut(string caption, string shortcut) =>
        shortcut.Length == 0 ? caption : Format("keys", "tip", caption, shortcut);

    /// <summary>
    /// The embedded catalogue of <paramref name="language"/>, or null when the window does not embed one. A
    /// catalogue that does not parse, repeats a key or holds a malformed placeholder throws: that is a build defect,
    /// which the catalogue check finds.
    /// </summary>
    internal static Dictionary<string, Dictionary<string, CompositeFormat>>? Read(string language)
    {
        using var stream = typeof(Strings).Assembly.GetManifestResourceStream(language + ".json");
        return stream is null ? null : Parse(stream);
    }

    internal static Dictionary<string, Dictionary<string, CompositeFormat>> Parse(Stream stream)
    {
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("A catalogue holds an object of groups.");
        var groups = new Dictionary<string, Dictionary<string, CompositeFormat>>(StringComparer.Ordinal);
        foreach (var group in document.RootElement.EnumerateObject())
        {
            if (group.Value.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"The group {group.Name} is not an object of messages.");
            var messages = new Dictionary<string, CompositeFormat>(StringComparer.Ordinal);
            foreach (var message in group.Value.EnumerateObject())
            {
                if (message.Value.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException($"The message {group.Name}.{message.Name} is not text.");
                // JsonDocument keeps both of two equal names, so a repeated key is found here.
                if (!messages.TryAdd(message.Name, CompositeFormat.Parse(message.Value.GetString()!)))
                    throw new InvalidDataException($"The key {group.Name}.{message.Name} appears twice.");
            }
            if (!groups.TryAdd(group.Name, messages))
                throw new InvalidDataException($"The group {group.Name} appears twice.");
        }
        return groups;
    }

    /// <summary>The numbers of the placeholders in a message, such as 0 and 1 in "{0} ({1})".</summary>
    internal static IReadOnlySet<string> Placeholders(string text) =>
        PlaceholderPattern().Matches(text).Where(match => match.Groups[1].Success).Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex(@"\{\{|\{(\d+)[^}]*\}")]
    private static partial Regex PlaceholderPattern();

    private static string? Parent(string tag) => tag.LastIndexOf('-') is > 0 and var end ? tag[..end] : null;

#if DEBUG
    /// <summary>
    /// The pseudo-language's form of an English message: accented letters, a message of up to 12 characters twice as
    /// long and a longer one half as long again, with its placeholders kept. An access key stays the letter it is.
    /// </summary>
    internal static string PseudoText(string key, string text)
    {
        const string plain = "aeiouyAEIOUYcnsCNS";
        const string accented = "áéíóúýÁÉÍÓÚÝçñšÇÑŠ";
        if (key.EndsWith("_key", StringComparison.Ordinal))
            return text;
        var result = new StringBuilder("[", text.Length * 2 + 2);
        for (var index = 0; index < text.Length; index++)
        {
            var letter = text[index];
            if (letter == '{' && text.IndexOf('}', index) is var end and > 0 && !text.AsSpan(index).StartsWith("{{"))
            {
                result.Append(text, index, end - index + 1);
                index = end;
            }
            else if ((letter == '{' || letter == '}') && index + 1 < text.Length && text[index + 1] == letter)
            {
                result.Append(letter, 2);
                index++;
            }
            else
                result.Append(plain.IndexOf(letter) is var at and >= 0 ? accented[at] : letter);
        }
        var length = text.Length <= 12 ? text.Length * 2 : text.Length * 3 / 2;
        return result.Append('·', Math.Max(0, length - text.Length - 2)).Append(']').ToString();
    }
#endif

    /// <summary>One language's messages, each from that language or its parent language.</summary>
    private sealed class Messages(string language, Dictionary<string, Dictionary<string, CompositeFormat>> messages)
    {
        internal string Language { get; } = language;

        internal CompositeFormat? Find(string group, string key) =>
            messages.TryGetValue(group, out var named) && named.TryGetValue(key, out var format) ? format : null;

        /// <summary>
        /// A translated message whose key English lacks, or whose placeholders differ from English's, is left out, so a
        /// catalogue that English has moved past still loads. A message the language and its parent both lack shows as
        /// its dotted key.
        /// </summary>
        internal static Messages Load(string language)
        {
            var english = TryRead(English) ?? new();
#if DEBUG
            if (language == Pseudo)
            {
                return new(language, english.ToDictionary(group => group.Key, group => group.Value.ToDictionary(
                    message => message.Key, message => CompositeFormat.Parse(PseudoText(message.Key, message.Value.Format)))));
            }
#endif
            var chain = new List<string>();
            for (var tag = language; tag is not null; tag = Parent(tag))
                chain.Insert(0, tag);
            var text = new Dictionary<string, Dictionary<string, CompositeFormat>>(StringComparer.Ordinal);
            foreach (var tag in chain)
            {
                if ((tag == English ? english : TryRead(tag)) is not { } translated)
                    continue;
                foreach (var (group, messages) in translated)
                {
                    foreach (var (key, format) in messages)
                    {
                        if (!english.TryGetValue(group, out var reference) || !reference.TryGetValue(key, out var source) ||
                            !Placeholders(format.Format).SetEquals(Placeholders(source.Format)))
                            continue;
                        if (!text.TryGetValue(group, out var target))
                            text.Add(group, target = new(StringComparer.Ordinal));
                        target[key] = format;
                    }
                }
            }
            return new(language, text);
        }

        // At run time a catalogue that cannot be read gives no messages, so its keys show and nothing else fails.
        private static Dictionary<string, Dictionary<string, CompositeFormat>>? TryRead(string language)
        {
            try
            {
                return Read(language);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or FormatException)
            {
                Trace.TraceWarning("The {0} catalogue cannot be read: {1}", language, error.Message);
                return null;
            }
        }
    }
}
