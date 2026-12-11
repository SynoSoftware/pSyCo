using System.Collections.Immutable;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;

/// <summary>A search in a panel and a panel's saved columns, on a real temporary folder without the index.</summary>
static class PanelSearchChecks
{
    internal static async Task CheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-PanelSearch-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
        var tab = commander.Left;
        string? revealed = null;
        tab.RevealRequested += (_, row) => revealed = row.Name;
        try
        {
            File.WriteAllText(Path.Join(root.FullName, "report.txt"), "top");
            File.WriteAllText(Path.Join(root.FullName, "other.log"), "other");
            var deep = root.CreateSubdirectory("Projects").CreateSubdirectory("Accounts");
            File.WriteAllText(Path.Join(deep.FullName, "report.txt"), "deep");

            await tab.NavigateAsync(root.FullName).WaitAsync(deadline.Token);
            var other = tab.Rows.Single(row => row.Name == "other.log");
            tab.SetMarksAndFocus([other], other);

            await tab.FindAsync("report").WaitAsync(deadline.Token);
            var results = tab.Rows;
            Check(tab.Search is { State: PanelSearchState.Finished } && results.Count == 2 &&
                results.All(row => row.Name == "report.txt") &&
                results.Select(row => row.Location).Order(StringComparer.Ordinal)
                    .SequenceEqual([string.Empty, Path.Join("Projects", "Accounts")]),
                "A search in the panel did not list every match below the folder with the folder that holds it.");

            var deepResult = results.Single(row => row.Location.Length > 0);
            tab.SetMarksAndFocus([deepResult], deepResult);
            Check(tab.CaptureSelection() is null && !tab.HasSelection && tab.Current is null && !tab.CanCompare,
                "An operation would act on a search result as if it were an entry of the panel's folder.");

            tab.EndSearch();
            Check(tab.Search is null && tab.Rows.Count == 3 && revealed == "other.log" &&
                tab.CaptureSelection() is { } snapshot && snapshot.SelectedPaths(deadline.Token).IsEmpty,
                "Leaving the search did not show the folder, with the cursor where it was and no result still selected.");

            await tab.FindAsync("report").WaitAsync(deadline.Token);
            await tab.NavigateAsync(deep.FullName).WaitAsync(deadline.Token);
            Check(tab.Search is null && tab.Rows.Single().Name == "report.txt" && tab.Path == deep.FullName,
                "Going to another folder left the panel showing search results.");

            await CheckColumnsAsync(root.CreateSubdirectory("state").FullName);
        }
        finally
        {
            tab.Close();
            commander.Right.Close();
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckColumnsAsync(string directory)
    {
        var store = new ViewStateFile(directory);
        var columns = new PanelColumns(["Name", "Attributes", "Extension", "Folder", "Size", "Modified"],
            ImmutableDictionary<string, bool>.Empty.Add("Attributes", true).Add("Size", false));
        await store.SaveAsync(new ViewState { LeftColumns = columns });
        var loaded = (await store.LoadAsync()).State;
        Check(loaded.LeftColumns is { } left && left.Order.SequenceEqual(columns.Order) && left.Shown.Count == 2 &&
            left.Shown["Attributes"] && !left.Shown["Size"] && loaded.RightColumns is null,
            "A panel's columns did not survive a restart.");

        var path = Path.Join(directory, "view-state.json");
        await File.WriteAllTextAsync(path, """{"activeSide":"Right","leftSort":{"column":"Size","descending":true}}""");
        var older = await store.LoadAsync();
        Check(older.Error is null && older.State.LeftColumns is null && older.State.ActiveSide == Side.Right &&
            older.State.LeftSort == new EntrySort(EntryColumn.Size, Descending: true),
            "A view state saved before panels kept their columns did not load.");

        await File.WriteAllTextAsync(path, """{"leftColumns":{"order":["Name",7,"Size"],"shown":{"Size":"yes","Attributes":true}}}""");
        var damaged = (await store.LoadAsync()).State.LeftColumns;
        Check(damaged is { } kept && kept.Order.SequenceEqual(["Name", "Size"]) && kept.Shown.Count == 1 && kept.Shown["Attributes"],
            "One unreadable column name discarded the panel's other columns.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
