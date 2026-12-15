using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Syno.Files;
using Syno.SyCo.Models;

namespace Syno.SyCo.Services.Storage;

public sealed class ViewStateFile(string directory)
{
    private const int MaxFileBytes = 8 * 1024 * 1024;
    private const int MaxPathChars = 32_767;
    private const int ColumnIdLimit = 64;
    private const string DayFormat = "yyyy-MM-dd";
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
                ViewerPlacement = ReadPlacement(Read(root, "viewerPlacement")),
                ActiveSide = activeSide.ValueKind == JsonValueKind.String && activeSide.ValueEquals(nameof(Side.Right))
                    ? Side.Right : Side.Left,
                Left = ReadSide(root, "left"),
                Right = ReadSide(root, "right"),
                Favorites = ReadFavorites(Read(root, "favorites")),
                RecentCommands = ReadCommands(Read(root, "recentCommands")),
                ShowHiddenFiles = showHidden.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? showHidden.GetBoolean() : ViewState.DefaultShowHiddenFiles,
                Splitter = splitter.ValueKind == JsonValueKind.Number &&
                    splitter.TryGetDouble(out var ratio) && ratio is > 0 and < 1 ? ratio : 0.5,
                Arrangement = ReadName(Read(root, "arrangement"), PanelArrangement.SideBySide),
                SearchInspector = ReadInspector(Read(root, "searchInspector")),
                Compare = ReadCompare(Read(root, "compare")),
                SearchFilterPane = ReadSearchFilterPane(Read(root, "searchFilterPane"))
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

    /// <summary>
    /// A side as the file keeps it: the tab the side shows in flat keys, which a file saved before tabs holds alone, and
    /// the other tabs in <c>InactiveTabs</c>. The shown tab goes back to its place among them. A shown folder that
    /// cannot be read leaves out only that tab, so the side shows a neighbour; a side with no readable tab has none.
    /// </summary>
    /// <param name="prefix">"left" or "right", the start of each of the side's keys.</param>
    private static SavedSide ReadSide(JsonElement root, string prefix)
    {
        var (tabs, shownIndex) = ReadTabs(Read(root, prefix + "InactiveTabs"), Read(root, prefix + "ActiveTabIndex"));
        var recent = ReadFolders(Read(root, prefix + "Recent"), ViewState.SavedRecentLimit);
        if (ReadFolder(Read(root, prefix + "Folder")) is not { } folder)
            return new(new SideTabs(tabs, Math.Clamp(shownIndex, 0, Math.Max(0, tabs.Length - 1))), recent);

        var shown = new SavedTab(folder, ReadSort(Read(root, prefix + "Sort")), ReadColumns(Read(root, prefix + "Columns")),
            ReadTabName(Read(root, prefix + "TabName")), ReadLock(root, prefix + "TabLock", prefix + "TabLocked"),
            ReadMaskFilter(Read(root, prefix + "MaskFilter")));
        shownIndex = Math.Clamp(shownIndex, 0, tabs.Length);
        return new(new SideTabs(tabs.Insert(shownIndex, shown), shownIndex), recent);
    }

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

    /// <summary>A missing pane reads as hidden, and an unreadable height as the default one, so the open state still loads.</summary>
    /// <summary>A missing or unreadable choice keeps its default, and the others still load.</summary>
    private static CompareChoices ReadCompare(JsonElement value)
    {
        var defaults = CompareChoices.Default;
        if (value.ValueKind != JsonValueKind.Object)
            return defaults;
        return new(Flag("caseSensitive", defaults.CaseSensitive), Flag("ignoreRepeatedSpaces", defaults.IgnoreRepeatedSpaces),
            Flag("onlyDifferences", defaults.OnlyDifferences),
            ReadInt(value, "context") is int context && context is >= 0 and <= CompareChoices.MaxContext ? context : defaults.Context);

        bool Flag(string name, bool fallback) => Read(value, name).ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback
        };
    }

    private static InspectorLayout ReadInspector(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return InspectorLayout.Default;
        var height = Read(value, "height");
        return new InspectorLayout(Read(value, "open").ValueKind == JsonValueKind.True,
            height.ValueKind == JsonValueKind.Number && height.TryGetDouble(out var pixels) &&
            pixels is > 0 and <= InspectorLayout.MaxHeight ? pixels : InspectorLayout.DefaultHeight);
    }

    /// <summary>A missing or damaged choice reads as its first choice, so the other choices still load.</summary>
    private static SearchFilterPane ReadSearchFilterPane(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return SearchFilterPane.Default;
        var attributes = default(AttributeFilters);
        var choices = Read(value, "attributes");
        if (choices.ValueKind == JsonValueKind.Object)
        {
            foreach (var (attribute, letter) in AttributeFilters.Listed)
                attributes = attributes.With(attribute, ReadName(Read(choices, letter.ToString()), AttributeChoice.Any));
        }
        var location = ReadFolder(Read(value, "location")) is { } folder && Path.IsPathFullyQualified(folder) ? folder : null;
        return new SearchFilterPane
        {
            IsOpen = Read(value, "open").ValueKind == JsonValueKind.True,
            Filters = new SearchFilters
            {
                Location = location,
                DirectChildren = location is not null && Read(value, "directChildren").ValueKind == JsonValueKind.True,
                Kind = ReadName(Read(value, "kind"), KindFilter.All),
                Modified = ReadName(Read(value, "modified"), ModifiedFilter.AnyTime),
                ModifiedFrom = ReadDay(Read(value, "modifiedFrom")),
                ModifiedTo = ReadDay(Read(value, "modifiedTo")),
                Size = ReadName(Read(value, "size"), SizeFilter.AnySize),
                MinimumSize = ReadSize(Read(value, "minimumSize")),
                MaximumSize = ReadSize(Read(value, "maximumSize")),
                SizeUnit = ReadName(Read(value, "sizeUnit"), SizeUnit.Megabytes),
                Attributes = attributes
            },
            LatestFolders = ReadFolders(Read(value, "latestFolders"), SearchFilterPane.LatestFolderLimit)
        };
    }

    private static T ReadName<T>(JsonElement value, T fallback) where T : struct, Enum
    {
        foreach (var known in Enum.GetValues<T>())
        {
            if (value.ValueKind == JsonValueKind.String && value.ValueEquals(known.ToString()))
                return known;
        }
        return fallback;
    }

    private static DateOnly? ReadDay(JsonElement value) => value.ValueKind == JsonValueKind.String &&
        DateOnly.TryParseExact(value.GetString(), DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    private static ulong? ReadSize(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var size) ? size : null;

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

    /// <summary>Unreadable columns read as the default columns, and one unreadable name leaves out only itself.</summary>
    private static PanelColumns? ReadColumns(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return null;
        var order = ImmutableArray.CreateBuilder<string>();
        var ids = Read(value, "order");
        if (ids.ValueKind == JsonValueKind.Array)
        {
            foreach (var id in ids.EnumerateArray())
            {
                if (ReadColumnId(id) is { } name && !order.Contains(name))
                    order.Add(name);
                if (order.Count == PanelColumns.Limit)
                    break;
            }
        }
        var shown = ImmutableDictionary.CreateBuilder<string, bool>(StringComparer.Ordinal);
        var states = Read(value, "shown");
        if (states.ValueKind == JsonValueKind.Object)
        {
            foreach (var state in states.EnumerateObject())
            {
                if (state.Name.Length is > 0 and <= ColumnIdLimit && state.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    shown[state.Name] = state.Value.GetBoolean();
                if (shown.Count == PanelColumns.Limit)
                    break;
            }
        }
        return order.Count == 0 && shown.Count == 0 ? null : new PanelColumns(order.ToImmutable(), shown.ToImmutable());
    }

    /// <summary>
    /// A tab's lock by its name; a file saved before tabs had two lock kinds holds only the boolean, true for
    /// <see cref="TabLock.Locked"/>. An unknown name reads as no lock.
    /// </summary>
    private static TabLock ReadLock(JsonElement parent, string name, string earlierName) =>
        ReadName(Read(parent, name), Read(parent, earlierName).ValueKind == JsonValueKind.True ? TabLock.Locked : TabLock.None);

    /// <summary>
    /// An unreadable tab leaves out only itself, and the shown tab keeps its place among the tabs that remain. A tab file
    /// reads its tabs here too.
    /// </summary>
    internal static (ImmutableArray<SavedTab> Tabs, int ActiveIndex) ReadTabs(JsonElement array, JsonElement activeIndex)
    {
        if (array.ValueKind != JsonValueKind.Array)
            return ([], 0);

        var saved = activeIndex.ValueKind == JsonValueKind.Number && activeIndex.TryGetInt32(out var number) ? number : 0;
        var tabs = ImmutableArray.CreateBuilder<SavedTab>();
        var before = 0;
        var position = 0;
        foreach (var value in array.EnumerateArray())
        {
            if (tabs.Count == ViewState.InactiveTabLimit)
                break;
            if (value.ValueKind == JsonValueKind.Object && ReadFolder(Read(value, "folder")) is { } folder &&
                Path.IsPathFullyQualified(folder))
            {
                tabs.Add(new SavedTab(folder, ReadSort(Read(value, "sort")), ReadColumns(Read(value, "columns")),
                    ReadTabName(Read(value, "name")), ReadLock(value, "lock", "locked"), ReadMaskFilter(Read(value, "maskFilter"))));
                if (position < saved)
                    before++;
            }
            position++;
        }
        if (tabs.Count == 0)
            return ([], 0);
        return (tabs.ToImmutable(), before);
    }

    /// <summary>A mask that is unreadable or no longer parses reads as none, so the tab shows every entry.</summary>
    private static NameMask? ReadMaskFilter(JsonElement value) => ReadFolder(value) is { } text ? NameMask.Parse(text) : null;

    /// <summary>An unreadable or too long name reads as none, so the tab shows its folder's name.</summary>
    private static string? ReadTabName(JsonElement value) =>
        ReadFolder(value) is { Length: > 0 and <= ViewState.TabNameLimit } name ? name : null;

    private static string? ReadColumnId(JsonElement value) => value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 and <= ColumnIdLimit } id ? id : null;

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

    // A command that this version does not have leaves out only itself.
    private static ImmutableArray<CommandId> ReadCommands(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
            return [];
        var commands = ImmutableArray.CreateBuilder<CommandId>();
        foreach (var value in array.EnumerateArray())
        {
            if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } name && !char.IsAsciiDigit(name[0]) &&
                Enum.TryParse<CommandId>(name, out var id) && Enum.IsDefined(id) && !commands.Contains(id))
                commands.Add(id);
            if (commands.Count == ViewModels.TitleSearch.RecentLimit)
                break;
        }
        return commands.ToImmutable();
    }

    private static ImmutableArray<FavoriteNode> ReadFavorites(JsonElement array)
    {
        var nodes = ImmutableArray.CreateBuilder<FavoriteNode>();
        var count = 0;
        AddFavorites(array, depth: 0, nodes, ref count);
        return nodes.ToImmutable();
    }

    /// <summary>
    /// Adds the nodes of <paramref name="array"/> to <paramref name="nodes"/>, which <paramref name="depth"/> groups hold.
    /// A file saved before favorites had groups holds folders alone; each gets its folder's name as title. An unreadable
    /// node, or one of a kind that a later version wrote, leaves out only itself. A group without a readable title, or
    /// below the depth limit, gives its favorites to the group around it.
    /// </summary>
    /// <param name="count">The nodes added to the whole tree so far; the rest is left out at the limit.</param>
    private static void AddFavorites(JsonElement array, int depth, ImmutableArray<FavoriteNode>.Builder nodes, ref int count)
    {
        if (array.ValueKind != JsonValueKind.Array)
            return;
        foreach (var value in array.EnumerateArray())
        {
            if (count == FavoriteTree.NodeLimit)
                return;
            var isNode = value.ValueKind == JsonValueKind.Object;
            var kind = isNode ? Read(value, "kind") : default;
            if (!isNode || IsKind(kind, "favorite"))
            {
                if (ReadFolder(isNode ? Read(value, "folder") : value) is not { } folder || !Path.IsPathFullyQualified(folder))
                    continue;
                var title = isNode ? ReadFavoriteTitle(value) : null;
                nodes.Add(new Favorite(title ?? FavoriteTree.TitleFor(folder), folder));
                count++;
            }
            else if (IsKind(kind, "separator"))
            {
                nodes.Add(new FavoriteSeparator());
                count++;
            }
            else if (IsKind(kind, "group"))
            {
                var children = Read(value, "children");
                if (depth == FavoriteTree.DepthLimit || ReadFavoriteTitle(value) is not { } title)
                {
                    AddFavorites(children, depth, nodes, ref count);
                    continue;
                }
                count++;
                var inner = ImmutableArray.CreateBuilder<FavoriteNode>();
                AddFavorites(children, depth + 1, inner, ref count);
                nodes.Add(new FavoriteGroup(title, inner.ToImmutable()));
            }
        }

        static bool IsKind(JsonElement kind, string name) => kind.ValueKind == JsonValueKind.String && kind.ValueEquals(name);
    }

    private static string? ReadFavoriteTitle(JsonElement node) =>
        ReadFolder(Read(node, "title")) is { Length: > 0 and <= FavoriteTree.TitleLimit } title ? title : null;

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
        WriteSide(writer, "left", state.Left);
        WriteSide(writer, "right", state.Right);
        WriteFavorites(writer, "favorites", state.Favorites);
        writer.WriteStartArray("recentCommands");
        foreach (var command in state.RecentCommands)
            writer.WriteStringValue(command.ToString());
        writer.WriteEndArray();
        writer.WriteNumber("splitter", state.Splitter);
        writer.WriteString("arrangement", state.Arrangement.ToString());
        writer.WriteStartObject("searchInspector");
        writer.WriteBoolean("open", state.SearchInspector.IsOpen);
        writer.WriteNumber("height", state.SearchInspector.Height);
        writer.WriteEndObject();
        WriteSearchFilterPane(writer, state.SearchFilterPane);
        writer.WriteStartObject("compare");
        writer.WriteBoolean("caseSensitive", state.Compare.CaseSensitive);
        writer.WriteBoolean("ignoreRepeatedSpaces", state.Compare.IgnoreRepeatedSpaces);
        writer.WriteBoolean("onlyDifferences", state.Compare.OnlyDifferences);
        writer.WriteNumber("context", state.Compare.Context);
        writer.WriteEndObject();
        WritePlacement(writer, "placement", state.Placement);
        WritePlacement(writer, "viewerPlacement", state.ViewerPlacement);
        writer.WriteEndObject();
    }

    /// <summary>The tab the side shows in flat keys, and the other tabs in <c>InactiveTabs</c>, as <see cref="ReadSide"/> reads them.</summary>
    private static void WriteSide(Utf8JsonWriter writer, string prefix, SavedSide side)
    {
        var tabs = side.Tabs.Tabs;
        var shownIndex = tabs.IsEmpty ? 0 : Math.Clamp(side.Tabs.ActiveIndex, 0, tabs.Length - 1);
        WriteFolders(writer, prefix + "Recent", side.Recent);
        if (!tabs.IsEmpty)
        {
            var shown = tabs[shownIndex];
            WriteFolder(writer, prefix + "Folder", shown.Folder);
            WriteSort(writer, prefix + "Sort", shown.Sort);
            WriteColumns(writer, prefix + "Columns", shown.Columns);
            WriteFolder(writer, prefix + "TabName", shown.Name);
            writer.WriteString(prefix + "TabLock", shown.Lock.ToString());
            WriteFolder(writer, prefix + "MaskFilter", shown.MaskFilter?.Text);
        }
        WriteTabs(writer, prefix + "InactiveTabs", tabs.IsEmpty ? tabs : tabs.RemoveAt(shownIndex));
        writer.WriteNumber(prefix + "ActiveTabIndex", shownIndex);
    }

    private static void WriteSearchFilterPane(Utf8JsonWriter writer, SearchFilterPane pane)
    {
        var filters = pane.Filters;
        writer.WriteStartObject("searchFilterPane");
        writer.WriteBoolean("open", pane.IsOpen);
        WriteFolder(writer, "location", filters.Location);
        writer.WriteBoolean("directChildren", filters.DirectChildren);
        writer.WriteString("kind", filters.Kind.ToString());
        writer.WriteString("modified", filters.Modified.ToString());
        if (filters.ModifiedFrom is { } firstDay)
            writer.WriteString("modifiedFrom", firstDay.ToString(DayFormat, CultureInfo.InvariantCulture));
        if (filters.ModifiedTo is { } lastDay)
            writer.WriteString("modifiedTo", lastDay.ToString(DayFormat, CultureInfo.InvariantCulture));
        writer.WriteString("size", filters.Size.ToString());
        if (filters.MinimumSize is { } minimum)
            writer.WriteNumber("minimumSize", minimum);
        if (filters.MaximumSize is { } maximum)
            writer.WriteNumber("maximumSize", maximum);
        writer.WriteString("sizeUnit", filters.SizeUnit.ToString());
        writer.WriteStartObject("attributes");
        foreach (var (attribute, letter) in AttributeFilters.Listed)
        {
            if (filters.Attributes[attribute] is var choice and not AttributeChoice.Any)
                writer.WriteString(letter.ToString(), choice.ToString());
        }
        writer.WriteEndObject();
        WriteFolders(writer, "latestFolders", pane.LatestFolders);
        writer.WriteEndObject();
    }

    private static void WritePlacement(Utf8JsonWriter writer, string name, WindowPlacement? placement)
    {
        if (placement is null)
            return;
        writer.WriteStartObject(name);
        writer.WriteNumber("x", placement.X);
        writer.WriteNumber("y", placement.Y);
        writer.WriteNumber("width", placement.Width);
        writer.WriteNumber("height", placement.Height);
        writer.WriteBoolean("maximized", placement.Maximized);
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

    private static void WriteColumns(Utf8JsonWriter writer, string name, PanelColumns? columns)
    {
        if (columns is null)
            return;
        writer.WriteStartObject(name);
        writer.WriteStartArray("order");
        foreach (var id in columns.Order)
            writer.WriteStringValue(id);
        writer.WriteEndArray();
        writer.WriteStartObject("shown");
        foreach (var (id, shown) in columns.Shown)
            writer.WriteBoolean(id, shown);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    internal static void WriteTabs(Utf8JsonWriter writer, string name, ImmutableArray<SavedTab> tabs)
    {
        if (tabs.IsEmpty)
            return;

        writer.WriteStartArray(name);
        foreach (var tab in tabs)
        {
            writer.WriteStartObject();
            WriteFolder(writer, "folder", tab.Folder);
            WriteSort(writer, "sort", tab.Sort);
            WriteColumns(writer, "columns", tab.Columns);
            WriteFolder(writer, "name", tab.Name);
            if (tab.Lock != TabLock.None)
                writer.WriteString("lock", tab.Lock.ToString());
            WriteFolder(writer, "maskFilter", tab.MaskFilter?.Text);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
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

    private static void WriteFavorites(Utf8JsonWriter writer, string name, ImmutableArray<FavoriteNode> nodes)
    {
        if (nodes.IsEmpty)
            return;

        writer.WriteStartArray(name);
        foreach (var node in nodes)
        {
            writer.WriteStartObject();
            switch (node)
            {
                case Favorite favorite:
                    writer.WriteString("kind", "favorite");
                    WriteFolder(writer, "title", favorite.Title);
                    WriteFolder(writer, "folder", favorite.Folder);
                    break;
                case FavoriteGroup group:
                    writer.WriteString("kind", "group");
                    WriteFolder(writer, "title", group.Title);
                    WriteFavorites(writer, "children", group.Children);
                    break;
                case FavoriteSeparator:
                    writer.WriteString("kind", "separator");
                    break;
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    // Windows paths can contain UTF-16 code units that JSON strings cannot preserve.
    private static ReadOnlySpan<byte> PathBytes(string path) => MemoryMarshal.AsBytes(path.AsSpan());
}
