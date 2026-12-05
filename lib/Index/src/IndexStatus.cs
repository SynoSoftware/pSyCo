namespace Syno.Index;

public enum IndexVisibility
{
    Unknown,
    EveryFile,
    Filtered,
    Unidentified
}

public sealed record IndexStatus
{
    public required string Server { get; init; }
    public required bool Ready { get; init; }
    public required IndexVisibility Visibility { get; init; }
    public required IReadOnlyList<IndexVolume> Volumes { get; init; }
    public IndexInclusion? Inclusion { get; init; }
    internal IReadOnlyList<IReadOnlyList<string>> ExcludedMounts { get; init; } = [];
    internal IReadOnlyList<string>? Aliases { get; init; }
}

public sealed record IndexVolume
{
    public required string Id { get; init; }
    public required IReadOnlyList<string> Mounts { get; init; }
    public required string Phase { get; init; }
    public required bool MetadataPending { get; init; }
    public required ulong UnreadFolders { get; init; }
}

public sealed record IndexInclusion(
    bool IncludesNewDrives, bool ExcludesHidden, bool ExcludesSystem, string ExcludedNames,
    IReadOnlyList<IndexDriveChoice> Drives);

public sealed record IndexDriveChoice(string Volume, bool Indexed, IReadOnlyList<IndexFolderChoice> Folders);

public sealed record IndexFolderChoice(string Path, bool Indexed);
