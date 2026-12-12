namespace Syno.Files;

public enum ListingCompleteness
{
    Complete,
    Incomplete,
    Unavailable
}

public enum ListingSource
{
    Filesystem,
    Index,
    Archive
}

public readonly record struct FolderPage(
    int Offset, int Total, ReadOnlyMemory<FolderRow> Rows, ListingCompleteness Completeness);

public readonly record struct FolderRow(FolderEntry Entry, bool IsGone);
public readonly record struct FolderChange(Exception? WatchFailure);
internal sealed record FolderContents(List<FolderEntry> Entries, ListingSource Source, Exception? Failure = null,
    FileIdentity? Identity = null)
{
    internal string? ResolvedPath { get; init; }
}

public sealed class FolderListing : IAsyncDisposable
{
    public const int PageLimit = 512;

    private List<FolderEntry>? _entries;
    private readonly FolderWatch _watch;
    private readonly FolderReference _reference;
    private readonly IDisposable? _kept;
    private ResolvedFolder? _resolved;

    /// <param name="kept">What the listing keeps until it is disposed, such as the copy of an archive inside another.</param>
    internal FolderListing(string folder, FolderContents contents, FolderWatch watch, IDisposable? kept = null)
    {
        _reference = new(folder, contents.Identity) { ResolvedPath = contents.ResolvedPath };
        _entries = contents.Entries;
        _watch = watch;
        _kept = kept;
        Source = contents.Source;
        Failure = contents.Failure;
        Completeness = Failure is null ? ListingCompleteness.Complete
            : contents.Entries.Count == 0 ? ListingCompleteness.Unavailable : ListingCompleteness.Incomplete;
    }

    /// <remarks>An indexed listing may publish its rows before its folder identity is available.</remarks>
    public FolderReference Reference => Volatile.Read(ref _entries) is null
        ? _reference : Volatile.Read(ref _resolved)?.Reference ?? _reference;
    public string Folder => _reference.Path;
    public ListingSource Source { get; }
    public Exception? Failure { get; }
    public ListingCompleteness Completeness { get; }

    internal void PublishReference(FolderReference reference) => Volatile.Write(ref _resolved, new ResolvedFolder(reference));

    /// <summary>Waits for the first notification that calls for a new listing.</summary>
    public Task<FolderChange> WaitForChangeAsync(CancellationToken cancellationToken = default) =>
        _watch.WaitForChangeAsync(cancellationToken);

    /// <summary>Requests a replacement for this snapshot after an edit or an explicit refresh.</summary>
    public void RequestRefresh() => _watch.ReportChange();

    /// <summary>Reads a bounded page at the captured positions, including rows observed to be gone.</summary>
    public FolderPage ReadPage(int offset, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, PageLimit);

        var entries = Volatile.Read(ref _entries) ?? throw new ObjectDisposedException(nameof(FolderListing));
        var length = Math.Min(limit, Math.Max(0, entries.Count - offset));
        if (length == 0)
            return new FolderPage(offset, entries.Count, ReadOnlyMemory<FolderRow>.Empty, Completeness);

        var page = _watch.ReadRows(entries, offset, length);
        return new FolderPage(offset, entries.Count, page, Completeness);
    }

    /// <summary>Captures a case-insensitive name lookup over this listing's sorted entries.</summary>
    /// <remarks>The lookup uses no filesystem calls and remains valid after the listing is released.</remarks>
    public Func<string, bool> CaptureNames()
    {
        var entries = Volatile.Read(ref _entries) ?? throw new ObjectDisposedException(nameof(FolderListing));
        var low = 0;
        var high = entries.Count;
        while (low < high)
        {
            var at = low + (high - low) / 2;
            if (entries[at].IsDirectory)
                low = at + 1;
            else
                high = at;
        }
        var files = low;
        return name => ContainsName(entries, name, 0, files) || ContainsName(entries, name, files, entries.Count);
    }

    private static bool ContainsName(List<FolderEntry> entries, string name, int low, int high)
    {
        while (low < high)
        {
            var at = low + (high - low) / 2;
            var comparison = StringComparer.OrdinalIgnoreCase.Compare(entries[at].Name, name);
            if (comparison == 0)
                return true;
            if (comparison < 0)
                low = at + 1;
            else
                high = at;
        }
        return false;
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _entries, null);
        _kept?.Dispose();
        return _watch.DisposeAsync();
    }

    private sealed record ResolvedFolder(FolderReference Reference);
}
