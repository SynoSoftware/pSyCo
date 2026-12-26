using System.Diagnostics.CodeAnalysis;
using Syno.Files;

namespace Syno.SyCo.ViewModels;

/// <summary>What a Copy, Move, Sync or Mirror does at the destination, for the entries that go.</summary>
/// <param name="Replaced">The files there that the rule replaces.</param>
/// <param name="Kept">The files there that the rule leaves as they are.</param>
/// <param name="Uses">What the drive loses; negative when it gets more room.</param>
internal sealed record TransferCost(ExistingFiles Rule, ExistingCounts Replaced, ExistingCounts Kept, KnownAmount Uses)
{
    /// <summary>Null when it is not known.</summary>
    internal TransferDrive? Drive { get; init; }

    /// <summary>The files that a Move leaves at the source.</summary>
    internal KnownAmount LeftBehind { get; init; }

    /// <summary>A copy gets a number also where the destination does not have its name yet.</summary>
    internal bool GivesNumbers { get; init; }

    internal static TransferCost Of(IReadOnlyCollection<EntryCost> entries, ExistingFiles rule, TransferDrive? drive) =>
        new(rule, ExistingCounts.Sum(entries.Select(entry => entry.Replaces(rule))), ExistingCounts.Sum(entries.Select(entry => entry.Keeps(rule))),
            entries.Aggregate(new KnownAmount(0, 0), (sum, entry) => sum + entry.Uses(rule)))
        {
            Drive = drive, LeftBehind = entries.Aggregate(new KnownAmount(0, 0), (sum, entry) => sum + entry.LeavesBehind(rule)),
            GivesNumbers = rule != ExistingFiles.Skip && entries.Any(static entry => entry.IsNumbered)
        };
}

/// <summary>The words for what a transfer does, so the Copy dialog and the File operations page say the same.</summary>
internal static class TransferText
{
    internal static string Rule(ExistingFiles rule) => rule switch
    {
        ExistingFiles.UpdateNewer => Strings.Get("transfer", "update_newer"),
        ExistingFiles.UpdateChanged => Strings.Get("transfer", "update_changed"),
        ExistingFiles.KeepBoth => Strings.Get("transfer", "keep_both"),
        ExistingFiles.Skip => Strings.Get("transfer", "skip"),
        _ => Strings.Get("transfer", "ask")
    };

    /// <summary>What the rule does, in a sentence.</summary>
    internal static string Effect(ExistingFiles rule) => rule switch
    {
        ExistingFiles.UpdateNewer => Strings.Get("transfer", "update_newer_effect"),
        ExistingFiles.UpdateChanged => Strings.Get("transfer", "update_changed_effect"),
        ExistingFiles.KeepBoth => Strings.Get("transfer", "keep_both_effect"),
        ExistingFiles.Skip => Strings.Get("transfer", "skip_effect"),
        _ => Strings.Get("transfer", "ask_effect")
    };

    /// <summary>The rule, and the filter after it, such as "Replace older files · only *.jpg".</summary>
    internal static string Rule(ExistingFiles rule, string? filter) => filter is null ? Rule(rule)
        : OperationText.Join(Rule(rule), Strings.Format("transfer", "only", filter));

    /// <summary>The files that are replaced, such as "82 older files, 6 newer stay". A Move leaves the files that stay to
    /// <see cref="NotMoved"/>, so no fact stands twice.</summary>
    /// <param name="cost">Null while it is not known.</param>
    internal static string Replaces(FileOperationKind kind, TransferCost? cost)
    {
        if (cost is null)
            return OperationText.None;
        var stays = kind == FileOperationKind.Move ? null : Stays(cost.Kept);
        var text = cost.Rule switch
        {
            ExistingFiles.UpdateNewer => Older(cost, stays),
            ExistingFiles.UpdateChanged => Changed(cost),
            ExistingFiles.KeepBoth => cost.Kept.All.Exact == 0 ? Nothing(cost) : Strings.Get("transfer", "numbered"),
            ExistingFiles.Skip => stays is null ? Nothing(cost) : NothingBut(cost.Kept.All, stays),
            _ => Asks(cost)
        };
        return kind == FileOperationKind.Mirror ? OperationText.Join(text, Strings.Get("transfer", "asks_before_delete")) : text;
    }

    /// <summary>Whether files are replaced that were changed after those that replace them.</summary>
    internal static bool ReplacesNewer([NotNullWhen(true)] TransferCost? cost) => cost?.Replaced.Newer.Least > 0;

    /// <summary>The files that a Move leaves at the source.</summary>
    internal static string NotMoved(TransferCost? cost)
    {
        if (cost is null)
            return OperationText.None;
        var kept = cost.LeftBehind;
        if (kept.Exact == 0)
            return Strings.Get("transfer", "nothing");
        if (cost.Rule == ExistingFiles.Ask)
            return Strings.Get("transfer", "depends");
        if (kept.Least == 0)
            return Strings.Get("transfer", "there_unknown");
        return Counted(kept, kept.Least == cost.Kept.Newer.Least
            ? Strings.FormatCount("transfer", "newer_not_moved", kept.Least)
            : Strings.FormatCount("transfer", "files_not_moved", kept.Least));
    }

    /// <summary>What the drive loses, such as "23.4 GiB, 2% of D:".</summary>
    internal static string Uses(TransferCost? cost)
    {
        if (cost is not { Uses: var uses })
            return OperationText.None;
        if (uses.Most <= 0)
            return Strings.Get("transfer", "nothing");
        var isLeast = uses.Least > 0;
        if (!isLeast && uses.Most is null)
            return Strings.Get("transfer", "unknown");

        var bytes = isLeast ? uses.Least : uses.Most!.Value;
        var amount = ByteSize.Format(bytes);
        if (uses.Exact is null)
            amount = isLeast ? Strings.Format("transfer", "at_least", amount) : Strings.Format("transfer", "up_to", amount);
        if (isLeast && Excess(uses, cost.Drive) is { } excess)
            return Strings.Format("transfer", "too_much", amount, excess);
        if (cost.Drive is not { Size: { } size and > 0 } drive)
            return amount;
        var share = bytes / (double)size;
        return Strings.Format("transfer", "of_drive", amount,
            share < 0.01 ? Strings.Get("transfer", "under_one_percent") : OperationText.Percent(share), drive.Name);
    }

    /// <summary>The bytes of an entry, such as "≥ 6.2 GiB" for a folder that is not counted whole.</summary>
    internal static string Size(KnownAmount size) => size.Exact is { } exact ? ByteSize.Format(exact)
        : size.Least > 0 ? Strings.Format("transfer", "size_least", ByteSize.Format(size.Least)) : OperationText.None;

    /// <summary>What has the entry's name at the destination, such as "A folder, 12 older files"; empty for nothing.</summary>
    internal static string Existing(EntryCost entry, ExistingFiles rule)
    {
        if (entry.IsNumbered && rule != ExistingFiles.Skip)
            return Strings.Get("transfer", "gets_number");
        var files = entry.Replaces(rule) + entry.Keeps(rule);
        switch (entry.Existing)
        {
            case ExistingKind.None:
                return string.Empty;
            case ExistingKind.Link:
                return Strings.Get("transfer", "link_there");
            case ExistingKind.File:
                return files.Older.Exact == 1 ? Strings.Get("transfer", "older_there")
                    : files.Newer.Exact == 1 ? Strings.Get("transfer", "newer_there")
                    : files.Same.Exact == 1 ? Strings.Get("transfer", "same_there")
                    : files.Resized.Exact == 1 ? Strings.Get("transfer", "resized_there")
                    : Strings.Get("transfer", "file_there");
            case ExistingKind.Folder:
                List<string> parts = [];
                if (files.Older.Least != 0)
                    parts.Add(Strings.FormatCount("transfer", "older_files", files.Older.Least));
                if (files.Newer.Least != 0)
                    parts.Add(Strings.FormatCount("transfer", "newer_files", files.Newer.Least));
                if (files.Resized.Least != 0)
                    parts.Add(Strings.FormatCount("transfer", "resized_files", files.Resized.Least));
                if (parts.Count == 0 && files.Same.Least != 0)
                    parts.Add(Strings.FormatCount("transfer", "same_files", files.Same.Least));
                var isKnown = files.All.Exact is not null;
                return parts.Count == 0
                    ? isKnown ? Strings.Get("transfer", "folder_there") : Strings.Get("transfer", "folder_unknown")
                    : isKnown ? And(Strings.Get("transfer", "folder_there"), parts.Aggregate(And))
                    : Strings.Format("transfer", "folder_at_least", parts.Aggregate(And));
            default:
                return Strings.Get("transfer", "unknown");
        }
    }

    /// <summary>Why an entry cannot go.</summary>
    internal static string Reason(NoFit reason, EntryCost entry, ExistingFiles rule, TransferDrive? drive) => reason switch
    {
        NoFit.InsideItself => Strings.Get("transfer", "inside_itself"),
        NoFit.DifferentKind => entry.Entry.IsDirectory ? Strings.Get("transfer", "file_has_name") : Strings.Get("transfer", "folder_has_name"),
        NoFit.FileTooLarge when drive?.LargestFile is { } largest => Strings.Format("transfer", "too_large", ByteSize.Format(largest)),
        NoFit.NoSpace when Excess(entry.Uses(rule), drive) is { } excess => Strings.Format("transfer", "no_room", excess),
        // It fits alone, and the entries before it took the room.
        NoFit.NoSpace => Strings.Get("transfer", "no_room_together"),
        _ => Strings.Get("outcomes", "file_too_large")
    };

    private static string Older(TransferCost cost, string? stays)
    {
        var older = cost.Replaced.Older;
        if (older.Exact == 0)
            return stays is null ? Nothing(cost) : NothingBut(cost.Kept.All, stays);
        if (older.Least == 0)
            return Strings.Get("transfer", "older_unknown");
        var text = Strings.FormatCount("transfer", "older_files", older.Least);
        return Counted(older, stays is null ? text : And(text, stays));
    }

    private static string Changed(TransferCost cost)
    {
        var changed = cost.Replaced.All;
        if (changed.Exact == 0)
            return Nothing(cost);
        if (changed.Least == 0)
            return Strings.Get("transfer", "changed_unknown");
        var text = Strings.FormatCount("transfer", "changed_files", changed.Least);
        return Counted(changed, ReplacesNewer(cost)
            ? And(text, Strings.FormatCount("transfer", "newer", cost.Replaced.Newer.Least)) : text);
    }

    private static string Asks(TransferCost cost)
    {
        var files = cost.Kept.All;
        return files.Exact == 0 ? Nothing(cost)
            : files.Least == 0 ? Strings.Get("transfer", "asks_unknown")
            : files.Exact is null ? Strings.FormatCount("transfer", "asks_least", files.Least)
            : Strings.FormatCount("transfer", "asks", files.Least);
    }

    /// <returns>Null when no file is known to stay. A file that is the same already is no news.</returns>
    private static string? Stays(ExistingCounts kept)
    {
        var (newer, others) = (kept.Newer.Least, kept.Older.Least + kept.Resized.Least);
        return (newer, others) switch
        {
            (0, 0) => null,
            (_, 0) => Strings.FormatCount("transfer", "newer_stay", newer),
            _ => Strings.FormatCount("transfer", "files_stay", newer + others)
        };
    }

    private static string NothingBut(KnownAmount kept, string stays)
    {
        var nothing = Strings.Get("transfer", "nothing");
        return kept.Exact is null ? OperationText.Join(nothing, Counted(kept, stays)) : And(nothing, stays);
    }

    private static string Nothing(TransferCost cost) =>
        cost.GivesNumbers ? Strings.Get("transfer", "numbered") : Strings.Get("transfer", "nothing");

    private static string Counted(KnownAmount number, string text) =>
        number.Exact is null ? Strings.Format("transfer", "at_least", text) : text;

    private static string And(string first, string second) => Strings.Format("transfer", "list", first, second);

    /// <returns>How much of what is certainly written the drive has no room for; null when it has room or its room is not known.</returns>
    private static string? Excess(KnownAmount uses, TransferDrive? drive) =>
        drive?.Room is { } room && uses.Least > 0 && (ulong)uses.Least > room ? ByteSize.Format((ulong)uses.Least - room) : null;
}
