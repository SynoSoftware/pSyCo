namespace Syno.Files;

/// <summary>The files that an operation reads and changes, each with everything below it, so a later operation can wait for
/// them: a copy that reads a folder which another copy still fills would end complete with files missing.</summary>
internal sealed class UsedFiles
{
    private readonly List<Part> _parts = [];

    /// <summary>The path by which two operations recognise the same folder, whatever path each was given.</summary>
    internal static string PathOf(EntryHandle folder, string path) =>
        (folder.ReadResolvedPath() ?? path).TrimEnd(Path.DirectorySeparatorChar);

    /// <param name="path">A path of <see cref="PathOf"/>, like <paramref name="folder"/>.</param>
    internal static bool IsAtOrBelow(string path, string folder) => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == folder.Length || path[folder.Length] == Path.DirectorySeparatorChar);

    /// <summary>The files of a Copy or Move.</summary>
    /// <param name="sources">Each source folder with the entries that go; null for all of it.</param>
    /// <param name="written">The names that the transfer writes in <paramref name="destination"/>; null when it can write any.</param>
    internal static UsedFiles OfTransfer(IEnumerable<(string Folder, IEnumerable<string>? Names)> sources, TransferAction action,
        string destination, IEnumerable<string>? written)
    {
        var files = new UsedFiles();
        foreach (var (folder, names) in sources)
            files.Add(folder, names, isChanged: action == TransferAction.Move);
        files.Change(destination, written);
        return files;
    }

    /// <param name="folder">A path of <see cref="PathOf"/>.</param>
    /// <param name="names">The entries in the folder; null for all of it.</param>
    internal void Read(string folder, IEnumerable<string>? names = null) => Add(folder, names, isChanged: false);

    /// <inheritdoc cref="Read"/>
    internal void Change(string folder, IEnumerable<string>? names = null) => Add(folder, names, isChanged: true);

    private void Add(string folder, IEnumerable<string>? names, bool isChanged) =>
        _parts.Add(new(folder, names is null ? null : new(names, StringComparer.OrdinalIgnoreCase), isChanged));

    /// <summary>Whether one of the two changes files that the other uses.</summary>
    internal bool Meets(UsedFiles other) =>
        _parts.Any(part => other._parts.Any(theirs => (part.IsChanged || theirs.IsChanged) && part.Overlaps(theirs)));

    private sealed record Part(string Folder, HashSet<string>? Names, bool IsChanged)
    {
        internal bool Overlaps(Part other)
        {
            if (Folder.Length != other.Folder.Length)
                return Folder.Length < other.Folder.Length ? Holds(other.Folder) : other.Holds(Folder);
            return Folder.Equals(other.Folder, StringComparison.OrdinalIgnoreCase) &&
                (Names is null || other.Names is null || Names.Overlaps(other.Names));
        }

        /// <param name="folder">A longer path than <see cref="Folder"/>.</param>
        private bool Holds(string folder)
        {
            if (folder[Folder.Length] != Path.DirectorySeparatorChar || !folder.StartsWith(Folder, StringComparison.OrdinalIgnoreCase))
                return false;
            if (Names is null)
                return true;
            var below = folder.AsSpan(Folder.Length + 1);
            var end = below.IndexOf(Path.DirectorySeparatorChar);
            return Names.GetAlternateLookup<ReadOnlySpan<char>>().Contains(end < 0 ? below : below[..end]);
        }
    }
}
