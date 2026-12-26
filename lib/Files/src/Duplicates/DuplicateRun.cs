using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Syno.Index;

namespace Syno.Files;

/// <summary>One duplicate search: lists the folders, groups the files by name and size, then confirms the content of
/// the candidates, cheapest read first.</summary>
/// <remarks>
/// Only files that share their size with another file can be copies, so only those are read. The first and the last
/// 64 KB of each split most false groups with one small read, and a file of at most 128 KB is read whole there. Only
/// the files whose samples still match are hashed whole. Each device gets one reader inside the operation's turn, so
/// two disks read at the same time and one disk never serves two readers.
/// </remarks>
internal sealed class DuplicateRun(ImmutableArray<string> roots, DuplicateSearch request, DuplicateFinding operation)
{
    private const string FilesQuery = "file:";
    private const int SampleLength = 64 * 1024;
    private const int BufferLength = 1024 * 1024;
    private readonly Lock _gate = new();
    private readonly List<Listed> _listed = [];
    private readonly ImmutableArray<DuplicateUnread>.Builder _unread = ImmutableArray.CreateBuilder<DuplicateUnread>();
    private readonly List<Bucket> _hashing = [];
    private int _hardLinks;
    private int _unknownSizes;
    private DuplicateListing _listing;
    private FolderReadFailure? _folderFailure;

    /// <summary>The searched folders as full paths, without one that lies inside another.</summary>
    internal static ImmutableArray<string> Roots(ImmutableArray<string> folders)
    {
        List<string> roots = [];
        foreach (var folder in folders.Select(static folder => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)))
            .OrderBy(static folder => folder.Length))
        {
            if (!roots.Any(root => SourceFolder.IsAtOrBelow(root, folder)))
                roots.Add(folder);
        }
        return [.. roots];
    }

    internal async Task<DuplicateReport> RunAsync(OperationQueue queue, FileSearch search, CancellationToken stop)
    {
        var stopped = false;
        try
        {
            for (var root = 0; root < roots.Length; root++)
                await ListAsync(search, root, stop).ConfigureAwait(false);
            var buckets = SplitByKey(stop);
            if (request.Content == DuplicateContent.SameContent)
            {
                await CompareAsync(queue, buckets, stop).ConfigureAwait(false);
            }
            else
            {
                operation.Update(buckets.Sum(static bucket => bucket.Length),
                    static (progress, count) => progress with { Candidates = count });
                // Every group is known at once here, so they are confirmed in the report's order.
                List<DuplicateGroup> groups = [.. buckets.Select(GroupOf)];
                groups.Sort(ReportOrder);
                lock (_gate)
                {
                    foreach (var group in groups)
                        AddGroup(group);
                }
            }
        }
        catch (OperationCanceledException)
        {
            stopped = true;
        }
        return Report(stopped);
    }

    /// <summary>Lists the files below one folder from the index where it proves that it holds them all, else from the disk.</summary>
    private async Task ListAsync(FileSearch search, int root, CancellationToken stop)
    {
        var folder = roots[root];
        var start = _listed.Count;
        var unknownSizes = _unknownSizes;
        var opening = await search.OpenAsync(SearchQuery.Parse(FilesQuery, new QueryOptions(Scope: folder)), default,
            cancellationToken: stop).ConfigureAwait(false);
        while (true)
        {
            switch (opening)
            {
                case SearchOpening.Filesystem disk:
                    // An index that stops answering part way is replaced by the disk, which lists the folder again.
                    _listed.RemoveRange(start, _listed.Count - start);
                    _unknownSizes = unknownSizes;
                    await WalkAsync(disk, root, stop).ConfigureAwait(false);
                    return;
                case SearchOpening.Indexed indexed:
                    if (await ReadIndexAsync(search, indexed, root, stop).ConfigureAwait(false) is not { } next)
                        return;
                    opening = next;
                    break;
                default:
                    var unavailable = (SearchOpening.Unavailable)opening;
                    _folderFailure ??= unavailable.Fallback is SearchFallback.Unreadable unreadable ? unreadable.Failure
                        : new FolderReadFailure(folder, new IOException(unavailable.Index.Message));
                    if (_listed.Count > start)
                        Note(DuplicateListing.PartialIndex);
                    return;
            }
        }
    }

    /// <summary>Reads the index's answer window by window.</summary>
    /// <returns>The answer to go on with when the index no longer answers from its snapshot; null when the read ended.</returns>
    private async Task<SearchOpening?> ReadIndexAsync(FileSearch search, SearchOpening.Indexed opening, int root,
        CancellationToken stop)
    {
        var current = opening;
        var complete = opening is { Fallback: null, CoverageFailure: null } && Covers(opening.Page);
        while (true)
        {
            var page = current.Page;
            Add(page.Rows, root);
            var next = page.Offset + (ulong)page.Rows.Count;
            if (page.Rows.Count == 0 || next >= page.Total)
            {
                Note(complete ? DuplicateListing.Index : DuplicateListing.PartialIndex);
                return null;
            }
            var read = await search.ReadAsync(current, new SearchRange((uint)next, SearchRange.Limit), cancellationToken: stop)
                .ConfigureAwait(false);
            if (read is not SearchOpening.Indexed indexed)
                return read;
            // A new snapshot can order the matches differently, so a window may skip some.
            complete &= indexed.Page.Snapshot == page.Snapshot && Covers(indexed.Page);
            current = indexed;
        }
    }

    private static bool Covers(SearchPage page) =>
        page is { IndexReady: true, HasIncompleteCoverage: false, SkippedParts.Count: 0 };

    private async Task WalkAsync(SearchOpening.Filesystem disk, int root, CancellationToken stop)
    {
        await using var walk = disk.Search;
        var page = disk.Page;
        while (true)
        {
            Add(page.Rows, root);
            _folderFailure ??= page.FirstFailure;
            if (!page.HasMore)
                break;
            page = await walk.ReadNextAsync(stop).ConfigureAwait(false);
        }
        Note(DuplicateListing.Disk);
    }

    private void Note(DuplicateListing listing)
    {
        if (listing > _listing)
            _listing = listing;
    }

    private void Add(IReadOnlyList<SearchRow> rows, int root)
    {
        foreach (var row in rows)
        {
            if (row.IsDirectory || row.Path is not { } path)
                continue;
            long? size = row.Bytes is { } bytes ? (long)bytes : null;
            if (request.Content != DuplicateContent.Ignored)
            {
                if (size is null)
                {
                    _unknownSizes++;
                    continue;
                }
                // Every empty file equals every other, and deleting one frees nothing.
                if (size == 0)
                    continue;
            }
            _listed.Add(new(path, size, row.Modified, row.Attributes ?? FileAttributes.Normal,
                row.Identity is { } identity ? new FileIdentity(identity.Volume, identity.FileId) : null, root));
        }
        operation.Update(_listed.Count, static (progress, listed) => progress with { Listed = listed });
    }

    /// <returns>The files that share the name and size the search asks for, each set in path order, with the other
    /// names of one file left out.</returns>
    private List<Listed[]> SplitByKey(CancellationToken stop)
    {
        var files = CollectionsMarshal.AsSpan(_listed);
        files.Sort(Order);
        List<Listed[]> buckets = [];
        HashSet<FileIdentity> seen = [];
        List<Listed> members = [];
        for (var start = 0; start < files.Length;)
        {
            stop.ThrowIfCancellationRequested();
            var end = start + 1;
            while (end < files.Length && SameKey(files[start], files[end]))
                end++;
            if (end - start > 1)
            {
                seen.Clear();
                members.Clear();
                for (var index = start; index < end; index++)
                {
                    var file = files[index];
                    // A window of a changed index snapshot can name a file twice.
                    if (index > start && string.Equals(files[index - 1].Path, file.Path, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (file.Identity is { } identity && !seen.Add(identity))
                    {
                        _hardLinks++;
                        continue;
                    }
                    members.Add(file);
                }
                if (members.Count > 1)
                    buckets.Add([.. members]);
            }
            start = end;
        }
        _listed.Clear();
        _listed.TrimExcess();
        return buckets;
    }

    private int Order(Listed a, Listed b)
    {
        var order = request.SameName
            ? Path.GetFileName(a.Path.AsSpan()).CompareTo(Path.GetFileName(b.Path.AsSpan()), StringComparison.OrdinalIgnoreCase) : 0;
        if (order == 0 && request.Content != DuplicateContent.Ignored)
            order = Nullable.Compare(a.Size, b.Size);
        return order != 0 ? order : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
    }

    private bool SameKey(in Listed a, in Listed b) =>
        (!request.SameName || Path.GetFileName(a.Path.AsSpan()).Equals(Path.GetFileName(b.Path.AsSpan()), StringComparison.OrdinalIgnoreCase)) &&
        (request.Content == DuplicateContent.Ignored || a.Size == b.Size);

    /// <summary>Reads the candidates in the Transfers lane on their devices: first the samples of all, then the whole
    /// content of those whose samples match.</summary>
    private async Task CompareAsync(OperationQueue queue, List<Listed[]> buckets, CancellationToken stop)
    {
        var candidates = buckets.Sum(static bucket => bucket.Length);
        operation.Update(candidates, static (progress, count) => progress with { Candidates = count });
        if (candidates == 0)
            return;

        Dictionary<string, Lane> lanes = new(StringComparer.Ordinal);
        var used = new UsedFiles();
        var rootLanes = new (Lane? Lane, int Failure)?[roots.Length];
        foreach (var files in buckets)
        {
            var bucket = new Bucket(isHashed: false);
            foreach (var file in files)
                bucket.Members.Add(new Candidate(file, bucket));
            bucket.Pending = bucket.Members.Count;
            foreach (var candidate in bucket.Members)
            {
                var (lane, failure) = rootLanes[candidate.File.Root] ??= LaneOf(candidate.File.Root, lanes, used);
                if (lane is null)
                {
                    candidate.Failure = failure;
                    Decide(candidate);
                    continue;
                }
                candidate.Lane = lane;
                lane.Files.Add(candidate);
            }
        }
        if (lanes.Count == 0)
            return;

        var id = queue.Enqueue(OperationLane.Transfers, lanes.Values.SelectMany(static lane => lane.Devices), operation.Id, used);
        await queue.RunAsync(id, (work, turnStop) => ReadAsync(work, [.. lanes.Values], turnStop), stop).ConfigureAwait(false);
    }

    /// <summary>The reader of the devices that hold <paramref name="root"/>; a folder on the same disks shares it.</summary>
    private (Lane? Lane, int Failure) LaneOf(int root, Dictionary<string, Lane> lanes, UsedFiles used)
    {
        var opened = EntryHandle.OpenParent(roots[root]);
        if (opened is EntryOpen.Failed failed)
            return (null, unchecked((int)0x80070000 | failed.WindowsError));
        OperationVolume? volume;
        using (var handle = ((EntryOpen.Opened)opened).Entry)
        {
            volume = OperationVolume.Read(handle);
            used.Read(UsedFiles.PathOf(handle, roots[root]));
        }
        if (volume is null)
            return (null, unchecked((int)0x80070002));
        var key = string.Join('|', volume.Devices.Select(static device => device.Value).Order(StringComparer.Ordinal));
        if (!lanes.TryGetValue(key, out var lane))
            lanes.Add(key, lane = new Lane(volume.Devices));
        return (lane, 0);
    }

    private async Task<bool> ReadAsync(OperationWork work, Lane[] lanes, CancellationToken stop)
    {
        await Task.WhenAll(lanes.Select(lane => Task.Run(() => ReadLaneAsync(work, lane, whole: false, stop), stop)))
            .ConfigureAwait(false);
        foreach (var lane in lanes)
            lane.Files.Clear();
        foreach (var bucket in _hashing)
        {
            foreach (var candidate in bucket.Members)
                candidate.Lane!.Files.Add(candidate);
        }
        await Task.WhenAll(lanes.Select(lane => Task.Run(() => ReadLaneAsync(work, lane, whole: true, stop), stop)))
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>Reads one device's candidates in path order, which keeps the reads of one folder together.</summary>
    private async Task ReadLaneAsync(OperationWork work, Lane lane, bool whole, CancellationToken stop)
    {
        var buffer = GC.AllocateUninitializedArray<byte>(BufferLength);
        lane.Files.Sort(static (a, b) => string.Compare(a.File.Path, b.File.Path, StringComparison.OrdinalIgnoreCase));
        foreach (var candidate in lane.Files)
        {
            // The turn pauses here, and yields to a copy that the person moves ahead of it.
            if (!await work.Queue.EnterWorkAsync(work.Turn, stop).ConfigureAwait(false))
                throw new OperationCanceledException(stop);
            try
            {
                if (whole)
                    candidate.Key = Hash(candidate.File.Path, buffer, stop);
                else
                    (candidate.Key, candidate.IsWhole) = Sample(candidate.File.Path, buffer);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                candidate.Failure = error.HResult;
            }
            finally
            {
                work.Queue.LeaveWork(work.Turn);
            }
            Decide(candidate);
        }
    }

    /// <returns>A hash of the length, the first 64 KB and the last 64 KB; true when that covers the whole file.</returns>
    private (string Key, bool IsWhole) Sample(string path, byte[] buffer)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = RandomAccess.GetLength(file);
        using var hasher = ChecksumKind.Sha256.CreateHasher();
        Span<byte> size = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(size, length);
        hasher.Append(size);
        var isWhole = length <= 2 * SampleLength;
        if (isWhole)
        {
            Append(hasher, file, 0, (int)length, buffer);
        }
        else
        {
            Append(hasher, file, 0, SampleLength, buffer);
            Append(hasher, file, length - SampleLength, SampleLength, buffer);
        }
        return (Convert.ToHexString(hasher.Finish()), isWhole);
    }

    private void Append(ChecksumHasher hasher, SafeFileHandle file, long offset, int count, byte[] buffer)
    {
        var filled = 0;
        while (filled < count)
        {
            var read = RandomAccess.Read(file, buffer.AsSpan(filled, count - filled), offset + filled);
            if (read == 0)
                break;
            filled += read;
        }
        hasher.Append(buffer.AsSpan(0, filled));
        PublishBytes(filled);
    }

    private string Hash(string path, byte[] buffer, CancellationToken stop)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            FileOptions.SequentialScan);
        using var hasher = ChecksumKind.Sha256.CreateHasher();
        long offset = 0;
        int read;
        while ((read = RandomAccess.Read(file, buffer, offset)) > 0)
        {
            stop.ThrowIfCancellationRequested();
            hasher.Append(buffer.AsSpan(0, read));
            offset += read;
            PublishBytes(read);
        }
        return Convert.ToHexString(hasher.Finish());
    }

    private void PublishBytes(int bytes) =>
        operation.Update(bytes, static (progress, read) => progress with { Bytes = progress.Bytes + read });

    /// <summary>Records one candidate's outcome; the last outcome of a set splits it by content.</summary>
    private void Decide(Candidate candidate)
    {
        lock (_gate)
        {
            if (candidate.Failure is { } error)
            {
                _unread.Add(new(candidate.File.Path, error));
                Count(compared: 1);
            }
            if (--candidate.Bucket.Pending == 0)
                Settle(candidate.Bucket);
        }
    }

    private void Settle(Bucket bucket)
    {
        foreach (var same in bucket.Members.Where(static member => member.Failure is null)
            .GroupBy(static member => member.Key!, StringComparer.Ordinal))
        {
            Candidate[] copies = [.. same];
            if (copies.Length == 1)
            {
                Count(compared: 1);
            }
            else if (bucket.IsHashed || copies[0].IsWhole)
            {
                AddGroup(GroupOf([.. copies.Select(static copy => copy.File)]));
            }
            else
            {
                var next = new Bucket(isHashed: true) { Pending = copies.Length };
                foreach (var copy in copies)
                {
                    copy.Bucket = next;
                    copy.Key = null;
                    next.Members.Add(copy);
                }
                _hashing.Add(next);
            }
        }
    }

    private static DuplicateGroup GroupOf(Listed[] files) =>
        new([.. files.Select(static file => new DuplicateFile(file.Path, file.Size, file.Modified, file.Attributes))]);

    private void AddGroup(DuplicateGroup group)
    {
        operation.Confirm(group);
        operation.Update(group.Files.Length, static (progress, count) => progress with
        {
            Compared = progress.Compared + count,
            Groups = progress.Groups + 1
        });
    }

    private void Count(int compared) =>
        operation.Update(compared, static (progress, count) => progress with { Compared = progress.Compared + count });

    private DuplicateReport Report(bool stopped)
    {
        lock (_gate)
        {
            List<DuplicateGroup> groups = [.. operation.ReadGroups(0)];
            groups.Sort(ReportOrder);
            return new([.. groups], _unread.ToImmutable(), _hardLinks, _unknownSizes, _listing, _folderFailure, stopped);
        }
    }

    /// <summary>Groups by name in name order when the name counts, else the largest files first, where the most space is.</summary>
    private int ReportOrder(DuplicateGroup a, DuplicateGroup b)
    {
        var first = a.Files[0];
        var other = b.Files[0];
        var order = request.SameName
            ? Path.GetFileName(first.Path.AsSpan()).CompareTo(Path.GetFileName(other.Path.AsSpan()), StringComparison.OrdinalIgnoreCase)
            : Nullable.Compare(other.Size, first.Size);
        return order != 0 ? order : string.Compare(first.Path, other.Path, StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct Listed(string Path, long? Size, DateTimeOffset? Modified, FileAttributes Attributes,
        FileIdentity? Identity, int Root);

    /// <summary>Candidates that are copies as far as the reads so far show, and how many still wait for their read.</summary>
    private sealed class Bucket(bool isHashed)
    {
        internal bool IsHashed { get; } = isHashed;
        internal List<Candidate> Members { get; } = [];
        internal int Pending { get; set; }
    }

    private sealed class Candidate(Listed file, Bucket bucket)
    {
        internal Listed File { get; } = file;
        internal Bucket Bucket { get; set; } = bucket;
        internal Lane? Lane { get; set; }
        internal string? Key { get; set; }
        internal bool IsWhole { get; set; }
        internal int? Failure { get; set; }
    }

    private sealed class Lane(ImmutableArray<DeviceId> devices)
    {
        internal ImmutableArray<DeviceId> Devices { get; } = devices;
        internal List<Candidate> Files { get; } = [];
    }
}
