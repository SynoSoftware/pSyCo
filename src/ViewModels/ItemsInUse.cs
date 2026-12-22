using System.Collections.Immutable;
using Syno.Files;

namespace Syno.SyCo.ViewModels;

/// <summary>Items that an ended Delete or Move left behind, or that Unlock was asked about, with the programs that use them.</summary>
internal sealed class ItemsInUse
{
    private readonly HashSet<int> _held;

    /// <param name="asked">The items to look for. Each hold of <paramref name="holders"/> names its item by its place here.</param>
    /// <param name="holders">Null until the search has answered.</param>
    internal ItemsInUse(ImmutableArray<BlockedEntry> asked, HolderReport? holders = null)
    {
        Asked = asked;
        Holders = holders;
        _held = holders is null ? [] : [.. holders.Holders.SelectMany(static holder => holder.Holds).Select(static hold => hold.Item)];
        Entries = [.. asked.Where((entry, item) => entry.IsInUse || _held.Contains(item))];
    }

    internal ImmutableArray<BlockedEntry> Asked { get; }
    internal HolderReport? Holders { get; }

    /// <summary>The items known to be in use. Windows denies access for missing rights too, so an item that was only denied
    /// belongs here once a program that uses it is found.</summary>
    internal ImmutableArray<BlockedEntry> Entries { get; }

    /// <summary>Whether the items can be freed without a choice: every program only reads them or stands in their folder, so it
    /// keeps running and loses nothing.</summary>
    internal bool IsDirect => Holders is { IndexFailure: null } report && (report.IsComplete || !report.Holders.IsEmpty) &&
        report.Holders.All(static holder => holder is { CanUnlock: true, NeedsAdministrator: false } &&
            !holder.Holds.Any(static hold => hold.MayWrite));

    /// <summary>The programs in the status line, such as "PowerShell 7 and Adobe Acrobat" or "5 programs"; null while none is known.</summary>
    internal string? Users => Holders?.Holders.Select(static holder => holder.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray() switch
    {
        null or [] => null,
        [var name] => name,
        [var first, var second] => Strings.Format("unlock", "programs_two", first, second),
        var names => Strings.Format("unlock", "programs", names.Length)
    };

    /// <summary>The items in use that nothing holds any more once the programs that <paramref name="isReleased"/> names let go.</summary>
    internal ImmutableArray<BlockedEntry> FreedBy(Func<Holder, bool> isReleased)
    {
        if (Holders is null)
            return [];
        var kept = ReadHeld(isReleased);
        return [.. Asked.Where((entry, item) => !kept.Contains(item) && (entry.IsInUse || _held.Contains(item)))];
    }

    /// <summary>How many items stay held once the programs that <paramref name="isReleased"/> names let go. Unlike
    /// <see cref="FreedBy"/> it reads only what the programs hold, not every item.</summary>
    internal int CountHeld(Func<Holder, bool> isReleased) => ReadHeld(isReleased).Count;

    private HashSet<int> ReadHeld(Func<Holder, bool> isReleased) => Holders is not { } report ? []
        : report.Holders.Where(holder => !isReleased(holder)).SelectMany(static holder => holder.Holds)
            .Select(static hold => hold.Item).ToHashSet();
}
