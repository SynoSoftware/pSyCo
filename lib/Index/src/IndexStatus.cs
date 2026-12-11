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

    /// <summary>The mounts of each fixed drive that the Include settings leave out of the index.</summary>
    public IReadOnlyList<IReadOnlyList<string>> ExcludedMounts { get; init; } = [];
    internal IReadOnlyList<string>? Aliases { get; init; }
}

public sealed record IndexVolume
{
    public required string Id { get; init; }
    public required IReadOnlyList<string> Mounts { get; init; }
    public required string Phase { get; init; }
    public required bool MetadataPending { get; init; }
    public required ulong UnreadFolders { get; init; }

    /// <summary>The entries the index holds for the volume; null when the service does not say.</summary>
    public ulong? Entries { get; init; }

    /// <summary>How far a build of the volume's index has come; null while no build runs.</summary>
    public IndexBuild? Build { get; init; }

    /// <summary>The service's reason when <see cref="Phase"/> is Failed.</summary>
    public string? FailureReason { get; init; }
}

/// <summary>A build of a volume's index: reading the volume, with an estimated percent when known, or preparing what it read.</summary>
public sealed record IndexBuild(bool IsPreparing, ulong Entries, byte? Percent);

public sealed record IndexInclusion(
    bool IncludesNewDrives, bool ExcludesHidden, bool ExcludesSystem, string ExcludedNames,
    IReadOnlyList<IndexDriveChoice> Drives);

public sealed record IndexDriveChoice(string Volume, bool Indexed, IReadOnlyList<IndexFolderChoice> Folders);

public sealed record IndexFolderChoice(string Path, bool Indexed);
