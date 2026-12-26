namespace Syno.Files;

internal enum SyncVerdict { Current, Replace, CompareContent }

/// <summary>
/// Decides for one Sync or Mirror which destination files are current, by its <see cref="FileMatch"/>. A run started
/// from a comparison follows that comparison for every file that is still as it was listed, so it copies what the
/// person saw without reading the files again. A file that is not as listed is compared again by the rule and counted.
/// </summary>
internal sealed class SyncPlan
{
    /// <param name="compared">The entries of the comparison the run starts from; null when there is none.</param>
    /// <param name="continues">The run continues an interrupted one, which can have left a partial copy at full size.</param>
    /// <param name="cutOff">The destination files that the interrupted runs left cut off, when their record names every one
    /// of them; null when a run may have left one that the record does not name.</param>
    internal SyncPlan(FileMatch match, IReadOnlyList<TreeEntry>? compared, bool continues, IReadOnlySet<EntryIdentity>? cutOff)
    {
        Match = match;
        Continues = continues;
        _cutOff = cutOff;
        Unlisted = new(this, SyncFolder.ListState.Unlisted, null);
        New = new(this, SyncFolder.ListState.New, null);
        if (compared is null)
        {
            Root = Unlisted;
            return;
        }
        var root = new ListedFolder();
        foreach (var entry in compared)
        {
            var folder = root;
            var names = entry.Path.Split(Path.DirectorySeparatorChar);
            for (var index = 0; index < names.Length - 1; index++)
                folder = folder.Folders.GetOrAdd(names[index], static () => new());
            folder.Entries.Set(names[^1], entry);
        }
        _listed = root;
        Root = new(this, SyncFolder.ListState.Listed, root);
    }

    private readonly IReadOnlySet<EntryIdentity>? _cutOff;
    private readonly ListedFolder? _listed;

    internal FileMatch Match { get; }
    internal bool Continues { get; }
    internal SyncFolder Root { get; }
    internal SyncFolder Unlisted { get; }
    internal SyncFolder New { get; }

    /// <summary>The entries found other than the comparison listed them.</summary>
    internal long Changed { get; private set; }

    internal void NoteChanged() => Changed++;

    /// <summary>
    /// The listed entries to copy that the run did not find in the source folders it read to their end: they left the
    /// source after the comparison. A folder the run could not read, or did not reach, counts none.
    /// </summary>
    internal long LeftSource => _listed is { IsRead: true } root ? root.CountLeft() : 0;

    /// <summary>Whether an interrupted run can have left this destination file as a partial copy at full size.</summary>
    internal bool MayBeCutOff(TransferEntry existing) =>
        Continues && (_cutOff is null || existing.Identity is not { } identity || _cutOff.Contains(identity));
}

/// <summary>A folder that the comparison read on both sides: the entries it listed there, and its folders below that
/// hold listed entries.</summary>
internal sealed class ListedFolder
{
    // The listed entries to copy whose names the run read in the source.
    private HashSet<TreeEntry>? _seen;

    internal ListedNames<TreeEntry> Entries { get; } = new();
    internal ListedNames<ListedFolder> Folders { get; } = new();

    /// <summary>The comparison found something in this folder that the run copies or reports.</summary>
    internal bool HoldsWork => _holdsWork ??= Entries.Values.Any(static entry => entry.Difference is not (TreeDifference.Same or
        TreeDifference.DestinationOnly)) || Folders.Values.Any(static folder => folder.HoldsWork);

    private bool? _holdsWork;

    /// <summary>The run read this folder's name in its source parent.</summary>
    internal bool IsSeen { get; private set; }

    /// <summary>The run read this folder in the source to its end.</summary>
    internal bool IsRead { get; set; }

    /// <summary>Notes a name the run read in this source folder. Names match without case, so a name that changed only
    /// in case is not counted as gone.</summary>
    internal void See(string name)
    {
        if (Entries.Find(name, ignoreCase: true) is { } entry && Copies(entry))
            (_seen ??= new(ReferenceEqualityComparer.Instance)).Add(entry);
        if (Folders.Find(name, ignoreCase: true) is { } folder)
            folder.IsSeen = true;
    }

    /// <param name="gone">This folder itself left the source, and everything listed in it with it.</param>
    internal long CountLeft(bool gone = false)
    {
        long left = 0;
        foreach (var entry in Entries.Values)
        {
            if (Copies(entry) && (gone || _seen?.Contains(entry) != true))
                left++;
        }
        foreach (var folder in Folders.Values)
        {
            if (folder.IsRead)
                left += folder.CountLeft();
            else if (gone || !folder.IsSeen)
                left += folder.CountLeft(gone: true);
        }
        return left;
    }

    private static bool Copies(TreeEntry entry) => entry.Difference is TreeDifference.SourceOnly or TreeDifference.Changed;
}

/// <summary>Finds a listed name as the destination folder tells names apart, as the comparison matched them.</summary>
internal sealed class ListedNames<T> where T : class
{
    private readonly Dictionary<string, T> _exact = new(StringComparer.Ordinal);
    // A null value marks two listed names that differ only in case.
    private Dictionary<string, T?>? _folded;

    internal IEnumerable<T> Values => _exact.Values;

    internal T GetOrAdd(string name, Func<T> create)
    {
        if (!_exact.TryGetValue(name, out var found))
            Set(name, found = create());
        return found;
    }

    internal void Set(string name, T value)
    {
        _exact[name] = value;
        _folded = null;
    }

    /// <param name="ignoreCase">The destination folder does not tell names apart by case.</param>
    internal T? Find(string name, bool ignoreCase)
    {
        if (_exact.TryGetValue(name, out var found) || !ignoreCase)
            return found;
        return Folded().GetValueOrDefault(name);
    }

    /// <summary>
    /// True when <paramref name="name"/> fits two listed names that differ only in case, so <see cref="Find"/> gives
    /// none of them and the name is not "absent from the list".
    /// </summary>
    internal bool IsAmbiguous(string name, bool ignoreCase) =>
        ignoreCase && !_exact.ContainsKey(name) && Folded().TryGetValue(name, out var value) && value is null;

    private Dictionary<string, T?> Folded()
    {
        if (_folded is null)
        {
            _folded = new(StringComparer.OrdinalIgnoreCase);
            foreach (var (listed, value) in _exact)
                _folded[listed] = _folded.ContainsKey(listed) ? null : value;
        }
        return _folded;
    }
}

/// <summary>A folder of a Sync's source as its <see cref="SyncPlan"/> sees it.</summary>
internal sealed class SyncFolder
{
    private readonly SyncPlan _plan;
    private readonly ListState _state;
    private readonly ListedFolder? _listed;

    internal SyncFolder(SyncPlan plan, ListState state, ListedFolder? listed)
    {
        _plan = plan;
        _state = state;
        _listed = listed;
    }

    internal enum ListState
    {
        /// <summary>The comparison read this folder on both sides and listed its differences.</summary>
        Listed,
        /// <summary>The destination lacked the folder, so each file in it is new.</summary>
        New,
        /// <summary>No comparison covers the folder: the rule alone decides.</summary>
        Unlisted
    }

    /// <summary>False when the comparison listed a destination file of this name, so the run reads that file first
    /// instead of trying to create its own.</summary>
    internal bool ExpectsNoDestination(string name, bool ignoreCase) =>
        _state != ListState.Listed || Find(name, ignoreCase) is { Difference: TreeDifference.SourceOnly };

    /// <summary>Whether the comparison found nothing to copy at the name, nor below it, so the run leaves out a folder that both
    /// sides have. A folder that one side lacked then is not idle: it came later.</summary>
    internal bool IsIdle(string name, bool ignoreCase) =>
        _state == ListState.Listed && !_listed!.Entries.IsAmbiguous(name, ignoreCase) && !_listed.Folders.IsAmbiguous(name, ignoreCase) &&
        Find(name, ignoreCase) is null or { Difference: TreeDifference.Same } &&
        _listed.Folders.Find(name, ignoreCase)?.HoldsWork != true;

    /// <summary>Whether <see cref="Decide"/> calls the existing file current without a look at its content, and counts nothing.</summary>
    internal bool StaysAsListed(TransferEntry source, TransferEntry existing, bool ignoreCase)
    {
        var matches = _plan.Match.MetadataMatches(source, existing);
        return _state switch
        {
            ListState.Listed => Find(source.Name, ignoreCase) switch
            {
                null => matches && !_listed!.Entries.IsAmbiguous(source.Name, ignoreCase),
                { Difference: TreeDifference.Same } entry => IsListed(entry.Source, source) && IsListed(entry.Destination, existing),
                _ => false
            },
            ListState.Unlisted => ByRule(matches, source, existing) == SyncVerdict.Current,
            _ => false
        };
    }

    /// <summary>Counts a file the run creates where the comparison listed a destination file or nothing.</summary>
    internal void NoteNoDestination(string name, bool ignoreCase)
    {
        if (_state == ListState.Listed && Find(name, ignoreCase) is not { Difference: TreeDifference.SourceOnly })
            _plan.NoteChanged();
    }

    internal SyncVerdict Decide(TransferEntry source, TransferEntry existing, bool ignoreCase)
    {
        var matches = _plan.Match.MetadataMatches(source, existing);
        if (source.Kind != TransferKind.File)
            return matches ? SyncVerdict.Current : SyncVerdict.Replace;
        if (_state == ListState.Unlisted)
            return ByRule(matches, source, existing);
        if (_state == ListState.Listed)
        {
            switch (Find(source.Name, ignoreCase))
            {
                // The comparison found the files the same, or both appeared after it.
                case null when matches && !_listed!.Entries.IsAmbiguous(source.Name, ignoreCase):
                    return SyncVerdict.Current;
                case { Difference: TreeDifference.Changed or TreeDifference.Same } entry
                    when IsListed(entry.Source, source) && IsListed(entry.Destination, existing):
                    return entry.Difference == TreeDifference.Changed ? SyncVerdict.Replace : SyncVerdict.Current;
                case { Difference: TreeDifference.NotCompared }:
                    return ByRule(matches, source, existing);
            }
        }
        _plan.NoteChanged();
        return ByRule(matches, source, existing);
    }

    /// <summary>The plan of a source folder the run enters.</summary>
    /// <param name="created">The run created the destination folder.</param>
    /// <param name="ignoreCase">This folder's destination does not tell names apart by case.</param>
    internal SyncFolder Enter(string name, bool created, bool ignoreCase)
    {
        if (_state != ListState.Listed)
            return this;
        switch (Find(name, ignoreCase))
        {
            // The comparison lists no folder that it read on both sides.
            case null when !created:
                return new(_plan, ListState.Listed, _listed!.Folders.Find(name, ignoreCase) ?? Empty);
            case { Difference: TreeDifference.NotCompared }:
                return _plan.Unlisted;
            case { IsFolder: true, Difference: TreeDifference.SourceOnly } when created:
                return _plan.New;
        }
        _plan.NoteChanged();
        return created ? _plan.New : _plan.Unlisted;
    }

    private static readonly ListedFolder Empty = new();

    /// <summary>Notes a name the run read in this source folder, so a listed entry it never reads counts as gone from the source.</summary>
    internal void NoteSeen(string name)
    {
        if (_state == ListState.Listed)
            _listed!.See(name);
    }

    /// <summary>Notes that the run read this source folder to its end.</summary>
    internal void NoteListed()
    {
        if (_state == ListState.Listed && _listed != Empty)
            _listed!.IsRead = true;
    }

    private SyncVerdict ByRule(bool matches, TransferEntry source, TransferEntry existing)
    {
        if (!matches)
            return SyncVerdict.Replace;
        // A partial copy has the full size, and its date is still another than the source's.
        if (_plan.Match.ByContent || source.Modified != existing.Modified && _plan.MayBeCutOff(existing))
            return SyncVerdict.CompareContent;
        return SyncVerdict.Current;
    }

    private TreeEntry? Find(string name, bool ignoreCase) => _listed!.Entries.Find(name, ignoreCase);

    private static bool IsListed(TreeSide? listed, TransferEntry file) =>
        listed is { } side && side.Size == (ulong?)file.Size && side.Modified == file.Modified;
}
