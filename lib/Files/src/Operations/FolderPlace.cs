using static Syno.Files.EntryEdits;

namespace Syno.Files;

/// <summary>Where a folder is that Windows can refuse to open or that is not there yet, for an operation that only holds its drive.</summary>
/// <param name="UsedPath">A path of <see cref="UsedFiles.PathOf"/>.</param>
/// <param name="ResolvedPath">Null on a share.</param>
internal sealed record FolderPlace(OperationVolume Volume, string UsedPath, string? ResolvedPath)
{
    /// <summary>Finds the volume by the nearest folder above that opens.</summary>
    /// <returns>Null when no folder above opens, or when Windows does not name the volume.</returns>
    internal static FolderPlace? Find(string folder)
    {
        for (var path = Path.TrimEndingDirectorySeparator(folder); path is not null; path = Path.GetDirectoryName(path))
        {
            if (OpenParent(path, EntryAccess.Traverse) is not EditParentOpen.Opened opened)
                continue;
            using var handle = opened.Parent.Handle;
            var below = folder[path.Length..].Trim(Path.DirectorySeparatorChar);
            return OperationVolume.Read(handle, resolve: true, out var resolved) is { } volume
                ? new(volume, Path.Join(UsedFiles.PathOf(handle, path), below), resolved is null ? null : Path.Join(resolved, below)) : null;
        }
        return null;
    }
}
