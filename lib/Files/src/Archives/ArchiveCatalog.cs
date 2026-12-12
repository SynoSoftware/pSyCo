using System.Buffers;
using System.Text;

namespace Syno.Files;

/// <summary>A stored path that the catalog changed to make it a safe Windows path.</summary>
public readonly record struct RenamedEntry(string StoredPath, string Path);

/// <summary>Maps stored paths to safe Windows paths and groups the entries by folder.</summary>
/// <remarks>Filled by one reader, then read by any number of listings.</remarks>
internal sealed class ArchiveCatalog
{
    internal const int EntryLimit = 4_000_000;
    private const int PathLimit = 32_767;
    private static readonly SearchValues<char> Forbidden = SearchValues.Create(Path.GetInvalidFileNameChars());
    private static readonly char[] Separators = ['/', '\\'];

    private readonly Dictionary<string, Dictionary<string, FolderEntry>> _folders =
        new(StringComparer.OrdinalIgnoreCase) { [""] = new(StringComparer.OrdinalIgnoreCase) };
    private readonly List<RenamedEntry> _renamed = [];

    internal int Count { get; private set; }
    internal IReadOnlyList<RenamedEntry> Renamed => _renamed;

    /// <exception cref="InvalidDataException">The archive exceeds the entry or path limit.</exception>
    internal void Add(StoredEntry stored)
    {
        if (Count >= EntryLimit)
            throw new InvalidDataException($"The archive holds more than {EntryLimit:N0} entries.");
        if (stored.Path.Length > PathLimit)
            throw new InvalidDataException("A stored path is longer than Windows allows.");

        var path = MapPath(stored.Path, out var changed);
        if (path.Length == 0)
            return;
        Count++;
        if (changed)
            _renamed.Add(new RenamedEntry(stored.Path, path));

        var split = path.LastIndexOf('\\');
        var folder = AddFolder(split < 0 ? "" : path[..split]);
        var name = path[(split + 1)..];
        if (stored.Kind == StoredKind.Directory)
        {
            AddFolder(path);
            folder[name] = new FolderEntry(name, FileAttributes.Directory, null, stored.Modified);
        }
        else
            folder[name] = new FolderEntry(name, FileAttributes.Normal, stored.Size, stored.Modified);
    }

    /// <returns>A copy of the folder's entries, or null when the archive has no such folder.</returns>
    internal List<FolderEntry>? ReadFolder(string path) =>
        _folders.TryGetValue(path, out var entries) ? [.. entries.Values] : null;

    internal bool HasFolder(string path) => _folders.ContainsKey(path);

    internal FolderEntry? Find(string folder, string name) =>
        _folders.TryGetValue(folder, out var entries) && entries.TryGetValue(name, out var entry) ? entry : null;

    /// <summary>
    /// Follows Total Commander: a <c>..</c> segment becomes <c>__</c> and a character Windows forbids becomes <c>_</c>.
    /// A drive or a leading separator is dropped, so every path stays inside the archive folder.
    /// </summary>
    internal static string MapPath(string stored, out bool changed)
    {
        changed = stored.Length > 0 && (stored[0] is '/' or '\\');
        var segments = stored.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        var path = new StringBuilder(stored.Length);
        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (segment == ".")
                continue;
            if (index == 0 && segment.Length == 2 && segment[1] == ':' && char.IsAsciiLetter(segment[0]))
            {
                changed = true;
                continue;
            }
            if (segment == "..")
            {
                segment = "__";
                changed = true;
            }
            else if (segment.AsSpan().ContainsAny(Forbidden))
            {
                segment = string.Create(segment.Length, segment, static (target, source) =>
                {
                    for (var at = 0; at < source.Length; at++)
                        target[at] = Forbidden.Contains(source[at]) ? '_' : source[at];
                });
                changed = true;
            }
            if (path.Length > 0)
                path.Append('\\');
            path.Append(segment);
        }
        return path.ToString();
    }

    // Walks the segments in a loop, not by recursion: a stored path can hold thousands of them.
    private Dictionary<string, FolderEntry> AddFolder(string path)
    {
        if (_folders.TryGetValue(path, out var found))
            return found;

        var current = _folders[""];
        var start = 0;
        while (true)
        {
            var end = path.IndexOf('\\', start);
            var prefix = end < 0 ? path : path[..end];
            if (!_folders.TryGetValue(prefix, out var child))
            {
                child = new Dictionary<string, FolderEntry>(StringComparer.OrdinalIgnoreCase);
                _folders.Add(prefix, child);
                var name = prefix[start..];
                current[name] = new FolderEntry(name, FileAttributes.Directory, null, null);
            }
            if (end < 0)
                return child;
            current = child;
            start = end + 1;
        }
    }
}
