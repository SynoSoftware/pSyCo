using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Syno.SyCo;
using Windows.System;

/// <summary>
/// The catalogue and the choice of language, without a window. A key the source asks for and the catalogue lacks shows
/// as its dotted name on screen, and a catalogue that does not parse shows every caption so.
/// </summary>
static partial class LanguageChecks
{
    internal static void Check()
    {
        var english = Strings.Read(Strings.English)
            ?? throw new InvalidOperationException("The assembly does not embed en.json.");
        var keys = english.SelectMany(group => group.Value.Keys.Select(key => group.Key + "." + key)).ToHashSet();

        var used = UsedKeys();
        var missing = used.Where(key => !keys.Contains(key)).Order().ToArray();
        Require(missing.Length == 0, "The source asks for keys that en.json lacks: " + string.Join(", ", missing));
        var unused = keys.Where(key => !used.Contains(key)).Order().ToArray();
        Require(unused.Length == 0, "en.json holds keys that no source asks for: " + string.Join(", ", unused));

        foreach (var (group, messages) in english)
        {
            foreach (var (key, one) in messages.Where(static message => message.Key.EndsWith("_one", StringComparison.Ordinal)))
            {
                var other = key[..^"_one".Length] + "_other";
                Require(messages.TryGetValue(other, out var many) &&
                    Strings.Placeholders(one.Format).SetEquals(Strings.Placeholders(many.Format)),
                    $"{group}.{key} has no _other form, or its placeholders differ from it.");
            }
            foreach (var key in messages.Keys.Where(static key => key.EndsWith("_other", StringComparison.Ordinal)))
                Require(messages.ContainsKey(key[..^"_other".Length] + "_one"), $"{group}.{key} has no _one form.");
        }

        var reference = Flatten(english);
        CheckAccessKeys(Strings.English, reference);
        foreach (var language in Strings.Languages)
        {
#if DEBUG
            if (language == Strings.Pseudo)
                continue;
#endif
            if (language != Strings.English)
                CheckShipped(language, reference);
        }

        Require(Strings.FormatCount("status", "operations", 1) == string.Format(CultureInfo.CurrentCulture, english["status"]["operations_one"], 1L) &&
                Strings.FormatCount("status", "operations", 0) == string.Format(CultureInfo.CurrentCulture, english["status"]["operations_other"], 0L) &&
                Strings.FormatCount("status", "operations", 2) == string.Format(CultureInfo.CurrentCulture, english["status"]["operations_other"], 2L),
            "A counted message did not take its _one form for 1 and its _other form for 0 and 2.");
        Require(Strings.LanguageName(null) == english["languages"]["windows_default"].Format &&
                Strings.LanguageName(Strings.English) == "English" && Strings.LanguageName("es") == "Spanish (Español)" &&
                Strings.LanguageName("nl") == "Dutch (Nederlands)" && Strings.LanguageName("tr") == "Turkish (Türkçe)",
            "A language list did not name a language in English with its own name in brackets.");
        Require(Strings.ShortcutText(VirtualKey.Delete, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift) == "Ctrl+Shift+Delete" &&
                Strings.ShortcutText(VirtualKey.Number1, VirtualKeyModifiers.Control) == "Ctrl+1" && Strings.ShortcutText(null) == "",
            "A key combination was not worded from the keys group, or a digit key showed its enum name.");

        Require(Throws(() => Strings.Parse(Stream("""{ "menu": { "file": "File", "file": "Folder" } }"""))),
            "A catalogue that repeats a key loaded, keeping one of the two messages without a word.");
        Require(Throws(() => Strings.Parse(Stream("""{ "menu": { "file": "File {0" } }"""))),
            "A catalogue with a broken placeholder loaded.");
        Require(Strings.Get("menu", "absent") == "menu.absent", "A missing message did not show its dotted key.");
        Require(Strings.Caption(CommandId.SelectAll) == english["commands"]["select_all"].Format,
            "A command's caption is not the message named by its identity.");

        Require(Strings.Choose("en", ["fr-FR"]) == "en", "A saved language lost to the Windows language.");
        Require(Strings.Choose("en-GB", ["fr-FR"]) == "en", "A saved regional language did not choose its parent language.");
        Require(Strings.Choose(null, ["fr-FR", "en-US"]) == "en",
            "Windows default skipped a Windows language whose parent ships.");
        Require(Strings.Choose(null, ["fr-FR"]) == "en", "No shipped Windows language did not end in English.");
        Require(Strings.Match("tr-TR") == "tr", "A regional Windows tag did not match its shipped parent language.");
        Require(Strings.Match("fr") is null && Strings.Choose("fr", ["en-US"]) == "en",
            "A saved language the window does not ship was not read as Windows default.");
#if DEBUG
        Require(Strings.Choose(null, ["fr-FR", "qps-ploc", "en-US"]) == Strings.Pseudo,
            "Windows default took a later Windows language over the first shipped one.");
        Require(Strings.Choose("fr", ["qps-ploc"]) == Strings.Pseudo,
            "A saved language the window does not ship chose English instead of Windows default.");
        foreach (var (group, messages) in english)
        {
            foreach (var (key, message) in messages)
            {
                var pseudo = Strings.PseudoText(key, message.Format);
                Require(Strings.Placeholders(pseudo).SetEquals(Strings.Placeholders(message.Format)),
                    $"The pseudo-language lost a placeholder of {group}.{key}.");
                Require(key.EndsWith("_key", StringComparison.Ordinal) ? pseudo == message.Format : pseudo.Length > message.Format.Length,
                    $"The pseudo-language changed the access key {group}.{key}, or did not lengthen the message.");
            }
        }
#endif
    }

    /// <summary>
    /// A shipped catalogue against English, as gozler-ui's catalogue test checks it. A gap shows on screen only in that
    /// language, as a dotted key, so the check names every gap instead of the first.
    /// </summary>
    private static void CheckShipped(string language, Dictionary<string, string> english)
    {
        Dictionary<string, Dictionary<string, CompositeFormat>>? catalogue;
        try
        {
            catalogue = Strings.Read(language);
        }
        catch (Exception error) when (error is InvalidDataException or FormatException or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException($"{language}.json does not load, so every caption shows its dotted key: {error.Message}");
        }
        Require(catalogue is not null, $"The assembly does not embed {language}.json, which Strings.Languages ships.");
        var messages = Flatten(catalogue!);
        var extra = messages.Keys.Where(key => !english.ContainsKey(key)).Order().ToArray();
        Require(extra.Length == 0, $"{language}.json holds keys that en.json lacks: " + string.Join(", ", extra));
        var missing = english.Keys.Where(key => !messages.ContainsKey(key)).Order().ToArray();
        Require(missing.Length == 0,
            $"{language}.json lacks {missing.Length} keys of en.json, which show as their dotted names: " + string.Join(", ", missing));
        var differing = messages.Where(message => !Strings.Placeholders(message.Value).SetEquals(Strings.Placeholders(english[message.Key])))
            .Select(message => message.Key).Order().ToArray();
        Require(differing.Length == 0,
            $"{language}.json has other placeholders than en.json, so these messages are left out: " + string.Join(", ", differing));
        CheckAccessKeys(language, messages);
    }

    // An access key is the one letter that Alt and the key press.
    private static void CheckAccessKeys(string language, Dictionary<string, string> messages)
    {
        var wrong = messages.Where(message => message.Key.EndsWith("_key", StringComparison.Ordinal) && message.Value.Length != 1)
            .Select(message => message.Key).Order().ToArray();
        Require(wrong.Length == 0, $"{language}.json has access keys that are not one character: " + string.Join(", ", wrong));
    }

    /// <summary>The messages of a catalogue by their dotted keys, such as <c>menu.file</c>.</summary>
    private static Dictionary<string, string> Flatten(Dictionary<string, Dictionary<string, CompositeFormat>> catalogue) =>
        catalogue.SelectMany(group => group.Value.Select(message => (Key: group.Key + "." + message.Key, message.Value.Format)))
            .ToDictionary(message => message.Key, message => message.Format);

    /// <summary>
    /// The keys the source asks for: each call of Strings.Get, Format or FormatCount with a literal group and key, each
    /// XAML binding of Catalogue.Text.Get, every command's caption, and every shipped language's name.
    /// </summary>
    private static HashSet<string> UsedKeys()
    {
        var used = Enum.GetValues<CommandId>().Select(static id => "commands." + Strings.KeyOf(id)).ToHashSet();
        foreach (var language in Strings.Languages)
        {
#if DEBUG
            if (language == Strings.Pseudo)
                continue;
#endif
            used.Add("languages." + language.Replace('-', '_').ToLowerInvariant());
        }
        var source = Path.GetFullPath(Path.Join(Path.GetDirectoryName(ThisFile())!, "..", "src"));
        var files = Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories)
            .Where(static file => file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".xaml", StringComparison.Ordinal))
            .Where(static file => !file.Contains(@"\obj\", StringComparison.Ordinal) && !file.Contains(@"\bin\", StringComparison.Ordinal));
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (Match binding in TextBinding().Matches(text))
                used.Add(binding.Groups[1].Value + "." + binding.Groups[2].Value);
            foreach (Match call in TextCall().Matches(text))
            {
                var key = call.Groups[2].Value + "." + call.Groups[3].Value;
                if (call.Groups[1].Value == "FormatCount")
                {
                    used.Add(key + "_one");
                    used.Add(key + "_other");
                }
                else
                    used.Add(key);
            }
        }
        return used;
    }

    // Strings.Get("group", "key"), and the same calls without "Strings." inside Strings itself.
    [GeneratedRegex("""(?<![\w.])(?:Strings\.)?(Get|Format|FormatCount)\(\s*"([a-z0-9_]+)"\s*,\s*"([a-z0-9_]+)"\s*[,)]""")]
    private static partial Regex TextCall();

    // XAML's {x:Bind Catalogue.Text.Get('group', 'key'), Mode=OneWay}.
    [GeneratedRegex("""Text\.Get\('([a-z0-9_]+)',\s*'([a-z0-9_]+)'\)""")]
    private static partial Regex TextBinding();

    private static string ThisFile([CallerFilePath] string path = "") => path;

    private static MemoryStream Stream(string json) => new(Encoding.UTF8.GetBytes(json));

    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (Exception error) when (error is InvalidDataException or FormatException or System.Text.Json.JsonException)
        {
            return true;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
