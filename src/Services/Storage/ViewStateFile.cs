using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using Syno.SyCo.Models;

namespace Syno.SyCo.Services.Storage;

public sealed class ViewStateFile(string directory)
{
    private const int MaxFileBytes = 8 * 1024 * 1024;
    private const int MaxPathChars = 32_767;
    private readonly string _path = Path.Combine(directory, "view-state.json");
    private readonly Work _work = new();

    public Task<ViewStateLoad> LoadAsync() => Task.Run(Load);

    public Task SaveAsync(ViewState state) => _work.WriteAsync(() => Save(state));

    private ViewStateLoad Load()
    {
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var length = stream.Length;
            if (length > MaxFileBytes)
                throw new InvalidDataException("The view-state file is too large.");

            var bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The view-state file must contain an object.");

            var activeSide = Read(root, "activeSide");
            var splitter = Read(root, "splitter");
            var showHidden = Read(root, "showHiddenFiles");
            return new(new ViewState
            {
                Placement = ReadPlacement(Read(root, "placement")),
                ActiveSide = activeSide.ValueKind == JsonValueKind.String && activeSide.ValueEquals(nameof(Side.Right))
                    ? Side.Right : Side.Left,
                LeftFolder = ReadFolder(Read(root, "leftFolder")),
                RightFolder = ReadFolder(Read(root, "rightFolder")),
                LeftRecent = ReadFolders(Read(root, "leftRecent"), ViewState.SavedRecentLimit),
                RightRecent = ReadFolders(Read(root, "rightRecent"), ViewState.SavedRecentLimit),
                LeftSort = ReadSort(Read(root, "leftSort")),
                RightSort = ReadSort(Read(root, "rightSort")),
                Favorites = ReadFolders(Read(root, "favorites"), ViewState.FavoriteLimit),
                ShowHiddenFiles = showHidden.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? showHidden.GetBoolean() : ViewState.DefaultShowHiddenFiles,
                Splitter = splitter.ValueKind == JsonValueKind.Number &&
                    splitter.TryGetDouble(out var ratio) && ratio is > 0 and < 1 ? ratio : 0.5
            });
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(new ViewState());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return new(new ViewState(), error);
        }
    }

    private static JsonElement Read(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) ? value : default;

    private static int? ReadInt(JsonElement parent, string name)
    {
        var value = Read(parent, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    }

    private static WindowPlacement? ReadPlacement(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            ReadInt(value, "x") is not int x || ReadInt(value, "y") is not int y ||
            ReadInt(value, "width") is not int width || width <= 0 ||
            ReadInt(value, "height") is not int height || height <= 0)
            return null;

        return new WindowPlacement
        {
            X = x,
            Y = y,
            Width = width,
            Height = height,
            Maximized = Read(value, "maximized").ValueKind == JsonValueKind.True
        };
    }

    /// <summary>A missing or unknown sort reads as the listing's own order, so the panel still opens.</summary>
    private static EntrySort? ReadSort(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return null;
        var column = Read(value, "column");
        foreach (var known in Enum.GetValues<EntryColumn>())
        {
            if (column.ValueKind == JsonValueKind.String && column.ValueEquals(known.ToString()))
                return new EntrySort(known, Read(value, "descending").ValueKind == JsonValueKind.True);
        }
        return null;
    }

    private static string? ReadFolder(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || !value.TryGetBytesFromBase64(out var bytes) ||
            bytes.Length % sizeof(char) != 0 || bytes.Length > MaxPathChars * sizeof(char))
            return null;

        return new string(MemoryMarshal.Cast<byte, char>(bytes));
    }

    private static ImmutableArray<string> ReadFolders(JsonElement array, int limit)
    {
        if (array.ValueKind != JsonValueKind.Array)
            return [];

        var folders = ImmutableArray.CreateBuilder<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in array.EnumerateArray())
        {
            if (ReadFolder(value) is { } path && Path.IsPathFullyQualified(path) && seen.Add(path))
                folders.Add(path);
            if (folders.Count == limit)
                break;
        }
        return folders.ToImmutable();
    }

    private void Save(ViewState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                Write(stream, state);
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

    private static void Write(Stream stream, ViewState state)
    {
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteString("activeSide", state.ActiveSide.ToString());
        writer.WriteBoolean("showHiddenFiles", state.ShowHiddenFiles);
        WriteFolder(writer, "leftFolder", state.LeftFolder);
        WriteFolder(writer, "rightFolder", state.RightFolder);
        WriteFolders(writer, "leftRecent", state.LeftRecent);
        WriteFolders(writer, "rightRecent", state.RightRecent);
        WriteSort(writer, "leftSort", state.LeftSort);
        WriteSort(writer, "rightSort", state.RightSort);
        WriteFolders(writer, "favorites", state.Favorites);
        writer.WriteNumber("splitter", state.Splitter);
        if (state.Placement is { } placement)
        {
            writer.WriteStartObject("placement");
            writer.WriteNumber("x", placement.X);
            writer.WriteNumber("y", placement.Y);
            writer.WriteNumber("width", placement.Width);
            writer.WriteNumber("height", placement.Height);
            writer.WriteBoolean("maximized", placement.Maximized);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    private static void WriteFolder(Utf8JsonWriter writer, string name, string? folder)
    {
        if (folder is not null)
            writer.WriteBase64String(name, PathBytes(folder));
    }

    private static void WriteSort(Utf8JsonWriter writer, string name, EntrySort? sort)
    {
        if (sort is not { } order)
            return;
        writer.WriteStartObject(name);
        writer.WriteString("column", order.Column.ToString());
        writer.WriteBoolean("descending", order.Descending);
        writer.WriteEndObject();
    }

    private static void WriteFolders(Utf8JsonWriter writer, string name, ImmutableArray<string> folders)
    {
        if (folders.IsEmpty)
            return;

        writer.WriteStartArray(name);
        foreach (var folder in folders)
            writer.WriteBase64StringValue(PathBytes(folder));
        writer.WriteEndArray();
    }

    // Windows paths can contain UTF-16 code units that JSON strings cannot preserve.
    private static ReadOnlySpan<byte> PathBytes(string path) => MemoryMarshal.AsBytes(path.AsSpan());
}
