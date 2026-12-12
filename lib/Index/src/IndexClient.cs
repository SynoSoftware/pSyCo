using System.Text;
using System.Text.Json;

namespace Syno.Index;

public sealed partial class IndexClient
{
    public const ushort ProtocolVersion = 22;
    public const int FolderSizeNameLimit = 200;
    private const int FileHintLimit = 8;
    private static readonly byte[] Hello = JsonSerializer.SerializeToUtf8Bytes(new
    {
        t = "Hello",
        proto_min = ProtocolVersion,
        proto_max = ProtocolVersion,
        client = "pSyCo"
    });
    private static readonly byte[] Status = """{"t":"Status","links_held":null}"""u8.ToArray();
    private static readonly byte[] StatusWithLinks = """{"t":"Status","links_held":0}"""u8.ToArray();
    private static readonly UTF8Encoding PathEncoding = new(false, throwOnInvalidBytes: true);
    private static readonly long MaxFileTime = DateTime.MaxValue.ToFileTimeUtc();
    private readonly Func<CancellationToken, Task<Stream>> _open;

    public IndexClient() : this(cancellationToken => IndexPipe.OpenAsync(IndexPipe.Name, cancellationToken)) { }

    internal IndexClient(Func<CancellationToken, Task<Stream>> open) => _open = open;

    public Task<IndexOutcome<IndexStatus>> ReadStatusAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
        Task.Run(() => RequestAsync(ReceiveStatusAsync, timeout, cancellationToken), cancellationToken);

    public Task<IndexOutcome<bool>> CheckCoverageAsync(string folder, bool descendants, TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadChildrenAsync(folder, timeout, async (frames, greeting, path, token) =>
        {
            var status = await ReceiveStatusAsync(frames, greeting, StatusWithLinks, token).ConfigureAwait(false);
            return BrowseCoverage.Includes(status, path, descendants);
        }, cancellationToken), cancellationToken);

    /// <param name="writes">Also asks for each entry's writes of the last hour, so the reply holds the files written in
    /// that hour too, and only those, because a folder of a million files would otherwise send every one.</param>
    public Task<IndexOutcome<IndexedFolderSizes>> ReadFolderSizesAsync(
        string folder, TimeSpan timeout, CancellationToken cancellationToken = default, IReadOnlyList<string>? names = null,
        bool writes = false) =>
        Task.Run(() => ReadChildrenAsync(folder, timeout,
            (frames, _, path, token) => ReadSizesAsync(frames, path, names, writes, token), cancellationToken), cancellationToken);

    public Task<IndexOutcome<IReadOnlyList<IndexedEntry>>> ReadFolderAsync(
        string folder, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadChildrenAsync(folder, timeout, ReadFolderAsync, cancellationToken), cancellationToken);

    public Task<IndexOutcome<IndexedTreeTotals>> ReadTreeTotalsAsync(
        string parent, IReadOnlyList<string> names, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadChildrenAsync(parent, timeout,
            (frames, greeting, path, token) => ReadTreeTotalsAsync(frames, greeting, path, names, token),
            cancellationToken), cancellationToken);

    public Task<IndexOutcome<IReadOnlyList<IndexedEntry>>> ReadFileHintsAsync(
        string folder, ulong minimumBytes, TimeSpan timeout, CancellationToken cancellationToken) =>
        Task.Run(() => ReadChildrenAsync(folder, timeout,
            (frames, greeting, path, token) => ReadFileHintsAsync(frames, greeting, path, minimumBytes, token),
            cancellationToken), cancellationToken);

    private Task<IndexOutcome<T>> ReadChildrenAsync<T>(
        string folder, TimeSpan timeout, Func<Frames, Greeting, string, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(folder))
            throw new ArgumentException("An index folder request requires an absolute path.", nameof(folder));

        try
        {
            folder = NormalizeFolder(folder);
        }
        catch (Exception error) when (error is ArgumentException or IOException)
        {
            return Task.FromResult<IndexOutcome<T>>(new IndexOutcome<T>.Failed(
                new(IndexFailureKind.Refused, "The index protocol cannot represent this folder path.")));
        }

        return RequestAsync((frames, greeting, token) => read(frames, greeting, folder, token), timeout, cancellationToken);
    }

    private static string NormalizeFolder(string folder)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        _ = PathEncoding.GetByteCount(path);
        return path;
    }

    private static async Task<IndexedTreeTotals> ReadTreeTotalsAsync(
        Frames frames, Greeting greeting, string parent, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var status = await ReceiveStatusAsync(frames, greeting, StatusWithLinks, cancellationToken).ConfigureAwait(false);
        if (names.Any(name => !BrowseCoverage.Includes(status, Path.Join(parent, name), descendants: true)))
            throw new IndexRequestException(IndexFailureKind.Refused, "The index cannot establish coverage of every requested tree.");

        var sizes = await ReadSizesAsync(frames, parent, names, writes: false, cancellationToken).ConfigureAwait(false);
        if (!sizes.IsComplete || sizes.MetadataPending)
            throw new IndexRequestException(IndexFailureKind.Refused, "The index returned incomplete folder totals.");

        var remaining = new HashSet<string>(names, StringComparer.Ordinal);
        ulong items = 0;
        ulong bytes = 0;
        foreach (var entry in sizes.Entries)
        {
            if (!remaining.Remove(entry.Name))
                continue;
            if (entry is not { Bytes: { } size, Files: { } files, Folders: { } folders })
                throw new IndexRequestException(IndexFailureKind.Refused, "A requested folder has no size or counts.");
            if (ulong.MaxValue - bytes < size)
                throw new InvalidDataException("The combined folder sizes exceed the range of the index total.");
            items += (ulong)files + folders;
            bytes += size;
        }

        if (remaining.Count != 0)
            throw new IndexRequestException(IndexFailureKind.Refused, "The index did not return every requested folder.");
        return new IndexedTreeTotals(items, bytes);
    }

    private static Task<IndexStatus> ReceiveStatusAsync(Frames frames, Greeting greeting, CancellationToken cancellationToken) =>
        ReceiveStatusAsync(frames, greeting, Status, cancellationToken);

    private static async Task<IndexStatus> ReceiveStatusAsync(
        Frames frames, Greeting greeting, byte[] request, CancellationToken cancellationToken)
    {
        await frames.SendAsync(request, cancellationToken).ConfigureAwait(false);
        using var reply = await frames.ReceiveControlAsync(cancellationToken).ConfigureAwait(false);
        return ControlReplies.ReadStatus(reply.RootElement, greeting);
    }

    /// <param name="written">With <paramref name="foldersOnly"/>, also finds the files written in the last hour.</param>
    private static byte[] FolderSearch(string folder, bool foldersOnly, string[] wants, IReadOnlyList<string>? names = null,
        bool written = false)
    {
        List<QueryTerm[]> clauses = [[new(new QueryTest.Text(QueryField.Parent, folder))]];
        QueryTerm folders = new(new QueryTest.Kind(EntryKind.Folder));
        if (foldersOnly && written)
            clauses.Add([folders, new(new QueryTest.Numbers(QueryField.Writes, new(1, ulong.MaxValue)))]);
        else if (foldersOnly)
            clauses.Add([folders]);
        if (names is not null)
        {
            if (names.Count is 0 or > FolderSizeNameLimit)
                throw new ArgumentOutOfRangeException(nameof(names));
            var terms = names.Where(CanEncodeName)
                .Select(name => new QueryTerm(new QueryTest.Text(QueryField.NameWildcard, name))).ToArray();
            if (terms.Length == 0)
                throw new IndexRequestException(IndexFailureKind.Refused, "The index cannot represent the requested entry names.");
            clauses.Add(terms);
        }

        return SearchMessage(new SearchQuery(folder, !foldersOnly, [.. clauses]), new
        {
            Rows = new
            {
                sort = new { key = "Name", dir = "Asc" },
                offset = 0,
                limit = names is null ? ResultPages<IndexedEntry>.Limit : 4096,
                wants
            }
        });
    }

    private static bool CanEncodeName(string name)
    {
        if (name.Length == 0 || name.AsSpan().IndexOfAny('*', '?') >= 0)
            return false;
        try
        {
            _ = PathEncoding.GetByteCount(name);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static async Task<IndexedFolderSizes> ReadSizesAsync(
        Frames frames, string folder, IReadOnlyList<string>? names, bool writes, CancellationToken cancellationToken)
    {
        var fields = ResultPages<IndexedFolderSize>.Size | ResultPages<IndexedFolderSize>.Counts;
        using var pages = new ResultPages<IndexedFolderSize>(null,
            (byte)(writes ? fields | ResultPages<IndexedFolderSize>.Writes : fields),
            entry => entry.IsDirectory || writes ? new(entry.Name, entry.Bytes, entry.Files, entry.Folders, entry.Writes)
                : throw new InvalidDataException("The index returned a file in a folder-size reply."));
        var request = FolderSearch(folder, foldersOnly: true, writes ? ["Size", "Counts", "Writes"] : ["Size", "Counts"], names,
            written: writes);
        await ReadPagesAsync(frames, request, pages, cancellationToken).ConfigureAwait(false);
        return new IndexedFolderSizes(pages.Entries, pages.Total, pages.IsComplete, pages.HasPendingMetadata);
    }

    private static async Task<IReadOnlyList<IndexedEntry>> ReadFolderAsync(
        Frames frames, Greeting greeting, string folder, CancellationToken cancellationToken)
    {
        var status = await ReceiveStatusAsync(frames, greeting, StatusWithLinks, cancellationToken).ConfigureAwait(false);
        if (!BrowseCoverage.Includes(status, folder))
            throw new IndexRequestException(IndexFailureKind.Refused, "The index cannot establish coverage of this folder.");

        using var pages = new ResultPages<IndexedEntry>(folder,
            ResultPages<IndexedEntry>.Size | ResultPages<IndexedEntry>.Modified | ResultPages<IndexedEntry>.Attributes,
            ReadEntry, requestIdentity: true);
        await ReadPagesAsync(frames, FolderSearch(folder, foldersOnly: false, ["Size", "DateModified", "Attributes", "Identity"]),
            pages, cancellationToken).ConfigureAwait(false);
        if (!pages.IsComplete)
            throw new IndexRequestException(IndexFailureKind.Refused, "The index returned an incomplete folder listing.");
        return pages.Entries;
    }

    private static IndexedEntry ReadEntry(ResultPages<IndexedEntry>.Entry entry)
    {
        if (entry.Attributes is not uint attributes ||
            (((FileAttributes)attributes).HasFlag(FileAttributes.Directory) != entry.IsDirectory) ||
            (!entry.IsDirectory && entry.Bytes is > long.MaxValue) ||
            (entry.FileTime.HasValue && (entry.FileTime.Value < 0 || entry.FileTime.Value > MaxFileTime)))
            throw new InvalidDataException("The index returned invalid folder metadata.");

        return new IndexedEntry(entry.Name, (FileAttributes)attributes,
            entry.IsDirectory || entry.Bytes is null ? null : (long)entry.Bytes.Value,
            entry.FileTime is long time ? new DateTimeOffset(DateTime.FromFileTimeUtc(time)) : null, entry.Identity);
    }

    private static async Task<IReadOnlyList<IndexedEntry>> ReadFileHintsAsync(Frames frames, Greeting greeting,
        string folder, ulong minimumBytes, CancellationToken cancellationToken)
    {
        var status = await ReceiveStatusAsync(frames, greeting, StatusWithLinks, cancellationToken).ConfigureAwait(false);
        if (!BrowseCoverage.Includes(status, folder))
            throw new IndexRequestException(IndexFailureKind.Refused, "The index cannot establish coverage of this folder.");

        QueryTerm[][] clauses =
        [
            [new(new QueryTest.Text(QueryField.Parent, folder))],
            [new(new QueryTest.Kind(EntryKind.File))],
            [new(new QueryTest.Numbers(QueryField.Size, new(minimumBytes, ulong.MaxValue)))]
        ];
        var request = SearchMessage(new SearchQuery(folder, matchCase: true, clauses), new
        {
            Rows = new
            {
                sort = new { key = "Size", dir = "Desc" },
                offset = 0,
                limit = FileHintLimit,
                wants = new[] { "Size", "Attributes", "Identity" }
            }
        });
        using var pages = new ResultPages<IndexedEntry>(folder, ResultPages<IndexedEntry>.Size | ResultPages<IndexedEntry>.Attributes,
            ReadEntry, requestIdentity: true) { RowLimit = FileHintLimit };
        await ReadPagesAsync(frames, request, pages, cancellationToken).ConfigureAwait(false);
        if (pages.HasIncompleteCoverage)
            throw new IndexRequestException(IndexFailureKind.Refused, "The index returned incomplete folder coverage.");
        return pages.Entries.Where(entry => entry.Identity is not null && entry.Size is long bytes && bytes >= 0 &&
            (ulong)bytes >= minimumBytes && (entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0).ToArray();
    }

    private static async Task ReadPagesAsync<T>(
        Frames frames, byte[] request, ResultPages<T> pages, CancellationToken cancellationToken)
    {
        await frames.SendAsync(request, cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var payload = await frames.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (payload[0] == 0)
            {
                using var control = JsonDocument.Parse(payload.AsMemory(1));
                ControlReplies.RequireSearchType(control.RootElement, "Results");
            }
            if (!pages.ReadPage(payload))
                return;
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private async Task<IndexOutcome<T>> RequestAsync<T>(
        Func<Frames, Greeting, CancellationToken, Task<T>> request, TimeSpan timeout, CancellationToken cancellationToken,
        bool connectDeadlineOnly = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await using var pipe = await _open(deadline.Token).ConfigureAwait(false);
            var frames = new Frames(pipe);
            await frames.SendAsync(Hello, deadline.Token).ConfigureAwait(false);
            using var hello = await frames.ReceiveControlAsync(deadline.Token).ConfigureAwait(false);
            var greeting = ControlReplies.ReadGreeting(hello.RootElement, ProtocolVersion);
            if (connectDeadlineOnly)
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            var value = await request(frames, greeting, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return new IndexOutcome<T>.Available(value);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return new IndexOutcome<T>.Failed(new(IndexFailureKind.TimedOut, "The index did not reply before the deadline."));
        }
        catch (IndexRequestException error)
        {
            return new IndexOutcome<T>.Failed(new(error.Kind, error.Message));
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or EndOfStreamException
            or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            return new IndexOutcome<T>.Failed(new(IndexFailureKind.InvalidReply, error.Message));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return new IndexOutcome<T>.Failed(new(IndexFailureKind.Unavailable, error.Message));
        }
    }
}
