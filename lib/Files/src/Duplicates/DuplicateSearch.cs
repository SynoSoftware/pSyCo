using System.Collections.Immutable;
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

[SupportedOSPlatform("windows")]
internal sealed class DuplicateOperation(OperationQueue queue, FileSearch search)
{
    internal Operation<DuplicateProgress, DuplicateReport> Start(DuplicateSearch request, CancellationToken token,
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
