using Syno.Files;
using Syno.Index;
using Syno.SyCo;
using Syno.SyCo.ViewModels;

/// <summary>Search's lasting rules, driven through a fake index so no gozlerd runs.</summary>
static class SearchChecks
{
    internal static async Task CheckAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;

        var offline = new Search(new FileSearch(index: null), _ => Task.CompletedTask);
        await offline.FindAsync("report").WaitAsync(token);
        Check(offline.State == SearchState.Unavailable && offline.CanRetry && offline.Rows.Count == 0 &&
              offline.EmptyDetail.Length > 0, "A search without the index did not say why it can't search.");

        var index = new FakeIndex(total: 1_000);
        var search = new Search(index, _ => Task.CompletedTask);
        await search.FindAsync("report").WaitAsync(token);
        Check(search.State == SearchState.Found && search.Rows.Count == 1_000 && search.Summary == $"{1_000:N0} results" &&
              search.Rows[0].Name == "0.txt" && search.Rows[999].Name.Length == 0,
            "The first window did not list the whole answer with only its first rows read.");

        await search.ReadVisibleAsync([search.Rows[998], search.Rows[999]]).WaitAsync(token);
        Check(search.Rows[999].Name == "999.txt" && search.Rows[500].Name.Length == 0 &&
              index.Reads.SequenceEqual([new SearchRange(768, 232)]),
            "Scrolling to the last row did not read exactly the window that holds it.");

        var rows = search.Rows;
        await search.FindAsync("attrib:Q").WaitAsync(token);
        Check(ReferenceEquals(search.Rows, rows) && search.State == SearchState.Found && search.IsNoticeError &&
              search.Notice.StartsWith("Column ", StringComparison.Ordinal),
            "A query that does not parse removed the listed results or hid its column.");

        var held = index.Hold();
        var older = search.FindAsync("alpha");
        await held.Started.Task.WaitAsync(token);
        await search.FindAsync("beta").WaitAsync(token);
        var shown = search.Rows;
        held.Reply.SetResult(index.Answer(0, label: "late"));
        await older.WaitAsync(token);
        Check(ReferenceEquals(search.Rows, shown) && search.Rows[0].Folder != @"C:\late",
            "A late reply of an older query replaced the newer results.");

        held = index.Hold();
        var hidden = search.FindAsync("gamma");
        await held.Started.Task.WaitAsync(token);
        search.SetShown(false);
        held.Reply.SetResult(index.Answer(0, label: "hidden"));
        await hidden.WaitAsync(token);
        Check(ReferenceEquals(search.Rows, shown), "A reply that arrived while Search was hidden was shown.");
        search.SetShown(true);
        await WaitUntilAsync(() => search.Text == "gamma" && !ReferenceEquals(search.Rows, shown), token);
        Check(search.State == SearchState.Found, "Showing Search again did not search for the typed text.");

        var version = search.ListVersion;
        await search.SortAsync(new SearchSort(SearchSortKey.Size, Descending: true)).WaitAsync(token);
        Check(index.Sorts == 1 && search.ListVersion == version + 1,
            "A new order did not reorder the answer through the index as a new list.");

        var broad = new Search(new FakeIndex(total: 250_000), _ => Task.CompletedTask);
        await broad.FindAsync("a").WaitAsync(token);
        Check(broad.Rows.Count == Search.RowLimit && broad.Summary == $"First {Search.RowLimit:N0} of {250_000:N0} results",
            "A broad answer held more rows than the limit or hid how many it left out.");
        await broad.ReadVisibleAsync([broad.Rows[^1]]).WaitAsync(token);
        Check(broad.Rows[^1].Name == $"{Search.RowLimit - 1}.txt", "The last listed row of a broad answer was not read.");

        await search.FindAsync(string.Empty).WaitAsync(token);
        Check(search.State == SearchState.Waiting && search.Rows.Count == 0, "Clearing the box kept the results.");
        await search.CloseAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition())
        {
            token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    /// <summary>An index that answers <c>total</c> rows named by position, in folders named by request.</summary>
    private sealed class FakeIndex(ulong total) : IResultSource
    {
        private Held? _held;
        private int _opened;

        internal List<SearchRange> Reads { get; } = [];
        internal int Sorts { get; private set; }

        internal Held Hold() => _held = new Held();

        public Task<SearchOpening> OpenAsync(SearchQuery query, SearchSort order, CancellationToken cancellationToken)
        {
            _opened++;
            if (_held is { } held)
            {
                _held = null;
                held.Started.SetResult();
                return ReplyAsync(held);
            }
            return Task.FromResult<SearchOpening>(new SearchOpening.Indexed(query, order, Answer(0, $"open{_opened}")));

            async Task<SearchOpening> ReplyAsync(Held waiting) =>
                new SearchOpening.Indexed(query, order, await waiting.Reply.Task);
        }

        public Task<SearchOpening> ReadAsync(SearchOpening.Indexed current, SearchRange range,
            CancellationToken cancellationToken)
        {
            Reads.Add(range);
            return Task.FromResult<SearchOpening>(current with { Page = Answer(range.Offset, "read", range.Count) });
        }

        public Task<SearchOpening> SortAsync(SearchOpening.Indexed current, SearchSort order, SearchRange range,
            CancellationToken cancellationToken)
        {
            Sorts++;
            return Task.FromResult<SearchOpening>(current with { Order = order, Page = Answer(0, "sorted") });
        }

        internal SearchPage Answer(uint offset, string label, uint count = SearchRange.Limit)
        {
            var rows = new List<SearchRow>();
            for (var position = (ulong)offset; position < Math.Min(total, offset + (ulong)count); position++)
                rows.Add(new SearchRow($@"C:\{label}\{position}.txt", false, position, null, null, null));
            return new SearchPage(offset, total, rows, new SearchSnapshot(1u), IndexReady: true,
                HasIncompleteCoverage: false, HasPendingMetadata: false, MatchesChanged: false, [], [], []);
        }
    }

    private sealed class Held
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<SearchPage> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
