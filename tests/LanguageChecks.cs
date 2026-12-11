using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Syno.SyCo;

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
        Require(Strings.Match("tr") is null && Strings.Choose("tr", ["en-US"]) == "en",
            "A saved language the window does not ship was not read as Windows default.");
#if DEBUG
        Require(Strings.Choose(null, ["fr-FR", "qps-ploc", "en-US"]) == Strings.Pseudo,
            "Windows default took a later Windows language over the first shipped one.");
        Require(Strings.Choose("tr", ["qps-ploc"]) == Strings.Pseudo,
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
