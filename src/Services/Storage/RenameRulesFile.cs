using System.Collections.Immutable;
using System.Text.Json;
using Syno.Files;
using Syno.SyCo.Models;

namespace Syno.SyCo.Services.Storage;

/// <summary>
/// Multi-Rename's saved renames and box histories, in a file of their own in the data folder. A save writes the
/// whole file to a temporary file that then replaces it. A member that a saved rename lacks, such as one an earlier
/// version did not write, keeps its default; a saved rename or history text that cannot be read leaves out only itself.
/// </summary>
internal sealed class RenameRulesFile(string directory)
{
    private const int MaxFileBytes = 4 * 1024 * 1024;
    private const int MaxTextChars = 2048;
    private const int MaxDigits = 10;
    private readonly string _path = Path.Combine(directory, "multi-rename.json");
    private readonly Work _work = new();

    /// <returns>The rules, and why the file could not be read when it could not; the rules are then empty.</returns>
    internal Task<(RenameRules Rules, Exception? Error)> LoadAsync() => Task.Run(Load);

    internal Task SaveAsync(RenameRules rules) => _work.WriteAsync(() => Save(rules));

    private (RenameRules, Exception?) Load()
    {
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaxFileBytes)
                throw new InvalidDataException("The Multi-Rename file is too large.");
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The Multi-Rename file must contain an object.");
            var history = Read(root, "history");
            return (new RenameRules
            {
                Saved = ReadSaved(Read(root, "saved")),
                NameMasks = ReadHistory(Read(history, "name")),
                ExtensionMasks = ReadHistory(Read(history, "extension")),
                Searches = ReadHistory(Read(history, "search")),
                Replacements = ReadHistory(Read(history, "replace")),
            }, null);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return (new RenameRules(), null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return (new RenameRules(), error);
        }
    }

    private static JsonElement Read(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

    private static ImmutableArray<SavedRename> ReadSaved(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
            return [];
        var saved = ImmutableArray.CreateBuilder<SavedRename>();
        foreach (var value in array.EnumerateArray())
        {
            if (ReadRename(value) is { } rename && !saved.Any(other => RenameRules.NameComparer.Equals(other.Name, rename.Name)))
                saved.Add(rename);
            if (saved.Count == RenameRules.SavedLimit)
                break;
        }
        return RenameRules.Sort(saved.ToImmutable());
    }

    /// <returns>Null when the entry has no usable name or a member of the wrong kind.</returns>
    private static SavedRename? ReadRename(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            Text(Read(value, "name")) is not { Length: > 0 and <= RenameRules.NameLimit } name)
            return null;
        var defaults = RenameFields.Default;
        var digits = Read(value, "digits");
        int? readDigits = digits.ValueKind switch
        {
            JsonValueKind.Undefined => defaults.Digits,
            JsonValueKind.Null => null,
            JsonValueKind.Number when digits.TryGetInt32(out var count) && count is >= 1 and <= MaxDigits => count,
            _ => 0,
        };
        if (readDigits == 0 ||
            TextOr(value, "nameMask", defaults.Name) is not { } nameMask ||
            TextOr(value, "extensionMask", defaults.Extension) is not { } extensionMask ||
            TextOr(value, "search", defaults.Search) is not { } search ||
            TextOr(value, "replace", defaults.Replacement) is not { } replacement ||
            FlagOr(value, "matchCase", defaults.MatchCase) is not { } matchCase ||
            FlagOr(value, "firstOnly", defaults.FirstOnly) is not { } firstOnly ||
            FlagOr(value, "includeExtension", defaults.IncludeExtension) is not { } includeExtension ||
            FlagOr(value, "regularExpression", defaults.RegularExpression) is not { } regularExpression ||
            FlagOr(value, "wholeName", defaults.WholeName) is not { } wholeName ||
            CaseOr(value, defaults.Case) is not { } kind ||
            NumberOr(value, "start", defaults.Start) is not { } start ||
            NumberOr(value, "step", defaults.Step) is not { } step)
            return null;
        return new(name, new RenameFields(nameMask, extensionMask, search, replacement, matchCase, firstOnly,
            includeExtension, regularExpression, wholeName, kind, start, step, readDigits));
    }

    private static string? Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= MaxTextChars } text ? text : null;

    private static string? TextOr(JsonElement parent, string name, string fallback) =>
        Read(parent, name) is { ValueKind: JsonValueKind.Undefined } ? fallback : Text(Read(parent, name));

    private static bool? FlagOr(JsonElement parent, string name, bool fallback) => Read(parent, name).ValueKind switch
    {
        JsonValueKind.Undefined => fallback,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static long? NumberOr(JsonElement parent, string name, long fallback)
    {
        var value = Read(parent, name);
        if (value.ValueKind == JsonValueKind.Undefined)
            return fallback;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) &&
            number is >= -999_999_999 and <= 999_999_999 ? number : null;
    }

    private static RenameCase? CaseOr(JsonElement parent, RenameCase fallback)
    {
        var value = Read(parent, "case");
        if (value.ValueKind == JsonValueKind.Undefined)
            return fallback;
        foreach (var known in Enum.GetValues<RenameCase>())
        {
            if (value.ValueKind == JsonValueKind.String && value.ValueEquals(known.ToString()))
                return known;
        }
        return null;
    }

    private static ImmutableArray<string> ReadHistory(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
            return [];
        var texts = ImmutableArray.CreateBuilder<string>();
        foreach (var value in array.EnumerateArray())
        {
            if (Text(value) is { Length: > 0 } text && !texts.Contains(text))
                texts.Add(text);
            if (texts.Count == RenameRules.HistoryLimit)
                break;
        }
        return texts.ToImmutable();
    }

    private void Save(RenameRules rules)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                Write(stream, rules);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, _path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Report the save failure even if its temporary file cannot be removed.
            }
            throw;
        }
    }

    private static void Write(Stream stream, RenameRules rules)
    {
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteStartArray("saved");
        foreach (var (name, fields) in rules.Saved)
        {
            writer.WriteStartObject();
            writer.WriteString("name", name);
            writer.WriteString("nameMask", fields.Name);
            writer.WriteString("extensionMask", fields.Extension);
            writer.WriteString("search", fields.Search);
            writer.WriteString("replace", fields.Replacement);
            writer.WriteBoolean("matchCase", fields.MatchCase);
            writer.WriteBoolean("firstOnly", fields.FirstOnly);
            writer.WriteBoolean("includeExtension", fields.IncludeExtension);
            writer.WriteBoolean("regularExpression", fields.RegularExpression);
            writer.WriteBoolean("wholeName", fields.WholeName);
            writer.WriteString("case", fields.Case.ToString());
            writer.WriteNumber("start", fields.Start);
            writer.WriteNumber("step", fields.Step);
            if (fields.Digits is { } digits)
                writer.WriteNumber("digits", digits);
            else
                writer.WriteNull("digits");
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteStartObject("history");
        WriteTexts(writer, "name", rules.NameMasks);
        WriteTexts(writer, "extension", rules.ExtensionMasks);
        WriteTexts(writer, "search", rules.Searches);
        WriteTexts(writer, "replace", rules.Replacements);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteTexts(Utf8JsonWriter writer, string name, ImmutableArray<string> texts)
    {
        writer.WriteStartArray(name);
        foreach (var text in texts)
            writer.WriteStringValue(text);
        writer.WriteEndArray();
    }
}
