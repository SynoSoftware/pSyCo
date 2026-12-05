namespace Syno.Files;

public sealed record FolderDifferences(IReadOnlyList<string> Left, IReadOnlyList<string> Right);

public static class FolderComparison
{
    /// <summary>Finds direct files missing on one side or newer than their counterpart.</summary>
    /// <remarks>Supply complete listings. A folded name is used only when it identifies one file on each side.</remarks>
    public static FolderDifferences Compare(IEnumerable<FolderEntry> left, IEnumerable<FolderEntry> right,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var leftFiles = new FilesByName(left, cancellationToken);
        var rightFiles = new FilesByName(right, cancellationToken);
        return new FolderDifferences(FindMarks(leftFiles, rightFiles, cancellationToken),
            FindMarks(rightFiles, leftFiles, cancellationToken));
    }

    private static IReadOnlyList<string> FindMarks(FilesByName here, FilesByName there, CancellationToken token)
    {
        List<string> names = [];
        foreach (var file in here.Exact.Values)
        {
            token.ThrowIfCancellationRequested();
            if (there.Exact.TryGetValue(file.Name, out var exact))
            {
                if (IsNewer(file, exact))
                    names.Add(file.Name);
            }
            else if (!there.Folded.TryGetValue(file.Name, out var folded))
                names.Add(file.Name);
            else if (folded is { } other && here.Folded[file.Name] is not null && IsNewer(file, other))
                names.Add(file.Name);
        }
        return names.AsReadOnly();
    }

    private static bool IsNewer(FolderEntry file, FolderEntry other) =>
        file.Modified is { } modified && other.Modified is { } previous && modified > previous;

    private sealed class FilesByName
    {
        internal Dictionary<string, FolderEntry> Exact { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, FolderEntry?> Folded { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal FilesByName(IEnumerable<FolderEntry> entries, CancellationToken token)
        {
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (!entry.IsDirectory && Exact.TryAdd(entry.Name, entry) && !Folded.TryAdd(entry.Name, entry))
                    Folded[entry.Name] = null;
            }
        }
    }
}
