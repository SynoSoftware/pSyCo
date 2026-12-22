using System.Text.Json;
using Syno.SyCo.Models;

namespace Syno.SyCo.Services.Storage;

/// <summary>What reading a tab file gave.</summary>
internal abstract record TabSetRead
{
    /// <param name="LeftOut">The saved tabs that could not be read, which the set leaves out.</param>
    internal sealed record Loaded(TabSet Tabs, int LeftOut) : TabSetRead;

    /// <param name="Reason">Windows' reason, in the language of Windows.</param>
    internal sealed record Unreadable(string Reason) : TabSetRead;

    internal sealed record TooLarge : TabSetRead;

    /// <summary>The file is no JSON object, or it holds no tab with a readable full folder path.</summary>
    internal sealed record NoTabs : TabSetRead;
}

/// <summary>
/// A file of both sides' folder tabs that the person chooses, as Total Commander's "Save tabs on both sides to file"
/// writes it. Each tab is written as the view state writes a saved tab. The file comes from anywhere, so its size is
/// bounded, each tab is checked as the view state checks it, and unknown fields are ignored.
/// </summary>
internal static class TabSetFile
{
    internal const int MaxFileBytes = 8 * 1024 * 1024;
    internal const string Extension = ".json";

    internal static TabSetRead Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaxFileBytes)
                return new TabSetRead.TooLarge();
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            using var document = JsonDocument.Parse(FileText.Decode(bytes));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new TabSetRead.NoTabs();
            var (left, leftOut) = ReadSide(root, "left");
            var (right, rightOut) = ReadSide(root, "right");
            return left is null && right is null ? new TabSetRead.NoTabs()
                : new TabSetRead.Loaded(new TabSet(left, right), leftOut + rightOut);
        }
        // Reading a text throws InvalidOperationException for an escape such as \ud800 that is half a character.
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return new TabSetRead.NoTabs();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new TabSetRead.Unreadable(error.Message);
        }
    }

    private static (SideTabs? Side, int LeftOut) ReadSide(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var side) || side.ValueKind != JsonValueKind.Object ||
            !side.TryGetProperty("tabs", out var array) || array.ValueKind != JsonValueKind.Array)
            return (null, 0);
        var (tabs, activeIndex) = ViewStateFile.ReadTabs(array, side.TryGetProperty("activeTabIndex", out var index) ? index : default);
        var leftOut = array.GetArrayLength() - tabs.Length;
        return (tabs.IsEmpty ? null : new SideTabs(tabs, activeIndex), leftOut);
    }

    /// <exception cref="IOException">The file could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">Windows refused to write the file.</exception>
    internal static void Write(string path, TabSet set)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        WriteSide(writer, "left", set.Left);
        WriteSide(writer, "right", set.Right);
        writer.WriteEndObject();
    }

    private static void WriteSide(Utf8JsonWriter writer, string name, SideTabs? side)
    {
        if (side is null)
            return;
        writer.WriteStartObject(name);
        ViewStateFile.WriteTabs(writer, "tabs", side.Tabs);
        writer.WriteNumber("activeTabIndex", side.ActiveIndex);
        writer.WriteEndObject();
    }
}
