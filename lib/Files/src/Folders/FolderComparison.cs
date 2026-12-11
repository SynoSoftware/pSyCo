namespace Syno.Files;

/// <param name="Left">The left files missing on the right or newer than their counterpart; <paramref name="Right"/> likewise.</param>
/// <param name="LeftSame">The left files whose counterpart has the same date and size; <paramref name="RightSame"/> likewise.</param>
public sealed record FolderDifferences(IReadOnlyList<string> Left, IReadOnlyList<string> Right,
    IReadOnlyList<string> LeftSame, IReadOnlyList<string> RightSame);

public static class FolderComparison
{
    /// <summary>
    /// Finds direct files missing on one side or newer than their counterpart, and the files equal to their counterpart.
    /// A file with an older date, a different size or an unknown date or size is neither.
    /// </summary>
    /// <remarks>Supply complete listings. A folded name is used only when it identifies one file on each side.</remarks>
    public static FolderDifferences Compare(IEnumerable<FolderEntry> left, IEnumerable<FolderEntry> right,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var leftFiles = new FilesByName(left, cancellationToken);
        var rightFiles = new FilesByName(right, cancellationToken);
        var (leftMarks, leftSame) = Classify(leftFiles, rightFiles, cancellationToken);
        var (rightMarks, rightSame) = Classify(rightFiles, leftFiles, cancellationToken);
        return new FolderDifferences(leftMarks, rightMarks, leftSame, rightSame);
    }

    private static (IReadOnlyList<string> Marks, IReadOnlyList<string> Same) Classify(FilesByName here, FilesByName there,
        CancellationToken token)
    {
        List<string> marks = [];
        List<string> same = [];
        foreach (var file in here.Exact.Values)
        {
            token.ThrowIfCancellationRequested();
            FolderEntry? counterpart;
            if (there.Exact.TryGetValue(file.Name, out var exact))
                counterpart = exact;
            else if (!there.Folded.TryGetValue(file.Name, out var folded))
            {
                marks.Add(file.Name);
                continue;
            }
            else
                counterpart = here.Folded[file.Name] is not null ? folded : null;

            if (counterpart is not { } other)
                continue;
            if (IsNewer(file, other))
                marks.Add(file.Name);
            else if (IsSame(file, other))
                same.Add(file.Name);
        }
        return (marks.AsReadOnly(), same.AsReadOnly());
    }

    private static bool IsNewer(FolderEntry file, FolderEntry other) =>
        file.Modified is { } modified && other.Modified is { } previous && modified > previous;

    private static bool IsSame(FolderEntry file, FolderEntry other) =>
        file.Modified is { } modified && modified == other.Modified && file.Size is { } size && size == other.Size;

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
