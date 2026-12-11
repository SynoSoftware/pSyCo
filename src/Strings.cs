using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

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

    /// <summary>The languages the window ships, in the order the language lists show them.</summary>
    internal static ImmutableArray<string> Languages { get; } =
#if DEBUG
        [English, Pseudo];
#else
        [English];
#endif

    private static Messages _current = Messages.Load(English);
    private static Syno.TableView.Strings? _table;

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
        Changed?.Invoke();
    }

    // Enumerated only when no saved language decides.
    private static IEnumerable<string> WindowsLanguages()
    {
        foreach (var tag in Windows.System.UserProfile.GlobalizationPreferences.Languages)
            yield return tag;
    }

    /// <summary>The message, or its dotted key, such as <c>menu.file</c>, when the language lacks it.</summary>
    internal static string Get(string group, string key) => _current.Find(group, key)?.Format ?? group + "." + key;

    /// <summary>The message with its numbered placeholders filled, formatted for the Windows region.</summary>
    internal static string Format(string group, string key, params object?[] values) =>
        _current.Find(group, key) is { } format ? string.Format(CultureInfo.CurrentCulture, format, values) : group + "." + key;

    /// <summary>
    /// A counted message: <c>key_one</c> for a count of 1 and <c>key_other</c> otherwise, with the count as
    /// <c>{0}</c> and <paramref name="values"/> after it. The rule holds for English and Spanish; a language with other
    /// plural forms needs its rule first.
    /// </summary>
    internal static string FormatCount(string group, string key, long count, params object?[] values) =>
        Format(group, key + (count == 1 ? "_one" : "_other"), [count, .. values]);

    /// <summary>A command's caption, the message <c>commands.&lt;its name in snake_case&gt;</c>.</summary>
    internal static string Caption(CommandId id) => Get("commands", KeyOf(id));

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
    /// A language as the language lists name it: in the current language, with its own name in brackets when that
    /// differs, so a person who chose a language they cannot read still finds their own.
    /// </summary>
    internal static string LanguageName(string tag)
    {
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
