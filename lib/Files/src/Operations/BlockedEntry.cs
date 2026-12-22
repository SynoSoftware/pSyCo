using System.Collections.Immutable;

namespace Syno.Files;

/// <summary>An entry that a Delete or Move could not finish with, for a reason that a program using a file can cause.</summary>
/// <param name="Entry">The selected entry or one below it.</param>
/// <param name="Path">The file or folder that Windows refused: the entry, or its copy at the destination.</param>
/// <param name="IsInUse">False when Windows only denied access, which another program or missing rights can cause.</param>
public readonly record struct BlockedEntry(string Entry, string Path, bool IsInUse)
{
    internal static BlockedEntry? From(string entry, string path, int windowsError)
    {
        const int accessDenied = 5;
        const int sharingViolation = 32;
        const int lockViolation = 33;
        const int userMappedFile = 1224;
        return windowsError switch
        {
            sharingViolation or lockViolation or userMappedFile => new(entry, path, IsInUse: true),
            accessDenied => new(entry, path, IsInUse: false),
            _ => null
        };
    }

    internal static BlockedEntry? From(string entry, EntryEditOutcome outcome) => outcome switch
    {
        EntryEditOutcome.Refused refused => From(entry, refused.Path, refused.WindowsError),
        // A failed copy names its destination, but opening the source is what another program refuses.
        EntryEditOutcome.CopyFailed failed when (failed.HResult & 0xFFFF0000) == 0x80070000 => From(entry, entry, failed.HResult & 0xFFFF),
        _ => null
    };
}

/// <summary>Finds the entries that lead to a few paths, to run an operation again for those alone.</summary>
internal sealed class EntryPaths
{
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _above = new(StringComparer.OrdinalIgnoreCase);

    internal EntryPaths(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            _paths.Add(path);
            for (var folder = Path.GetDirectoryName(path); folder is not null && _above.Add(folder);)
                folder = Path.GetDirectoryName(folder);
        }
    }

    internal EntryPaths(IEnumerable<BlockedEntry> entries) : this(entries.Select(static entry => entry.Entry)) { }

    /// <returns>The path that names the entry itself, as it was given; null when none does.</returns>
    internal string? Named(string entry) => _paths.TryGetValue(entry, out var path) ? path : null;

    /// <summary>Whether the folder holds one of the paths, at any depth.</summary>
    internal bool IsAbove(string folder) => _above.Contains(folder);

    /// <summary>Whether the entry is one of the paths, or lies above or below one.</summary>
    internal bool Includes(string entry) => IsAbove(entry) || Covers(entry);

    /// <summary>Whether the entry is one of the paths, or lies below one.</summary>
    internal bool Covers(string entry)
    {
        for (var path = entry; path is not null; path = Path.GetDirectoryName(path))
        {
            if (_paths.Contains(path))
                return true;
        }
        return false;
    }

    /// <summary>The entries of one folder that lead to the paths.</summary>
    internal ImmutableArray<FolderEntry> Narrow(string folder, ImmutableArray<FolderEntry> entries) =>
        [.. entries.Where(entry => Includes(Path.Join(folder, entry.Name)))];
}

/// <summary>What a Copy or Move that runs again does: only the entries that an earlier run left, and only the source of a file
/// that an earlier Move already copied.</summary>
internal sealed record UnfinishedTransfer(EntryPaths Entries, IReadOnlyDictionary<string, TransferItem.Copied> Copies, string? Name)
{
    /// <summary>Runs once this run has a recovery record of its own or needs none, because until then the earlier run's
    /// record still says what is left.</summary>
    internal required Action TakenOver { get; init; }

    internal static IReadOnlyDictionary<string, TransferItem.Copied> CopiesIn(IEnumerable<TransferItem> items) =>
        items.OfType<TransferItem.Copied>().Where(static item => item.Output is not null)
            .ToDictionary(static item => item.Source, StringComparer.OrdinalIgnoreCase);
}
