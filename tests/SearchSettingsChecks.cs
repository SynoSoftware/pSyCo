using System.Collections.Immutable;
using Syno.Files;
using Syno.Index;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;

/// <summary>
/// The settings ported from gozler-ui that a person would see go wrong: search as you type, what an empty box lists,
/// whether Select by mask takes folders, which items Search's row menu shows, and that a settings file from an earlier
/// version keeps today's behaviour.
/// </summary>
static class SearchSettingsChecks
{
    internal static async Task CheckAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await CheckEarlierFileAsync();
        await CheckRowMenuFileAsync();
        CheckRowMenu();
        try
        {
            await CheckTypingAsync(deadline.Token);
            await CheckEmptyBoxAsync(deadline.Token);
            await CheckMaskFoldersAsync(deadline.Token);
        }
        finally
        {
            Search.SearchesAsYouType = true;
            Search.ListsEverythingWhenEmpty = false;
            Tab.MaskSelectsFolders = true;
        }
    }

    private static async Task CheckEarlierFileAsync()
    {
        var folder = Directory.CreateTempSubdirectory("pSyCo-SearchSettings-");
        try
        {
            var path = Path.Join(folder.FullName, "settings.json");
            await File.WriteAllTextAsync(path, """{ "theme": "Dark" }""");
            Check((await PreferencesFile.OpenAsync(folder.FullName)).Current is
                {
                    SearchAsYouType: true, ShowEverythingWhenEmpty: false, SelectQueryOnClick: false,
                    SelectQueryOnActivation: false, MaskSelectsFolders: true
                },
                "A settings file from an earlier version changed how Search's box or Select by mask behaves.");

            await File.WriteAllTextAsync(path, """{ "theme": "Dark", "searchAsYouType": "no", "maskSelectsFolders": false }""");
            var file = await PreferencesFile.OpenAsync(folder.FullName);
            Check(file.LoadError is null && file.Current is { Theme: Theme.Dark, SearchAsYouType: true, MaskSelectsFolders: false },
                "A search setting this version cannot read did not fall back alone.");

            await file.UpdateAsync(current => current with { SearchAsYouType = false, ShowEverythingWhenEmpty = true });
            var restarted = await PreferencesFile.OpenAsync(folder.FullName);
            Check(restarted.LoadError is null && restarted.Current is
                { SearchAsYouType: false, ShowEverythingWhenEmpty: true, MaskSelectsFolders: false },
                "The search settings did not survive a restart.");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>
    /// The row menu's choices: a file from an earlier version keeps every item shown, a value or an item this version
    /// cannot read changes nothing else and an unknown item survives a save, and the choices survive a restart.
    /// </summary>
    private static async Task CheckRowMenuFileAsync()
    {
        var folder = Directory.CreateTempSubdirectory("pSyCo-RowMenu-");
        try
        {
            var path = Path.Join(folder.FullName, "settings.json");
            await File.WriteAllTextAsync(path, """{ "theme": "Dark" }""");
            Check((await PreferencesFile.OpenAsync(folder.FullName)).Current.SearchMenu.IsEmpty,
                "A settings file from an earlier version hid an item of Search's row menu.");

            await File.WriteAllTextAsync(path,
                """{ "searchMenu": { "Delete": "Hidden", "Properties": "Sometimes", "CopyNames": 2, "Explore": "Hidden" } }""");
            var file = await PreferencesFile.OpenAsync(folder.FullName);
            var read = file.Current.SearchMenu;
            Check(file.LoadError is null && read.Count == 3 && read[SearchMenuItem.Delete] == MenuItemVisibility.Hidden &&
                read[SearchMenuItem.Properties] == MenuItemVisibility.Shown && read[SearchMenuItem.CopyNames] == MenuItemVisibility.Shown,
                "A row menu choice this version cannot read did not fall back to Show alone.");

            await file.UpdateAsync(current => current with
            {
                SearchMenu = current.SearchMenu.SetItem(SearchMenuItem.CopyNames, MenuItemVisibility.WithShift)
            });
            var restarted = await PreferencesFile.OpenAsync(folder.FullName);
            Check(restarted.LoadError is null &&
                restarted.Current.SearchMenu.GetValueOrDefault(SearchMenuItem.CopyNames) == MenuItemVisibility.WithShift &&
                restarted.Current.SearchMenu.GetValueOrDefault(SearchMenuItem.Delete) == MenuItemVisibility.Hidden,
                "The row menu's choices did not survive a restart.");
            Check((await File.ReadAllTextAsync(path)).Contains("\"Explore\""),
                "A save lost a row menu item that a later version wrote.");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Which items and separators the row menu shows, from the choices, Shift and the row's kind.</summary>
    private static void CheckRowMenu()
    {
        // The row menu's order on the Search page; null for a separator.
        SearchMenuItem?[] menu =
        [
            SearchMenuItem.OpenFolders, SearchMenuItem.OpenFiles, SearchMenuItem.ShowInCommander, SearchMenuItem.OpenLocation, null,
            SearchMenuItem.CopyPaths, SearchMenuItem.CopyNames, SearchMenuItem.CopyToFolder, SearchMenuItem.MoveToFolder,
            SearchMenuItem.Delete, null, SearchMenuItem.Properties
        ];
        var none = ImmutableDictionary<SearchMenuItem, MenuItemVisibility>.Empty;
        ImmutableDictionary<SearchMenuItem, MenuItemVisibility> With(params SearchMenuItem[] items) =>
            items.Aggregate(none, (choices, item) => choices.SetItem(item, MenuItemVisibility.Hidden));
        string Shown(ImmutableDictionary<SearchMenuItem, MenuItemVisibility> choices, bool shift = false, bool folder = false) =>
            string.Concat(RowMenu.Shown(menu, choices, shift, folder).Select(shown => shown ? '1' : '0'));

        Check(Shown(none) == "011111111111", "With no choice made, the row menu on a file did not show today's items.");
        Check(Shown(none, folder: true) == "101111111111", "The row menu on a folder did not take Open (folders)'s choice.");
        Check(Shown(With(SearchMenuItem.OpenFolders), folder: true) == "001111111111",
            "Open showed on a folder that Open (folders) hides.");
        Check(Shown(With(SearchMenuItem.CopyPaths, SearchMenuItem.CopyNames, SearchMenuItem.CopyToFolder,
                SearchMenuItem.MoveToFolder, SearchMenuItem.Delete)) == "011100000011",
            "A hidden group left two separators side by side.");
        Check(Shown(With(SearchMenuItem.Properties)) == "011111111100", "A hidden last item left a separator at the menu's end.");
        Check(Shown(With(SearchMenuItem.OpenFiles, SearchMenuItem.ShowInCommander, SearchMenuItem.OpenLocation)) == "000001111111",
            "A hidden first group left a separator at the menu's top.");

        var shiftDelete = none.SetItem(SearchMenuItem.Delete, MenuItemVisibility.WithShift);
        Check(Shown(shiftDelete) == "011111111011" && Shown(shiftDelete, shift: true) == "011111111111",
            "An item shown only with Shift did not follow Shift.");
        Check(!RowMenu.Shown(menu, With(Enum.GetValues<SearchMenuItem>()), shift: true, folder: false).Contains(true),
            "With every item hidden, the row menu still had something to show.");
    }

    /// <summary>Off, typing searches nothing, and Enter, which runs Refresh, searches for the typed text.</summary>
    private static async Task CheckTypingAsync(CancellationToken token)
    {
        Search.SearchesAsYouType = false;
        var index = new FakeIndex();
        var search = new Search(index, SearchChecks.OnSearchPage(), _ => Task.CompletedTask);
        try
        {
            await search.FindAsync("report").WaitAsync(token);
            Check(index.Opened == 0 && search.State == SearchState.Waiting,
                "With search as you type off, typing ran a search.");
            await search.RefreshAsync().WaitAsync(token);
            Check(index.Opened == 1 && search.State == SearchState.Found && search.Text == "report",
                "With search as you type off, Enter did not search for the typed text.");

            Search.SearchesAsYouType = true;
            await search.FindAsync("reports").WaitAsync(token);
            Check(index.Opened == 2, "With search as you type on, typing did not search.");
        }
        finally
        {
            await search.CloseAsync();
        }
    }

    /// <summary>On, an empty box lists everything as soon as Search opens; turned off, the list empties.</summary>
    private static async Task CheckEmptyBoxAsync(CancellationToken token)
    {
        Search.ListsEverythingWhenEmpty = true;
        var index = new FakeIndex();
        var search = new Search(index, SearchChecks.OnSearchPage(), _ => Task.CompletedTask);
        try
        {
            await WaitUntilAsync(() => search.State == SearchState.Found, token);
            Check(index.Opened == 1 && search.Rows.Count == FakeIndex.Total,
                "An empty box did not list every file when the setting is on.");

            Search.ListsEverythingWhenEmpty = false;
            await search.ApplyEmptyBoxAsync().WaitAsync(token);
            Check(search.State == SearchState.Waiting && search.Rows.Count == 0,
                "Turning the setting off left every file listed under an empty box.");

            await search.FindAsync("report").WaitAsync(token);
            var opened = index.Opened;
            Search.ListsEverythingWhenEmpty = true;
            await search.ApplyEmptyBoxAsync().WaitAsync(token);
            Check(index.Opened == opened && search.State == SearchState.Found,
                "Changing the empty-box setting searched again while the box holds text.");
        }
        finally
        {
            await search.CloseAsync();
        }
    }

    /// <summary>Off, Select by mask leaves a matching folder as it is, and Unselect still takes it out.</summary>
    private static async Task CheckMaskFoldersAsync(CancellationToken token)
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-MaskFolders-");
        var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
        var tab = commander.Left;
        IReadOnlyList<EntryRow> requested = [];
        tab.MarksRequested += (_, marks) => requested = marks;
        try
        {
            root.CreateSubdirectory("report");
            File.WriteAllText(Path.Join(root.FullName, "report.txt"), "file");
            File.WriteAllText(Path.Join(root.FullName, "other.log"), "other");
            Check(await tab.NavigateAsync(root.FullName).WaitAsync(token), "The mask fixture folder did not open.");
            var mask = NameMask.Parse("report*") ?? throw new InvalidOperationException("The fixture mask did not parse.");
            var folder = tab.Rows.Single(row => row.Name == "report");
            var file = tab.Rows.Single(row => row.Name == "report.txt");

            Tab.MaskSelectsFolders = false;
            tab.MarkMatching(mask, select: true);
            Check(requested is [var only] && ReferenceEquals(only, file),
                "With folders left out, Select by mask marked a folder.");

            tab.SetMarksAndFocus([folder, file], null);
            tab.MarkMatching(mask, select: false);
            Check(requested.Count == 0, "Unselect by mask left a matching folder marked.");

            Tab.MaskSelectsFolders = true;
            tab.SetMarksAndFocus([], null);
            tab.MarkMatching(mask, select: true);
            Check(requested.Count == 2 && requested.Contains(folder) && requested.Contains(file),
                "With folders included, Select by mask did not mark the matching folder.");
        }
        finally
        {
            tab.Close();
            commander.Right.Close();
            root.Delete(recursive: true);
        }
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

    /// <summary>An index that answers every query with the same few files.</summary>
    private sealed class FakeIndex : IResultSource
    {
        internal const int Total = 3;

        internal int Opened { get; private set; }

        public Task<SearchOpening> OpenAsync(SearchQuery query, SearchSort order, SearchFields fields,
            CancellationToken cancellationToken)
        {
            Opened++;
            return Task.FromResult<SearchOpening>(new SearchOpening.Indexed(query, order, Answer()));
        }

        public Task<SearchOpening> ReadAsync(SearchOpening.Indexed current, SearchRange range, bool checkMatches,
            SearchFields fields, CancellationToken cancellationToken) =>
            Task.FromResult<SearchOpening>(current with { Page = Answer() });

        public Task<SearchOpening> SortAsync(SearchOpening.Indexed current, SearchSort order, SearchRange range,
            SearchFields fields, CancellationToken cancellationToken) =>
            Task.FromResult<SearchOpening>(current with { Order = order, Page = Answer() });

        public Task<SearchOpening> RefreshAsync(SearchOpening.Indexed current, SearchRange range, SearchFields fields,
            CancellationToken cancellationToken) =>
            Task.FromResult<SearchOpening>(current with { Page = Answer() });

        public Task<SearchExportOutcome> ExportAsync(SearchQuery query, SearchExport export, IProgress<ulong> progress,
            CancellationToken cancellationToken) =>
            Task.FromResult<SearchExportOutcome>(new SearchExportOutcome.Cancelled());

        private static SearchPage Answer() => new(0, Total,
            [.. Enumerable.Range(0, Total).Select(position => new SearchRow($@"C:\found\{position}.txt", false, 1, null, null, null))],
            new SearchSnapshot(1u), IndexReady: true, HasIncompleteCoverage: false, HasPendingMetadata: false,
            MatchesChanged: false, [], [], []);
    }
}
