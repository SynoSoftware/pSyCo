using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Syno.Settings;

/// <summary>
/// The component's own text, such as Save and Cancel, from its embedded catalogues <c>Resources/&lt;tag&gt;.json</c>,
/// with parent-language and English fallback, as TableView's <c>Strings</c> does. The host gives it to
/// <see cref="View.Strings"/>; the labels of the host's settings stay in the host's catalogue.
/// </summary>
public sealed class Strings
{
    private static readonly Lazy<Strings> Fallback = new(() =>
        new Strings(Read("en") ?? throw new InvalidDataException("The embedded English catalogue is missing."),
            CultureInfo.GetCultureInfo("en")));

    internal static Strings English => Fallback.Value;

    private readonly Dictionary<string, Dictionary<string, string>> _text;
    private readonly CultureInfo _culture;

    private Strings(Dictionary<string, Dictionary<string, string>> text, CultureInfo culture)
    {
        _text = text;
        _culture = culture;
    }

    /// <summary>The text in <paramref name="language"/>; a message it lacks reads from its parent language, then English.</summary>
    /// <exception cref="CultureNotFoundException">.NET does not know <paramref name="language"/>.</exception>
    public static Strings Load(string language)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        var culture = CultureInfo.GetCultureInfo(language);
        var text = English._text.ToDictionary(group => group.Key, group => new Dictionary<string, string>(group.Value));
        var languages = new Stack<string>();
        for (var current = culture; current.Name.Length > 0; current = current.Parent)
            languages.Push(current.Name);
        foreach (var name in languages)
        {
            if (name.Equals("en", StringComparison.OrdinalIgnoreCase) || Read(name) is not { } translated)
                continue;
            foreach (var group in translated)
            {
                if (!text.TryGetValue(group.Key, out var messages))
                    continue;
                foreach (var message in group.Value)
                {
                    // A translation with other placeholders than English would drop or invent a value, so English stays.
                    if (English._text[group.Key].TryGetValue(message.Key, out var english) &&
                        Placeholders(message.Value).SetEquals(Placeholders(english)))
                        messages[message.Key] = message.Value;
                }
            }
        }
        return new Strings(text, culture);
    }

    internal string FindSetting => Get("view", "find_setting");
    internal string AdvancedMode => Get("view", "advanced_mode");
    internal string On => Get("state", "on");
    internal string Off => Get("state", "off");
    internal string Browse => Get("row", "browse");
    internal string ChooseFolder => Get("row", "choose_folder");
    internal string ChooseFile => Get("row", "choose_file");
    internal string WholeNumber => Get("row", "whole_number");
    internal string Edit => Get("dialog", "edit");
    internal string EditTip(string title) => string.Format(_culture, Get("dialog", "edit_tip"), title);
    internal string Save => Get("dialog", "save");
    internal string Cancel => Get("dialog", "cancel");
    internal string CheckValues => Get("dialog", "check_values");

    private string Get(string group, string key) =>
        _text.TryGetValue(group, out var messages) && messages.TryGetValue(key, out var text) ? text : group + "." + key;

    private static HashSet<int> Placeholders(string value)
    {
        var indices = new HashSet<int>();
        for (var offset = 0; offset < value.Length; offset++)
        {
            if (value[offset] != '{')
                continue;
            if (offset + 1 < value.Length && value[offset + 1] == '{')
            {
                offset++;
                continue;
            }
            var start = ++offset;
            while (offset < value.Length && char.IsAsciiDigit(value[offset]))
                offset++;
            indices.Add(int.Parse(value.AsSpan(start, offset - start), CultureInfo.InvariantCulture));
        }
        return indices;
    }

    private static Dictionary<string, Dictionary<string, string>>? Read(string language)
    {
        var assembly = typeof(Strings).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.Equals(language + ".json", StringComparison.OrdinalIgnoreCase));
        if (resource is null)
            return null;
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var document = JsonDocument.Parse(stream);
        var text = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var group in document.RootElement.EnumerateObject())
        {
            var messages = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var message in group.Value.EnumerateObject())
            {
                var value = message.Value.GetString()
                    ?? throw new InvalidDataException($"Null message '{group.Name}.{message.Name}'.");
                _ = CompositeFormat.Parse(value);
                if (!messages.TryAdd(message.Name, value))
                    throw new InvalidDataException($"Duplicate message '{group.Name}.{message.Name}'.");
            }
            if (!text.TryAdd(group.Name, messages))
                throw new InvalidDataException($"Duplicate text group '{group.Name}'.");
        }
        return text;
    }
}
