namespace Syno.Index;

/// <summary>An entry of a folder-size reply: a folder with its size and counts, or, when the request asked for writes, a
/// file written in the last hour.</summary>
/// <param name="Writes">The entry's writes of the last hour; null when the request did not ask for them or the index sent none.</param>
public readonly record struct IndexedFolderSize(string Name, ulong? Bytes, uint? Files, uint? Folders, SearchWrites? Writes = null);

public sealed record IndexedFolderSizes(
    IReadOnlyList<IndexedFolderSize> Entries, ulong Total, bool IsComplete, bool MetadataPending);

/// <summary>Combined descendant counts and file bytes, excluding the requested roots.</summary>
public readonly record struct IndexedTreeTotals(ulong Items, ulong Bytes);

public readonly record struct IndexedIdentity(Guid Volume, UInt128 FileId);

public readonly record struct IndexedEntry(string Name, FileAttributes Attributes, long? Size, DateTimeOffset? Modified,
    IndexedIdentity? Identity = null);
