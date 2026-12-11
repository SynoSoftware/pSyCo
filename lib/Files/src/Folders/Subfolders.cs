namespace Syno.Files;

/// <summary>The names of the folders directly in a folder, in name order; <paramref name="Failure"/> says why the read stopped early.</summary>
public sealed record Subfolders(IReadOnlyList<string> Names, Exception? Failure);

/// <summary>Full paths of the folders a name search found, and how many the index holds in all.</summary>
public sealed record FolderMatches(IReadOnlyList<string> Paths, ulong Total);
