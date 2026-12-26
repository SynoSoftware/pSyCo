using System.Collections.Immutable;
using System.IO.Compression;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.ViewModels;

/// <summary>The Viewer's lasting rules, on real temporary files: one page read at a byte position,
/// navigation, Find, Copy, a file that cannot open, and release of the file when the window closes.</summary>
static class ViewerWindowChecks
{
    internal static async Task CheckAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var folder = Directory.CreateTempSubdirectory("psyco-viewer-");
        try
        {
            // 200,000 lines of 13 bytes, so line n starts at byte 13 * n.
            var log = Path.Combine(folder.FullName, "app.log");
            await File.WriteAllTextAsync(log, string.Concat(Enumerable.Range(0, 200_000).Select(n => $"line {n:D6}\r\n")), token);
            string? clipboard = null;
            var viewer = new ViewerDocument(log, text =>
            {
                clipboard = text;
                return Task.FromResult(true);
            });
            viewer.Resize(10, 80);
            await viewer.OpenAsync().WaitAsync(token);
            Check(viewer.State == ViewerState.Shown && viewer.Mode == ViewerMode.Text && viewer.EncodingName == "UTF-8" &&
                  viewer.PageText.StartsWith("line 000000\nline 000001", StringComparison.Ordinal) &&
                  viewer.PageText.Split('\n').Length == 10 && viewer.PositionText == "Top" &&
                  viewer.SizeText == $"{2_600_000:N0} bytes",
                "A text file did not open at its start in UTF-8 with one page of rows.");

            viewer.GoToEnd();
            await WaitUntilAsync(() => viewer.PositionText == "End", token);
            Check(viewer.PageText.EndsWith("line 199999", StringComparison.Ordinal),
                "End did not show the file's last line at the bottom.");

            viewer.ScrollTo(0.5);
            await WaitUntilAsync(() => viewer.PageText.StartsWith("line 100000", StringComparison.Ordinal), token);
            Check(viewer.PositionText == "50%", "A jump to the middle of the file did not show the middle.");

            viewer.ScrollRows(1);
            await WaitUntilAsync(() => viewer.PageText.StartsWith("line 100001", StringComparison.Ordinal), token);
            viewer.ScrollPages(1);
            await WaitUntilAsync(() => viewer.PageText.StartsWith("line 100011", StringComparison.Ordinal), token);
            viewer.ScrollRows(-11);
            await WaitUntilAsync(() => viewer.PageText.StartsWith("line 100000", StringComparison.Ordinal), token);

            viewer.GoToStart();
            await WaitUntilAsync(() => viewer.PositionText == "Top", token);
            viewer.FindText = "line 150000";
            viewer.FindNext.Execute(null);
            await WaitUntilAsync(() => viewer.PageText.StartsWith("line 150000", StringComparison.Ordinal), token);
            Check(viewer.Highlights is [{ Start: 0, Length: 11 }] && viewer.Copy.CanExecute(null),
                "Find did not select the match and show its line at the top.");

            viewer.Copy.Execute(null);
            await WaitUntilAsync(() => clipboard is not null, token);
            Check(clipboard == "line 150000", "Copy did not put the selected text on the clipboard.");

            viewer.FindText = "missing";
            viewer.FindNext.Execute(null);
            await WaitUntilAsync(() => viewer.NoticeKind == ViewerNoticeKind.Warning, token);
            Check(viewer.Notice == "Couldn’t find “missing”." && viewer.Highlights.Count == 1,
                "A Find with no match did not say so, or dropped the selection.");

            Check(viewer.GoTo("300000"), "Go to refused a line number past the end.");
            await WaitUntilAsync(() => viewer.NoticeKind == ViewerNoticeKind.Warning && viewer.PositionText == "End", token);
            Check(viewer.PageText.EndsWith("line 199999", StringComparison.Ordinal) &&
                  viewer.Notice.Contains($"{200_000:N0} lines", StringComparison.Ordinal),
                "Go to past the last line did not show the last page and say how many lines the file has.");
            Check(!viewer.GoTo("line ten") && viewer.NoticeKind == ViewerNoticeKind.Warning,
                "Go to took text that names no place, or did not say what it takes.");
            // Line 150,001 holds "line 150000", where Hex below expects the page to start.
            Check(viewer.GoTo("150001"), "Go to refused a line number.");
            await WaitUntilAsync(() => viewer.PageText.StartsWith("line 150000", StringComparison.Ordinal), token);

            viewer.ShowHex.Execute(null);
            await WaitUntilAsync(() => viewer.IsHex, token);
            Check(viewer.Highlights.Count == 0 && viewer.PositionText == (13 * 150_000).ToString("X8"),
                "Hex did not show the shown byte's row, or kept a part of the text selected.");

            await viewer.CloseAsync().WaitAsync(token);
            // The handle is closed, so nothing else holds the file.
            using (File.Open(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
            }

            var binary = Path.Combine(folder.FullName, "image.bin");
            await File.WriteAllBytesAsync(binary, [0x4D, 0x5A, 0x00, 0x01, .. new byte[60]], token);
            var hex = new ViewerDocument(binary, _ => Task.FromResult(true));
            hex.Resize(10, 80);
            await hex.OpenAsync().WaitAsync(token);
            Check(hex.IsHex && hex.PageText.StartsWith("00000000  4D 5A 00 01", StringComparison.Ordinal) &&
                  hex.PageText.Split('\n').Length == 4 && hex.PositionText == "00000000",
                "A file with a zero byte did not open as Hex rows of 16 bytes.");
            await hex.CloseAsync().WaitAsync(token);

            var missing = new ViewerDocument(Path.Combine(folder.FullName, "missing.txt"), _ => Task.FromResult(true));
            await missing.OpenAsync().WaitAsync(token);
            Check(missing.State == ViewerState.Failed && missing.CanRetry &&
                  missing.EmptyTitle == "Windows couldn’t open missing.txt" && missing.EmptyDetail.Length > 0,
                "A file that does not open did not say why, with Retry.");
            Check(!missing.CanOpenFind && !missing.ShowsPage && !missing.CanZoom, "Find, Go to or Zoom stayed on for a file that did not open.");
            await missing.CloseAsync().WaitAsync(token);

            // Marked files: N shows the next one from its start, and stops at the last one.
            var first = Path.Combine(folder.FullName, "a.txt");
            var second = Path.Combine(folder.FullName, "b.txt");
            await File.WriteAllTextAsync(first, "first file\r\n", token);
            await File.WriteAllTextAsync(second, "second file\r\n", token);
            var marked = new ViewerDocument([first, second], 0, _ => Task.FromResult(true));
            marked.Resize(10, 80);
            await marked.OpenAsync().WaitAsync(token);
            Check(marked.Title == "a.txt (1 of 2) – View" && !marked.PreviousFile.CanExecute(null) && marked.NextFile.CanExecute(null),
                "The first of two marked files did not offer only Next file.");
            marked.NextFile.Execute(null);
            await WaitUntilAsync(() => marked.PageText.StartsWith("second file", StringComparison.Ordinal), token);
            Check(marked.Title == "b.txt (2 of 2) – View" && marked.PositionText == "Top" &&
                  !marked.NextFile.CanExecute(null) && marked.PreviousFile.CanExecute(null),
                "Next file did not show the last marked file from its start, or offered a file after it.");
            marked.NextFile.Execute(null);
            Check(marked.Title == "b.txt (2 of 2) – View", "Next file moved past the last marked file.");
            marked.PreviousFile.Execute(null);
            await WaitUntilAsync(() => marked.PageText.StartsWith("first file", StringComparison.Ordinal), token);
            marked.NextFile.Execute(null);
            marked.GoToEnd();
            await WaitUntilAsync(() => marked.PageText.StartsWith("second file", StringComparison.Ordinal), token);
            Check(marked.Title == "b.txt (2 of 2) – View", "A move on the page stopped the open of the next file.");
            await marked.CloseAsync().WaitAsync(token);

            await CheckArchiveFilesAsync(folder.FullName, token);
            await CheckPicturesAsync(folder.FullName, token);
            await CheckArchivePicturesAsync(folder.FullName, token);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
        CheckPlacement();
    }

    /// <summary>Marked files inside an archive: N and P walk them in order, each is written out only when it shows and
    /// removed when the Viewer leaves it or closes, and one that cannot be written says why while N still moves on.</summary>
    private static async Task CheckArchiveFilesAsync(string folder, CancellationToken token)
    {
        var zip = Path.Combine(folder, "files.zip");
        using (var output = File.Create(zip))
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
        {
            foreach (var (name, text) in new[] { ("docs/a.txt", "first file\r\n"), ("docs/b.txt", "second file\r\n") })
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                await writer.WriteAsync(text);
            }
        }
        var opened = await new Archives().OpenAsync(zip, cancellationToken: token) as ArchiveOpening.Opened;
        Check(opened is not null, "The Viewer's sample ZIP did not open.");
        var views = Directory.CreateDirectory(Path.Combine(folder, "views")).FullName;
        ImmutableArray<string> files = [.. new[] { "a.txt", "missing.txt", "b.txt" }.Select(name => Path.Join(zip, "docs", name))];
        var viewer = new ViewerDocument(files, 0, _ => Task.FromResult(true), new ViewedArchive(opened!.Archive, views));
        viewer.Resize(10, 80);
        await viewer.OpenAsync().WaitAsync(token);
        Check(viewer.PageText.StartsWith("first file", StringComparison.Ordinal) && viewer.Title == "a.txt (1 of 3) – View" &&
              Directory.GetDirectories(views).Length == 1,
            "The first file of an archive did not show, or more than the shown file was written out.");

        viewer.NextFile.Execute(null);
        await WaitUntilAsync(() => viewer.State == ViewerState.Failed, token);
        Check(viewer.CanRetry && viewer.EmptyDetail.Length > 0 && viewer.NextFile.CanExecute(null),
            "A file of the archive that could not be written did not say why, or Next file stopped there.");

        viewer.NextFile.Execute(null);
        await WaitUntilAsync(() => viewer.IsPageShown && viewer.PageText.StartsWith("second file", StringComparison.Ordinal), token);
        await WaitUntilAsync(() => Directory.GetDirectories(views).Length == 1, token);
        Check(viewer.Title == "b.txt (3 of 3) – View" &&
              File.Exists(Path.Combine(Directory.GetDirectories(views)[0], "b.txt")),
            "Next file did not show the next file of the archive, or kept the copy of the file before.");

        viewer.PreviousFile.Execute(null);
        await WaitUntilAsync(() => viewer.Title == "missing.txt (2 of 3) – View" && viewer.State == ViewerState.Failed, token);
        await viewer.CloseAsync().WaitAsync(token);
        await WaitUntilAsync(() => Directory.GetDirectories(views).Length == 0, token);
    }

    // A picture of one pixel. The window decodes it, so these checks only hand its file around.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    /// <summary>A picture, a text file and a PDF each open in their own mode as N moves through them, the PDF's pages
    /// turn within the file, and a picture that does not decode says why while Text and Hex still show it.</summary>
    private static async Task CheckPicturesAsync(string folder, CancellationToken token)
    {
        const int pageCount = 3;
        var (picture, notes, pdf, broken) = (Path.Combine(folder, "a.png"), Path.Combine(folder, "notes.txt"),
            Path.Combine(folder, "pages.pdf"), Path.Combine(folder, "broken.png"));
        await File.WriteAllBytesAsync(picture, Png, token);
        await File.WriteAllTextAsync(notes, "some notes\r\n", token);
        await File.WriteAllBytesAsync(pdf, InspectorChecks.PdfOf(pageCount), token);
        await File.WriteAllTextAsync(broken, "not a picture\r\n", token);
        var viewer = new ViewerDocument([picture, notes, pdf, broken], 0, _ => Task.FromResult(true));
        viewer.Resize(10, 80);
        await viewer.OpenAsync().WaitAsync(token);
        Check(viewer.IsPicture && viewer.ShowsPicture && !viewer.ShowsPage &&
              viewer.Picture is ViewerPicture.Image { Path: var shown } && shown == picture,
            "F3 on a picture showed its bytes instead of the picture.");

        viewer.ShowHex.Execute(null);
        await WaitUntilAsync(() => viewer.IsHex, token);
        Check(viewer.PageText.StartsWith("00000000  89 50 4E 47", StringComparison.Ordinal) && viewer.Picture is null,
            "A picture did not show as Hex.");
        viewer.ShowPicture.Execute(null);
        await WaitUntilAsync(() => viewer.Picture is ViewerPicture.Image, token);

        viewer.NextFile.Execute(null);
        await WaitUntilAsync(() => viewer.IsText, token);
        Check(viewer.PageText.StartsWith("some notes", StringComparison.Ordinal) && viewer.Picture is null,
            "Next file kept the picture on screen in place of the text file.");

        viewer.NextFile.Execute(null);
        await WaitUntilAsync(() => viewer.Picture is ViewerPicture.Pages, token);
        Check(viewer.Picture is ViewerPicture.Pages { Index: 0, Document.Count: pageCount } &&
              viewer.PositionText == $"Page 1 of {pageCount}",
            "A PDF did not open on its first page with its page count.");
        Check(viewer.StepPage(1) && viewer.PositionText == $"Page 2 of {pageCount}" &&
              viewer.StepPage(int.MaxValue) && viewer.StepPage(1) && viewer.PositionText == $"Page {pageCount} of {pageCount}" &&
              viewer.StepPage(int.MinValue) && viewer.PositionText == $"Page 1 of {pageCount}",
            "Page Down, Page Up, Home or End left the PDF's pages.");

        viewer.NextFile.Execute(null);
        await WaitUntilAsync(() => viewer.Picture is ViewerPicture.Image, token);
        var damaged = (ViewerPicture.Image)viewer.Picture!;
        viewer.ReportPictureFailure(damaged, "bad header", unchecked((int)0x88982F61));
        Check(viewer.IsPictureFailed && viewer.PictureFailure.Contains("bad header", StringComparison.Ordinal) &&
              viewer.ShowText.CanExecute(null) && viewer.ShowHex.CanExecute(null),
            "A picture that did not decode did not say why, or did not offer Text and Hex.");
        viewer.ShowText.Execute(null);
        await WaitUntilAsync(() => viewer.ShowsPage, token);
        viewer.ReportPictureFailure(damaged, "late", decodeError: null);
        Check(viewer.IsText && viewer.PageText.StartsWith("not a picture", StringComparison.Ordinal),
            "Text did not show a broken picture's file, or a late decode replaced it.");
        await viewer.CloseAsync().WaitAsync(token);
        File.Delete(pdf);
        Check(!File.Exists(pdf), "The Viewer held a PDF open after Next file left it.");
    }

    /// <summary>A picture and a PDF inside an archive show from their copies, and each copy is removed once the decode
    /// or the PDF has let go of it, so nothing of the archive stays on the disk after Close.</summary>
    private static async Task CheckArchivePicturesAsync(string folder, CancellationToken token)
    {
        var zip = Path.Combine(folder, "pictures.zip");
        using (var output = File.Create(zip))
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
        {
            foreach (var (name, bytes) in new[] { ("a.png", Png), ("b.pdf", InspectorChecks.PdfOf(2)) })
            {
                using var entry = archive.CreateEntry(name).Open();
                await entry.WriteAsync(bytes, token);
            }
        }
        var opened = await new Archives().OpenAsync(zip, cancellationToken: token) as ArchiveOpening.Opened;
        Check(opened is not null, "The Viewer's ZIP of pictures did not open.");
        var views = Directory.CreateDirectory(Path.Combine(folder, "picture-views")).FullName;
        var viewer = new ViewerDocument([Path.Join(zip, "a.png"), Path.Join(zip, "b.pdf")], 0, _ => Task.FromResult(true),
            new ViewedArchive(opened!.Archive, views));
        viewer.Resize(10, 80);
        await viewer.OpenAsync().WaitAsync(token);
        Check(viewer.Picture is ViewerPicture.Image { Path: var copy } && File.Exists(copy) &&
              copy.StartsWith(views, StringComparison.OrdinalIgnoreCase),
            "A picture inside an archive did not show from its copy.");

        // The window's decode still holds the picture's copy while the Viewer shows the PDF.
        var held = ((ViewerPicture.Image)viewer.Picture!).Path;
        var decode = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = viewer.ReadPictureAsync(() => decode.Task);
        viewer.NextFile.Execute(null);
        await WaitUntilAsync(() => viewer.Picture is ViewerPicture.Pages, token);
        Check(File.Exists(held), "The copy of a picture was removed while its decode still read it.");
        decode.SetResult(true);
        await WaitUntilAsync(() => Directory.GetDirectories(views).Length == 1, token);

        var pages = (ViewerPicture.Pages)viewer.Picture!;
        var render = viewer.ReadPictureAsync(() => Task.Run(() => pages.Document.RenderAsync(0, 2000, 2000, token), token));
        await viewer.CloseAsync().WaitAsync(token);
        Check(render.IsCompleted && Directory.GetDirectories(views).Length == 0,
            "Closing the Viewer left the copy of a PDF from an archive on the disk.");
    }

    /// <summary>A saved Viewer place opens on the screen it overlaps, and a place on a removed screen falls back to the default.</summary>
    private static void CheckPlacement()
    {
        (int X, int Y, int Width, int Height)[] screens = [(0, 0, 1920, 1040), (1920, 0, 1280, 984)];
        var removed = new WindowPlacement { X = -2600, Y = 100, Width = 1000, Height = 700 };
        Check(removed.FitIn(screens) is null, "A Viewer saved on a screen that is gone did not take its default place.");

        var across = new WindowPlacement { X = 2800, Y = 600, Width = 1000, Height = 700, Maximized = true };
        Check(across.FitIn(screens) is { X: 2200, Y: 284, Width: 1000, Height: 700, Maximized: true },
            "A Viewer saved partly off its screen did not move fully onto that screen.");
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
