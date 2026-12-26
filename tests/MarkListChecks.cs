using System.Text;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;

/// <summary>The commands that mark by a list, by the cursor's entry, and that step between marks. Delete and Move act on what they mark.</summary>
static class MarkListChecks
{
    internal static async Task CheckAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var root = Directory.CreateTempSubdirectory("pSyCo-MarkList-");
        var lists = Directory.CreateTempSubdirectory("pSyCo-MarkListFiles-");
        var commander = new Commander(new ViewState { ActiveSide = Side.Left }, new Engine(new Folders(index: null)));
        var tab = commander.Left;
        IReadOnlyList<EntryRow>? requested = null;
        tab.MarksRequested += (_, marks) => requested = marks;
        try
        {
            string[] names = [".env", ".gitignore", "img_1.cr2", "IMG_1.JPG", "img_10.jpg", "README", "readme.txt"];
            foreach (var name in names)
                File.WriteAllText(Path.Join(root.FullName, name), name);
            foreach (var folder in new[] { "a", "b" })
                File.WriteAllText(Path.Join(root.CreateSubdirectory(folder).FullName, "same.txt"), folder);
            Check(await tab.NavigateAsync(root.FullName).WaitAsync(deadline.Token), "The fixture folder did not open.");

            CheckSameName();
            CheckSteps();
            CheckSavedMarks();
            await CheckListsAsync(deadline.Token);
            await CheckResultsAsync(deadline.Token);
        }
        finally
        {
            tab.Close();
            commander.Right.Close();
            root.Delete(recursive: true);
            lists.Delete(recursive: true);
        }

        EntryRow Row(string name) => tab.Rows.Single(row => row.Name == name);
        bool Marked(params string[] expected) => requested is not null &&
            requested.Select(row => row.Name).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal));

        void CheckSameName()
        {
            tab.SetMarksAndFocus([], Row("img_1.cr2"));
            tab.MarkSame(SameAs.Name, select: true);
            Check(Marked("img_1.cr2", "IMG_1.JPG"), "Select same name missed another case, or marked a longer name that Delete would remove.");
            tab.SetMarksAndFocus([], Row("README"));
            tab.MarkSame(SameAs.Name, select: true);
            Check(Marked("README", "readme.txt"), "Select same name treated a name without an extension as another name.");
            tab.SetMarksAndFocus([], Row(".gitignore"));
            tab.MarkSame(SameAs.Name, select: true);
            Check(Marked(".gitignore"), "Select same name on .gitignore marked .env, which Delete would remove.");

            tab.SetMarksAndFocus([Row("README"), Row("readme.txt"), Row("img_10.jpg")], Row("README"));
            tab.MarkSame(SameAs.Name, select: false);
            Check(Marked("img_10.jpg"), "Unselect same name left an entry of that name marked, or took another mark off.");
            requested = null;
            tab.MarkSame(SameAs.Folder, select: true);
            Check(requested is null, "Select same folder acted in a plain folder, where it would mark every entry.");
        }

        void CheckSteps()
        {
            EntryRow? reached = null;
            void Reach(object? sender, EntryRow row) => reached = row;
            EntryRow? Step(EntryRow? from, bool forward)
            {
                reached = null;
                tab.SetMarksAndFocus([Row("IMG_1.JPG"), Row("readme.txt")], from);
                tab.GoToMark(forward);
                return reached;
            }

            var sort = tab.Sort;
            tab.RevealRequested += Reach;
            tab.Sort = new EntrySort(EntryColumn.Name);
            Check(Step(Row("IMG_1.JPG"), forward: true)?.Name == "readme.txt" && Step(Row("README"), forward: false)?.Name == "IMG_1.JPG",
                "Next or previous selected entry did not go to the nearest marked entry.");
            Check(Step(Row("readme.txt"), forward: true) is null && Step(Row("IMG_1.JPG"), forward: false) is null,
                "Next or previous selected entry left the last marked entry.");
            Check(Step(null, forward: true)?.Name == "IMG_1.JPG" && Step(null, forward: false) is null,
                "From the parent line, the next selected entry was not the first one.");
            tab.Sort = new EntrySort(EntryColumn.Name, Descending: true);
            Check(Step(Row("readme.txt"), forward: true)?.Name == "IMG_1.JPG",
                "Next selected entry did not follow the order the panel shows.");
            tab.Sort = sort;
            tab.RevealRequested -= Reach;
        }

        void CheckSavedMarks()
        {
            tab.SetMarksAndFocus([Row("README")], null);
            tab.SaveMarks();
            tab.ClearMarks();
            Check(Marked(), "Unselect all left an entry marked.");
            tab.SetMarksAndFocus([], null);
            tab.RestoreMarks();
            Check(Marked("README"), "Restore selection did not bring back the selection that Save selection kept.");
        }

        async Task CheckListsAsync(CancellationToken token)
        {
            var path = Path.Join(lists.FullName, "list.txt");
            ClipboardTextRead clipboard = new ClipboardTextRead.NoText();
            string? notice = null;
            var list = new MarkList(commander, message =>
            {
                notice = message;
                return Task.CompletedTask;
            }, _ => Task.FromResult<string?>(path), () => Task.FromResult(clipboard));
            async Task LoadAsync()
            {
                requested = null;
                notice = null;
                await list.LoadFileAsync().WaitAsync(token);
            }

            // UTF-16 is what Total Commander writes.
            File.WriteAllText(path, $"readme.TXT\r\n\r\n{Path.Join(root.FullName, "img_10.jpg")}\na\\\r\nmissing.txt\r\n", Encoding.Unicode);
            tab.SetMarksAndFocus([Row("README")], null);
            await LoadAsync();
            Check(Marked("readme.txt", "img_10.jpg", "a"),
                "Load selection marked other entries than the list names, so Delete would remove a file the list did not name.");
            Check(notice is null && tab.Message?.Contains("3 of 4", StringComparison.Ordinal) == true,
                "Load selection did not say how many names the folder does not show.");

            tab.SetMarksAndFocus([], null);
            tab.SetFilter(new RowFilter.Text("jpg"));
            await LoadAsync();
            Check(Marked("img_10.jpg") && tab.Message?.Contains("1 of 4", StringComparison.Ordinal) == true,
                "Load selection marked an entry that the filter hides.");
            tab.SetFilter(null);

            tab.SetMarksAndFocus([Row("README"), Row("img_10.jpg")], null);
            await list.SaveAsync().WaitAsync(token);
            Check(MarkListFile.Read(path) is MarkListRead.Loaded saved && string.Join('|', saved.Lines) == "README|img_10.jpg",
                "Save selection to file did not write the marked names one to a line.");
            var failed = false;
            try
            {
                MarkListFile.Write(path, Enumerable.Range(0, 2).Select(static index => index == 0 ? "lost" : throw new IOException()));
            }
            catch (IOException)
            {
                failed = true;
            }
            Check(failed && MarkListFile.Read(path) is MarkListRead.Loaded { Lines: ["README", "img_10.jpg"] } &&
                  Directory.GetFiles(lists.FullName) is [var only] && only == path,
                "A failed save of a list emptied the list that was there, or left its temporary file.");

            File.WriteAllBytes(path, new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x0A });
            await LoadAsync();
            Check(requested is null && notice is not null, "A program loaded as a list changed the marks or gave no reason.");
            using (var large = new FileStream(path, FileMode.Create))
                large.SetLength(MarkListFile.MaxBytes + 1L);
            await LoadAsync();
            Check(requested is null && notice is not null && MarkListFile.Read(path) is MarkListRead.TooLarge,
                "An oversized list changed the marks or gave no reason.");
            Check(MarkListFile.Parse(new StringBuilder().Insert(0, "a\n", MarkListFile.MaxLines + 1).ToString()) is MarkListRead.TooLarge,
                "A list with too many lines was read.");

            requested = null;
            notice = null;
            await list.LoadClipboardAsync().WaitAsync(token);
            Check(requested is null && notice is not null, "A clipboard without text changed the marks or gave no reason.");
            var noText = notice;
            clipboard = new ClipboardTextRead.Busy();
            await list.LoadClipboardAsync().WaitAsync(token);
            Check(requested is null && notice != noText, "A busy clipboard was reported as a clipboard without text.");
            clipboard = new ClipboardTextRead.Found("README");
            await list.LoadClipboardAsync().WaitAsync(token);
            Check(Marked("README") && tab.Message is null, "Load selection from clipboard did not mark the copied name.");
        }

        async Task CheckResultsAsync(CancellationToken token)
        {
            await tab.ToggleBranchAsync().WaitAsync(token);
            Check(tab.Search is { IsBranch: true }, "The branch view of the fixture did not open.");
            var first = Path.Join(root.FullName, "a");
            var row = tab.Rows.Single(shown => shown.Name == "same.txt" && shown.Folder == first);
            Check(tab.MarkListed(Tab.ListKeys([@"a\same.txt"], root.FullName, inResults: true), root.FullName, tab.Search) &&
                requested is [var listed] && ReferenceEquals(listed, row),
                "A list of paths marked a file of the same name in another folder.");
            tab.SetMarksAndFocus([row], row);
            Check(tab.ListMarks() is [var written] && written == Path.Join(first, "same.txt"),
                "Save selection to file wrote a result without its folder.");
            tab.MarkSame(SameAs.Folder, select: true);
            Check(requested is [var inFolder] && ReferenceEquals(inFolder, row), "Select same folder marked an entry of another folder.");
            tab.MarkSame(SameAs.NameAndExtension, select: true);
            Check(requested is { Count: 2 }, "Select same name and extension missed the file of that name in another folder.");
            requested = null;
            Check(!tab.MarkListed(Tab.ListKeys(["README"], root.FullName, inResults: false), root.FullName, search: null) && requested is null,
                "A list read for the folder marked entries in the results that replaced it.");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
