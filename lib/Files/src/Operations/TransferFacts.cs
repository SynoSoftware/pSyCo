using System.Collections.Immutable;
using Syno.Index;

namespace Syno.Files;

/// <summary>A number of files or bytes, by what is known of it.</summary>
/// <param name="Least">The number is not smaller. It is negative for a drive that gets more room.</param>
/// <param name="Most">The number is not larger; null when nothing limits it.</param>
public readonly record struct KnownAmount(long Least, long? Most)
{
    internal static KnownAmount Exactly(ulong number) => new(Signed(number), Signed(number));

    public long? Exact => Most == Least ? Most : null;

    public static KnownAmount operator +(KnownAmount first, KnownAmount second) => new(Add(first.Least, second.Least),
        first.Most is { } most && second.Most is { } other ? Add(most, other) : null);

    internal static long Signed(ulong number) => number > long.MaxValue ? long.MaxValue : (long)number;

    internal static long Add(long first, long second) => (long)Int128.Clamp((Int128)first + second, long.MinValue, long.MaxValue);
}

/// <summary>Files whose names the destination has, by how the file there compares with the source.</summary>
/// <param name="Resized">The same date and another size.</param>
public readonly record struct ExistingCounts(KnownAmount Older, KnownAmount Newer, KnownAmount Same, KnownAmount Resized)
{
    public KnownAmount All => Older + Newer + Same + Resized;

    public static ExistingCounts operator +(ExistingCounts first, ExistingCounts second) => new(first.Older + second.Older,
        first.Newer + second.Newer, first.Same + second.Same, first.Resized + second.Resized);

    public static ExistingCounts Sum(IEnumerable<ExistingCounts> counts)
    {
        var none = KnownAmount.Exactly(0);
        return counts.Aggregate(new ExistingCounts(none, none, none, none), static (sum, next) => sum + next);
    }
}

/// <summary>Why a selected entry cannot go to the destination.</summary>
public enum NoFit
{
    /// <summary>It needs more room than the entries before it left.</summary>
    NoSpace,
    /// <summary>The drive's file system holds no file of this size.</summary>
    FileTooLarge,
    /// <summary>A folder there has the name of the file, or a file that of the folder.</summary>
    DifferentKind,
    /// <summary>The destination is the folder itself, or lies below it.</summary>
    InsideItself
}

/// <summary>What has a selected entry's name at the destination.</summary>
public enum ExistingKind { Unknown, None, File, Folder, Link }

/// <summary>What a Copy or Move does with one selected entry, for every rule at once.</summary>
public sealed class EntryCost
{
    /// <summary>The folder that holds the entry.</summary>
    public required string Folder { get; init; }
    public required FolderEntry Entry { get; init; }
    public ExistingKind Existing { get; internal init; }
    /// <summary>The size of the file that has the entry's name at the destination.</summary>
    public long? ExistingSize { get; internal init; }
    /// <summary>The copy gets a number under every rule that writes it: it goes into its own folder, or another selected entry has its name.</summary>
    public bool IsNumbered { get; internal init; }
    /// <summary>It goes into its own folder. Such a copy is written under every rule.</summary>
    internal bool IsInOwnFolder { get; init; }
    internal bool IsInsideItself { get; init; }
    /// <summary>A Move within one volume writes no data.</summary>
    internal bool IsRenamed { get; init; }
    /// <summary>The volume can share the blocks of a file, or compresses it, so a copy can take less than its size.</summary>
    internal bool MayTakeLess { get; init; }
    internal bool IsDifferentKind { get; init; }
    internal IndexedComparison Files { get; set; } = new();

    /// <summary>The bytes of the entry with everything below it.</summary>
    public KnownAmount Size
    {
        get
        {
            var known = new[] { Files.Missing, Files.Older, Files.Newer, Files.Same, Files.Resized, Files.Blocked, Files.Unknown }
                .Aggregate(0L, static (sum, files) => KnownAmount.Add(sum, KnownAmount.Signed(files.Bytes)));
            return new(known, Files.IsComplete ? known : null);
        }
    }

    /// <summary>The files at the destination that the rule replaces.</summary>
    public ExistingCounts Replaces(ExistingFiles rule) => Count(rule, replaced: true);

    /// <summary>The files at the destination that the rule leaves as they are.</summary>
    public ExistingCounts Keeps(ExistingFiles rule) => Count(rule, replaced: false);

    /// <summary>The files that a Move leaves at the source, because something has their name.</summary>
    public KnownAmount LeavesBehind(ExistingFiles rule)
    {
        if (rule == ExistingFiles.KeepBoth)
            return KnownAmount.Exactly(0);
        var kept = Keeps(rule).All + KnownAmount.Exactly(Files.Blocked.Files);
        // Under Skip the first entry of the name wins, and nothing says which files two folders of one name share.
        return !IsNumbered || IsInOwnFolder || rule != ExistingFiles.Skip ? kept
            : kept + (Entry.IsDirectory ? new KnownAmount(0, null) : KnownAmount.Exactly(1));
    }

    /// <summary>What the drive loses: the bytes written less those of the files that they replace.</summary>
    public KnownAmount Uses(ExistingFiles rule)
    {
        if (IsDifferentKind || IsInsideItself)
            return KnownAmount.Exactly(0);
        // Under Skip the first entry of the name wins. Only two folders become one, with the files that neither has yet.
        if (IsNumbered && !IsInOwnFolder && rule == ExistingFiles.Skip)
            return Entry.IsDirectory && !IsRenamed ? new(0, Size.Exact) : KnownAmount.Exactly(0);
        var written = Files.Missing.Bytes;
        // What an unfinished copy of the file holds already.
        var freed = Files.Missing.ExistingBytes;
        foreach (var (isReplaced, files) in ByClass(rule))
        {
            if (isReplaced || rule == ExistingFiles.KeepBoth)
                written = Saturate(written, files.Bytes);
            if (isReplaced)
                freed = Saturate(freed, files.ExistingBytes);
        }
        var least = KnownAmount.Signed(written);
        long? most = Files.IsComplete ? KnownAmount.Add(least, KnownAmount.Signed(Files.Unknown.Bytes)) : null;
        var bytes = IsRenamed ? KnownAmount.Exactly(0) : new KnownAmount(MayTakeLess ? 0 : least, most);
        return bytes + new KnownAmount(-KnownAmount.Signed(freed), -KnownAmount.Signed(freed));
    }

    private static ulong Saturate(ulong first, ulong second) => first > ulong.MaxValue - second ? ulong.MaxValue : first + second;

    private ExistingCounts Count(ExistingFiles rule, bool replaced)
    {
        // A selection can hold a hundred thousand entries, and each change in the dialog counts them all.
        var isChanged = rule == ExistingFiles.UpdateChanged;
        return new(Known(Files.Older, rule == ExistingFiles.UpdateNewer || isChanged), Known(Files.Newer, isChanged), Known(Files.Same, false),
            Known(Files.Resized, isChanged));

        KnownAmount Known(ComparedFiles compared, bool isReplaced)
        {
            if (isReplaced != replaced)
                return KnownAmount.Exactly(0);
            var files = KnownAmount.Signed(compared.Files);
            return new(files, Files.IsComplete ? KnownAmount.Add(files, KnownAmount.Signed(Files.Unknown.Files)) : null);
        }
    }

    private (bool IsReplaced, ComparedFiles Files)[] ByClass(ExistingFiles rule) =>
    [
        (rule is ExistingFiles.UpdateNewer or ExistingFiles.UpdateChanged, Files.Older),
        (rule == ExistingFiles.UpdateChanged, Files.Newer),
        (false, Files.Same),
        (rule == ExistingFiles.UpdateChanged, Files.Resized)
    ];
}

/// <summary>The drive or share that a transfer writes to. Each part that Windows does not tell is null.</summary>
/// <param name="Name">As the person knows it, such as "F:" or "\\nas\media".</param>
/// <param name="Free">What the person can still write there.</param>
/// <param name="Room">The free space less what the transfers that run or wait will still write there, by their
/// <see cref="TransferSelection.Claim"/>. One without a claim, such as a continued or repeated one, takes nothing: its total also
/// counts what the destination already has, so the room would look smaller than it is.</param>
/// <param name="LargestFile">The size of the largest file that it holds; null also when it has no limit.</param>
public sealed record TransferDrive(string Name, ulong? Size, ulong? Free, ulong? Room, ulong? LargestFile);

/// <summary>What a transfer will write to a drive, for <see cref="TransferSelection.Claim"/>.</summary>
public sealed class TransferClaim
{
    /// <param name="net">What the drive loses.</param>
    /// <param name="gross">The bytes of the same entries in the transfer's total.</param>
    internal TransferClaim(VolumeId volume, ulong net, ulong gross) => (Volume, Net, Gross) = (volume, net, gross);

    internal VolumeId Volume { get; }
    internal ulong Net { get; }
    internal ulong Gross { get; }

    /// <summary>What the transfer still takes once <paramref name="done"/> bytes of its total are written or passed.</summary>
    internal ulong Left(ulong done) => Gross == 0 || done >= Gross ? 0 : (ulong)((UInt128)Net * (Gross - done) / Gross);
}

/// <summary>What a Copy or Move costs, before it starts. It comes from the folder listings and the index, and opens no file.</summary>
public sealed record TransferFacts(ImmutableArray<EntryCost> Entries)
{
    /// <summary>Null when the destination cannot be used.</summary>
    public TransferDrive? Drive { get; internal init; }
    /// <summary>Why the transfer would be refused whatever it takes.</summary>
    public EntryEditOutcome? Refusal { get; internal init; }
    /// <summary>The operation that the transfer would wait for; null when it would start at once.</summary>
    public OperationId? WaitsFor { get; internal init; }
    internal VolumeId? Volume { get; init; }

    /// <summary>Decides for each entry whether it goes, in their order. One that does not go leaves its room to the others.</summary>
    /// <param name="chosen">Whether the person wants the entry, by its place; one that is not wanted takes no room.</param>
    /// <returns>Null for an entry that goes, and for one that is not wanted and would go.</returns>
    /// <remarks>Only what is certain counts, because leaving an entry out for the rest would be a guess.</remarks>
    public ImmutableArray<NoFit?> Fit(ExistingFiles rule, Func<int, bool> chosen)
    {
        var answers = ImmutableArray.CreateBuilder<NoFit?>(Entries.Length);
        Int128? room = Drive?.Room;
        for (var index = 0; index < Entries.Length; index++)
        {
            var entry = Entries[index];
            var uses = entry.Uses(rule);
            // Replaced files give their room back only when the bytes written are known.
            var needs = uses.Exact ?? Math.Max(uses.Least, 0);
            NoFit? refusal = entry.IsInsideItself ? NoFit.InsideItself
                : entry.IsDifferentKind ? NoFit.DifferentKind
                : !entry.Entry.IsDirectory && entry.Entry.Size is { } size && Drive?.LargestFile is { } most && (ulong)size > most &&
                    uses != KnownAmount.Exactly(0) ? NoFit.FileTooLarge
                : needs > room ? NoFit.NoSpace : null;
            answers.Add(refusal);
            if (refusal is null && chosen(index))
                room -= needs;
        }
        return answers.MoveToImmutable();
    }

    /// <summary>What the chosen entries will write, so a transfer that starts later is told the room that is left.</summary>
    public TransferClaim? Claim(ExistingFiles rule, Func<int, bool> chosen)
    {
        if (Volume is not { } volume)
            return null;
        var entries = Entries.Where((_, index) => chosen(index)).ToArray();
        return new(volume, net: (ulong)Math.Max(entries.Aggregate(0L, (sum, entry) => KnownAmount.Add(sum, entry.Uses(rule).Least)), 0),
            gross: (ulong)entries.Aggregate(0L, static (sum, entry) => KnownAmount.Add(sum, entry.Size.Least)));
    }
}
