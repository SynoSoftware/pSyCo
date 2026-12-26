using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Syno.Files;
using Syno.Index;

CheckQueries();
CheckWholeNameRegex();
CheckSearchRegexTranslation();
CheckExportFormats();
CheckExportFolderTable();
await CheckFolderSizesAsync();
await CheckVisibleSizesAsync();
await CheckWrittenSizesAsync();
await CheckTreeTotalsAsync();
await CheckFileHintsAsync();
await CheckFolderListingAsync();
await CheckSearchAsync();
await CheckSearchSnapshotsAsync();
await CheckSearchFailuresAsync();
await CheckStatusAsync();
await CheckHoldersAsync();
await CheckComparisonAsync();
await CheckDrivesAsync();
await CheckRejectedReplyAsync(IndexFailureKind.Incompatible, """{"t":"Hello","proto":21,"server":"fixture","ready":true}"""u8.ToArray());
await CheckRejectedReplyAsync(IndexFailureKind.Incompatible, """{"t":"Error","code":"Unsupported","message":"Protocol mismatch"}"""u8.ToArray());
await CheckRejectedReplyAsync(IndexFailureKind.InvalidReply, null);
await CheckSkippedScopeAsync();
await CheckFilesystemFallbackAsync();
if (OperatingSystem.IsWindows())
{
    await CheckTransferWhileIndexWaitsAsync();
    await CheckTransferFactsAsync();
    await CheckScopedSearchAsync();
    await CheckSearchNavigationAsync();
    await CheckSearchExportAsync();
}
Console.WriteLine("Index checks passed.");

static void CheckQueries()
{
    static string Wire(SearchQuery query)
    {
        using var message = JsonDocument.Parse(IndexClient.SearchMessage(query, "Totals"));
        return message.RootElement.GetProperty("query").GetRawText();
    }

    static void Matches(string input, string expected, QueryOptions? options = null)
    {
        using var actual = JsonDocument.Parse(Wire(SearchQuery.Parse(input, options)));
        using var fixture = JsonDocument.Parse(expected);
        Require(JsonElement.DeepEquals(actual.RootElement, fixture.RootElement),
            $"Query '{input}' compiled to {actual.RootElement}.");
    }

    Matches("""Report "quarterly review" case:0""", """
        {"match_case":false,"clauses":[{"terms":[{"negated":false,"test":{"Ordered":{
          "terms":["Report","quarterly review"],"term_match":"Anywhere","match_path":false}}}]}]}
        """, new(MatchCase: true));
    Matches("!<a|b> <x|file:report>", """
        {"match_case":false,"clauses":[
          {"terms":[{"negated":true,"test":{"Name":"a"}}]},
          {"terms":[{"negated":true,"test":{"Name":"b"}}]},
          {"terms":[{"negated":false,"test":{"Name":"x"}},{"negated":false,"test":{"Kind":"File"}}]},
          {"terms":[{"negated":false,"test":{"Name":"x"}},{"negated":false,"test":{"Name":"report"}}]}
        ]}
        """);
    Matches("ext:cs size:1 file: a ext:*.txt size:2 folder:", """
        {"match_case":false,"clauses":[
          {"terms":[{"negated":false,"test":{"Name":"a"}}]},
          {"terms":[{"negated":false,"test":{"Kind":"Folder"}}]},
          {"terms":[{"negated":false,"test":{"Size":{"min":2,"max":2}}}]},
          {"terms":[{"negated":false,"test":{"Extension":["txt"]}}]}
        ]}
        """);
    Matches("metric:size:<2kb attrib:hs child-folder-count:>=4", """
        {"match_case":false,"clauses":[
          {"terms":[{"negated":false,"test":{"Attributes":6}}]},
          {"terms":[{"negated":false,"test":{"ChildCount":{"kind":"Folder","range":{"min":4,"max":18446744073709551615}}}}]},
          {"terms":[{"negated":false,"test":{"Size":{"min":0,"max":1999}}}]}
        ]}
        """);
    Matches("size:<1kb|2kb>", """
        {"match_case":false,"clauses":[{"terms":[
          {"negated":false,"test":{"Size":{"min":1024,"max":1024}}},
          {"negated":false,"test":{"Size":{"min":2048,"max":2048}}}
        ]}]}
        """);
    Matches(@"?case: prefix:a no-case:B nowildcards:a*b regex:\.pdf$|\.txt$", """
        {"match_case":false,"clauses":[
          {"terms":[{"negated":false,"test":{"Cased":{"match_case":true,"test":{"NameWordStart":"a"}}}}]},
          {"terms":[{"negated":false,"test":{"Cased":{"match_case":false,"test":{"Name":"B"}}}}]},
          {"terms":[{"negated":false,"test":{"Cased":{"match_case":true,"test":{"Name":"a*b"}}}}]},
          {"terms":[{"negated":false,"test":{"Cased":{"match_case":true,"test":{"NameRegex":"\\.pdf$|\\.txt$"}}}}]}
        ]}
        """);
    Matches(@"path:*/docs/*.md ww:quarterly", """
        {"match_case":false,"clauses":[
          {"terms":[{"negated":false,"test":{"PathWildcard":"*\\docs\\*.md"}}]},
          {"terms":[{"negated":false,"test":{"NameWholeWord":"quarterly"}}]}
        ]}
        """);
    Matches("dm:today", """
        {"match_case":false,"clauses":[{"terms":[{"negated":false,"test":{"DateModified":{
          "min":134116992000000000,"max":134117855999999999}}}]}]}
        """, new(Start: new DateTimeOffset(2026, 1, 1, 14, 30, 0, TimeSpan.Zero), TimeZone: TimeZoneInfo.Utc));

    foreach (var text in new[] { "a|", "a!b", "a|path:", "<>", "size:overlarge", "unknownfunction:", "attrib:?", "wfn:size:1",
        new string('<', 33) + "a" + new string('>', 33), string.Join('|', Enumerable.Repeat("<a b>", 9)) })
    {
        try
        {
            _ = SearchQuery.Parse(text, new(OrderedTerms: false));
            throw new InvalidOperationException($"Expected a syntax error for '{text}'.");
        }
        catch (QuerySyntaxException error)
        {
            Require(error.Column > 0, $"A query error needs a column for '{text}'.");
        }
    }
}

static void CheckWholeNameRegex()
{
    (string Pattern, bool EndsInComment, QueryField Field)[] cases =
    [
        (@"report\.txt|readme\.txt", false, QueryField.NameRegex),
        (@"Report 2026\.txt", false, QueryField.NameRegex),
        (@"(?x)report\.txt#comment", true, QueryField.NameRegex),
        (@"(?ix)(?-x:#file)[[\w]&&[^z]]#comment", true, QueryField.NameRegex),
        (@"(?x)[]a]\#\.txt", false, QueryField.NameRegex),
        (@"(?x)(?-x)report#txt", false, QueryField.NameRegex),
        (@"(?x:report\.txt)#literal", false, QueryField.NameRegex),
        ("(?x) report # comment with )\n \\.txt", false, QueryField.NameRegex),
        (@"(?x)C:\\work\\report\.txt#path", true, QueryField.PathRegex),
        (@"[#x]\\.txt", false, QueryField.PathRegex)
    ];
    foreach (var (pattern, endsInComment, field) in cases)
    {
        var query = SearchQuery.Parse("wfn:regex:\"" + pattern + "\"");
        var expected = @"\A(?:" + pattern + (endsInComment ? "\n" : "") + @")\z";
        Require(query.Clauses is [[{ Test: QueryTest.Text regex }]] && regex == new QueryTest.Text(field, expected),
            $"Whole-name regex '{pattern}' must retain its target and leave both anchors active.");
    }
}

// Multi-Rename runs Search's regex: syntax on .NET, so a pattern must mean the same or be refused.
static void CheckSearchRegexTranslation()
{
    (string Pattern, string Expected)[] translated =
    [
        (@"(\w+)-(?<day>\d+)", @"(\w+)-(?<day>\d+)"),
        (@"(?P<year>\d{4})-(?P<m>\d\d)", @"(?<year>\d{4})-(?<m>\d\d)"),
        (@"\x{e9}\u{1F600}\U0001F600", @"\u00E9(?:\uD83D\uDE00)(?:\uD83D\uDE00)"),
        (@"\pL\PN\p{^Uppercase_Letter}\p{gc=Nd}\p{gc!=Nd}", @"\p{L}\P{N}\P{Lu}\p{Nd}\P{Nd}"),
        (@"[[:alpha:][:digit:]_]", @"[A-Za-z0-9_]"),
        (@"[^[:space:]]", @"[^\t\n\v\f\r\x20]"),
        (@"[]a]", @"[\]a]"),
        (@"(?iR)a(?R)b(?u)c(?-i:d)", @"(?i)abc(?-i:d)"),
        ("(?x) [ a b ] # c", "(?x) [ab] # c"),
        (@"(?x:[ a ])[ b]", @"(?x:[a])[ b]")
    ];
    foreach (var (pattern, expected) in translated)
        Require(SearchRegex.Translate(pattern) is RegexTranslation.Ready { Pattern: var actual } && actual == expected,
            $"Regex '{pattern}' must translate to '{expected}'.");

    (string Pattern, int Offset)[] refused =
    [
        (@"\pL\p{Greek}", 3), (@"[[:^alpha:]]", 1), (@"[a-z&&[^aeiou]]", 4), (@"[a[bc]]", 2), (@"a\<b", 1),
        (@"\b{start}", 0), (@"(?U)a+", 2), (@"(?-u:\w)", 3), (@"\x{110000}", 0), (@"[\x{1F600}]", 1)
    ];
    foreach (var (pattern, offset) in refused)
        Require(SearchRegex.Translate(pattern) is RegexTranslation.Unsupported { Offset: var actual } && actual == offset,
            $"Regex '{pattern}' must be refused at {offset}, because .NET would read it differently.");
}

static void CheckExportFormats()
{
    var time = new DateTimeOffset(2026, 1, 1, 14, 30, 0, TimeSpan.Zero);
    var row = new SearchRow("C:\\docs\\quoted \"file\".txt", false, 12, time, FileAttributes.Archive, null)
    {
        Details = new(time, null, null, new SearchWrites(4, 300, true))
    };
    foreach (var format in Enum.GetValues<SearchExportFormat>())
    {
        using var bytes = new MemoryStream();
        using (var writer = new SearchExportWriter(bytes, format,
            [SearchExportColumn.Size, SearchExportColumn.DateModified, SearchExportColumn.Extension, SearchExportColumn.Written],
            TimeZoneInfo.Utc))
            writer.Write(row);
        var preamble = Encoding.UTF8.GetPreamble();
        var output = bytes.ToArray();
        Require(output.AsSpan().StartsWith(preamble), $"{format} must have the UTF-8 BOM.");
        var expected = format switch
        {
            SearchExportFormat.Csv =>
                "Size,Date Modified,Extension,Written,Written At Least,Filename\r\n" +
                "12,2026-01-01T14:30:00,\"txt\",300,1,\"C:\\docs\\quoted \"\"file\"\".txt\"\r\n",
            SearchExportFormat.Tsv =>
                "Size\tDate Modified\tExtension\tWritten\tWritten At Least\tFilename\r\n" +
                "12\t2026-01-01T14:30:00\ttxt\t300\t1\t\"C:\\docs\\quoted \"\"file\"\".txt\"\r\n",
            _ => "C:\\docs\\quoted \"file\".txt\r\n"
        };
        Require(Encoding.UTF8.GetString(output.AsSpan(preamble.Length)) == expected,
            $"{format} must preserve gozler's column order, quoting and line endings.");
    }
}

static void CheckExportFolderTable()
{
    using var folders = new ResultParents(streaming: true);
    var count = ResultParents.MemoryLimit + 5000;
    var volume = Guid.Parse("12345678-9012-3456-7890-123456789012");
    var name = new string(['A', '\ud800', 'B']);
    for (var at = 0; at < count; at++)
        folders.Add(new ResultParent((uint)at, name, volume));
    var spilled = folders[ResultParents.MemoryLimit];
    Require(spilled.Id == ResultParents.MemoryLimit && spilled.Name == name && spilled.Volume == volume,
        "Folders from older frames must retain exact Windows names and identity after spilling.");
}

static async Task CheckStatusAsync()
{
    var outcome = await ExchangeAsync((client, token) => client.ReadStatusAsync(TimeSpan.FromSeconds(5), token),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            using var request = JsonDocument.Parse(await frames.ReceiveAsync(token));
            Require(request.RootElement.GetProperty("t").GetString() == "Status", "Expected a status request.");
            await SendControlAsync(frames, """
                {"t":"Status","caller_sees":"Filtered","volumes":[
                  {"guid":"volume","mounts":["C:\\"],"phase":{"phase":"Live"},"metadata_pending":false,"unread_folders":0}
                ],"include":{"include_new_drives":false,"exclude_hidden":true,"exclude_system":false,"excluded_names":"","drives":[]}}
                """u8.ToArray(), token);
        });

    Require(outcome is IndexOutcome<IndexStatus>.Available
    {
        Value:
        {
            Server: "fixture", Ready: true, Visibility: IndexVisibility.Filtered, Volumes: [{ Phase: "Live" }],
            Inclusion: { IncludesNewDrives: false, ExcludesHidden: true }
        }
    }, "Expected the index readiness and caller visibility from the fixture.");
}

static async Task CheckSearchAsync()
{
    var request = new SearchRequest.Find(SearchQuery.Literal("alpha | beta", new(MatchPath: true, MatchCase: true)),
        new(0, 2), new(SearchSortKey.Size, Descending: true));
    var result = await ExchangeAsync((client, token) => client.SearchAsync(request, TimeSpan.FromSeconds(5), token),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            using var message = JsonDocument.Parse(await frames.ReceiveAsync(token));
            var body = message.RootElement;
            var query = body.GetProperty("query");
            var rows = body.GetProperty("returns").GetProperty("Rows");
            Require(body.GetProperty("t").GetString() == "Search" && body.GetProperty("my_permissions").GetBoolean() &&
                body.GetProperty("scope").ValueKind == JsonValueKind.Null && query.GetProperty("match_case").GetBoolean() &&
                query.GetProperty("clauses")[0].GetProperty("terms")[0].GetProperty("test").GetProperty("Path").GetString()
                    == "alpha | beta" &&
                rows.GetProperty("sort").GetProperty("key").GetString() == "Size" &&
                rows.GetProperty("sort").GetProperty("dir").GetString() == "Desc" &&
                rows.GetProperty("limit").GetUInt32() == 2 &&
                rows.GetProperty("wants").EnumerateArray().Select(value => value.GetString())
                    .SequenceEqual(["Size", "DateModified", "Attributes", "Identity"]),
                "An ordinary window must ask for basic metadata and identities only.");

            await SendControlAsync(frames, """{"t":"Skipped","parts":["example"]}"""u8.ToArray(), token);
            await SendControlAsync(frames, """
                {"t":"FoldersLeftOut","not_indexed":["D:\\"],"not_in_index":["C:\\Omitted"]}
                """u8.ToArray(), token);
            await frames.SendAsync(SearchResultFrame(SearchFixture.First), token);
            await frames.SendAsync(SearchResultFrame(SearchFixture.Second), token);
        });

    Require(result is IndexOutcome<SearchPage>.Available
    {
        Value:
        {
            Offset: 0, Total: 5_000_000, IndexReady: true, Snapshot: null, HasIncompleteCoverage: true,
            HasPendingMetadata: true, SkippedParts: ["example"], ExcludedScopes: [@"D:\"], MissingScopes: [@"C:\Omitted"],
            Rows: [{ Path: @"C:\alpha.txt", Bytes: 42 }, { Path: @"C:\Child\beta.txt", Bytes: null }]
        }
    }, "The search must retain usable rows, exact paths and partial-coverage notices in a bounded window.");
}

static async Task CheckSearchSnapshotsAsync()
{
    const string id = "00112233445566778899aabbccddeeff";
    const string replacementId = "ffeeddccbbaa99887766554433221100";
    var snapshot = new SearchSnapshot(UInt128.Parse(id, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
    var replacement = new SearchSnapshot(UInt128.Parse(replacementId, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
    var queried = SearchQuery.Parse("alpha", new(@"C:\Child", DirectChildren: true));
    SearchRequest[] requests =
    [
        new SearchRequest.Capture(queried, new(0, 1), Replaces: snapshot),
        new SearchRequest.Read(snapshot, new(77, 1), CheckMatches: true),
        new SearchRequest.Sort(snapshot, new(0, 1), new(SearchSortKey.Extension)),
        new SearchRequest.Update(queried, snapshot, new(0, 1), new(SearchSortKey.Extension))
    ];
    foreach (var request in requests)
    {
        var outcome = await ExchangeAsync((client, token) => client.SearchAsync(request, TimeSpan.FromSeconds(5), token),
            async (frames, token) =>
            {
                await GreetAsync(frames, token);
                await ReplySearchAccessAsync(frames, "Filtered", token);
                using var message = JsonDocument.Parse(await frames.ReceiveAsync(token));
                var body = message.RootElement;
                switch (request)
                {
                    case SearchRequest.Capture:
                        var capture = body.GetProperty("returns").GetProperty("ResultSnapshot");
                        Require(body.GetProperty("scope").GetString() == @"C:\Child" &&
                            body.GetProperty("my_permissions").GetBoolean() &&
                            body.GetProperty("query").GetProperty("clauses")[0].GetProperty("terms")[0]
                                .GetProperty("test").GetProperty("Parent").GetString() == @"C:\Child" &&
                            capture.GetProperty("replaces").GetString() == id && !capture.TryGetProperty("update", out _),
                            "Expected a scoped snapshot replacement.");
                        break;
                    case SearchRequest.Read:
                        Require(body.GetProperty("t").GetString() == "ResultSnapshotRows" && body.GetProperty("id").GetString() == id &&
                            body.GetProperty("offset").GetUInt32() == 77 &&
                            body.GetProperty("wants").EnumerateArray().Any(want => want.GetString() == "Changed"),
                            "Expected a bounded read of the existing order and its change flag.");
                        await frames.SendAsync(SearchResultFrame(SearchFixture.Gone), token);
                        return;
                    case SearchRequest.Sort:
                        Require(body.GetProperty("t").GetString() == "SortResultSnapshot" && body.GetProperty("id").GetString() == id &&
                            body.GetProperty("rows").GetProperty("sort").GetProperty("key").GetString() == "Extension",
                            "Expected a sort of the existing matches.");
                        break;
                    case SearchRequest.Update:
                        var update = body.GetProperty("returns").GetProperty("ResultSnapshot");
                        Require(body.GetProperty("t").GetString() == "Search" &&
                            body.GetProperty("my_permissions").GetBoolean() && update.GetProperty("replaces").GetString() == id &&
                            update.GetProperty("update").GetBoolean() &&
                            update.GetProperty("rows").GetProperty("sort").GetProperty("key").GetString() == "Extension",
                            "Expected an update of the retained query and order.");
                        break;
                }
                await SendControlAsync(frames,
                    Encoding.UTF8.GetBytes($$"""{"t":"ResultSnapshot","id":"{{replacementId}}","total":5000000}"""), token);
                await frames.SendAsync(SearchResultFrame(SearchFixture.Second, includeRoot: true), token);
            });
        Require(outcome is IndexOutcome<SearchPage>.Available { Value: { Snapshot: { } actual, Rows.Count: 1 } page } &&
            actual == (request is SearchRequest.Read ? snapshot : replacement) && page.Offset == request.Range.Offset &&
            (request is SearchRequest.Read
                ? page.MatchesChanged && page.Rows[0].IsGone
                : !page.MatchesChanged && page.Rows[0] is { Path: @"C:\Child\beta.txt", Identity: { } identity } &&
                    identity.FileId == 7),
            "Snapshot windows must preserve gone slots, match-change signals and the active handle.");
    }
}

static async Task CheckSearchFailuresAsync()
{
    var request = new SearchRequest.Read(new SearchSnapshot(1), new(100, 1));
    foreach (var visibility in new[] { "Filtered", "EveryFile" })
    {
        var result = await ExchangeAsync((client, token) => client.SearchAsync(request, TimeSpan.FromSeconds(5), token),
            async (frames, token) =>
            {
                await GreetAsync(frames, token);
                await ReplySearchAccessAsync(frames, visibility, token);
                if (visibility == "Filtered")
                {
                    using var message = JsonDocument.Parse(await frames.ReceiveAsync(token));
                    Require(message.RootElement.GetProperty("t").GetString() == "ResultSnapshotRows",
                        "Expected a snapshot read after confirming index access.");
                    await SendControlAsync(frames, """{"t":"Error","code":"ResultSnapshotGone","message":"expired"}"""u8.ToArray(), token);
                }
            });
        var expected = visibility == "Filtered" ? IndexFailureKind.SnapshotExpired : IndexFailureKind.Refused;
        Require(result is IndexOutcome<SearchPage>.Failed { Failure.Kind: var kind } && kind == expected,
            "The caller must be able to recover from an expired or refused snapshot.");
    }

    var find = new SearchRequest.Find(SearchQuery.Literal("alpha"), new(0, 1));
    var tooMany = await ExchangeAsync((client, token) => client.SearchAsync(find, TimeSpan.FromSeconds(5), token),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            _ = await frames.ReceiveAsync(token);
            await frames.SendAsync(SearchResultFrame(SearchFixture.First), token);
            await frames.SendAsync(SearchResultFrame(SearchFixture.Second), token);
        });
    Require(tooMany is IndexOutcome<SearchPage>.Failed { Failure.Kind: IndexFailureKind.InvalidReply },
        "A daemon reply cannot exceed the requested row window.");
}

static async Task CheckScopedSearchAsync()
{
    var root = Directory.CreateTempSubdirectory("syco-search");
    try
    {
        var scope = root.CreateSubdirectory("scope");
        var child = scope.CreateSubdirectory("child");
        await File.WriteAllTextAsync(Path.Join(scope.FullName, "Café report.txt"), "report");
        await File.WriteAllTextAsync(Path.Join(child.FullName, "Cafe report.txt"), "report");
        await File.WriteAllTextAsync(Path.Join(child.FullName, "Cafe report.md"), "report");
        await File.WriteAllTextAsync(Path.Join(root.FullName, "Cafe report outside.txt"), "report");

        var search = new FileSearch(index: null);
        var query = SearchQuery.Parse("cafe report file: size:>0 ext:txt", new(Scope: scope.FullName));
        var opened = await ExchangeAsync(
            (client, token) => new FileSearch(client).OpenAsync(query, default, pageSize: 1, cancellationToken: token),
            async (frames, token) =>
            {
                await GreetAsync(frames, token);
                using var request = JsonDocument.Parse(await frames.ReceiveAsync(token));
                Require(request.RootElement.GetProperty("scope").GetString() == scope.FullName,
                    "gozlerd must receive the selected scope before any filesystem search.");
                await SendControlAsync(frames,
                    """{"t":"Error","code":"BadQuery","message":"Folder is not indexed"}"""u8.ToArray(), token);
            });
        Require(opened is SearchOpening.Filesystem
        {
            Index: IndexOutcome<SearchPage>.Failed { Failure.Kind: IndexFailureKind.Refused },
            Page: { Offset: 0, Rows.Count: 1, HasMore: true }
        },
            "A scoped search should deliver its first match while the walk has more work.");
        var local = (SearchOpening.Filesystem)opened;
        await using (local.Search)
        {
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try
            {
                await local.Search.ReadNextAsync(canceled.Token);
                throw new InvalidOperationException("A canceled page request must stop.");
            }
            catch (OperationCanceledException) when (canceled.IsCancellationRequested)
            {
            }

            HashSet<string?> paths = new(StringComparer.Ordinal);
            var page = local.Page;
            while (true)
            {
                Require(page.Offset == (ulong)paths.Count && page.Rows.Count <= 1 && page.FirstFailure is null,
                    "Filesystem pages must publish at stable offsets and respect their window.");
                foreach (var row in page.Rows)
                    Require(paths.Add(row.Path), "A resumed search repeated a row.");
                if (!page.HasMore)
                    break;
                page = await local.Search.ReadNextAsync();
            }
            Require(paths.SetEquals([Path.Join(scope.FullName, "Café report.txt"), Path.Join(child.FullName, "Cafe report.txt")]),
                "The fallback must preserve ordered text, accents, size, extension, and the selected scope.");
        }

        var direct = await search.OpenAsync(SearchQuery.Parse("cafe", new(scope.FullName, DirectChildren: true)), default,
            fields: SearchFields.DateCreated | SearchFields.Counts | SearchFields.Writes);
        Require(direct is SearchOpening.Filesystem
        {
            Search.UnavailableFields: SearchFields.Counts | SearchFields.Writes,
            Page: { HasMore: false, Visited: 2, Rows: [{ Bytes: null, Modified: null, Attributes: null, Details.Created: not null }] }
        }, "Direct-child search must leave the child tree unopened and report the requested metadata it cannot provide.");
        await using (var directSearch = ((SearchOpening.Filesystem)direct).Search) { }

        var unsupported = await search.OpenAsync(SearchQuery.Parse("file: writes:>2", new(scope.FullName)), default);
        Require(unsupported is SearchOpening.Unavailable { Fallback: SearchFallback.Unsupported { Predicates: ["Writes"] } },
            "The disk walk must decline the entire query when an indexed predicate cannot be evaluated.");
        var requiresScope = await search.OpenAsync(SearchQuery.Parse("cafe"), default);
        Require(requiresScope is SearchOpening.Unavailable { Fallback: SearchFallback.ScopeRequired },
            "An unavailable index must never cause an unscoped disk walk.");
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckSearchNavigationAsync()
{
    const uint end = 4_999_999;
    var query = SearchQuery.Literal("alpha");
    var range = new SearchRange(end, 1);
    var order = new SearchSort(SearchSortKey.Extension, Descending: true);
    var current = new SearchOpening.Indexed(query, order,
        new SearchPage(0, 5_000_000, [], new SearchSnapshot(1), true, false, false, false, [], [], []));
    const SearchFields fields = SearchFields.DateCreated | SearchFields.Counts | SearchFields.Writes;
    static bool HasDetails(JsonElement wants) => wants.EnumerateArray().Select(value => value.GetString())
        .SequenceEqual(["DateCreated", "Counts", "Writes", "Identity"]);

    var reopened = await ExchangeAsync((client, token) => new FileSearch(client).ReadAsync(current, range, fields: fields, cancellationToken: token),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            await ReplySearchAccessAsync(frames, "Filtered", token);
            using var read = JsonDocument.Parse(await frames.ReceiveAsync(token));
            Require(read.RootElement.GetProperty("t").GetString() == "ResultSnapshotRows" &&
                read.RootElement.GetProperty("offset").GetUInt32() == end && HasDetails(read.RootElement.GetProperty("wants")),
                "A far window must read the existing order with the requested metadata.");
            await SendControlAsync(frames, """{"t":"Error","code":"ResultSnapshotGone","message":"expired"}"""u8.ToArray(), token);
        },
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            await ReplySearchAccessAsync(frames, "Filtered", token);
            using var capture = JsonDocument.Parse(await frames.ReceiveAsync(token));
            var rows = capture.RootElement.GetProperty("returns").GetProperty("ResultSnapshot").GetProperty("rows");
            Require(capture.RootElement.GetProperty("my_permissions").GetBoolean() && rows.GetProperty("limit").GetUInt32() == 1 &&
                rows.GetProperty("offset").GetUInt32() == end && rows.GetProperty("sort").GetProperty("dir").GetString() == "Desc" &&
                HasDetails(rows.GetProperty("wants")), "Reopening an expired order must preserve the range, sort and fields.");
            await SendControlAsync(frames, """{"t":"ResultSnapshot","id":"00000000000000000000000000000002","total":5000000}"""u8.ToArray(), token);
            await frames.SendAsync(SearchResultFrame(SearchFixture.Details, includeRoot: true), token);
        });
    Require(reopened is SearchOpening.Indexed
    {
        Page:
        {
            Offset: end, Snapshot.Id: var id, HasPartialWrites: true,
            Rows: [{ Details: { Created: not null, Files: 12, Folders: 3, Writes: { Count: 4, Bytes: 300, BytesAtLeast: true } } }]
        }
    } && id == 2, "The replacement window must carry the requested metadata and mark partial writes.");

    var uncaptured = current with { Page = current.Page with { Snapshot = null } };
    var ordinary = await ExchangeAsync((client, token) => new FileSearch(client).ReadAsync(uncaptured, range, fields: fields, cancellationToken: token),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            await ReplySearchAccessAsync(frames, "EveryFile", token);
            using var search = JsonDocument.Parse(await frames.ReceiveAsync(token));
            var rows = search.RootElement.GetProperty("returns").GetProperty("Rows");
            Require(search.RootElement.GetProperty("my_permissions").GetBoolean() &&
                rows.GetProperty("offset").GetUInt32() == end && HasDetails(rows.GetProperty("wants")),
                "Broader default access must use a fresh caller-filtered window with the same fields.");
            await frames.SendAsync(SearchResultFrame(SearchFixture.Details, includeRoot: true), token);
        });
    Require(ordinary is SearchOpening.Indexed { Page: { Offset: end, Snapshot: null, Rows.Count: 1 } },
        "Ordinary windows do not claim stable snapshot positions.");
}

static async Task CheckSearchExportAsync()
{
    var folder = Directory.CreateTempSubdirectory("syco-export");
    try
    {
        var destination = Path.Join(folder.FullName, "results.csv");
        var query = SearchQuery.Parse("report");
        var request = new SearchExport(destination, SearchExportFormat.Csv, [SearchExportColumn.Size]);
        var exported = await ExchangeAsync((client, token) => new FileSearch(client).ExportAsync(query, request, cancellationToken: token),
            async (frames, token) =>
            {
                await GreetAsync(frames, token);
                using var message = JsonDocument.Parse(await frames.ReceiveAsync(token));
                var body = message.RootElement;
                var rows = body.GetProperty("returns").GetProperty("Rows");
                Require(body.GetProperty("my_permissions").GetBoolean() &&
                    rows.GetProperty("limit").ValueKind == JsonValueKind.Null &&
                    rows.GetProperty("wants")[0].GetString() == "Size", "Export must issue one caller-filtered search with no limit.");
                await SendControlAsync(frames, """{"t":"Skipped","parts":["indexed-part"]}"""u8.ToArray(), token);
                await frames.SendAsync(SearchResultFrame(SearchFixture.First, total: 2), token);
                await frames.SendAsync(SearchResultFrame(SearchFixture.Second, total: 2), token);
            });

        Require(exported is SearchExportOutcome.Indexed { Rows: 2, Coverage: { HasPendingMetadata: true, SkippedParts: ["indexed-part"] } },
            "An export should carry late metadata and skipped query notices beside the written row count.");
        Require(await File.ReadAllTextAsync(destination) == "Size,Filename\r\n42,\"C:\\alpha.txt\"\r\n,\"C:\\Child\\beta.txt\"\r\n",
            "The export must include both frames and preserve missing numbers as empty cells.");

        await File.WriteAllTextAsync(destination, "existing");
        var local = SearchQuery.Parse("", new(Scope: folder.FullName, DirectChildren: true));
        var rejected = await new FileSearch(index: null).ExportAsync(local, request);
        Require(rejected is SearchExportOutcome.WriteFailed && await File.ReadAllTextAsync(destination) == "existing",
            "An existing destination must survive an export without overwrite consent.");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var cancelled = await new FileSearch(index: null).ExportAsync(local, request with { Overwrite = true }, cancellationToken: cancel.Token);
        Require(cancelled is SearchExportOutcome.Cancelled && await File.ReadAllTextAsync(destination) == "existing" &&
            folder.EnumerateFiles().Count() == 1, "Cancellation must preserve the existing export and leave no staging files.");

        var interrupted = await ExchangeAsync(
            (client, token) => new FileSearch(client).ExportAsync(query, request with { Overwrite = true }, cancellationToken: token),
            async (frames, token) =>
            {
                await GreetAsync(frames, token);
                _ = await frames.ReceiveAsync(token);
                await frames.SendAsync(SearchResultFrame(SearchFixture.First, total: 2), token);
                await SendControlAsync(frames, """{"t":"Error","code":"BadQuery","message":"The index changed"}"""u8.ToArray(), token);
            });
        Require(interrupted is SearchExportOutcome.SearchFailed && await File.ReadAllTextAsync(destination) == "existing" &&
            folder.EnumerateFiles().Count() == 1, "An index failure after the first frame must discard the staged export.");

        var textPath = Path.Join(folder.FullName, "paths.txt");
        var fromDisk = await new FileSearch(index: null).ExportAsync(local, new(textPath, SearchExportFormat.Txt, []));
        Require(fromDisk is SearchExportOutcome.Filesystem { Rows: 1, FirstFailure: null } &&
            await File.ReadAllTextAsync(textPath) == destination + "\r\n",
            "A local export must include the real matches and exclude its private staging file.");
    }
    finally
    {
        folder.Delete(recursive: true);
    }
}

static async Task ReplySearchAccessAsync(Frames frames, string visibility, CancellationToken token)
{
    using var status = JsonDocument.Parse(await frames.ReceiveAsync(token));
    Require(status.RootElement.GetProperty("t").GetString() == "Status", "Expected a snapshot access check.");
    await SendControlAsync(frames,
        Encoding.UTF8.GetBytes($$"""{"t":"Status","caller_sees":"{{visibility}}","volumes":[]}"""), token);
}

static byte[] SearchResultFrame(SearchFixture fixture, bool includeRoot = false, ulong total = 5_000_000)
{
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);
    writer.Write((byte)1);
    writer.Write(total);
    writer.Write(0UL);
    var flags = fixture switch
    {
        SearchFixture.First => (byte)1,
        SearchFixture.Second => (byte)4,
        SearchFixture.Details => (byte)32,
        _ => (byte)64
    };
    var hasIdentity = includeRoot || fixture == SearchFixture.Gone;
    writer.Write((byte)(flags | (hasIdentity ? 16 : 0)));
    var hasRoot = includeRoot || fixture == SearchFixture.First;
    var hasChild = fixture == SearchFixture.Second;
    writer.Write((hasRoot ? 1u : 0) + (hasChild ? 1u : 0));
    if (hasRoot)
    {
        writer.Write(uint.MaxValue);
        WriteName(writer, "C:"u8);
        if (hasIdentity)
            WriteName(writer, @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\"u8);
    }
    if (hasChild)
    {
        writer.Write(0u);
        WriteName(writer, "Child"u8);
    }

    writer.Write(1u);
    switch (fixture)
    {
        case SearchFixture.First:
            writer.Write(0u);
            WriteName(writer, "alpha.txt"u8);
            writer.Write((byte)2);
            writer.Write(42UL);
            break;
        case SearchFixture.Second:
            writer.Write(1u);
            WriteName(writer, "beta.txt"u8);
            writer.Write((byte)0);
            if (hasIdentity)
            {
                writer.Write(7UL);
                writer.Write(0UL);
            }
            break;
        case SearchFixture.Gone:
            writer.Write(uint.MaxValue);
            WriteName(writer, []);
            writer.Write((byte)16);
            break;
        case SearchFixture.Details:
            writer.Write(0u);
            WriteName(writer, "inventory"u8);
            writer.Write((byte)(1 | 32 | 64 | 128));
            writer.Write(134116992000000000L);
            writer.Write(12u);
            writer.Write(3u);
            writer.Write(4u);
            writer.Write(300UL);
            writer.Write((byte)16);
            writer.Write(7UL);
            writer.Write(0UL);
            break;
    }
    return stream.ToArray();
}

static async Task CheckFolderSizesAsync()
{
    var folder = Path.GetFullPath("indexed-folder");
    var outcome = await ExchangeAsync((client, token) => client.ReadFolderSizesAsync(folder, TimeSpan.FromSeconds(5), token),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            using var document = JsonDocument.Parse(await frames.ReceiveAsync(token));
            var request = document.RootElement;
            var clauses = request.GetProperty("query").GetProperty("clauses");
            Require(request.GetProperty("t").GetString() == "Search" &&
                request.GetProperty("scope").GetString() == folder &&
                request.GetProperty("my_permissions").GetBoolean() &&
                clauses[0].GetProperty("terms")[0].GetProperty("test").GetProperty("Parent").GetString() == folder &&
                clauses[1].GetProperty("terms")[0].GetProperty("test").GetProperty("Kind").GetString() == "Folder",
                "Expected a single caller-permitted direct-child request.");
            var wants = request.GetProperty("returns").GetProperty("Rows").GetProperty("wants");
            Require(wants[0].GetString() == "Size" && wants[1].GetString() == "Counts", "Expected sizes and counts.");

            await frames.SendAsync(SizePage(first: true), token);
            await frames.SendAsync(SizePage(first: false), token);
        });

    Require(outcome is IndexOutcome<IndexedFolderSizes>.Available
    {
        Value:
        {
            IsComplete: true, MetadataPending: true, Total: 2,
            Entries: [{ Name: "empty", Bytes: 0, Files: 0, Folders: 0 }, { Name: "\uD800", Bytes: null }]
        }
    }, "Expected zero and unknown sizes to stay distinct, with names preserved across pages.");
}

static async Task CheckVisibleSizesAsync()
{
    var folder = Path.GetFullPath("indexed-folder");
    string[] names = ["empty", "year [2026]"];
    var result = await ExchangeAsync(
        (client, token) => client.ReadFolderSizesAsync(folder, TimeSpan.FromSeconds(5), token, names),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            using var document = JsonDocument.Parse(await frames.ReceiveAsync(token));
            var query = document.RootElement.GetProperty("query");
            var terms = query.GetProperty("clauses")[2].GetProperty("terms");
            Require(terms.GetArrayLength() == names.Length && terms[0].GetProperty("test")
                .GetProperty("NameWildcard").GetString() == names[0] && terms[1].GetProperty("test")
                .GetProperty("NameWildcard").GetString() == names[1],
                "A visible refresh must request only the named rows within the parent scope.");
            await frames.SendAsync(SizePage(first: true), token);
            await frames.SendAsync(SizePage(first: false), token);
        });
    Require(result is IndexOutcome<IndexedFolderSizes>.Available, "Expected a reply to a visible-size request.");
}

static async Task CheckWrittenSizesAsync()
{
    var folder = Path.GetFullPath("indexed-folder");
    var outcome = await ExchangeAsync(
        (client, token) => client.ReadFolderSizesAsync(folder, TimeSpan.FromSeconds(5), token, writes: true),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            using var document = JsonDocument.Parse(await frames.ReceiveAsync(token));
            var request = document.RootElement;
            var terms = request.GetProperty("query").GetProperty("clauses")[1].GetProperty("terms");
            var wants = request.GetProperty("returns").GetProperty("Rows").GetProperty("wants");
            Require(terms.GetArrayLength() == 2 && terms[0].GetProperty("test").GetProperty("Kind").GetString() == "Folder" &&
                terms[1].GetProperty("test").GetProperty("Writes").GetProperty("range").GetProperty("min").GetUInt64() == 1 &&
                wants.GetArrayLength() == 3 && wants[2].GetString() == "Writes",
                "A request for writes must ask for the folders and the files written in the last hour, with their writes.");
            await frames.SendAsync(WrittenPage(), token);
        });
    Require(outcome is IndexOutcome<IndexedFolderSizes>.Available
    {
        Value.Entries:
        [
            { Name: "docs", Bytes: 40, Files: 2, Folders: 0, Writes: { Count: 3, Bytes: 4096, BytesAtLeast: false } },
            { Name: "log.txt", Files: null, Writes: { Count: 7, Bytes: null } }
        ]
    }, "Expected a folder's counts and a written file's writes in one folder-size reply.");
}

static byte[] WrittenPage()
{
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);
    writer.Write((byte)1);
    writer.Write(2UL);
    writer.Write(0UL);
    writer.Write((byte)0);
    writer.Write(2u);
    writer.Write(uint.MaxValue);
    WriteName(writer, "C:"u8);
    writer.Write(0u);
    WriteName(writer, "indexed-folder"u8);
    writer.Write(2u);
    writer.Write(1u);
    WriteName(writer, "docs"u8);
    writer.Write((byte)(1 | 2 | 64 | 128));
    writer.Write(40UL);
    writer.Write(2u);
    writer.Write(0u);
    writer.Write(3u);
    writer.Write(4096UL);
    writer.Write((byte)0);
    writer.Write(1u);
    WriteName(writer, "log.txt"u8);
    writer.Write((byte)(2 | 128));
    writer.Write(10UL);
    writer.Write(7u);
    writer.Write(0UL);
    // The written bytes are only a least, and none is known.
    writer.Write((byte)16);
    return stream.ToArray();
}

static async Task CheckHoldersAsync()
{
    var outcome = await ExchangeAsync((client, token) => client.ReadHoldersAsync([@"\D\a"], TimeSpan.FromSeconds(5), token),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            using var request = JsonDocument.Parse(await frames.ReceiveAsync(token));
            Require(request.RootElement.GetProperty("t").GetString() == "Holders" &&
                    request.RootElement.GetProperty("paths").GetRawText() == "[[92,68,92,97]]",
                "The question for the programs that use items did not carry their paths as UTF-16 numbers.");
            await SendControlAsync(frames, """
                {"t":"Holders","files":[{"path":[92,68,92,97],"is_folder":true,
                "open":[{"process":7,"handle":4294967300,"access":1048608}],"running":[8],"loaded":[9]}],"protected":2,"late":true}
                """u8.ToArray(), token);
        });
    Require(outcome is IndexOutcome<IndexedHolders>.Available
        {
            Value: { Protected: 2, IsLate: true, Uses: [{ Path: @"\D\a", IsFolder: true, Running: [8], Loaded: [9],
                Open: [{ Process: 7, Handle: 4294967300, Access: 1048608 }] }] }
        }, "The programs that use an item were not read as the service sent them.");

    var refused = await ExchangeAsync((client, token) => client.ReadHoldersAsync([@"\D\a"], TimeSpan.FromSeconds(5), token),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            await frames.ReceiveAsync(token);
            await SendControlAsync(frames, """{"t":"Error","code":"UnknownRequest","message":"unknown variant"}"""u8.ToArray(), token);
        });
    Require(refused is IndexOutcome<IndexedHolders>.Failed { Failure.Kind: IndexFailureKind.UnknownRequest },
        "An older service's refusal was not told apart, so the window could not say that the service is too old.");
}

static async Task CheckDrivesAsync()
{
    var health = await ExchangeAsync((client, token) => client.ReadDriveHealthAsync(TimeSpan.FromSeconds(5), token),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            using var request = JsonDocument.Parse(await frames.ReceiveAsync(token));
            Require(request.RootElement.GetProperty("t").GetString() == "DiskHealth", "Drive health asked another question.");
            await SendControlAsync(frames, """
                {"t":"DiskHealth","disks":[
                  {"number":0,"model":"Fast","mounts":["C:\\","D:\\"],"bus":17,"used":4,"written":38386000000000,"unread":null},
                  {"number":1,"model":null,"mounts":[],"bus":null,"used":null,"written":null,"unread":{"Failed":{"code":5}}},
                  {"number":2,"model":"Slow","mounts":["E:\\"],"bus":11,"used":null,"written":null,"unread":"UnsupportedBus"}]}
                """u8.ToArray(), token);
        });
    Require(health is IndexOutcome<IReadOnlyList<IndexedDrive>>.Available
        {
            Value: [{ Model: "Fast", Mounts: [@"C:\", @"D:\"], Used: 4, Written: 38386000000000, Unread: null },
                { Model: null, Bus: null, Unread: DriveUnread.Failed, ErrorCode: 5 }, { Bus: 11, Unread: DriveUnread.UnsupportedBus }]
        }, "A drive's figures, or the reason why it has none, were not read as the service sent them.");

    var limits = new WriteLimits(FileWrites: 3600, FileBytes: null, FolderBytes: null, ProgramBytes: null, DriveWeeks: 10,
        CopiedIntoItself: true);
    var writes = await ExchangeAsync((client, token) =>
        client.WaitForWritesAsync(limits, new(ulong.MaxValue - 5, 7), TimeSpan.FromSeconds(5), token),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            using var request = JsonDocument.Parse(await frames.ReceiveAsync(token));
            Require(request.RootElement.GetRawText() ==
                """{"t":"Wear","after":{"run":18446744073709551610,"number":7},"copies":4,"limits":{"file_writes":3600,"file_written":null,"folder_written":null,"program_written":null,"disk_week":10}}""",
                "The question about writes did not carry the position and the limits.");
            // 1,400 GiB is the limit of ten normal weeks of 140 GiB.
            await SendControlAsync(frames, """
                {"t":"Wear","run":18446744073709551610,"highest":12,"dropped":0,
                 "events":[{"number":10,"top":"C:\\a","deepest":null,"period":1,"copies":5,"time":1}],
                 "alarms":[
                  {"number":11,"what":{"FileWrites":{"path":null}},"value":3601,"at_least":true,"limit":3600,"time":1},
                  {"number":12,"what":{"DiskWeek":{"model":"Fast","mounts":["C:\\"],"since":0}},"value":3006477107200,
                   "at_least":false,"limit":1503238553600,"time":864000000000},
                  {"number":12,"what":"NtfsMemory","value":1,"at_least":false,"limit":1,"time":1}]}
                """u8.ToArray(), token);
        });
    Require(writes is IndexOutcome<WriteEvents>.Available
        {
            Value: { Position: { Run: ulong.MaxValue - 5, Number: 12 }, Events: [
                WriteEvent.CopiedIntoItself { Path: @"C:\a", Copies: 5 },
                WriteEvent.FileWrites { Path: null, Count: 3601, IsAtLeast: true },
                WriteEvent.DriveWeek { Model: "Fast", NormalWeeks: 20, Counted: { TotalDays: 1 } }] }
        }, "The crossed limits were not read as the service sent them.");
}

static async Task CheckTreeTotalsAsync()
{
    const string parent = @"C:\Indexed";
    string[] names = ["First", "Second"];
    const string status = """
        {"t":"Status","caller_sees":"Filtered","links":[],"volumes":[
          {"guid":"volume","mounts":["C:\\"],"phase":{"phase":"Live"},"metadata_pending":false,"unread_folders":0}
        ],"include":{"include_new_drives":true,"exclude_hidden":false,"exclude_system":false,"excluded_names":"","drives":[]}}
        """;
    var first = new IndexedFolderSize("First", 900, 5, 2);
    var second = new IndexedFolderSize("Second", 88, 4, 1);
    var other = new IndexedFolderSize("FIRST", 500, 4, 1);
    var complete = await ReadTotals(status, TreeSizesPage(0, first, second, other));
    Require(complete is IndexOutcome<IndexedTreeTotals>.Available { Value: { Items: 12, Bytes: 988 } },
        "The estimate must add only the exact requested rows' counts and bytes, excluding the roots.");
    var partial = await ReadTotals(status, TreeSizesPage(4, first, second));
    Require(partial is IndexOutcome<IndexedTreeTotals>.Failed { Failure.Kind: IndexFailureKind.Refused },
        "Pending metadata must leave a transfer total unknown.");
    var missing = await ReadTotals(status, TreeSizesPage(0, first, other));
    Require(missing is IndexOutcome<IndexedTreeTotals>.Failed { Failure.Kind: IndexFailureKind.Refused },
        "An estimate must not use a partial selection.");
    var unknown = await ReadTotals(status, TreeSizesPage(0, first, second with { Bytes = null }));
    Require(unknown is IndexOutcome<IndexedTreeTotals>.Failed { Failure.Kind: IndexFailureKind.Refused },
        "An unknown folder size must not count as zero.");
    var overflow = await ReadTotals(status, TreeSizesPage(0, first with { Bytes = ulong.MaxValue }, second));
    Require(overflow is IndexOutcome<IndexedTreeTotals>.Failed { Failure.Kind: IndexFailureKind.InvalidReply },
        "The combined folder size must not wrap around.");
    var leftOut = await ReadTotals(status, [0, .. """{"t":"FoldersLeftOut"}"""u8.ToArray()]);
    Require(leftOut is IndexOutcome<IndexedTreeTotals>.Failed { Failure.Kind: IndexFailureKind.Refused },
        "A partial scope must leave a transfer total unknown.");

    var alias = status.Replace("\"links\":[]",
        """ "links":[{"link":"C:\\Indexed\\First\\nested\\junction","target":"D:\\Other"}] """);
    var incomplete = await ReadTotals(alias, null);
    Require(incomplete is IndexOutcome<IndexedTreeTotals>.Failed { Failure.Kind: IndexFailureKind.Refused },
        "The aggregate must not count a junction inside the tree that the transfer will not descend into.");

    async Task<IndexOutcome<IndexedTreeTotals>> ReadTotals(string coverage, byte[]? response) =>
        await ExchangeAsync((client, token) => client.ReadTreeTotalsAsync(parent, names, TimeSpan.FromSeconds(5), token),
            async (frames, token) =>
            {
                await GreetAsync(frames, token);
                using var statusRequest = JsonDocument.Parse(await frames.ReceiveAsync(token));
                Require(statusRequest.RootElement.GetProperty("links_held").GetUInt64() == 0,
                    "Estimate requests must check which trees gozlerd covers.");
                await SendControlAsync(frames, Encoding.UTF8.GetBytes(coverage), token);
                if (response is null)
                    return;

                using var document = JsonDocument.Parse(await frames.ReceiveAsync(token));
                var search = document.RootElement;
                var clauses = search.GetProperty("query").GetProperty("clauses");
                var wants = search.GetProperty("returns").GetProperty("Rows").GetProperty("wants");
                var terms = clauses[2].GetProperty("terms");
                Require(search.GetProperty("scope").GetString() == parent && search.GetProperty("my_permissions").GetBoolean() &&
                    clauses[0].GetProperty("terms")[0].GetProperty("test").GetProperty("Parent").GetString() == parent &&
                    clauses[1].GetProperty("terms")[0].GetProperty("test").GetProperty("Kind").GetString() == "Folder" &&
                    terms.EnumerateArray().Select(term => term.GetProperty("test").GetProperty("NameWildcard").GetString()).SequenceEqual(names) &&
                    wants[0].GetString() == "Size" && wants[1].GetString() == "Counts",
                    "The estimate must read the stored size and counts for the named direct children of one parent.");
                await frames.SendAsync(response, token);
            });
}

static async Task CheckFolderListingAsync()
{
    const string folder = @"C:\Indexed";
    const string status = """
        {"t":"Status","caller_sees":"Filtered","links":[],"volumes":[
          {"guid":"volume","mounts":["C:\\"],"phase":{"phase":"Live"},"metadata_pending":false,"unread_folders":0}
        ],"include":{"include_new_drives":true,"exclude_hidden":false,"exclude_system":false,"excluded_names":"","drives":[]}}
        """;

    var volume = Guid.ParseExact("01234567-89ab-cdef-0123-456789abcdef", "D");
    var identity = new IndexedIdentity(volume, new UInt128(7, 42));
    var complete = await ReadListing(status, ListingPage("Indexed", flags: 0, identity));
    Require(complete is IndexOutcome<IReadOnlyList<IndexedEntry>>.Available
    {
        Value: [{ Name: "alpha.txt", Attributes: FileAttributes.Hidden, Size: 10, Identity: var actual }]
    } && actual == identity, "Expected a direct-child row with its attributes, byte count and full identity.");

    var invalid = await ReadListing(status, ListingPage("Indexed", flags: 0, identity with { FileId = 0 }));
    Require(invalid is IndexOutcome<IReadOnlyList<IndexedEntry>>.Failed { Failure.Kind: IndexFailureKind.InvalidReply },
        "A zero file ID must not become a valid selection identity.");

    var incomplete = await ReadListing(status, ListingPage("Indexed", flags: 2));
    Require(incomplete is IndexOutcome<IReadOnlyList<IndexedEntry>>.Failed { Failure.Kind: IndexFailureKind.Refused },
        "A changing index must not publish an incomplete listing.");

    var wrongFolder = await ReadListing(status, ListingPage("indexed", flags: 0));
    Require(wrongFolder is IndexOutcome<IReadOnlyList<IndexedEntry>>.Failed { Failure.Kind: IndexFailureKind.InvalidReply },
        "An index reply naming a different parent must be rejected.");

    var filtered = await ReadListing(status.Replace("\"exclude_hidden\":false", "\"exclude_hidden\":true"), null);
    Require(filtered is IndexOutcome<IReadOnlyList<IndexedEntry>>.Failed { Failure.Kind: IndexFailureKind.Refused },
        "A live volume with hidden entries excluded must not publish a full listing.");

    var aliased = await ReadListing(status.Replace("\"links\":[]",
        """ "links":[{"link":"C:\\Indexed","target":"D:\\Elsewhere"}] """), null);
    Require(aliased is IndexOutcome<IReadOnlyList<IndexedEntry>>.Failed { Failure.Kind: IndexFailureKind.Refused },
        "An alias must not borrow evidence from the non-alias drive.");

    async Task<IndexOutcome<IReadOnlyList<IndexedEntry>>> ReadListing(string reply, byte[]? page) =>
        await ExchangeAsync((client, token) => client.ReadFolderAsync(folder, TimeSpan.FromSeconds(5), token),
            async (frames, token) =>
            {
                await GreetAsync(frames, token);
                using var statusRequest = JsonDocument.Parse(await frames.ReceiveAsync(token));
                Require(statusRequest.RootElement.GetProperty("links_held").GetUInt64() == 0,
                    "The browse request must ask for the current folder links.");
                await SendControlAsync(frames, Encoding.UTF8.GetBytes(reply), token);
                if (page is null)
                    return;

                using var document = JsonDocument.Parse(await frames.ReceiveAsync(token));
                var search = document.RootElement;
                var query = search.GetProperty("query");
                var clauses = query.GetProperty("clauses");
                var wants = search.GetProperty("returns").GetProperty("Rows").GetProperty("wants");
                Require(search.GetProperty("scope").GetString() == folder &&
                    search.GetProperty("my_permissions").GetBoolean() &&
                    query.GetProperty("match_case").GetBoolean() && clauses.GetArrayLength() == 1 &&
                    clauses[0].GetProperty("terms")[0].GetProperty("test").GetProperty("Parent").GetString() == folder &&
                    wants.EnumerateArray().Any(want => want.GetString() == "Identity"),
                    "Expected identities for the exact parent without a filter that could leave out entries.");
                await frames.SendAsync(page, token);
            });
}

static async Task CheckFileHintsAsync()
{
    const string folder = @"C:\Indexed";
    const string status = """
        {"t":"Status","caller_sees":"Filtered","links":[],"volumes":[
          {"guid":"volume","mounts":["C:\\"],"phase":{"phase":"Live"},"metadata_pending":false,"unread_folders":0}
        ],"include":{"include_new_drives":true,"exclude_hidden":false,"exclude_system":false,"excluded_names":"","drives":[]}}
        """;
    var identity = new IndexedIdentity(Guid.ParseExact("01234567-89ab-cdef-0123-456789abcdef", "D"), (UInt128)42);
    var limited = await ReadHints(ListingPage("Indexed", flags: 0, identity, hint: true));
    Require(limited is IndexOutcome<IReadOnlyList<IndexedEntry>>.Available
    {
        Value: [{ Name: "alpha.txt", Size: 10, Identity: var actual }]
    } && actual == identity, "A bounded reply must keep its file identity even when more names match.");

    var incomplete = await ReadHints(ListingPage("Indexed", flags: 2, identity, hint: true));
    Require(incomplete is IndexOutcome<IReadOnlyList<IndexedEntry>>.Failed { Failure.Kind: IndexFailureKind.Refused },
        "An incomplete folder reply must leave native discovery in control.");
    var misplaced = await ReadHints(ListingPage("Elsewhere", flags: 0, identity, hint: true));
    Require(misplaced is IndexOutcome<IReadOnlyList<IndexedEntry>>.Failed { Failure.Kind: IndexFailureKind.InvalidReply },
        "A hint must come from the exact requested parent.");

    async Task<IndexOutcome<IReadOnlyList<IndexedEntry>>> ReadHints(byte[] page) =>
        await ExchangeAsync((client, token) => client.ReadFileHintsAsync(folder, 8, TimeSpan.FromSeconds(5), token),
            async (frames, token) =>
            {
                await GreetAsync(frames, token);
                _ = await frames.ReceiveAsync(token);
                await SendControlAsync(frames, Encoding.UTF8.GetBytes(status), token);
                using var document = JsonDocument.Parse(await frames.ReceiveAsync(token));
                var search = document.RootElement;
                var rows = search.GetProperty("returns").GetProperty("Rows");
                var clauses = search.GetProperty("query").GetProperty("clauses");
                Require(search.GetProperty("scope").GetString() == folder && search.GetProperty("my_permissions").GetBoolean() &&
                    clauses[0].GetProperty("terms")[0].GetProperty("test").GetProperty("Parent").GetString() == folder &&
                    clauses[1].GetProperty("terms")[0].GetProperty("test").GetProperty("Kind").GetString() == "File" &&
                    clauses[2].GetProperty("terms")[0].GetProperty("test").GetProperty("Size").GetProperty("min").GetUInt64() == 8 &&
                    rows.GetProperty("limit").GetInt32() == 8 && rows.GetProperty("sort").GetProperty("key").GetString() == "Size" &&
                    rows.GetProperty("sort").GetProperty("dir").GetString() == "Desc",
                    "Lookahead must request a bounded batch of the largest files directly inside one folder.");
                await frames.SendAsync(page, token);
            });
}

static byte[] ListingPage(string parent, byte flags, IndexedIdentity? identity = null, bool hint = false)
{
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);
    writer.Write((byte)1);
    writer.Write(hint ? 20UL : 1UL);
    writer.Write(0UL);
    writer.Write(identity is null ? flags : (byte)(flags | 16));
    writer.Write(2u);
    writer.Write(uint.MaxValue);
    WriteName(writer, "C:"u8);
    if (identity is { } captured)
        WriteName(writer, Encoding.UTF8.GetBytes($@"\\?\Volume{captured.Volume:B}\"));
    writer.Write(0u);
    WriteName(writer, Encoding.UTF8.GetBytes(parent));
    writer.Write(1u);
    writer.Write(1u);
    WriteName(writer, "alpha.txt"u8);
    writer.Write(hint ? (byte)(2 | 8) : (byte)(2 | 4 | 8));
    writer.Write(10UL);
    if (!hint)
        writer.Write(133_485_408_000_000_000L);
    writer.Write((uint)FileAttributes.Hidden);
    if (identity is { } file)
    {
        writer.Write(unchecked((ulong)file.FileId));
        writer.Write((ulong)(file.FileId >> 64));
    }
    return stream.ToArray();
}

static byte[] SizePage(bool first)
{
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);
    writer.Write((byte)1);
    writer.Write(2UL);
    writer.Write(0UL);
    writer.Write(first ? (byte)1 : (byte)(4 | 32));
    writer.Write(first ? 2u : 0u);
    if (first)
    {
        writer.Write(uint.MaxValue);
        WriteName(writer, "C:"u8);
        writer.Write(0u);
        WriteName(writer, "indexed-folder"u8);
    }

    writer.Write(1u);
    writer.Write(1u);
    if (first)
    {
        WriteName(writer, "empty"u8);
        writer.Write((byte)(1 | 2 | 64));
        writer.Write(0UL);
        writer.Write(0u);
        writer.Write(0u);
    }
    else
    {
        WriteName(writer, [0xED, 0xA0, 0x80]); // A UTF-16 surrogate in a Windows filename travels as WTF-8.
        writer.Write((byte)1);
    }
    return stream.ToArray();
}

static byte[] TreeSizesPage(byte flags, params IndexedFolderSize[] sizes)
{
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);
    writer.Write((byte)1);
    writer.Write((ulong)sizes.Length);
    writer.Write(0UL);
    writer.Write(flags);
    writer.Write(2u);
    writer.Write(uint.MaxValue);
    WriteName(writer, "C:"u8);
    writer.Write(0u);
    WriteName(writer, "Indexed"u8);
    writer.Write((uint)sizes.Length);
    foreach (var size in sizes)
    {
        writer.Write(1u);
        WriteName(writer, Encoding.UTF8.GetBytes(size.Name));
        var hasCounts = size.Files.HasValue && size.Folders.HasValue;
        writer.Write((byte)(1 | (size.Bytes.HasValue ? 2 : 0) | (hasCounts ? 64 : 0)));
        if (size.Bytes is { } bytes)
            writer.Write(bytes);
        if (hasCounts)
        {
            writer.Write(size.Files.GetValueOrDefault());
            writer.Write(size.Folders.GetValueOrDefault());
        }
    }
    return stream.ToArray();
}

static void WriteName(BinaryWriter writer, ReadOnlySpan<byte> name)
{
    writer.Write((uint)name.Length);
    writer.Write(name);
}

static async Task CheckRejectedReplyAsync(IndexFailureKind kind, byte[]? reply)
{
    var outcome = await ExchangeAsync((client, token) => client.ReadStatusAsync(TimeSpan.FromSeconds(5), token),
        async (frames, token) =>
        {
            _ = await frames.ReceiveAsync(token);
            if (reply is not null)
                await SendControlAsync(frames, reply, token);
            else
                await frames.SendAsync(new byte[] { 1 }, token);
        });
    Require(outcome is IndexOutcome<IndexStatus>.Failed rejected && rejected.Failure.Kind == kind, $"Expected {kind}.");
}

static async Task CheckSkippedScopeAsync()
{
    var outcome = await ExchangeAsync(
        (client, token) => client.ReadFolderSizesAsync(Path.GetFullPath("missing"), TimeSpan.FromSeconds(5), token),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            _ = await frames.ReceiveAsync(token);
            await SendControlAsync(frames, """{"t":"Skipped","parts":["Parent"]}"""u8.ToArray(), token);
        });
    Require(outcome is IndexOutcome<IndexedFolderSizes>.Failed { Failure.Kind: IndexFailureKind.Refused },
        "A skipped scope must not look like a successfully sized empty folder.");
}

static async Task CheckFilesystemFallbackAsync()
{
    var folder = Directory.CreateTempSubdirectory("commander-fallback-");
    try
    {
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "on-disk.txt"), "local");
        await using var listing = await ExchangeAsync(
            (client, token) => new Folders(client).OpenAsync(folder.FullName, token),
            async (frames, token) =>
            {
                _ = await frames.ReceiveAsync(token);
                await SendControlAsync(frames,
                    """{"t":"Error","code":"Unsupported","message":"Protocol mismatch"}"""u8.ToArray(), token);
            });
        var page = listing.ReadPage(0, 1);
        Require(listing.Source == ListingSource.Filesystem && page.Completeness == ListingCompleteness.Complete &&
            page.Total == 1 && page.Rows.Span[0].Entry.Name == "on-disk.txt",
            "An unavailable index must fall back to the same real folder.");
    }
    finally
    {
        folder.Delete(recursive: true);
    }
}

static async Task CheckComparisonAsync()
{
    var volume = Guid.ParseExact("01234567-89ab-cdef-0123-456789abcdef", "D");
    var outcome = await ExchangeAsync((client, token) => client.CompareAsync(volume, [(new UInt128(1, 0xAB), "A\u00E9"), (2, "gone")],
        new IndexedIdentity(volume, 5), TimeSpan.FromSeconds(5), token), async (frames, token) =>
    {
        await GreetAsync(frames, token);
        using var request = JsonDocument.Parse(await frames.ReceiveAsync(token));
        using var expected = JsonDocument.Parse("""
            {"t":"Compare","volume":"\\\\?\\Volume{01234567-89ab-cdef-0123-456789abcdef}",
             "entries":[{"file_id":"000000000000000100000000000000ab","name":[65,233]},{"file_id":"00000000000000000000000000000002","name":[103,111,110,101]}],
             "into":{"Folder":{"volume":"\\\\?\\Volume{01234567-89ab-cdef-0123-456789abcdef}","file_id":"00000000000000000000000000000005"}}}
            """);
        foreach (var field in expected.RootElement.EnumerateObject())
            Require(JsonElement.DeepEquals(request.RootElement.GetProperty(field.Name), field.Value), $"The comparison request holds another {field.Name}.");
        Require(request.RootElement.GetProperty("limit_ms").GetUInt32() is > 0 and < 5000, "The service must answer before the client gives up.");
        await SendControlAsync(frames, """
            {"t":"Compared","entries":[{"there":{"Folder":{"size":9}},"older":{"files":3,"bytes":30,"there_bytes":21,"largest":20},"complete":true},null]}
            """u8.ToArray(), token);
    });
    Require(outcome is IndexOutcome<IReadOnlyList<IndexedComparison?>>.Available
        { Value: [{ Older: { Files: 3, Bytes: 30, ExistingBytes: 21 }, Missing.Files: 0, IsComplete: true }, null] },
        "The comparison must keep each class and the place of a folder that is not in the index.");

    var toNew = await ExchangeAsync((client, token) => client.CompareAsync(volume, [(2, "a")], into: null, TimeSpan.FromSeconds(5), token),
        async (frames, token) =>
        {
            await GreetAsync(frames, token);
            using var request = JsonDocument.Parse(await frames.ReceiveAsync(token));
            Require(request.RootElement.GetProperty("into").GetString() == "New", "A destination that does not exist must be sent as New.");
            await SendControlAsync(frames, """{"t":"Error","code":"UnknownRequest","message":"unknown variant"}"""u8.ToArray(), token);
        });
    Require(toNew is IndexOutcome<IReadOnlyList<IndexedComparison?>>.Failed { Failure.Kind: IndexFailureKind.UnknownRequest },
        "An older service must be told apart from one that refuses.");
}

// The Copy dialog shows these facts: a folder's come from the index, and with an older service only its size is known.
static async Task CheckTransferFactsAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-Facts-");
    try
    {
        var source = root.CreateSubdirectory("source").FullName;
        var destination = root.CreateSubdirectory("destination").FullName;
        Directory.CreateDirectory(Path.Join(source, "photos"));
        Directory.CreateDirectory(Path.Join(destination, "photos"));
        await using var listing = await new Folders(index: null).OpenAsync(source);
        var photos = listing.ReadPage(0, 1).Rows.Span[0].Entry;
        if (photos.Identity is null)
        {
            Console.WriteLine("SKIPPED: the facts of a folder, because the volume gives no file IDs.");
            return;
        }

        var compared = await ReadAsync(async (frames, token) =>
        {
            await GreetAsync(frames, token);
            _ = await frames.ReceiveAsync(token);
            await SendControlAsync(frames, """
                {"t":"Compared","entries":[{"there":{"Folder":{"size":500}},"missing":{"files":2,"bytes":100,"there_bytes":0,"largest":60},
                 "older":{"files":3,"bytes":40,"there_bytes":30,"largest":20},"newer":{"files":4,"bytes":50,"there_bytes":60,"largest":20},"complete":true}]}
                """u8.ToArray(), token);
        });
        Require(compared is { Existing: ExistingKind.Folder, Size.Exact: 190 } &&
            compared.Replaces(ExistingFiles.UpdateNewer).All.Exact == 3 && compared.Keeps(ExistingFiles.UpdateNewer).Newer.Exact == 4 &&
            compared.Uses(ExistingFiles.UpdateNewer).Most == 110 && compared.Uses(ExistingFiles.Skip).Most == 100 &&
            compared.Uses(ExistingFiles.KeepBoth).Most == 190, "The facts must say what each rule replaces, keeps and writes.");

        var older = await ReadAsync(async (frames, token) =>
        {
            await GreetAsync(frames, token);
            _ = await frames.ReceiveAsync(token);
            await SendControlAsync(frames, """{"t":"Error","code":"UnknownRequest","message":"unknown variant"}"""u8.ToArray(), token);
        });
        Require(older.Replaces(ExistingFiles.UpdateNewer).All is { Least: 0, Exact: null } && older.Uses(ExistingFiles.UpdateNewer).Exact is null,
            "Without a comparison the numbers must be unknown and not zero.");

        async Task<EntryCost> ReadAsync(Func<Frames, CancellationToken, Task> compare)
        {
            var asked = 0;
            return await ExchangeAsync(async (client, token) =>
            {
                // Only the comparison reaches the service of this check; the question for the folder's size finds none.
                var operations = new FileOperations(client);
                var facts = await operations.ReadTransferFactsAsync(new(source, destination, [photos], ExistingFiles.UpdateNewer),
                    FileOperationKind.Copy, token);
                await operations.ShutdownAsync();
                Require(facts is { Refusal: null, WaitsFor: null, Drive.Free: > 0 }, "The facts must name the drive and its free space.");
                return facts.Entries.Single();
            }, async (frames, token) =>
            {
                Require(Interlocked.Increment(ref asked) == 1, "One question must cover all selected folders.");
                await compare(frames, token);
            });
        }
    }
    finally
    {
        root.Delete(recursive: true);
    }
}

static async Task CheckTransferWhileIndexWaitsAsync()
{
    var root = Directory.CreateTempSubdirectory("pSyCo-HeldIndex-");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var pending = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
    var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var requests = 0;
    var ended = 0;
    var operations = new FileOperations(new IndexClient(async token =>
    {
        if (Interlocked.Increment(ref requests) == 2)
            opened.TrySetResult();
        try
        {
            return await pending.Task.WaitAsync(token);
        }
        finally
        {
            if (Interlocked.Increment(ref ended) == 2)
                canceled.TrySetResult();
        }
    }));

    try
    {
        var source = root.CreateSubdirectory("source").FullName;
        var destination = root.CreateSubdirectory("destination").FullName;
        File.WriteAllText(Path.Join(source, "ready.txt"), "copy now");
        File.WriteAllText(Path.Join(source, "replace.txt"), "incoming");
        var protectedPath = Path.Join(destination, "replace.txt");
        File.WriteAllText(protectedPath, "keep");
        File.SetAttributes(protectedPath, FileAttributes.Hidden);

        var sync = operations.StartSync(source, destination, deadline.Token);
        var snapshot = sync.ReadProgress();
        while (!snapshot.Ended && snapshot.Progress is not { Counts.Completed: 1, Questions.Count: 1 })
        {
            await sync.WaitForProgressAsync(snapshot, deadline.Token);
            snapshot = sync.ReadProgress();
        }
        await opened.Task.WaitAsync(deadline.Token);
        Require(!snapshot.Ended && Volatile.Read(ref ended) == 0 &&
            File.ReadAllText(Path.Join(destination, "ready.txt")) == "copy now",
            "The first copy waited for an index request to complete.");
        Require(sync.Answer(snapshot.Progress.Questions.Keys.Single(), TransferDecision.Skip), "The transfer did not accept Skip.");
        var report = await sync.Completion.WaitAsync(deadline.Token);
        await canceled.Task.WaitAsync(deadline.Token);
        Require(report is { Stopped: false, Counts: { Completed: 1, Skipped: 1 } } && File.ReadAllText(protectedPath) == "keep",
            "A stalled index prevented the operation from finishing.");
    }
    finally
    {
        deadline.Cancel();
        await operations.ShutdownAsync();
        root.Delete(recursive: true);
    }
}

static async Task<T> ExchangeAsync<T>(
    Func<IndexClient, CancellationToken, Task<T>> request,
    params Func<Frames, CancellationToken, Task>[] answers)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var names = answers.Select(_ => $"commander-index-check-{Guid.NewGuid():N}").ToArray();
    var servers = new List<NamedPipeServerStream>(names.Length);
    int next = 0;
    try
    {
        foreach (var name in names)
            servers.Add(new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly));
        var responses = Task.WhenAll(servers.Select((server, index) => ServeAsync(server, answers[index])));
        var result = request(new IndexClient(ConnectAsync), deadline.Token);
        await Task.WhenAll(result, responses);
        return await result;
    }
    finally
    {
        foreach (var server in servers)
            await server.DisposeAsync();
    }

    async Task ServeAsync(NamedPipeServerStream server, Func<Frames, CancellationToken, Task> answer)
    {
        await server.WaitForConnectionAsync(deadline.Token);
        await answer(new Frames(server), deadline.Token);
    }

    async Task<Stream> ConnectAsync(CancellationToken token)
    {
        var index = Interlocked.Increment(ref next) - 1;
        if (index >= names.Length)
            throw new IOException("The client requested an unexpected connection.");
        var pipe = new NamedPipeClientStream(".", names[index], PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(token);
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }
}

static async Task GreetAsync(Frames frames, CancellationToken token)
{
    using var document = JsonDocument.Parse(await frames.ReceiveAsync(token));
    var request = document.RootElement;
    Require(request.GetProperty("t").GetString() == "Hello" &&
        request.GetProperty("proto_min").GetUInt16() == IndexClient.ProtocolVersion &&
        request.GetProperty("proto_max").GetUInt16() == IndexClient.ProtocolVersion, "Expected exact-version negotiation.");
    await SendControlAsync(frames, """{"t":"Hello","proto":22,"server":"fixture","ready":true}"""u8.ToArray(), token);
}

static ValueTask SendControlAsync(Frames frames, byte[] json, CancellationToken token)
{
    var payload = new byte[1 + json.Length];
    json.CopyTo(payload, 1);
    return frames.SendAsync(payload, token);
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

enum SearchFixture
{
    First,
    Second,
    Gone,
    Details
}
