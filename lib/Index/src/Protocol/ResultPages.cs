using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;

namespace Syno.Index;

internal sealed class ResultPages<T>(string? folder, byte fields, Func<ResultPages<T>.Entry, T> convert,
    bool requestIdentity = false, bool includePaths = false, bool streaming = false) : IDisposable
{
    internal const int Limit = 100_000;
    private const uint NoParent = uint.MaxValue;
    private const int MaxRootNameBytes = 32_768;
    private const int MaxRowsPerPage = 4096;
    private const int MaxNameLength = 255;
    private const int MaxNameBytes = 3 * MaxNameLength;
    private const int MaxPathLength = 32_767;
    private const byte More = 1, Incomplete = 2, MetadataPending = 4, Identities = 16, WritesPartial = 32, Changed = 64;
    internal const byte Directory = 1, Size = 2, Modified = 4, Attributes = 8, Created = 32, Counts = 64, Writes = 128;
    private const byte Gone = 16;
    private readonly List<T> _entries = [];
    private readonly ResultParents? _parents = folder is not null || includePaths || requestIdentity ? new(streaming) : null;
    private readonly Dictionary<uint, string>? _paths = includePaths ? [] : null;
    private uint _parentCount;
    private uint? _parent;
    private int _cachedPathCharacters;
    private ulong _total;
    private ulong _rowCount;
    private bool _incomplete;
    private bool _metadataPending;
    private bool? _hasIdentities;

    internal int RowLimit { get; init; } = Limit;
    internal bool AllowGone { get; init; }
    internal bool CheckMatches { get; init; }
    internal bool MatchesChanged { get; private set; }
    internal bool HasPartialWrites { get; private set; }

    internal readonly record struct Entry(
        string Name, bool IsDirectory, ulong? Bytes, long? FileTime, uint? Attributes, uint? Files, uint? Folders,
        IndexedIdentity? Identity, string? Path, long? Created = null, SearchWrites? Writes = null);

    internal bool ReadPage(ReadOnlyMemory<byte> payload)
    {
        if (payload.Span[0] != 1)
            throw new InvalidDataException("The index returned an unexpected results frame type.");

        var reader = new PayloadReader(payload.Span[1..]);
        _total = reader.UInt64();
        _ = reader.UInt64(); // The protocol retains a generation field even when its value is zero.
        var flags = reader.Byte();
        var hasIdentities = (flags & Identities) != 0;
        if ((flags & ~(More | Incomplete | MetadataPending | Identities | WritesPartial | (CheckMatches ? Changed : 0))) != 0 ||
            (hasIdentities && !requestIdentity) ||
            (_hasIdentities is bool previous && previous != hasIdentities))
            throw new InvalidDataException("The results page contains unexpected fields.");
        _hasIdentities = hasIdentities;
        _incomplete |= (flags & Incomplete) != 0;
        _metadataPending |= (flags & MetadataPending) != 0;
        MatchesChanged |= (flags & Changed) != 0;
        HasPartialWrites |= (flags & WritesPartial) != 0;

        var folders = reader.UInt32();
        var folderLimit = streaming ? uint.MaxValue : ResultParents.MemoryLimit;
        if (folders > folderLimit - _parentCount)
            throw new InvalidDataException("An index reply describes too many folders.");
        for (var i = 0u; i < folders; i++)
        {
            var parent = reader.UInt32();
            if (parent != NoParent && parent >= _parentCount)
                throw new InvalidDataException("A folder in the index reply refers to an unknown parent.");
            var name = reader.TakeName(parent == NoParent ? MaxRootNameBytes : MaxNameBytes);
            if (_parents is { } parents)
            {
                Guid? volume = !hasIdentities ? null : parent == NoParent ? ReadVolume(ref reader) : parents[parent].Volume;
                parents.Add(new ResultParent(parent, DecodeName(name), volume));
            }
            _parentCount++;
        }

        var count = reader.UInt32();
        if (count > MaxRowsPerPage || (!streaming && count > RowLimit - _entries.Count) || (count == 0 && (flags & More) != 0))
            throw new InvalidDataException("The results page has an invalid row count.");
        for (var i = 0u; i < count; i++)
            ReadEntry(ref reader, hasIdentities);

        _rowCount += count;
        if (reader.Remaining != 0 || _total < _rowCount)
            throw new InvalidDataException("The results page has inconsistent contents.");
        return (flags & More) != 0;
    }

    internal IReadOnlyList<T> Entries => _entries.AsReadOnly();
    internal ulong RowsRead => _rowCount;
    internal ulong Total => _total;
    internal bool HasIncompleteCoverage => _incomplete;
    internal bool IsComplete => !_incomplete && _total == (ulong)_entries.Count;
    internal bool HasPendingMetadata => _metadataPending;
    internal void ClearRows() => _entries.Clear();

    public void Dispose() => _parents?.Dispose();

    private void ReadEntry(ref PayloadReader reader, bool hasIdentities)
    {
        var parent = reader.UInt32();
        var name = DecodeName(reader.TakeName(MaxNameBytes));
        var flags = reader.Byte();
        if (AllowGone && flags == Gone && parent == NoParent && name.Length == 0)
        {
            _entries.Add(convert(new Entry(name, false, null, null, null, null, null, null, null)));
            return;
        }

        if (parent >= _parentCount)
            throw new InvalidDataException("An index row refers to an unknown parent.");
        if (!includePaths)
        {
            if (_parent.HasValue && _parent.Value != parent)
                throw new InvalidDataException("The index returned rows outside a single parent.");
            if (_parent is null && folder is not null)
                RequireParent(parent, folder);
            _parent = parent;
        }
        RequireName(name);
        if ((flags & ~(Directory | fields)) != 0)
            throw new InvalidDataException("The index returned an unexpected result row.");

        ulong? bytes = (flags & Size) != 0 ? reader.UInt64() : null;
        long? modified = (flags & Modified) != 0 ? (long)reader.UInt64() : null;
        long? created = (flags & Created) != 0 ? (long)reader.UInt64() : null;
        uint? attributes = (flags & Attributes) != 0 ? reader.UInt32() : null;
        uint? files = null;
        uint? folders = null;
        if ((flags & Counts) != 0)
        {
            files = reader.UInt32();
            folders = reader.UInt32();
        }
        SearchWrites? writes = null;
        if ((flags & Writes) != 0)
        {
            var count = reader.UInt32();
            var written = reader.UInt64();
            var atLeast = (reader.Byte() & 16) != 0;
            writes = new SearchWrites(count, atLeast && written == 0 ? null : written, atLeast && written != 0);
        }
        IndexedIdentity? identity = null;
        if (hasIdentities)
        {
            var fileId = reader.UInt128();
            if (fileId == 0 || _parents?[parent].Volume is not { } volume)
                throw new InvalidDataException("The index returned an invalid file identity.");
            identity = new IndexedIdentity(volume, fileId);
        }
        var path = _paths is null ? null : JoinPath(ParentPath(parent, _paths), name);
        _entries.Add(convert(new Entry(name, (flags & Directory) != 0, bytes, modified, attributes, files, folders, identity, path,
            created, writes)));
    }

    private static void RequireName(string name)
    {
        if (name.Length is 0 or > MaxNameLength || name.AsSpan().IndexOfAny("\0\\/:") >= 0 || name is "." or "..")
            throw new InvalidDataException("The index returned an invalid entry name.");
    }

    private string ParentPath(uint id, Dictionary<uint, string> paths)
    {
        if (paths.TryGetValue(id, out var path))
            return path;

        var parents = _parents!;
        var parent = parents[id];
        var segments = new Stack<string>();
        var length = 0;
        while (parent.Id != NoParent)
        {
            RequireName(parent.Name);
            length += parent.Name.Length + 1;
            if (length >= MaxPathLength)
                throw new InvalidDataException("The index returned an overlong path.");
            segments.Push(parent.Name);
            parent = parents[parent.Id];
        }
        var root = parent.Name.TrimEnd('\\');
        var rootPath = root + "\\";
        if (!Path.IsPathFullyQualified(rootPath) || root.AsSpan().IndexOfAny('\0', '/') >= 0 ||
            root.Split('\\').Any(segment => segment is "." or "..") || rootPath.Length + length > MaxPathLength)
            throw new InvalidDataException("The index returned an invalid mount path.");

        path = segments.Count == 0 ? rootPath : rootPath + string.Join('\\', segments);
        if (streaming && (paths.Count == MaxRowsPerPage || _cachedPathCharacters + path.Length > 2 * 1024 * 1024))
        {
            paths.Clear();
            _cachedPathCharacters = 0;
        }
        paths.Add(id, path);
        if (streaming)
            _cachedPathCharacters += path.Length;
        return path;
    }

    private static string JoinPath(string parent, string name)
    {
        var path = Path.Join(parent, name);
        if (path.Length > MaxPathLength)
            throw new InvalidDataException("The index returned an overlong path.");
        return path;
    }

    private static Guid ReadVolume(ref PayloadReader reader)
    {
        const string prefix = @"\\?\Volume";
        var root = DecodeName(reader.TakeName(prefix.Length + 39)).AsSpan().TrimEnd('\\');
        if (!root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(root[prefix.Length..], "B", out var volume) || volume == Guid.Empty)
            throw new InvalidDataException("The index returned an invalid identity volume.");
        return volume;
    }

    private void RequireParent(uint id, string expected)
    {
        var path = expected.AsSpan().TrimEnd('\\');
        while (_parents is not null)
        {
            var parent = _parents[id];
            if (parent.Id == NoParent && path.Length == 2 &&
                path.Equals(parent.Name.AsSpan().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return;

            var separator = path.LastIndexOf('\\');
            if (parent.Id == NoParent || separator < 0 || !path[(separator + 1)..].SequenceEqual(parent.Name))
                break;
            path = path[..separator];
            id = parent.Id;
        }
        throw new InvalidDataException("The index returned rows from a different folder.");
    }

    private static string DecodeName(ReadOnlySpan<byte> bytes)
    {
        if (Utf8.IsValid(bytes))
            return Encoding.UTF8.GetString(bytes);

        var name = new StringBuilder();
        while (!bytes.IsEmpty)
        {
            if (Rune.DecodeFromUtf8(bytes, out var rune, out var consumed) == System.Buffers.OperationStatus.Done)
            {
                name.Append(rune.ToString());
                bytes = bytes[consumed..];
            }
            else if (bytes.Length >= 3 && bytes[0] == 0xED &&
                bytes[1] is >= 0xA0 and <= 0xBF && bytes[2] is >= 0x80 and <= 0xBF)
            {
                name.Append((char)(0xD000 | ((bytes[1] & 0x3F) << 6) | (bytes[2] & 0x3F)));
                bytes = bytes[3..];
            }
            else
            {
                throw new InvalidDataException("The index returned an invalid encoded name.");
            }
        }
        return name.ToString();
    }

    private ref struct PayloadReader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> _bytes = bytes;

        internal readonly int Remaining => _bytes.Length;
        internal byte Byte() => Take(1)[0];
        internal uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(sizeof(uint)));
        internal ulong UInt64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(sizeof(ulong)));
        internal UInt128 UInt128() => BinaryPrimitives.ReadUInt128LittleEndian(Take(2 * sizeof(ulong)));

        internal ReadOnlySpan<byte> TakeName(int limit)
        {
            var length = UInt32();
            if (length > limit)
                throw new InvalidDataException("An encoded folder or entry name exceeds the permitted length.");
            return Take((int)length);
        }

        private ReadOnlySpan<byte> Take(int length)
        {
            if (length > _bytes.Length)
                throw new InvalidDataException("The index results page ended inside a field.");
            var value = _bytes[..length];
            _bytes = _bytes[length..];
            return value;
        }
    }
}
