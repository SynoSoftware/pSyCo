using System.Collections.Immutable;
using Syno.Files;
using Syno.Index;
using Syno.SyCo;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;
using Windows.System;

/// <summary>Search's lasting rules, driven through a fake index so no gozlerd runs.</summary>
static class SearchChecks
{
    internal static async Task CheckAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;

        var offline = new Search(new FileSearch(index: null), OnSearchPage(), _ => Task.CompletedTask);
        await offline.FindAsync("report").WaitAsync(token);
        Check(offline.State == SearchState.Unavailable && offline.CanRetry && offline.Rows.Count == 0 &&
              offline.EmptyDetail.Length > 0, "A search without the index did not say why it can't search.");

        var index = new FakeIndex(total: 1_000);
        var shell = OnSearchPage();
        var search = new Search(index, shell, _ => Task.CompletedTask);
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
        shell.Show(PageId.Settings);
        held.Reply.SetResult(index.Answer(0, label: "hidden"));
        await hidden.WaitAsync(token);
        Check(ReferenceEquals(search.Rows, shown), "A reply that arrived while Search was hidden was shown.");
        shell.Back();
        await WaitUntilAsync(() => search.Text == "gamma" && !ReferenceEquals(search.Rows, shown), token);
        Check(search.State == SearchState.Found, "Showing Search again did not search for the typed text.");

        var version = search.ListVersion;
        await search.SortAsync(new SearchSort(SearchSortKey.Size, Descending: true)).WaitAsync(token);
        Check(index.Sorts == 1 && search.ListVersion == version + 1,
            "A new order did not reorder the answer through the index as a new list.");

        var broad = new Search(new FakeIndex(total: 250_000), OnSearchPage(), _ => Task.CompletedTask);
        await broad.FindAsync("a").WaitAsync(token);
        Check(broad.Rows.Count == Search.RowLimit && broad.Summary == $"First {Search.RowLimit:N0} of {250_000:N0} results",
            "A broad answer held more rows than the limit or hid how many it left out.");
        await broad.ReadVisibleAsync([broad.Rows[^1]]).WaitAsync(token);
        Check(broad.Rows[^1].Name == $"{Search.RowLimit - 1}.txt", "The last listed row of a broad answer was not read.");
        await broad.CloseAsync();

        held = index.Hold();
        var opened = index.Opened;
        var unmatched = search.SetMatchAsync(QueryMatch.Anywhere, matchCase: true, matchPath: false);
        await held.Started.Task.WaitAsync(token);
        await search.SetMatchAsync(QueryMatch.WholeWords, matchCase: true, matchPath: false).WaitAsync(token);
        shown = search.Rows;
        held.Reply.SetResult(index.Answer(0, label: "unmatched"));
        await unmatched.WaitAsync(token);
        Check(index.Opened == opened + 2 && ReferenceEquals(search.Rows, shown) && search.Rows[0].Folder != @"C:\unmatched",
            "A match option did not search again, or the reply for the older options replaced the newer results.");

        await search.FindAsync(string.Empty).WaitAsync(token);
        Check(search.State == SearchState.Waiting && search.Rows.Count == 0, "Clearing the box kept the results.");
        await search.CloseAsync();

        await CheckSelectionAsync(token);
        await CheckFiltersAsync(token);
        await CheckSavedFiltersAsync(token);
        await CheckRefreshAsync(token);
        await CheckDeleteAsync(token);
        await CheckInspectorAsync(token);
    }

    /// <summary>The inspector below the results, on real temporary files: it reads nothing while its pane is hidden,
    /// drops the read of a result the selection left, shows each result at its own path, and totals several.</summary>
    private static async Task CheckInspectorAsync(CancellationToken token)
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-SearchInspector-");
        // The fake index answers the first window from "open1" and later windows from "read".
        var first = Directory.CreateDirectory(Path.Join(root.FullName, "open1")).FullName;
        var later = Directory.CreateDirectory(Path.Join(root.FullName, "read")).FullName;
        File.WriteAllText(Path.Join(first, "0.txt"), "zero");
        File.WriteAllText(Path.Join(first, "1.txt"), "one");
        File.WriteAllText(Path.Join(first, "2.txt"), "two");
        File.WriteAllText(Path.Join(later, "300.txt"), "three hundred");
        var search = new Search(new FakeIndex(total: 1_000) { Root = root.FullName }, OnSearchPage(), _ => Task.CompletedTask);
        var inspector = new Inspector(offersPanelCommands: false);
        List<string> pages = [];
        inspector.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(Inspector.Preview) && inspector.Preview is InspectorPreview.Page page)
                pages.Add(page.Text);
        };
        try
        {
            await search.FindAsync("report").WaitAsync(token);
            var rows = search.Rows;
            await search.ReadVisibleAsync([rows[300]]).WaitAsync(token);

            await search.SelectAsync([rows[0]], rows[0]).WaitAsync(token);
            Check(inspector.Preview is null && inspector.Facts.IsEmpty, "The inspector took a selection on Search while its pane was hidden.");
            // The pane shows and hides again before the selection settles: the read of 0.txt must end there.
            inspector.Follow(search);
            inspector.Follow(null);
            await search.SelectAsync([rows[1]], rows[1]).WaitAsync(token);
            Check(inspector.Title == "0.txt", "A hidden inspector followed the selection on Search.");

            inspector.Follow(search);
            await WaitUntilAsync(() => inspector.Preview is InspectorPreview.Page, token);
            Check(pages is ["one"] && inspector.Title == "1.txt" && inspector.Facts.Contains(new("Path", Path.Join(first, "1.txt"))),
                "A hidden pane's read showed, or the pane did not read the selected result when it showed again.");

            await search.SelectAsync([rows[2]], rows[2]).WaitAsync(token);
            await search.SelectAsync([rows[300]], rows[300]).WaitAsync(token);
            await WaitUntilAsync(() => inspector.Title == "300.txt" && inspector.Preview is InspectorPreview.Page, token);
            Check(pages is ["one", "three hundred"], "The read of a result the selection left showed.");
            Check(inspector.Facts.Contains(new("Path", Path.Join(later, "300.txt"))),
                "A result in another folder did not show its own path.");

            await search.SelectAsync([rows[0], rows[1], rows[99]], rows[0]).WaitAsync(token);
            await WaitUntilAsync(() => inspector.Preview is InspectorPreview.Message, token);
            Check(inspector.Title == "3 selected" &&
                  inspector.Preview is InspectorPreview.Message { Text: "3 files, 1 B, 1 size unknown" },
                "Several selected results did not show their count, their known size and the sizes the index lacks.");
        }
        finally
        {
            inspector.Follow(null);
            await search.CloseAsync();
            root.Delete(recursive: true);
        }
    }

    /// <summary>Delete from the results acts only on the files the person selected, takes each file
    /// once, and asks for the typed word when a selected row is not on screen.</summary>
    private static async Task CheckDeleteAsync(CancellationToken token)
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-SearchDelete-");
        var folder = Path.Join(root.FullName, "open1");
        Directory.CreateDirectory(folder);
        foreach (var name in Enumerable.Range(0, 10).Select(static number => $"{number}.txt").Append("new0.txt"))
            File.WriteAllText(Path.Join(folder, name), name);
        string FileOf(string name) => Path.Join(folder, name);

        var commander = new Commander(TabChecks.Opened(root.FullName, root.FullName),
            new Engine(new Folders(index: null)));
        List<DeletePrompt> prompts = [];
        var operations = new Operations(commander, FileOperations.OpenAsync(Path.Join(root.FullName, "recovery"),
            cancellationToken: token), prompt =>
        {
            prompts.Add(prompt);
            return Task.FromResult(prompt.Results is { HasUnseen: true } ? DeleteChoice.Cancel : DeleteChoice.Delete);
        }, message => throw new InvalidOperationException(message));
        var index = new FakeIndex(total: 10) { Root = root.FullName };
        var shell = OnSearchPage(_ => throw new InvalidOperationException("Delete on the Search page acted on the panel."));
        var search = new Search(index, shell, _ => Task.CompletedTask, operations);
        shell.SetResults(search);
        shell.Commands.SetShortcuts(ImmutableDictionary<CommandId, ImmutableArray<Shortcut>>.Empty.Add(CommandId.Delete, [new(VirtualKey.F9)]));
        var delete = shell.Commands.All.Single(command => command.Id == CommandId.Delete);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        operations.Ended += _ => ended.TrySetResult();
        try
        {
            await search.FindAsync("report").WaitAsync(token);
            var rows = search.Rows;
            await search.ReadVisibleAsync([.. rows]).WaitAsync(token);
            Check(!delete.LastAnswer, "Delete was on with no result selected.");
            await search.SelectAsync([rows[5], rows[7]], rows[5]).WaitAsync(token);
            Check(delete.LastAnswer && ReferenceEquals(shell.Commands.Resolve(new(VirtualKey.F9), editingText: true), delete) &&
                  shell.Commands.Resolve(new(VirtualKey.F8), editingText: false) is null,
                "The Search page did not follow the key that the person gave to Delete.");
            index.Inserted = 1;
            await search.RefreshAsync().WaitAsync(token);
            await search.DeleteAsync().WaitAsync(token);
            await ended.Task.WaitAsync(token);
            Check(prompts is [{ Entries: [{ Name: "5.txt" }], Results.HasUnseen: false }] && !File.Exists(FileOf("5.txt")) &&
                  File.Exists(FileOf("4.txt")) && File.Exists(FileOf("6.txt")) && File.Exists(FileOf("7.txt")),
                "A Delete after a refresh acted on files the refresh moved into the selected positions.");

            await search.SelectAsync([rows[6]], rows[6]).WaitAsync(token);
            await search.DeleteAsync().WaitAsync(token);
            Check(prompts.Count == 1 && rows[6].IsTaken && !search.CanOperate,
                "A row that a Delete took was offered to a second Delete.");

            await search.ReadVisibleAsync([rows[0]]).WaitAsync(token);
            await search.SelectAsync([rows[1], rows[2]], rows[1]).WaitAsync(token);
            await search.DeleteAsync().WaitAsync(token);
            Check(prompts is [_, { Results.HasUnseen: true }] && File.Exists(FileOf("0.txt")) && File.Exists(FileOf("1.txt")) &&
                  ResultsDelete.Confirms(" Delete") && !ResultsDelete.Confirms("delet"),
                "A Delete of rows that were not on screen skipped the typed word.");

            // The index may list a deleted file until it applies the change, so only an entry still on disk shows plain.
            await search.ReadVisibleAsync([.. rows]).WaitAsync(token);
            var locked = rows.Single(row => row.Name == "8.txt");
            var deleted = rows.Single(row => row.Name == "5.txt");
            var opened = index.Opened;
            ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (File.Open(FileOf("8.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await search.SelectAsync([locked], locked).WaitAsync(token);
                await search.DeleteAsync().WaitAsync(token);
                await ended.Task.WaitAsync(token);
                await WaitUntilAsync(() => !locked.IsTaken, token);
                Check(prompts.Count == 3 && File.Exists(FileOf("8.txt")) && deleted.IsTaken && index.Opened == opened,
                    "After a Delete that left its file on disk, the row stayed struck through until the next search, " +
                    "or a deleted file's row lost its strike.");
            }

            // A Delete of the folder from a panel strikes through the results below it.
            var below = rows.Single(row => row.Name == "0.txt");
            var panel = commander.Left;
            Check(await panel.NavigateAsync(root.FullName).WaitAsync(token), "The folder above the results did not open.");
            var holder = panel.Rows.Single(row => row.Name == "open1");
            panel.SetMarksAndFocus([holder], holder);
            ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await operations.DeleteAsync(panel).WaitAsync(token);
            await ended.Task.WaitAsync(token);
            Check(!Directory.Exists(folder), "The panel's Delete did not delete the folder of the results.");
            await WaitUntilAsync(() => below.IsTaken, token);
        }
        finally
        {
            await search.CloseAsync();
            await operations.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
            commander.Left.Close();
            commander.Right.Close();
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckSelectionAsync(CancellationToken token)
    {
        var index = new FakeIndex(total: 1_000);
        var search = new Search(index, OnSearchPage(), _ => Task.CompletedTask);
        await search.FindAsync("report").WaitAsync(token);
        var rows = search.Rows;
        await search.SelectAsync([rows[1], rows[2], rows[99], rows[600]], rows[1]).WaitAsync(token);
        Check(index.Reads.Contains(new SearchRange(512, 256)) && rows[600].Name == "600.txt",
            "A selected row that was never on screen was not read.");
        Check(search.SelectionSummary == "4 selected, 603 B, 1 size unknown" && search.CanCopy && !search.CanShowProperties,
            "The selection did not total the known sizes and count the unknown one.");

        await search.SelectAsync([rows[3]], rows[3]).WaitAsync(token);
        Check(search.CanShowProperties && search.CanOpenLocation, "One read entry could not show its properties or location.");
        await search.CloseAsync();
    }

    /// <summary>A filter narrows the query that is sent, shows as search text while it is set, and Clear
    /// filters sends the plain typed query again.</summary>
    private static async Task CheckFiltersAsync(CancellationToken token)
    {
        var index = new FakeIndex(total: 10);
        var search = new Search(index, OnSearchPage(), _ => Task.CompletedTask);
        await search.FindAsync("report").WaitAsync(token);
        await search.SetFiltersAsync(search.Filters with { Location = @"C:\Work", DirectChildren = true, Kind = KindFilter.Folders })
            .WaitAsync(token);
        Check(index.LastQuery is { Scope: @"C:\Work", DirectChildren: true },
            "A Location filter did not limit the query that was sent.");
        Check(search.HasFilters && search.FilterText == @"parent:C:\Work folder:", "A set filter was not shown as search text.");

        var opened = index.Opened;
        await search.ClearFiltersAsync().WaitAsync(token);
        Check(index.Opened == opened + 1 && index.LastQuery is { Scope: null, DirectChildren: false } && !search.HasFilters &&
              search.FilterText.Length == 0 && search.State == SearchState.Found,
            "Clear filters did not search again for the plain typed text.");

        await search.SetFiltersAsync(search.Filters with
        {
            Modified = ModifiedFilter.Custom, ModifiedFrom = new DateOnly(2026, 2, 1), ModifiedTo = new DateOnly(2026, 1, 1)
        }).WaitAsync(token);
        Check(search.IsNoticeError && !search.Notice.StartsWith("Column ", StringComparison.Ordinal),
            "A filter that does not parse named a column of text the person did not type.");
        await search.CloseAsync();

        // Without the index, the Location folder is walked on disk with the same clauses.
        var root = Directory.CreateTempSubdirectory("pSyCo-SearchFilters-");
        Directory.CreateDirectory(Path.Join(root.FullName, "sub"));
        File.WriteAllText(Path.Join(root.FullName, "a.txt"), "a");
        var disk = new Search(new FileSearch(index: null), OnSearchPage(), _ => Task.CompletedTask);
        try
        {
            await disk.SetFiltersAsync(SearchFilters.None with { Location = root.FullName }).WaitAsync(token);
            Check(disk.State == SearchState.Found && disk.Rows.Any(row => row.Name == "sub") && disk.Rows.Any(row => row.Name == "a.txt"),
                "A Location filter with no typed text did not list the folder's entries.");
            await disk.SetFiltersAsync(disk.Filters with { Kind = KindFilter.Folders }).WaitAsync(token);
            Check(disk.Rows is [{ Name: "sub" }], "The Folders filter did not narrow the results to folders.");
        }
        finally
        {
            await disk.CloseAsync();
            root.Delete(recursive: true);
        }
    }

    /// <summary>The filter pane kept across a restart searches with the same query, several attributes combine,
    /// Clear filters keeps the latest folders, and a start request's filters are not kept.</summary>
    private static async Task CheckSavedFiltersAsync(CancellationToken token)
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-SearchSavedFilters-");
        var index = new FakeIndex(total: 10);
        var search = new Search(index, OnSearchPage(), _ => Task.CompletedTask);
        Search? restored = null;
        try
        {
            search.ShowFilterPane(true);
            foreach (var number in Enumerable.Range(1, 6))
                await search.ChooseFolderAsync($@"C:\Work{number}").WaitAsync(token);
            await search.SetFiltersAsync(search.Filters with
            {
                DirectChildren = true,
                Kind = KindFilter.Pictures,
                Size = SizeFilter.Custom,
                MinimumSize = 2,
                SizeUnit = SizeUnit.Gigabytes,
                Attributes = search.Filters.Attributes.With(FileAttributes.Hidden, AttributeChoice.Only)
                    .With(FileAttributes.System, AttributeChoice.Exclude)
            }).WaitAsync(token);
            var query = search.FilterText;
            Check(query == @"parent:C:\Work6 pic: size:>=2gb attrib:h !attrib:s",
                "Two attribute choices did not each add their clause: " + query);
            Check(search.SavedFilterPane.LatestFolders.SequenceEqual([@"C:\Work2", @"C:\Work3", @"C:\Work4", @"C:\Work5", @"C:\Work6"]),
                "The Location list did not keep the 5 latest chosen folders, oldest leaving first.");

            await search.TakeRequestAsync(new StartAction.Search("report", @"D:\Elsewhere")).WaitAsync(token);
            var file = new ViewStateFile(root.FullName);
            await file.SaveAsync(new ViewState { SearchFilterPane = search.SavedFilterPane }).WaitAsync(token);
            var load = await file.LoadAsync().WaitAsync(token);
            restored = new Search(index, OnSearchPage(), _ => Task.CompletedTask, filterPane: load.State.SearchFilterPane);
            Check(load.Error is null && restored.FilterText == query && restored.IsFilterPaneOpen &&
                  restored.SavedFilterPane.LatestFolders.SequenceEqual(search.SavedFilterPane.LatestFolders),
                "The filter pane kept across a restart restored another query, or a start request's filters were kept: " +
                restored.FilterText);

            await restored.ClearFiltersAsync().WaitAsync(token);
            Check(!restored.HasFilters && restored.Locations.Count(location => location.Folder is not null) == 5,
                "Clear filters removed the latest chosen folders from the Location list.");
        }
        finally
        {
            await search.CloseAsync();
            if (restored is not null)
                await restored.CloseAsync();
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckRefreshAsync(CancellationToken token)
    {
        var index = new FakeIndex(total: 1_000);
        var search = new Search(index, OnSearchPage(), _ => Task.CompletedTask);
        await search.FindAsync("report").WaitAsync(token);
        var version = search.ListVersion;
        var rows = search.Rows;
        await search.ReadVisibleAsync([rows[4], rows[5], rows[6]]).WaitAsync(token);
        await search.SelectAsync([rows[5]], rows[5]).WaitAsync(token);
        ResultRow? replaced = null;
        search.SelectionReplaced += row => replaced = row;
        index.Inserted = 1;
        await search.RefreshAsync().WaitAsync(token);
        Check(search.ListVersion == version && ReferenceEquals(search.Rows[0], rows[0]) && search.Rows.Count == 1_001,
            "A refresh replaced the rows instead of taking the new matches into them.");
        Check(replaced is { Position: 6, Name: "5.txt" }, "A refresh lost the focused file that is still listed.");
        await search.CloseAsync();
    }

    /// <summary>A window model on the Search page, so a Search built with it works.</summary>
    internal static MainViewModel OnSearchPage(Func<Tab, Task>? requestDelete = null)
    {
        var shell = new MainViewModel(() => { }, new Commander(new ViewState(), new Engine(new Folders(index: null))),
            (_, _) => { }, _ => Task.FromResult<string?>(null), requestDelete);
        shell.Show(PageId.Search);
        return shell;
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

    /// <summary>An index that answers <c>total</c> rows named by position, in folders named by request.
    /// Every hundredth file's size is unknown.</summary>
    private sealed class FakeIndex(ulong total) : IResultSource
    {
        private Held? _held;

        internal List<SearchRange> Reads { get; } = [];
        internal int Opened { get; private set; }
        internal int Sorts { get; private set; }
        internal SearchQuery? LastQuery { get; private set; }

        /// <summary>The folder that holds the folders named by request.</summary>
        internal string Root { get; init; } = @"C:\";

        /// <summary>How many new files a refresh finds before the first one, in a new snapshot.</summary>
        internal uint Inserted { get; set; }

        internal Held Hold() => _held = new Held();

        public Task<SearchOpening> OpenAsync(SearchQuery query, SearchSort order, SearchFields fields,
            CancellationToken cancellationToken)
        {
            Opened++;
            LastQuery = query;
            if (_held is { } held)
            {
                _held = null;
                held.Started.SetResult();
                return ReplyAsync(held);
            }
            return Task.FromResult<SearchOpening>(new SearchOpening.Indexed(query, order, Answer(0, $"open{Opened}")));

            async Task<SearchOpening> ReplyAsync(Held waiting) =>
                new SearchOpening.Indexed(query, order, await waiting.Reply.Task);
        }

        public Task<SearchOpening> ReadAsync(SearchOpening.Indexed current, SearchRange range, bool checkMatches,
            SearchFields fields, CancellationToken cancellationToken)
        {
            Reads.Add(range);
            return Task.FromResult<SearchOpening>(current with { Page = Answer(range.Offset, "read", range.Count) });
        }

        public Task<SearchOpening> SortAsync(SearchOpening.Indexed current, SearchSort order, SearchRange range,
            SearchFields fields, CancellationToken cancellationToken)
        {
            Sorts++;
            return Task.FromResult<SearchOpening>(current with { Order = order, Page = Answer(0, "sorted") });
        }

        public Task<SearchOpening> RefreshAsync(SearchOpening.Indexed current, SearchRange range, SearchFields fields,
            CancellationToken cancellationToken)
        {
            var label = Path.GetFileName(Path.GetDirectoryName(current.Page.Rows[0].Path))!;
            return Task.FromResult<SearchOpening>(current with { Page = Answer(range.Offset, label, range.Count, Inserted) });
        }

        public Task<SearchExportOutcome> ExportAsync(SearchQuery query, SearchExport export, IProgress<ulong> progress,
            CancellationToken cancellationToken) =>
            Task.FromResult<SearchExportOutcome>(new SearchExportOutcome.Cancelled());

        internal SearchPage Answer(uint offset, string label, uint count = SearchRange.Limit, uint inserted = 0)
        {
            var listed = total + inserted;
            var rows = new List<SearchRow>();
            for (var position = (ulong)offset; position < Math.Min(listed, offset + (ulong)count); position++)
            {
                var file = position < inserted ? $"new{position}" : (position - inserted).ToString();
                ulong? bytes = position % 100 == 99 ? null : position - Math.Min(position, inserted);
                rows.Add(new SearchRow(Path.Join(Root, label, $"{file}.txt"), false, bytes, null, null, null));
            }
            return new SearchPage(offset, listed, rows, new SearchSnapshot(1u + inserted), IndexReady: true,
                HasIncompleteCoverage: false, HasPendingMetadata: false, MatchesChanged: false, [], [], []);
        }
    }

    private sealed class Held
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<SearchPage> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
