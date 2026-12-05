namespace Syno.Index;

public readonly record struct IndexedFolderSize(string Name, ulong? Bytes, uint? Files, uint? Folders);

public sealed record IndexedFolderSizes(
    IReadOnlyList<IndexedFolderSize> Entries, ulong Total, bool IsComplete, bool MetadataPending);

/// <summary>Combined descendant counts and file bytes, excluding the requested roots.</summary>
public readonly record struct IndexedTreeTotals(ulong Items, ulong Bytes);

public readonly record struct IndexedIdentity(Guid Volume, UInt128 FileId);

public readonly record struct IndexedEntry(string Name, FileAttributes Attributes, long? Size, DateTimeOffset? Modified,
    IndexedIdentity? Identity = null);
