using System.Globalization;
using System.Text.Json;

namespace Syno.Index;

public sealed partial class IndexClient
{
    private static readonly (SearchFields Field, byte Bit, string Name)[] Metadata =
    [
        (SearchFields.Size, ResultPages<SearchRow>.Size, nameof(SearchFields.Size)),
        (SearchFields.DateModified, ResultPages<SearchRow>.Modified, nameof(SearchFields.DateModified)),
        (SearchFields.Attributes, ResultPages<SearchRow>.Attributes, nameof(SearchFields.Attributes)),
        (SearchFields.DateCreated, ResultPages<SearchRow>.Created, nameof(SearchFields.DateCreated)),
        (SearchFields.Counts, ResultPages<SearchRow>.Counts, nameof(SearchFields.Counts)),
        (SearchFields.Writes, ResultPages<SearchRow>.Writes, nameof(SearchFields.Writes))
    ];

    public Task<IndexOutcome<SearchPage>> SearchAsync(
        SearchRequest request, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Range.Count > SearchRange.Limit)
            throw new ArgumentOutOfRangeException(nameof(request));
        return Task.Run(() => RequestAsync(
            (frames, greeting, token) => ReadSearchAsync(frames, greeting, request, token), timeout, cancellationToken),
            cancellationToken);
    }

    private static async Task<SearchPage> ReadSearchAsync(
        Frames frames, Greeting greeting, SearchRequest request, CancellationToken token)
    {
        if (request is not SearchRequest.Find)
        {
            var status = await ReceiveStatusAsync(frames, greeting, token).ConfigureAwait(false);
            if (status.Visibility != IndexVisibility.Filtered)
            {
                if (request is SearchRequest.Capture capture)
                    request = new SearchRequest.Find(capture.Query, capture.Range, capture.Order) { Fields = request.Fields };
                else
                    throw new IndexRequestException(IndexFailureKind.Refused,
                        "Result snapshots require the index to use the caller's Windows permissions.");
            }
        }

        var expectsSnapshot = request is SearchRequest.Capture or SearchRequest.Sort or SearchRequest.Update;
        var checkMatches = request is SearchRequest.Read { CheckMatches: true };
        var (wants, fields) = SelectFields(request.Fields, identity: true, checkMatches);
        using var pages = new ResultPages<SearchRow>(null, fields, ReadSearchRow, requestIdentity: true, includePaths: true)
        {
            AllowGone = request is not SearchRequest.Find,
            CheckMatches = checkMatches,
            RowLimit = (int)request.Range.Count
        };
        var reply = await ReceiveSearchAsync(frames, greeting, SearchMessage(request, wants), pages, expectsSnapshot,
            (request as SearchRequest.Read)?.Snapshot, consume: null, token).ConfigureAwait(false);
        if (reply.Snapshot.HasValue)
        {
            var remaining = pages.Total - Math.Min(pages.Total, request.Range.Offset);
            if (pages.RowsRead != Math.Min(remaining, request.Range.Count))
                throw new InvalidDataException("The index did not return every slot in the requested snapshot range.");
        }
        var coverage = reply.Coverage;
        return new SearchPage(request.Range.Offset, pages.Total, pages.Entries, reply.Snapshot, coverage.IndexReady,
            coverage.HasIncompleteCoverage, coverage.HasPendingMetadata, pages.MatchesChanged,
            coverage.SkippedParts, coverage.ExcludedScopes, coverage.MissingScopes) { HasPartialWrites = coverage.HasPartialWrites };
    }

    /// <summary>Reads a single search with no row limit. Returning false from the consumer closes the reply.</summary>
    /// <remarks>Rows are borrowed until the consumer completes. A final coverage report includes every page read.</remarks>
    public Task<IndexOutcome<SearchStream>> StreamSearchAsync(SearchQuery query, SearchSort ordering, SearchFields fields,
        Func<SearchChunk, CancellationToken, ValueTask<bool>> consume, TimeSpan connectTimeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(consume);
        return Task.Run(() => RequestAsync(async (frames, greeting, token) =>
        {
            var (wants, binaryFields) = SelectFields(fields);
            using var pages = new ResultPages<SearchRow>(null, binaryFields, ReadSearchRow, includePaths: true, streaming: true);
            var message = SearchMessage(query, new { Rows = SearchRows(0, null, ordering, wants) });
            var reply = await ReceiveSearchAsync(frames, greeting, message, pages, expectsSnapshot: false,
                snapshot: null, consume, token).ConfigureAwait(false);
            if (reply.Ended && pages.RowsRead != pages.Total)
                throw new InvalidDataException("The index ended an unlimited search before sending every reported row.");
            return new SearchStream(pages.Total, reply.Coverage, reply.Ended);
        }, connectTimeout, cancellationToken, connectDeadlineOnly: true), cancellationToken);
    }

    private static async Task<(SearchSnapshot? Snapshot, SearchCoverage Coverage, bool Ended)> ReceiveSearchAsync(
        Frames frames, Greeting greeting, byte[] message, ResultPages<SearchRow> pages, bool expectsSnapshot,
        SearchSnapshot? snapshot, Func<SearchChunk, CancellationToken, ValueTask<bool>>? consume, CancellationToken token)
    {
        IReadOnlyList<string>? skipped = null, excluded = null, missing = null;

        await frames.SendAsync(message, token).ConfigureAwait(false);
        while (true)
        {
            var payload = consume is null ? await frames.ReceiveAsync(token).ConfigureAwait(false)
                : await ReceiveExportFrameAsync(frames, token).ConfigureAwait(false);
            if (payload[0] == 0)
            {
                using var document = JsonDocument.Parse(payload.AsMemory(1));
                var reply = document.RootElement;
                switch (ControlReplies.ReadString(reply, "t"))
                {
                    case "Skipped" when skipped is null:
                        skipped = ReadNotices(reply, "parts");
                        break;
                    case "FoldersLeftOut" when excluded is null:
                        excluded = ReadNotices(reply, "not_indexed");
                        missing = ReadNotices(reply, "not_in_index");
                        break;
                    default:
                        ControlReplies.RequireType(reply, expectsSnapshot && snapshot is null ? "ResultSnapshot" : "Results",
                            IndexFailureKind.Refused);
                        if (!expectsSnapshot || snapshot is not null)
                            throw new InvalidDataException("The index returned an unexpected search reply.");
                        snapshot = ReadSnapshot(reply);
                        break;
                }
            }
            else
            {
                if (expectsSnapshot && snapshot is null)
                    throw new InvalidDataException("The index omitted the new result snapshot.");
                var more = pages.ReadPage(payload);
                if (consume is not null)
                {
                    var accepted = await consume(new(pages.Entries, Coverage()), token).ConfigureAwait(false);
                    pages.ClearRows();
                    if (!accepted)
                        return (snapshot, Coverage(), false);
                }
                if (!more)
                    return (snapshot, Coverage(), true);
            }
            token.ThrowIfCancellationRequested();
        }

        SearchCoverage Coverage() => new(greeting.Ready,
            pages.HasIncompleteCoverage || excluded is { Count: > 0 } || missing is { Count: > 0 },
            pages.HasPendingMetadata, pages.HasPartialWrites, skipped ?? [], excluded ?? [], missing ?? []);
    }

    private static async ValueTask<byte[]> ReceiveExportFrameAsync(Frames frames, CancellationToken token)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(TimeSpan.FromMinutes(2));
        try { return await frames.ReceiveAsync(idle.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IndexRequestException(IndexFailureKind.TimedOut, "The index stopped sending search results.");
        }
    }

    private static byte[] SearchMessage(SearchRequest request, IReadOnlyList<string> wants)
    {
        var range = request.Range;
        return request switch
        {
            SearchRequest.Find find => SearchMessage(find.Query, new { Rows = SearchRows(range.Offset, range.Count, find.Order, wants) }),
            SearchRequest.Capture capture => SearchMessage(capture.Query, new
            {
                ResultSnapshot = new { rows = SearchRows(range.Offset, range.Count, capture.Order, wants), replaces = SnapshotId(capture.Replaces) }
            }),
            SearchRequest.Update update => SearchMessage(update.Query, new
            {
                ResultSnapshot = new { rows = SearchRows(range.Offset, range.Count, update.Order, wants), replaces = SnapshotId(update.Snapshot), update = true }
            }),
            SearchRequest.Read read => JsonSerializer.SerializeToUtf8Bytes(new
            {
                t = "ResultSnapshotRows",
                id = SnapshotId(read.Snapshot),
                offset = range.Offset,
                limit = range.Count,
                wants
            }),
            SearchRequest.Sort sort => JsonSerializer.SerializeToUtf8Bytes(new
            {
                t = "SortResultSnapshot", id = SnapshotId(sort.Snapshot), rows = SearchRows(range.Offset, range.Count, sort.Order, wants)
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        };
    }

    private static object SearchRows(uint offset, uint? limit, SearchSort order, IReadOnlyList<string> wants)
    {
        var key = Enum.GetName(order.Key) ?? throw new ArgumentOutOfRangeException(nameof(order));
        return new { sort = new { key, dir = order.Descending ? "Desc" : "Asc" },
            offset, limit, wants };
    }

    private static (IReadOnlyList<string> Wants, byte Fields) SelectFields(SearchFields fields, bool identity = false, bool checkMatches = false)
    {
        byte bits = 0;
        List<string> wants = [];
        foreach (var (field, bit, name) in Metadata)
        {
            if ((field & fields) == 0)
                continue;
            wants.Add(name);
            bits |= bit;
        }
        if (identity)
            wants.Add("Identity");
        if (checkMatches)
            wants.Add("Changed");
        return (wants, bits);
    }

    internal static byte[] SearchMessage(SearchQuery query, object returns)
    {
        ArgumentNullException.ThrowIfNull(query);
        var message = JsonSerializer.SerializeToUtf8Bytes(new
        {
            t = "Search",
            scope = query.Scope,
            my_permissions = true,
            query = new
            {
                match_case = query.MatchCase,
                clauses = query.Clauses.Select(clause => new
                {
                    terms = clause.Select(term => new { negated = term.Negated, test = WireTest(term.Test) }).ToArray()
                }).ToArray()
            },
            returns
        });
        if (message.Length > Frames.MaxRequestLength)
            throw new IndexRequestException(IndexFailureKind.Refused, "The search request exceeds the protocol limit.");
        return message;
    }

    private static Dictionary<string, object> WireTest(QueryTest test) => new()
    {
        [test.Field.ToString()] = test switch
        {
            QueryTest.Text text => text.Value,
            QueryTest.Kind kind => kind.Value.ToString(),
            QueryTest.Extensions ext => ext.Values,
            QueryTest.Numbers { Field: QueryField.Repeats or QueryField.Writes or QueryField.Written } wrapped =>
                new { range = WireRange(wrapped.Range) },
            QueryTest.Numbers number => WireRange(number.Range),
            QueryTest.RelativeRange relative => new { kind = relative.RequiredKind?.ToString(), range = WireRange(relative.Range) },
            QueryTest.Missing missing => missing.Metadata.ToString(),
            QueryTest.Attributes attributes => (uint)attributes.Value,
            QueryTest.Ordered ordered => new { terms = ordered.Words, term_match = ordered.Match.ToString(), match_path = ordered.MatchPath },
            QueryTest.Cased cased => new { match_case = cased.MatchCase, test = WireTest(cased.Test) },
            QueryTest.Length length => new { target = length.FullPath ? "FullPath" : "Name", range = WireRange(length.Range) },
            QueryTest.Related related => new
            {
                relation = related.Relation.ToString(), kind = related.RequiredKind?.ToString(), text = related.Value
            },
            QueryTest.Dates { Field: QueryField.ChildDateModified } child => new
            {
                kind = child.RequiredKind?.ToString(), range = new { min = child.Range.Min, max = child.Range.Max }
            },
            QueryTest.Dates dates => new { min = dates.Range.Min, max = dates.Range.Max },
            _ => throw new InvalidOperationException("The index cannot serialize this query test.")
        }
    };

    private static object WireRange(QueryRange range) => new { min = range.Min, max = range.Max };

    private static SearchSnapshot ReadSnapshot(JsonElement reply)
    {
        var id = ControlReplies.ReadString(reply, "id");
        _ = reply.GetProperty("total").GetUInt64();
        if (id.Length != 32 || !UInt128.TryParse(id, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
            throw new InvalidDataException("The index returned an invalid result snapshot ID.");
        return new SearchSnapshot(value);
    }

    private static string? SnapshotId(SearchSnapshot? snapshot) =>
        snapshot?.Id.ToString("x32", CultureInfo.InvariantCulture);

    private static IReadOnlyList<string> ReadNotices(JsonElement reply, string name) =>
        ControlReplies.ReadArray(reply.GetProperty(name), item =>
            item.GetString() ?? throw new InvalidDataException("The index returned an empty search notice."));

    private static SearchRow ReadSearchRow(ResultPages<SearchRow>.Entry entry)
    {
        var row = new SearchRow(entry.Path, entry.IsDirectory, entry.Bytes, ReadDate(entry.FileTime),
            (FileAttributes?)entry.Attributes, entry.Identity);
        if (entry.Created is not null || entry.Files is not null || entry.Folders is not null || entry.Writes is not null)
            row = row with { Details = new(ReadDate(entry.Created), entry.Files, entry.Folders, entry.Writes) };
        return row;
    }

    private static DateTimeOffset? ReadDate(long? fileTime) => fileTime switch
    {
        null => null,
        < 0 => throw new InvalidDataException("The index returned an invalid result timestamp."),
        long time when time <= MaxFileTime => new DateTimeOffset(DateTime.FromFileTimeUtc(time)),
        _ => throw new InvalidDataException("The index returned an invalid result timestamp.")
    };
}
