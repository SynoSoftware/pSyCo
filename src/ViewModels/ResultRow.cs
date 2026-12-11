using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Index;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// One position of a search answer. The row exists before its entry is read, so the table can
/// scroll the whole answer while only the windows on screen are read.
/// </summary>
public sealed class ResultRow : INotifyPropertyChanged
{
    // An empty name tells a bound cell that every property changed.
    private static readonly PropertyChangedEventArgs Filled = new(string.Empty);

    // FileAttributes has no names for Unpinned (U), Pinned (P) and Recall on data access (M).
    private static readonly (char Letter, FileAttributes Attribute)[] AttributeLetters =
    [
        ('R', FileAttributes.ReadOnly), ('H', FileAttributes.Hidden), ('S', FileAttributes.System),
        ('D', FileAttributes.Directory), ('A', FileAttributes.Archive), ('V', FileAttributes.IntegrityStream),
        ('X', FileAttributes.NoScrubData), ('N', FileAttributes.Normal), ('T', FileAttributes.Temporary),
        ('L', FileAttributes.ReparsePoint), ('C', FileAttributes.Compressed), ('O', FileAttributes.Offline),
        ('I', FileAttributes.NotContentIndexed), ('E', FileAttributes.Encrypted),
        ('U', (FileAttributes)0x10_0000), ('P', (FileAttributes)0x8_0000), ('M', (FileAttributes)0x40_0000)
    ];

    private static readonly PropertyChangedEventArgs TakenChanged = new(nameof(IsTaken));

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
        { Path: null } => "No longer exists",
        { Path: { } path } => NameOf(path)
    };

    /// <returns>The last part of <paramref name="path"/>, or the whole path of a drive's root.</returns>
    internal static string NameOf(string path) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    public string Folder => Entry?.Path is { } path ? Path.GetDirectoryName(path) ?? string.Empty : string.Empty;

    public string SizeText => Entry switch
    {
        null or { IsGone: true } => string.Empty,
        { Bytes: ulong bytes } => bytes.ToString("N0"),
        { IsDirectory: true } => "Folder",
        _ => string.Empty
    };

    public string ModifiedText => Entry is { IsGone: false, Modified: { } modified }
        ? modified.ToLocalTime().ToString("g") : string.Empty;

    public string CreatedText => Entry is { IsGone: false, Details.Created: { } created }
        ? created.ToLocalTime().ToString("g") : string.Empty;

    public string Extension => Entry is { IsDirectory: false, Path: { } path } ? Path.GetExtension(path).TrimStart('.') : string.Empty;

    /// <summary>The attribute letters in es's order, as gozler prints them.</summary>
    public string AttributesText
    {
        get
        {
            if (Entry is not { IsGone: false, Attributes: { } attributes })
                return string.Empty;
            Span<char> letters = stackalloc char[AttributeLetters.Length];
            var count = 0;
            foreach (var (letter, attribute) in AttributeLetters)
            {
                if ((attributes & attribute) != 0)
                    letters[count++] = letter;
            }
            return new string(letters[..count]);
        }
    }

    public string FilesText => Entry is { IsGone: false, Details.Files: { } files } ? files.ToString("N0") : string.Empty;

    public string FoldersText => Entry is { IsGone: false, Details.Folders: { } folders } ? folders.ToString("N0") : string.Empty;

    /// <summary>The writes of the last hour; empty for none or unknown ones.</summary>
    public string WritesText => Entry is { IsGone: false, Details.Writes: { Count: > 0 } writes } ? writes.Count.ToString("N0") : string.Empty;

    /// <summary>The bytes the writes are known to have put on the disk, after "≥ " when that is only the least.</summary>
    public string WrittenText => Entry is { IsGone: false, Details.Writes: { Count: > 0, Bytes: { } bytes } writes }
        ? (writes.BytesAtLeast ? "≥ " : string.Empty) + bytes.ToString("N0") : string.Empty;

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
}

/// <summary>
/// The paths of the entries that Moves and Deletes have taken, which a search list shows struck
/// through. Each set is complete before it is added and never changes after, so a snapshot can be
/// read off the UI thread.
/// </summary>
internal sealed class TakenPaths
{
    private ImmutableArray<HashSet<string>> _sets = [];

    internal ImmutableArray<HashSet<string>> Snapshot => _sets;

    internal bool IsEmpty => _sets.IsEmpty;

    internal bool Contains(string path) => Contains(_sets, path);

    internal static bool Contains(ImmutableArray<HashSet<string>> sets, string path)
    {
        foreach (var set in sets)
        {
            if (set.Contains(path))
                return true;
        }
        return false;
    }

    /// <summary>Adds the paths that one request has taken until the next <see cref="Replace"/>.</summary>
    internal void Add(HashSet<string> paths) => _sets = _sets.Add(paths);

    internal void Replace(HashSet<string> paths) =>
        _sets = paths.Count == 0 ? ImmutableArray<HashSet<string>>.Empty : ImmutableArray.Create(paths);
}
