namespace Syno.Files;

public readonly record struct FileIdentity(Guid Volume, UInt128 FileId);

public readonly record struct FolderReference(string Path, FileIdentity? Identity = null)
{
    internal string? ResolvedPath { get; init; }
}

/// <param name="Created">When the entry was created, as the folder's directory read gives it; null where that read has
/// no such date, as in an archive or a listing from the index.</param>
public readonly record struct FolderEntry(
    string Name, FileAttributes Attributes, long? Size, DateTimeOffset? Modified, FileIdentity? Identity = null,
    DateTimeOffset? Created = null)
{
    public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
}
