namespace Syno.Files;

public readonly record struct FileIdentity(Guid Volume, UInt128 FileId);

public readonly record struct FolderReference(string Path, FileIdentity? Identity = null)
{
    internal string? ResolvedPath { get; init; }
}

public readonly record struct FolderEntry(
    string Name, FileAttributes Attributes, long? Size, DateTimeOffset? Modified, FileIdentity? Identity = null)
{
    public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
}
