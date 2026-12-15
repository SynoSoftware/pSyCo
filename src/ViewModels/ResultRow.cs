using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Index;
using Syno.SyCo.Models;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// One position of a search answer. The row exists before its entry is read, so the table can
/// scroll the whole answer while only the windows on screen are read.
/// </summary>
public sealed class ResultRow : INotifyPropertyChanged
{
    // An empty name tells a bound cell that every property changed.
    private static readonly PropertyChangedEventArgs Filled = new(string.Empty);

    private static readonly PropertyChangedEventArgs TakenChanged = new(nameof(IsTaken));
    private static readonly PropertyChangedEventArgs NameChanged = new(nameof(Name));
    private static readonly PropertyChangedEventArgs SizeTextChanged = new(nameof(SizeText));

    private readonly TakenPaths _taken;

    internal ResultRow(int position, TakenPaths taken)
    {
        Position = position;
        _taken = taken;
    }

    internal int Position { get; }
    internal SearchRow? Entry { get; private set; }

    /// <summary>A Move or Delete has taken this row's entry, so the row shows struck through and no
    /// other operation takes it.</summary>
    public bool IsTaken => Entry?.Path is { } path && _taken.Contains(path);

    public string Name => Entry switch
    {
        null => string.Empty,
        { Path: null } => Strings.Get("search", "no_longer_exists"),
        { Path: { } path } => NameOf(path)
    };

    /// <returns>The last part of <paramref name="path"/>, or the whole path of a drive's root.</returns>
    internal static string NameOf(string path) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    public string Folder => Entry?.Path is { } path ? Path.GetDirectoryName(path) ?? string.Empty : string.Empty;

    public string SizeText => Entry switch
    {
        null or { IsGone: true } => string.Empty,
        { Bytes: ulong bytes } => ListFormats.Size(bytes),
        { IsDirectory: true } => Strings.Get("search", "folder"),
        _ => string.Empty
    };

    public string ModifiedText => Entry is { IsGone: false, Modified: { } modified }
        ? ListFormats.Date(modified) : string.Empty;

    public string CreatedText => Entry is { IsGone: false, Details.Created: { } created }
        ? ListFormats.Date(created) : string.Empty;

    public string Extension => Entry is { IsDirectory: false, Path: { } path } ? Path.GetExtension(path).TrimStart('.') : string.Empty;

    /// <summary>Read by the Name cell when it shows the row; null, with no icon, until the entry is read and when it is
    /// gone. A link shows the plain icon: the index keeps the reparse-point attribute but not the reparse tag, so it
    /// cannot tell a junction or a symbolic link from a cloud, compressed or deduplicated file.</summary>
    public FileType? FileType => Entry is { IsGone: false, Path: { } path } ? FileType.Of(NameOf(path), Entry.IsDirectory, isLink: false) : null;

    /// <summary>The attribute letters in es's order, as gozler prints them.</summary>
    public string AttributesText => Entry is { IsGone: false, Attributes: { } attributes }
        ? AttributeLetters.Of(attributes) : string.Empty;

    public string FilesText => Entry is { IsGone: false, Details.Files: { } files } ? files.ToString("N0") : string.Empty;

    public string FoldersText => Entry is { IsGone: false, Details.Folders: { } folders } ? folders.ToString("N0") : string.Empty;

    /// <summary>The writes of the last hour; empty for none or unknown ones.</summary>
    public string WritesText => Entry is { IsGone: false, Details.Writes: { Count: > 0 } writes } ? writes.Count.ToString("N0") : string.Empty;

    /// <summary>The bytes the writes are known to have put on the disk, in the panel's unit.</summary>
    public string WrittenText => Entry is { IsGone: false, Details.Writes: { Count: > 0 } writes }
        ? ListFormats.Written(writes) : string.Empty;

    // A list row's accessible name is its item's text, so a screen reader reads the name.
    public override string ToString() => Name;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Fill(SearchRow entry)
    {
        if (Entry == entry)
            return;
        Entry = entry;
        PropertyChanged?.Invoke(this, Filled);
    }

    internal void PublishTaken() => PropertyChanged?.Invoke(this, TakenChanged);

    /// <summary>Tells the row's cells that <see cref="ListFormats"/> changed.</summary>
    internal void PublishFormats() => PropertyChanged?.Invoke(this, Filled);

    /// <summary>Tells the row's cells that the language changed. Only two properties hold words: the name of a gone
    /// entry and a folder's size.</summary>
    internal void RefreshText()
    {
        PropertyChanged?.Invoke(this, NameChanged);
        PropertyChanged?.Invoke(this, SizeTextChanged);
    }
}

/// <summary>
/// The paths of the entries that Moves and Deletes have taken, which a search list shows struck
/// through. An entry below a taken folder counts as taken. Each set is complete before it is added
/// and never changes after, so a snapshot can be read off the UI thread.
/// </summary>
internal sealed class TakenPaths
{
    private ImmutableArray<Set> _sets = [];

    internal ImmutableArray<Set> Snapshot => _sets;

    internal bool IsEmpty => _sets.IsEmpty;

    internal bool Contains(string path) => Contains(_sets, path);

    internal static bool Contains(ImmutableArray<Set> sets, string path)
    {
        foreach (var set in sets)
        {
            if (set.Contains(path))
                return true;
        }
        return false;
    }

    /// <summary>Adds the paths that one request has taken until the next <see cref="Replace"/>.</summary>
    internal void Add(Set paths) => _sets = _sets.Add(paths);

    internal void Replace(Set paths) => _sets = paths.IsEmpty ? ImmutableArray<Set>.Empty : ImmutableArray.Create(paths);

    internal void Clear() => _sets = [];

    /// <summary>One complete set of taken paths. Build it off the UI thread: it measures every path once.</summary>
    internal sealed class Set
    {
        private readonly HashSet<string> _paths;
        // A folder shorter than every path lies above them all, so the walk up from an entry stops there.
        private readonly int _shortest;

        /// <param name="paths">Compared without case; never changed after.</param>
        internal Set(HashSet<string> paths)
        {
            _paths = paths;
            // At least 1: the walk ends at an empty name, which has no folder above it.
            _shortest = paths.Count == 0 ? int.MaxValue : Math.Max(1, paths.Min(static path => path.Length));
        }

        internal bool IsEmpty => _paths.Count == 0;

        /// <returns>True when the set holds <paramref name="path"/> or a folder above it. Allocates nothing.</returns>
        internal bool Contains(string path)
        {
            var lookup = _paths.GetAlternateLookup<ReadOnlySpan<char>>();
            for (ReadOnlySpan<char> entry = path; entry.Length >= _shortest; entry = Path.GetDirectoryName(entry))
            {
                if (lookup.Contains(entry))
                    return true;
            }
            return false;
        }
    }
}
