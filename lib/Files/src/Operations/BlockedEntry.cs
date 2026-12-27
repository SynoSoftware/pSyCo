using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Syno.Files;

/// <summary>An entry that a Delete or Move could not finish with, for a reason that a program using a file can cause.</summary>
/// <param name="Entry">The selected entry or one below it.</param>
/// <param name="Path">The file or folder that Windows refused: the entry, or its copy at the destination.</param>
/// <param name="IsInUse">False when Windows only denied access, which another program or missing rights can cause.</param>
public readonly record struct BlockedEntry(string Entry, string Path, bool IsInUse)
{
    /// <summary>A folder that a Delete emptied and could not remove. What it holds now arrived later.</summary>
    [JsonInclude]
    internal bool IsEmptied { get; init; }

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
        EntryEditOutcome.ReplacementIncomplete incomplete => From(entry, incomplete.Failure),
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
    private readonly HashSet<string> _emptied = new(StringComparer.OrdinalIgnoreCase);

    internal EntryPaths(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            _paths.Add(path);
            AddAbove(Path.GetDirectoryName(path));
        }
    }

    internal EntryPaths(IReadOnlyCollection<BlockedEntry> entries)
        : this(entries.Where(static entry => !entry.IsEmptied).Select(static entry => entry.Entry))
    {
        foreach (var entry in entries)
        {
            if (entry.IsEmptied && _emptied.Add(entry.Entry))
                AddAbove(entry.Entry);
        }
    }

    private void AddAbove(string? folder)
    {
        while (folder is not null && _above.Add(folder))
            folder = Path.GetDirectoryName(folder);
    }

    /// <summary>Every path that was given.</summary>
    internal IEnumerable<string> All => _paths.Concat(_emptied);

    /// <returns>The path that names the entry itself, as it was given; null when none does.</returns>
    internal string? Named(string entry) => _paths.TryGetValue(entry, out var path) ? path : null;

    /// <summary>Whether only the folder itself is left, and nothing that it holds now.</summary>
    internal bool IsEmptied(string folder) => _emptied.Contains(folder);

    /// <summary>Whether the folder holds one of the paths, at any depth, or is one that <see cref="IsEmptied"/> names.</summary>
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
internal sealed class UnfinishedTransfer
{
    // Two files of a case-sensitive folder can differ only in the case of their names.
    private readonly Dictionary<string, TransferItem.Copied> _copies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EntryIdentity> _leftovers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, KeptFile> _kept = new(StringComparer.Ordinal);

    /// <param name="items">What the earlier run reported for the entries.</param>
    internal UnfinishedTransfer(EntryPaths entries, IEnumerable<TransferItem> items, string? name)
    {
        Entries = entries;
        Name = name;
        Items = [.. items.Where(item => entries.Named(item.Source) is not null)];
        foreach (var item in items)
        {
            if (item is TransferItem.Copied { Output: not null } copied)
                _copies[item.Source] = copied;
            if (item.Leftover is { } leftover)
                _leftovers[item.Source] = leftover;
            if (item is TransferItem.Kept { Existing: { } existing })
                _kept[item.Source] = existing;
        }
    }

    internal EntryPaths Entries { get; }
    internal string? Name { get; }

    /// <summary>What the earlier run reported for each of the paths.</summary>
    internal ImmutableArray<TransferItem> Items { get; }

    /// <summary>The files that an earlier Move copied without removing their source, by source path.</summary>
    internal IReadOnlyDictionary<string, TransferItem.Copied> Copies => _copies;

    /// <summary>The <see cref="TransferItem.Leftover"/> of each source that has one.</summary>
    internal IReadOnlyDictionary<string, EntryIdentity> Leftovers => _leftovers;

    /// <summary>The existing files that a rule kept and that the person decided about, by source path.</summary>
    internal IReadOnlyDictionary<string, KeptFile> Kept => _kept;

    /// <summary>Runs once this run has a recovery record of its own or needs none, because until then the earlier run's
    /// record still says what is left.</summary>
    internal required Action TakenOver { get; init; }

    /// <inheritdoc cref="TransferRun.RecordOwner"/>
    internal TransferRun? RecordOwner { get; init; }
}
