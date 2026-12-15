using System.Collections.Immutable;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;

/// <summary>A search in a panel, the commands on its results, the branch view and a panel's saved columns, on real
/// temporary folders without the index.</summary>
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
                results.All(row => row.Name == "report.txt" && row.Entry.Created is not null) &&
                results.Select(row => row.Location).Order(StringComparer.Ordinal)
                    .SequenceEqual([string.Empty, Path.Join("Projects", "Accounts")]),
                "A search in the panel did not list every match below the folder with the folder that holds it.");

            var deepResult = results.Single(row => row.Location.Length > 0);
            tab.SetMarksAndFocus([deepResult], deepResult);
            Check(tab.CaptureSelection() is ResultSnapshot selection &&
                selection.SelectedPaths(deadline.Token) is [var selected] && selected == Path.Join(deep.FullName, "report.txt") &&
                tab.HasSelection && ReferenceEquals(tab.Current, deepResult) && !tab.CanCompare,
                "A command would act on a search result as if it were the entry of the same name in the panel's folder.");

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
        await CheckResultOperationsAsync();
        await CheckBranchViewAsync();
        await CheckDuplicatesAsync();
    }

    /// <summary>
    /// Find duplicates over several folders, one inside another, lists each copy once in one numbered group, names each
    /// row's folder from the folder that holds them all, and keeps the folder's own sort for the next start while the
    /// panel stands in group order.
    /// </summary>
    private static async Task CheckDuplicatesAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-PanelDuplicates-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var one = root.CreateSubdirectory("one");
        var inner = one.CreateSubdirectory("inner");
        var two = root.CreateSubdirectory("two");
        foreach (var folder in new[] { one, inner, two })
            File.WriteAllText(Path.Join(folder.FullName, "same.txt"), "the same text");
        File.WriteAllText(Path.Join(two.FullName, "other.txt"), "other text");

        var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
        var operations = new Operations(commander,
            FileOperations.OpenAsync(Path.Join(root.FullName, "recovery"), cancellationToken: deadline.Token),
            _ => Task.FromResult(DeleteChoice.Delete), message => throw new InvalidOperationException(message),
            prompt => Task.FromResult<TransferOptions?>(new TransferOptions.Items(prompt.InitialDestination, ExistingFiles.Ask)));
        commander.ObserveOperations(operations);
        var tab = commander.Left;
        try
        {
            Check(await tab.NavigateAsync(root.FullName).WaitAsync(deadline.Token), "The duplicates folder did not open.");
            var folderSort = new EntrySort(EntryColumn.Size, Descending: true);
            tab.Sort = folderSort;
            var request = new DuplicateSearch([one.FullName, inner.FullName, two.FullName, one.FullName], SameName: false,
                DuplicateContent.SameContent);
            await operations.FindDuplicatesAsync(tab, _ => Task.FromResult<DuplicateSearch?>(request)).WaitAsync(deadline.Token);
            // The panel's table sorts by group while duplicates show, and tells the tab so.
            tab.Sort = new EntrySort(EntryColumn.Group, Descending: false);

            Check(tab.Search is { Kind: PanelSearchKind.Duplicates, State: PanelSearchState.Finished } && tab.Rows.Count == 3 &&
                tab.Rows.All(row => row is DuplicateRow { Group: 1, Name: "same.txt" }) &&
                tab.Rows.Select(row => row.Location).Order(StringComparer.Ordinal)
                    .SequenceEqual(["one", Path.Join("one", "inner"), "two"]),
                "Find duplicates over a folder, a folder inside it and the same folder twice did not list each copy once.");
            Check(tab.SavedSort == folderSort,
                "While duplicates showed, the group order replaced the folder's sort that the next start uses.");
            tab.EndSearch();
            Check(tab.Sort == folderSort, "Leaving duplicates did not give the folder its own sort again.");
        }
        finally
        {
            await operations.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
            tab.Close();
            commander.Right.Close();
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Rename, Copy and Delete of search results in a panel act on each file in its own folder, never on the entry of
    /// the same name in the searched folder, and the taken rows leave the list.
    /// </summary>
    private static async Task CheckResultOperationsAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-PanelResults-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var work = root.CreateSubdirectory("work");
        var target = root.CreateSubdirectory("target");
        var accounts = work.CreateSubdirectory("Projects").CreateSubdirectory("Accounts");
        File.WriteAllText(Path.Join(work.FullName, "report.txt"), "top");
        File.WriteAllText(Path.Join(work.FullName, "report.md"), "top md");
        File.WriteAllText(Path.Join(accounts.FullName, "report.txt"), "deep");
        File.WriteAllText(Path.Join(accounts.Parent!.FullName, "report.md"), "deep md");

        var commander = new Commander(TabChecks.Opened(work.FullName, target.FullName),
            new Engine(new Folders(index: null)));
        var operations = new Operations(commander,
            FileOperations.OpenAsync(Path.Join(root.FullName, "recovery"), cancellationToken: deadline.Token),
            _ => Task.FromResult(DeleteChoice.Delete), message => throw new InvalidOperationException(message),
            prompt => Task.FromResult<TransferOptions?>(new TransferOptions.Items(prompt.InitialDestination, ExistingFiles.Ask)));
        commander.ObserveOperations(operations);
        var tab = commander.Left;
        try
        {
            Check(await tab.NavigateAsync(work.FullName).WaitAsync(deadline.Token) &&
                await commander.Right.NavigateAsync(target.FullName).WaitAsync(deadline.Token),
                "The result operation folders did not open.");
            await tab.FindAsync("report").WaitAsync(deadline.Token);
            Check(tab.Rows.Count == 4, "The search did not list the four reports below the folder.");

            var deepMarkdown = tab.Rows.Single(row => row.Name == "report.md" && row.Location == "Projects");
            tab.SetMarksAndFocus([], deepMarkdown);
            await tab.EditNameAsync(EntryNameAction.Rename, _ => Task.FromResult<string?>("draft.md")).WaitAsync(deadline.Token);
            Check(File.Exists(Path.Join(accounts.Parent.FullName, "draft.md")) &&
                File.ReadAllText(Path.Join(work.FullName, "report.md")) == "top md" &&
                !File.Exists(Path.Join(work.FullName, "draft.md")) && tab.Rows.Count == 4 &&
                tab.Rows.Any(row => row.Name == "draft.md" && row.Location == "Projects"),
                "Renaming a search result did not rename it in its own folder and keep its row.");

            var deep = tab.Rows.Single(row => row.Name == "report.txt" && row.Location.Length > 0);
            tab.SetMarksAndFocus([deep], deep);
            await RunAsync(() => operations.TransferAsync(tab, FileOperationKind.Copy));
            Check(File.ReadAllText(Path.Join(target.FullName, "report.txt")) == "deep" && tab.Rows.Count == 4,
                "Copy of a search result copied the entry of the same name in the searched folder.");

            tab.SetMarksAndFocus([deep], deep);
            await RunAsync(() => operations.DeleteAsync(tab));
            Check(!File.Exists(Path.Join(accounts.FullName, "report.txt")) &&
                File.ReadAllText(Path.Join(work.FullName, "report.txt")) == "top" &&
                tab.Rows.Count == 3 && !tab.Rows.Contains(deep) && tab.Current is null,
                "Delete of a search result deleted the entry of the same name in the searched folder, or kept its row.");

            var top = tab.Rows.Single(row => row.Name == "report.txt");
            var place = IndexOf(top);
            var returned = RowsChange(() => tab.Rows.Contains(top));
            using (File.Open(Path.Join(work.FullName, "report.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                tab.SetMarksAndFocus([top], top);
                await RunAsync(() => operations.DeleteAsync(tab));
                await returned.WaitAsync(deadline.Token);
            }
            Check(File.Exists(Path.Join(work.FullName, "report.txt")) && IndexOf(top) == place && tab.Rows.Count == 3,
                "A search result whose Delete failed did not come back in its place.");

            var topMarkdown = tab.Rows.Single(row => row.Name == "report.md" && row.Location.Length == 0);
            place = IndexOf(topMarkdown);
            tab.SetMarksAndFocus([topMarkdown], topMarkdown);
            var draft = await operations.CaptureRenameAsync(tab).WaitAsync(deadline.Token);
            Check(draft is { Rows: [_] }, "Multi-Rename did not capture the marked search result.");
            var batch = await operations.RenameAsync(draft!.Rows, [new RenameName.Changed("notes.md")]).WaitAsync(deadline.Token);
            Check(File.Exists(Path.Join(work.FullName, "notes.md")) && tab.Rows.Count == 3 &&
                tab.Rows[place] is { Name: "notes.md", Location.Length: 0 } && !tab.Rows.Contains(topMarkdown),
                "Multi-Rename of a search result did not give its row the new name in its place.");

            await operations.UndoRenameAsync(batch!, work.FullName).WaitAsync(deadline.Token);
            Check(tab.Rows[place] is { Name: "report.md", Location.Length: 0 } undone &&
                File.Exists(Path.Join(undone.Folder, undone.Name)) && !File.Exists(Path.Join(work.FullName, "notes.md")),
                "After Undo a result row names another file: the row kept the batch's name.");

            // A swap goes through a temporary name in both directions; each row must follow its own file.
            EntryRow[] pair = [.. tab.Rows.Where(row => row.Location.Length == 0)];
            tab.SetMarksAndFocus([.. pair], pair[0]);
            var swap = await operations.CaptureRenameAsync(tab).WaitAsync(deadline.Token);
            Check(swap is { Rows.Length: 2 }, "Multi-Rename did not capture the two marked search results.");
            ImmutableArray<RenameName> swapped = [.. swap!.Rows.Select(row =>
                new RenameName.Changed(row.Entry.Name == "report.txt" ? "report.md" : "report.txt"))];
            var swapBatch = await operations.RenameAsync(swap.Rows, swapped).WaitAsync(deadline.Token);
            Check(HoldOwnFiles(), "After a swap of search results a row names another file.");
            await operations.UndoRenameAsync(swapBatch!, work.FullName).WaitAsync(deadline.Token);
            Check(HoldOwnFiles() && tab.Rows.Any(row => row is { Name: "report.txt", Location.Length: 0 }),
                "After Undo a result row names another file: each row of a swap must name its own file again.");
        }
        finally
        {
            await operations.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
            tab.Close();
            commander.Right.Close();
            root.Delete(recursive: true);
        }

        // The two top files differ in size, so a row that names the other file shows a size that file does not have.
        bool HoldOwnFiles() => tab.Rows.Where(row => row.Location.Length == 0).All(row =>
            File.Exists(Path.Join(row.Folder, row.Name)) && new FileInfo(Path.Join(row.Folder, row.Name)).Length == row.Entry.Size);

        int IndexOf(EntryRow row)
        {
            for (var index = 0; index < tab.Rows.Count; index++)
            {
                if (ReferenceEquals(tab.Rows[index], row))
                    return index;
            }
            return -1;
        }

        // Completes when the tab publishes rows for which the condition holds.
        Task RowsChange(Func<bool> condition)
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.PropertyChanged += OnChanged;
            return changed.Task;

            void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName != nameof(Tab.Rows) || !condition())
                    return;
                tab.PropertyChanged -= OnChanged;
                changed.TrySetResult();
            }
        }

        async Task RunAsync(Func<Task> request)
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnEnded(OperationFolders _) => ended.TrySetResult();
            operations.Ended += OnEnded;
            try
            {
                await request().WaitAsync(deadline.Token);
                await ended.Task.WaitAsync(deadline.Token);
            }
            finally
            {
                operations.Ended -= OnEnded;
            }
        }
    }

    /// <summary>The branch view lists every file below the folder and no folder, says the disk answered without the
    /// index, and Ctrl+B on a file opens the folder that holds it.</summary>
    private static async Task CheckBranchViewAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-PanelBranch-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
        var tab = commander.Left;
        string? revealed = null;
        tab.RevealRequested += (_, row) => revealed = row.Name;
        try
        {
            File.WriteAllText(Path.Join(root.FullName, "a.txt"), "a");
            var raw = root.CreateSubdirectory("Raw");
            File.WriteAllText(Path.Join(raw.FullName, "b.nef"), "b");
            var rejected = raw.CreateSubdirectory("Rejected");
            File.WriteAllText(Path.Join(rejected.FullName, "c.nef"), "c");
            root.CreateSubdirectory("Empty");

            await tab.NavigateAsync(root.FullName).WaitAsync(deadline.Token);
            await tab.ToggleBranchAsync().WaitAsync(deadline.Token);
            Check(tab.Search is { IsBranch: true, State: PanelSearchState.Finished } branch && tab.Rows.Count == 3 &&
                tab.Rows.All(row => !row.Entry.IsDirectory) &&
                tab.Rows.Select(row => row.Location).Order(StringComparer.Ordinal)
                    .SequenceEqual([string.Empty, "Raw", Path.Join("Raw", "Rejected")]) &&
                branch.Describe("3 items").StartsWith("Branch view read from the disk", StringComparison.Ordinal),
                "The branch view did not list every file below the folder, without folders, read from the disk.");

            var deepest = tab.Rows.Single(row => row.Name == "c.nef");
            tab.SetMarksAndFocus([], deepest);
            await tab.ToggleBranchAsync().WaitAsync(deadline.Token);
            Check(tab.Search is null && tab.Path == rejected.FullName && revealed == "c.nef",
                "Leaving the branch view on a file did not open its folder with the file under the cursor.");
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
        const string folder = @"C:\files";
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(folder));
        await store.SaveAsync(new ViewState
        {
            Left = new SavedSide(new SideTabs([new(folder, null, columns)], 0), []),
            Right = new SavedSide(new SideTabs([new(folder, null, null)], 0), [])
        });
        var loaded = (await store.LoadAsync()).State;
        Check(loaded.Left.Tabs.Tabs[0].Columns is { } left && left.Order.SequenceEqual(columns.Order) && left.Shown.Count == 2 &&
            left.Shown["Attributes"] && !left.Shown["Size"] && loaded.Right.Tabs.Tabs[0].Columns is null,
            "A panel's columns did not survive a restart.");

        var path = Path.Join(directory, "view-state.json");
        await File.WriteAllTextAsync(path, $$"""{"activeSide":"Right","leftFolder":"{{encoded}}","leftSort":{"column":"Size","descending":true}}""");
        var older = await store.LoadAsync();
        Check(older.Error is null && older.State.Left.Tabs.Tabs[0].Columns is null && older.State.ActiveSide == Side.Right &&
            older.State.Left.Tabs.Tabs[0].Sort == new EntrySort(EntryColumn.Size, Descending: true),
            "A view state saved before panels kept their columns did not load.");

        await File.WriteAllTextAsync(path, $$"""{"leftFolder":"{{encoded}}","leftColumns":{"order":["Name",7,"Size"],"shown":{"Size":"yes","Attributes":true}}}""");
        var damaged = (await store.LoadAsync()).State.Left.Tabs.Tabs[0].Columns;
        Check(damaged is { } kept && kept.Order.SequenceEqual(["Name", "Size"]) && kept.Shown.Count == 1 && kept.Shown["Attributes"],
            "One unreadable column name discarded the panel's other columns.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
