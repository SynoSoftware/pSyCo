using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Syno.Files;

/// <summary>What a file must share with another file, beyond the name, to be its copy.</summary>
public enum DuplicateContent
{
    /// <summary>Only the name counts.</summary>
    Ignored,
    SameSize,
    /// <summary>The same bytes, which also means the same size.</summary>
    SameContent
}

/// <summary>Find the files below <paramref name="Folders"/> that are copies of each other, as Total Commander's
/// Find duplicate files does.</summary>
/// <param name="Folders">Searched with their subfolders. A folder inside another one, or named twice, is searched once,
/// so a file never counts as its own copy.</param>
/// <param name="SameName">The copies have the same name, in any case.</param>
public sealed record DuplicateSearch(ImmutableArray<string> Folders, bool SameName, DuplicateContent Content);

/// <param name="Listed">Files listed below the folders so far; a search by size or content leaves out empty files.</param>
/// <param name="Candidates">Files that share their size, and name where it counts, with another file; only these are read.</param>
/// <param name="Compared">Candidates that are decided: grouped, found unique, or unreadable.</param>
/// <param name="Groups">Groups of copies found so far.</param>
public readonly record struct DuplicateProgress(int Listed, int Candidates, int Compared, long Bytes, int Groups);

/// <param name="Size">Null where the index has not yet read the size; only a search by name alone keeps such a file.</param>
public sealed record DuplicateFile(string Path, long? Size, DateTimeOffset? Modified, FileAttributes Attributes);

/// <summary>Two or more files that are copies of each other, in path order.</summary>
public sealed record DuplicateGroup(ImmutableArray<DuplicateFile> Files);

public sealed record DuplicateUnread(string Path, int HResult);

/// <summary>Where the list of files came from, from the most to the least complete.</summary>
public enum DuplicateListing
{
    Index,
    Disk,
    /// <summary>The index answered but does not prove that it holds every file of the folders.</summary>
    PartialIndex
}

/// <param name="Unread">Candidates that could not be read; the groups leave them out.</param>
/// <param name="HardLinks">Names left out because they are another name of a file already listed.</param>
/// <param name="UnknownSizes">Files left out because the index has not yet read their size.</param>
/// <param name="FolderFailure">The first folder that could not be listed; its files are missing.</param>
/// <param name="Stopped">The search stopped; the groups are those it had confirmed.</param>
public sealed record DuplicateReport(ImmutableArray<DuplicateGroup> Groups, ImmutableArray<DuplicateUnread> Unread,
    int HardLinks, int UnknownSizes, DuplicateListing Listing, FolderReadFailure? FolderFailure, bool Stopped);

/// <summary>A running duplicate search, which gives each group as soon as it is confirmed, so a list can show the groups
/// while the search still reads.</summary>
public sealed class DuplicateFinding : Operation<DuplicateProgress, DuplicateReport>
{
    private readonly Lock _groupsGate = new();
    private readonly List<DuplicateGroup> _groups = [];

    internal DuplicateFinding(Func<DuplicateFinding, CancellationToken, Task<DuplicateReport>> run,
        CancellationToken cancellationToken, CancellationToken laneToken)
        : base((operation, stop) => run((DuplicateFinding)operation, stop), cancellationToken, laneToken)
    {
    }

    /// <returns>The groups confirmed after the first <paramref name="start"/>, in the order they were confirmed. A
    /// confirmed group is never withdrawn or changed, so a reader that counts what it read gets each group once. The
    /// report's <see cref="DuplicateReport.Groups"/> holds the same groups in another order.</returns>
    public ImmutableArray<DuplicateGroup> ReadGroups(int start)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        lock (_groupsGate)
            return start >= _groups.Count ? [] : ImmutableArray.Create(CollectionsMarshal.AsSpan(_groups)[start..]);
    }

    /// <remarks>Call before the progress counts the group, so a reader woken by that count finds it.</remarks>
    internal void Confirm(DuplicateGroup group)
    {
        lock (_groupsGate)
            _groups.Add(group);
    }
}

[SupportedOSPlatform("windows")]
internal sealed class DuplicateOperation(OperationQueue queue, FileSearch search)
{
    internal DuplicateFinding Start(DuplicateSearch request, CancellationToken token,
        CancellationToken laneToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Folders.IsDefaultOrEmpty)
            throw new ArgumentException("A duplicate search needs a folder.", nameof(request));
        if (!request.SameName && request.Content == DuplicateContent.Ignored)
            throw new ArgumentException("A duplicate search needs the same name, size or content.", nameof(request));
        var roots = DuplicateRun.Roots(request.Folders);
        return new((operation, stop) => new DuplicateRun(roots, request, operation).RunAsync(queue, search, stop), token, laneToken);
    }
}
