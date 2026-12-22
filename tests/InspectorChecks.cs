using System.Text.Json.Nodes;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;
using Windows.System;

/// <summary>The inspector behind Quick View, on real temporary files: a hidden pane reads nothing, a newer cursor
/// position drops the older read, and a file that cannot be read still shows its facts and the reason.</summary>
static class InspectorChecks
{
    internal static async Task CheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Inspector-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
        var tab = commander.Left;
        var inspector = new Inspector();
        try
        {
            File.WriteAllText(Path.Join(root.FullName, "alpha.txt"), "alpha text");
            File.WriteAllText(Path.Join(root.FullName, "beta.txt"), "beta text");
            var locked = Path.Join(root.FullName, "locked.txt");
            File.WriteAllText(locked, "locked");
            await tab.NavigateAsync(root.FullName).WaitAsync(token);
            EntryRow Row(string name) => tab.Rows.Single(row => row.Name == name);

            List<string> pages = [];
            inspector.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(Inspector.Preview) && inspector.Preview is InspectorPreview.Page page)
                    pages.Add(page.Text);
            };

            Check(new InspectorNote.FolderContents(new(0, 0, 0, FolderSizeSource.Index), true).Text == Strings.Get("inspector", "folder_empty") &&
                    new InspectorNote.FolderContents(new(0, 0, 0, FolderSizeSource.PartialDisk), true).Text != Strings.Get("inspector", "folder_empty") &&
                    new InspectorNote.FolderContents(new(9, 1, 2, FolderSizeSource.Index), true).Text is var held &&
                    held.Contains(Strings.FormatCount("operations", "files", 1), StringComparison.Ordinal) &&
                    held.Contains(Strings.FormatCount("operations", "folders", 2), StringComparison.Ordinal),
                "A folder's preview did not say what it holds, or called a folder it could not read empty.");

            tab.SetMarksAndFocus([], Row("alpha.txt"));
            Check(inspector.Preview is null && inspector.Facts.IsEmpty, "The inspector took a cursor move while its pane was hidden.");
            // The pane shows and hides again before the cursor settles: the read of alpha.txt must end there.
            inspector.Follow(tab);
            inspector.Follow(null);
            tab.SetMarksAndFocus([], Row("beta.txt"));
            Check(inspector.Title == "alpha.txt", "A hidden inspector followed the cursor.");

            // Shown again, it reads the cursor's entry now. beta.txt's read starts after alpha.txt's would have, so a
            // read that the hidden pane did not cancel would show alpha.txt first.
            inspector.Follow(tab);
            await WaitUntilAsync(() => inspector.Preview is InspectorPreview.Page, token);
            Check(pages is ["beta text"] && inspector.Title == "beta.txt",
                "A hidden pane's read showed, or the pane did not read the cursor's entry when it showed again.");

            tab.SetMarksAndFocus([], Row("alpha.txt"));
            tab.SetMarksAndFocus([], Row("beta.txt"));
            tab.SetMarksAndFocus([], Row("alpha.txt"));
            await WaitUntilAsync(() => inspector.Preview is InspectorPreview.Page, token);
            Check(pages is ["beta text", "alpha text"] && inspector.Title == "alpha.txt",
                "The read of an entry the cursor left showed, or the entry under the cursor did not.");

            using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                tab.SetMarksAndFocus([], Row("locked.txt"));
                await WaitUntilAsync(() => inspector.Preview is InspectorPreview.Message, token);
                Check(inspector.Preview is InspectorPreview.Message { Text: var reason } &&
                    reason.StartsWith("Windows couldn’t read locked.txt: ", StringComparison.Ordinal) &&
                    reason.Length > "Windows couldn’t read locked.txt: ".Length &&
                    inspector.Facts.Contains(new("Name", "locked.txt")) && inspector.Facts.Contains(new("Path", locked)) &&
                    inspector.Facts.Contains(new("Size", "6 B (6 bytes)")),
                    "A file that cannot be read did not show its facts and the reason.");
            }

            // Commander's Quick View: a cursor move shows in it only while it follows the tab.
            var quickView = commander.QuickView;
            commander.Activate(commander.SideOf(tab));
            var covered = commander.OtherTab;
            commander.ToggleQuickView();
            Check(quickView.Title == "locked.txt", "Quick View did not follow the active panel when it opened.");
            commander.SetShown(false);
            tab.SetMarksAndFocus([], Row("alpha.txt"));
            Check(quickView.Title == "locked.txt", "Quick View followed the panel while the page was hidden.");
            commander.SetShown(true);
            Check(tab.IsActive && !covered.IsActive, "The panel Quick View covers became active again when the page showed.");
            Check(quickView.Title == "alpha.txt", "Quick View did not follow the active panel when the page showed again.");

            commander.SwapPanels();
            tab.SetMarksAndFocus([], Row("beta.txt"));
            Check(tab.IsActive && !covered.IsActive && commander.CoveredSide != commander.ActiveSide &&
                quickView.Title == "beta.txt", "Swap panels left Quick View over the active panel, or Quick View stopped following it.");

            var staying = commander.OpenTab(commander.SideOf(tab), root.FullName, activate: false);
            commander.MoveTabToOtherSide(tab);
            tab.SetMarksAndFocus([], Row("alpha.txt"));
            Check(ReferenceEquals(commander.ActiveTab, tab) && tab.IsActive && !staying.IsActive &&
                quickView.Title == "alpha.txt", "Quick View did not follow the active tab to the other side.");

            commander.CloseCover();
            tab.SetMarksAndFocus([], Row("beta.txt"));
            Check(tab.IsActive && staying.IsActive && quickView.Title == "alpha.txt",
                "Closing Quick View did not make the covered panel active again, or Quick View still followed the panel.");
        }
        finally
        {
            inspector.Follow(null);
            commander.Close();
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Quick View with many marks lists the first names at once and counts the rest, keeps the list in place of a
    /// "Reading" flash when the marks change, and leaves the Search inspector's totals alone; a HEIF image without its
    /// codec offers the Store page, and a damaged one does not.
    /// </summary>
    internal static async Task CheckMarksAndCodecAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-InspectorMarks-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
        var tab = commander.Left;
        var quickView = new Inspector(listsMarkedNames: true);
        var searchLike = new Inspector(offersPanelCommands: false);
        try
        {
            Directory.CreateDirectory(Path.Join(root.FullName, "sub"));
            for (var index = 0; index < Inspector.PageRows + 4; index++)
                File.WriteAllText(Path.Join(root.FullName, $"file{index:D2}.txt"), "x");
            File.WriteAllText(Path.Join(root.FullName, "missing.heic"), "not an image");
            File.WriteAllText(Path.Join(root.FullName, "damaged.heic"), "not an image");
            await tab.NavigateAsync(root.FullName).WaitAsync(token);
            EntryRow Row(string name) => tab.Rows.Single(row => row.Name == name);
            string Shown(EntryRow row) => row.Entry.IsDirectory ? row.Name + Path.DirectorySeparatorChar : row.Name;

            List<InspectorPreview?> previews = [];
            quickView.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(Inspector.Preview))
                    previews.Add(quickView.Preview);
            };
            quickView.Follow(tab);
            searchLike.Follow(tab);

            // The folder first, so its name is among those shown whatever the panel's sort.
            List<EntryRow> marked = [Row("sub"), .. tab.Rows.Where(row => row.Name != "sub")];
            IReadOnlyList<object> all = [.. marked];
            tab.SetMarksAndFocus(all, marked[0]);
            Check(quickView.Preview is InspectorPreview.Names { More: var more, List: var list } &&
                more == all.Count - Inspector.PageRows &&
                list.Split('\n').SequenceEqual(marked.Take(Inspector.PageRows).Select(Shown)) && list.StartsWith("sub\\"),
                "Quick View did not list the first marked names at once, listed more than its bound, or lost the count of the rest.");
            await WaitUntilAsync(() => quickView.Status.Length != 0, token);
            Check(quickView.Status == ((IInspectorSource)tab).DescribeMarks(all),
                "Quick View's status line did not show the totals of the marks as the panel counts them.");

            IReadOnlyList<object> three = [.. marked.Skip(1).Take(3)];
            tab.SetMarksAndFocus(three, marked[1]);
            Check(quickView.Preview is InspectorPreview.Names { More: 0, List: var few } &&
                few.Split('\n').SequenceEqual(marked.Skip(1).Take(3).Select(Shown)) &&
                !previews.Any(preview => preview is InspectorPreview.Reading),
                "A change of the marks flashed the reading message, or Quick View kept the old names.");
            await WaitUntilAsync(() => searchLike.Preview is InspectorPreview.Message, token);
            Check(searchLike.Preview is InspectorPreview.Message { Note: InspectorNote.Marks },
                "The Search inspector started to list names instead of the totals of the marks.");

            async Task<InspectorPreview.Picture> PictureOf(string name)
            {
                tab.SetMarksAndFocus([], Row(name));
                await WaitUntilAsync(() => quickView.Preview is InspectorPreview.Picture, token);
                return (InspectorPreview.Picture)quickView.Preview!;
            }
            quickView.ReportPictureFailure(await PictureOf("missing.heic"), "no decoder", unchecked((int)0x88982F50));
            Check(quickView.Preview is InspectorPreview.Message
                {
                    CanOpen: true, Note: InspectorNote.NoCodec { Codec.Page.AbsoluteUri: var page }
                } && page.StartsWith("ms-windows-store://pdp/?ProductId=9PMMSR1CGPWG", StringComparison.OrdinalIgnoreCase),
                "A HEIF image the decoder could not read did not offer the codec's Store page.");
            quickView.ReportPictureFailure(await PictureOf("damaged.heic"), "bad header", unchecked((int)0x88982F61));
            Check(quickView.Preview is InspectorPreview.Message { CanOpen: true, Note: InspectorNote.PictureFailed },
                "A damaged HEIF image sent the person to the Store for a codec that is installed.");
        }
        finally
        {
            quickView.Follow(null);
            searchLike.Follow(null);
            commander.Close();
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A PDF in Quick View: it opens on its first page, steps within its pages, keeps no more rendered pages than its
    /// bound, renders no larger than its cap, closes its file when another entry shows, and a file that is not a PDF
    /// shows the reason with Open.
    /// </summary>
    internal static async Task CheckPdfPagesAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-InspectorPdf-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
        var tab = commander.Left;
        var inspector = new Inspector();
        try
        {
            const int pageCount = PdfPages.KeptPages + 2;
            var pdf = Path.Join(root.FullName, "pages.pdf");
            File.WriteAllBytes(pdf, PdfOf(pageCount));
            File.WriteAllText(Path.Join(root.FullName, "broken.pdf"), "not a PDF");
            File.WriteAllText(Path.Join(root.FullName, "other.txt"), "other");

            Check(PdfPages.PixelSize(new(200, 100), 400, 400) == (400u, 200u) &&
                PdfPages.PixelSize(new(200, 100), 1e6, 1e6) == (PdfPages.MaxSide, PdfPages.MaxSide / 2),
                "A PDF page did not fit the pane, or a large pane rendered it beyond the size cap.");

            using (var pages = await PdfPages.OpenAsync(pdf, token))
            {
                byte[]? last = null;
                for (var index = 0; index < pageCount; index++)
                {
                    last = await pages.RenderAsync(index, 400, 400, token);
                    Check(last is { Length: > 0 } && pages.KeptCount <= PdfPages.KeptPages,
                        "A PDF page did not render, or Quick View kept more rendered pages than its bound.");
                }
                Check(pages.Count == pageCount && pages.KeptCount == PdfPages.KeptPages &&
                    ReferenceEquals(await pages.RenderAsync(pageCount - 1, 400, 400, token), last),
                    "Quick View lost the page count, or rendered a kept page again.");
                pages.Dispose();
                Check(await pages.RenderAsync(0, 400, 400, token) is null && pages.KeptCount == 0,
                    "Disposed PDF pages still rendered or kept their bitmaps.");
            }

            await tab.NavigateAsync(root.FullName).WaitAsync(token);
            EntryRow Row(string name) => tab.Rows.Single(row => row.Name == name);
            inspector.Follow(tab);
            tab.SetMarksAndFocus([], Row("pages.pdf"));
            await WaitUntilAsync(() => inspector.Preview is InspectorPreview.Pages, token);
            Check(inspector.Preview is InspectorPreview.Pages { Index: 0, Document.Count: pageCount } &&
                inspector.Status.StartsWith($"Page 1 of {pageCount}", StringComparison.Ordinal),
                "A PDF did not open on its first page with its page count.");
            Check(inspector.StepPage(1) && inspector.Preview is InspectorPreview.Pages { Index: 1 } &&
                inspector.StepPage(int.MaxValue) && inspector.Preview is InspectorPreview.Pages { Index: pageCount - 1 } &&
                inspector.StepPage(1) && inspector.Preview is InspectorPreview.Pages { Index: pageCount - 1 } &&
                inspector.StepPage(int.MinValue) && inspector.Preview is InspectorPreview.Pages { Index: 0 },
                "Page Down, Page Up, Home or End left the PDF's pages.");

            tab.SetMarksAndFocus([], Row("other.txt"));
            File.Delete(pdf);
            Check(!File.Exists(pdf), "Quick View held a PDF open after the cursor left it.");

            tab.SetMarksAndFocus([], Row("broken.pdf"));
            await WaitUntilAsync(() => inspector.Preview is InspectorPreview.Message, token);
            Check(inspector.Preview is InspectorPreview.Message { CanOpen: true, Note: InspectorNote.PdfFailed } &&
                inspector.Facts.Contains(new("Name", "broken.pdf")),
                "A file Windows cannot read as a PDF did not show the reason, its facts and Open.");
        }
        finally
        {
            inspector.Follow(null);
            commander.Close();
            root.Delete(recursive: true);
        }
    }

    /// <summary>A valid PDF of <paramref name="count"/> empty pages, 200 by 100 points each.</summary>
    internal static byte[] PdfOf(int count)
    {
        var text = new System.Text.StringBuilder("%PDF-1.4\n");
        List<int> offsets = [];
        void Add(string body)
        {
            offsets.Add(text.Length);
            text.Append($"{offsets.Count} 0 obj\n{body}\nendobj\n");
        }
        Add("<< /Type /Catalog /Pages 2 0 R >>");
        var kids = string.Join(' ', Enumerable.Range(3, count).Select(number => $"{number} 0 R"));
        Add($"<< /Type /Pages /Kids [{kids}] /Count {count} >>");
        for (var page = 0; page < count; page++)
            Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 100] >>");
        var table = text.Length;
        text.Append($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f\r\n");
        foreach (var offset in offsets)
            text.Append($"{offset:D10} 00000 n\r\n");
        text.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{table}\n%%EOF\n");
        return System.Text.Encoding.ASCII.GetBytes(text.ToString());
    }

    /// <summary>The Search inspector's command and its saved state: Ctrl+Q shows it on Search only, and its visibility
    /// and height survive a save and a load, while an earlier file loads it hidden at its default height.</summary>
    internal static async Task CheckSavedPaneAsync()
    {
        var directory = Directory.CreateTempSubdirectory("pSyCo-InspectorPane-");
        try
        {
            var commander = new Commander(new ViewState(), new Engine(new Folders(index: null)));
            var window = new MainViewModel(() => { }, commander, (_, _) => { }, _ => Task.FromResult<string?>(null));
            var toggle = window.Commands.All.Single(command => command.Id == CommandId.Inspector);
            Check(window.SearchInspector == InspectorLayout.Default && !toggle.CanExecute(null),
                "The Search inspector started open, or its command ran on the Commander page.");
            window.Show(PageId.Search);
            window.Commands.Resolve(new(VirtualKey.Q, VirtualKeyModifiers.Control), editingText: true)?.Execute(null);
            window.SetSearchInspectorHeight(312);
            Check(window.SearchInspector == new InspectorLayout(true, 312),
                "Ctrl+Q on Search did not show the inspector, or the height the person chose was not kept.");

            var file = new ViewStateFile(directory.FullName);
            await file.SaveAsync(new ViewState { SearchInspector = window.SearchInspector });
            var restored = new MainViewModel(() => { }, commander, (_, _) => { }, _ => Task.FromResult<string?>(null),
                searchInspector: (await file.LoadAsync()).State.SearchInspector);
            Check(restored.SearchInspector == new InspectorLayout(true, 312),
                "The inspector's visibility or height did not survive a save and a load.");

            var path = Path.Join(directory.FullName, "view-state.json");
            var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            json.Remove("searchInspector");
            await File.WriteAllTextAsync(path, json.ToJsonString());
            Check((await file.LoadAsync()) is { Error: null, State.SearchInspector: var earlier } && earlier == InspectorLayout.Default,
                "A view-state file saved before the inspector pane did not load it hidden at its default height.");

            json["searchInspector"] = new JsonObject { ["open"] = true, ["height"] = "tall" };
            await File.WriteAllTextAsync(path, json.ToJsonString());
            Check((await file.LoadAsync()).State.SearchInspector == new InspectorLayout(true, InspectorLayout.DefaultHeight),
                "An unreadable inspector height discarded the saved visibility.");
        }
        finally
        {
            directory.Delete(recursive: true);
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
}
