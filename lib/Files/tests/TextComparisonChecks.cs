using System.Runtime.Versioning;
using System.Text;
using Syno.Files;

[SupportedOSPlatform("windows")]
internal static class TextComparisonChecks
{
    internal static async Task RunAsync()
    {
        CheckRecurringLines();
        var root = Directory.CreateTempSubdirectory("pSyCo-TextComparison-");
        try
        {
            var leftPath = Path.Join(root.FullName, "left.txt");
            var rightPath = Path.Join(root.FullName, "right.txt");
            await File.WriteAllTextAsync(leftPath, "Alpha  beta\r\n{\r\nKeep pairing\r\n}\r\nEnd", new UTF8Encoding(true));
            await File.WriteAllTextAsync(rightPath, "alpha\tbeta\n{\ninserted\nKeep pairing\n}\nEnd\n", Encoding.BigEndianUnicode);
            await using var left = await ViewerFile.OpenAsync(leftPath);
            await using var right = await ViewerFile.OpenAsync(rightPath);
            var comparison = (ContentComparison.Text)await ContentComparison.ScanAsync(left, right);
            Require(comparison.Result.Changes is [{ LeftStart: 2, LeftCount: 0, RightStart: 2, RightCount: 1 }],
                "An insertion must not shift later lines. Case, repeated spaces and line endings compare by the chosen rules.");
            var page = await comparison.Result.ReadPageAsync(2, 2);
            Require(page is [{ Left: null, Right: { Number: 3, Marks: [{ Start: 0, Length: 8 }] }, Differs: true },
                { Left.Number: 3, Right.Number: 4, Differs: false }],
                "A page starting at an insertion must leave a blank side and retain both files' original line numbers.");
            Require(await ContentComparison.ScanAsync(left, right, new(CaseSensitive: true, IgnoreRepeatedSpaces: false)) is
                ContentComparison.Text { Result.Changes: [{ LeftStart: 0, LeftCount: 1 }, { LeftStart: 2, LeftCount: 0 }] },
                "Strict comparison must also mark the changed case and spacing on the first row.");
            await CheckResyncAsync(comparison.Result);
            await CheckFindAsync(comparison.Result);
            await CheckRedoAsync(comparison.Result);
            var merged = await comparison.Result.MergeAsync(CompareSide.Right, new(2, 1));
            Require(merged.IsIdentical && merged.Left.IsModified && !merged.Right.IsModified && !comparison.Result.Left.IsModified,
                "Merging an insertion must add it to the blank side and leave the previous revision available.");
            var removed = await comparison.Result.MergeAsync(CompareSide.Left, new(2, 1));
            Require(removed.IsIdentical && !removed.Left.IsModified && removed.Right.IsModified,
                "Merging from the blank side must delete just the selected line from the other file.");
            var edited = await removed.EditAsync(CompareSide.Right, "First\r\nSecond");
            Require(await edited.Right.EncodeAsync() is ComparisonEncoding.Encoded encoded &&
                encoded.Bytes.Span.SequenceEqual(new byte[] { 0xfe, 0xff }.Concat(Encoding.BigEndianUnicode.GetBytes("First\nSecond\n")).ToArray()),
                "Edits must encode with the original byte order mark, majority line ending, and final line ending.");

            var rawPath = Path.Join(root.FullName, "utf16-no-bom.txt");
            var utf8Path = Path.Join(root.FullName, "plain.txt");
            await File.WriteAllBytesAsync(rawPath, [0x41, 0, 0x0a, 0]);
            await File.WriteAllTextAsync(utf8Path, "A\n");
            await using var raw = await ViewerFile.OpenAsync(rawPath);
            await using var utf8 = await ViewerFile.OpenAsync(utf8Path);
            Require(await ContentComparison.ScanAsync(raw, utf8) is ContentComparison.Binary { Reason: BinaryComparisonReason.Detected } &&
                await ContentComparison.ScanAsync(raw, utf8, new(LeftEncoding: ViewerEncoding.Utf16LittleEndian)) is
                    ContentComparison.Text { Result.IsIdentical: true },
                "An explicit encoding must allow textual comparison of a file detected as binary.");
            await CheckDisplayAsync(root.FullName);
            await CheckEncodingAsync();
            await CheckSaveAsync(root.FullName);
            await CheckSaveBothAsync(root.FullName);
            await CheckEditDuringSaveAsync(root.FullName);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckFindAsync(TextComparison comparison)
    {
        var forward = ViewerFindDirection.Forward;
        var backward = ViewerFindDirection.Backward;
        Require(await comparison.FindAsync(new("INSERTED"), new(CompareSide.Left, 2, 0), forward) ==
            new ComparisonTextMatch(CompareSide.Right, 2, new(0, 8)),
            "Find must skip a blank aligned row and search the other side with the right row number.");
        Require(await comparison.FindAsync(new("INSERTED", MatchCase: true), new(CompareSide.Left, 0, 0), forward) is null,
            "Find must honor its own case option.");

        var line = "😀 catfish 猫cat cat";
        var edited = await comparison.EditAsync(CompareSide.Left, line);
        var word = new TextFindQuery("cat", WholeWords: true);
        var index = line.LastIndexOf("cat", StringComparison.Ordinal);
        var hit = new ComparisonTextMatch(CompareSide.Left, 0, new(index, 3));
        Require(await edited.FindAsync(word, new(CompareSide.Left, 0, 0), forward) == hit &&
            await edited.FindAsync(word, new(CompareSide.Left, 0, index + 3), backward) == hit &&
            await edited.FindAsync(word, new(CompareSide.Left, 0, index + 2), backward) is null,
            "Find must use the edited text, return UTF-16 columns, and respect whole words and the backward caret.");

        const int prefix = 16 * 1024 - 1;
        var longLine = await edited.EditAsync(CompareSide.Left, new string('x', prefix) + "needle" + new string('x', prefix + 1));
        var acrossWindow = new ComparisonTextMatch(CompareSide.Left, 0, new(prefix, 6));
        Require(await longLine.FindAsync(new("needle"), new(CompareSide.Left, 0, 0), forward) == acrossWindow &&
            await longLine.FindAsync(new("needle"), new(CompareSide.Left, 0, int.MaxValue), backward) == acrossWindow,
            "Find must keep matches that cross a search window boundary in either direction.");
    }

    private static async Task CheckRedoAsync(TextComparison comparison)
    {
        var original = comparison.Left.Text;
        var first = await comparison.EditAsync(CompareSide.Left, original.Replace("Alpha", "First", StringComparison.Ordinal));
        var second = await first.EditAsync(CompareSide.Left, first.Left.Text.Replace("End", "Last", StringComparison.Ordinal));
        var undone = await (await second.UndoAsync()).UndoAsync();
        Require(undone.Left.Text == original && undone.CanRedo && !undone.CanUndo,
            "Undo must restore the text and offer Redo.");
        var redone = await (await undone.RedoAsync()).RedoAsync();
        Require(redone.Left.Text == second.Left.Text && redone.Changes.SequenceEqual(second.Changes) && !redone.CanRedo &&
            redone.CanUndo && (await redone.UndoAsync()).Left.Text == first.Left.Text,
            "Redo must make the undone changes again in order, and Undo must reverse them again.");
        var edited = await (await redone.UndoAsync()).EditAsync(CompareSide.Right, "new");
        Require(!edited.CanRedo && edited.CanUndo, "A new edit must clear the changes that Redo could make.");
    }

    private static async Task CheckResyncAsync(TextComparison comparison)
    {
        var edited = await comparison.EditAsync(CompareSide.Left, comparison.Left.Text.Replace("Alpha", "Edited", StringComparison.Ordinal));
        var resynced = await edited.ResyncAsync(new(2, 3));
        var page = await resynced.ReadPageAsync(0, resynced.RowCount);
        Require(page.Any(row => row is { Left.Number: 2, Right.Number: 3, Differs: true }) &&
            ReferenceEquals(resynced.Left, edited.Left) && resynced.CanUndo,
            "Resync must pair the chosen lines across an adjacent insertion and preserve the text draft and undo.");

        var replaced = await resynced.ResyncAsync(new(2, 2));
        page = await replaced.ReadPageAsync(0, replaced.RowCount);
        Require(page.Any(row => row is { Left.Number: 2, Right.Number: 2, Differs: false }),
            "A new pair must replace a previous pair that uses the same physical line.");

        var undone = await resynced.UndoAsync();
        Require(!undone.Left.IsModified && !undone.CanUndo && undone.Changes.SequenceEqual(comparison.Changes) &&
            undone.Pairs.IsEmpty, "Undo must restore the text and discard manual pairs based on the edited lines.");

        // Left "{" (line 2) is paired with the inserted right line 3, so the right "{" before it has no partner.
        var forced = await comparison.ResyncAsync(new(2, 3));
        page = await forced.ReadPageAsync(0, forced.RowCount);
        Require(forced.Pairs is [{ Left: 2, Right: 3 }] && page is
            [{ Left.Number: 1, Right.Number: 1, Differs: false }, { Left: null, Right.Number: 2, Differs: true },
             { Left.Number: 2, Right.Number: 3, Differs: true }, { Left.Number: 3, Right.Number: 4, Differs: false }, ..],
            "The lines before a pair must align among themselves, and the pair must share one row.");
        var cleared = await forced.ClearPairsAsync();
        Require(cleared.Pairs.IsEmpty && cleared.Changes.SequenceEqual(comparison.Changes) && ReferenceEquals(cleared.Left, forced.Left),
            "Clearing the pairs must align the same text as before Resync.");
    }

    private static async Task CheckEncodingAsync()
    {
        var malformed = ComparisonText.Decode(new("bad.txt", null), [0xef, 0xbb, 0xbf, 0xc3, 0x28],
            new(ViewerMode.Text, ViewerEncoding.Utf8, 3), CancellationToken.None);
        Require(malformed is { ReadOnlyReason: TextReadOnlyReason.IncompatibleEncoding },
            "A malformed file may be compared, but editing cannot silently replace its invalid bytes.");
        var codePage = ComparisonText.Decode(new("cp1252.txt", null), [0xe9],
            new(ViewerMode.Text, ViewerEncoding.Windows1252, 0), CancellationToken.None);
        Require(codePage is { ReadOnlyReason: null } && await codePage.Edit("文", CancellationToken.None).EncodeAsync() is
            ComparisonEncoding.Unencodable { Offset: 0 }, "An edit that the source code page cannot represent must fail explicitly.");
    }

    private static async Task CheckSaveAsync(string root)
    {
        var original = Path.Join(root, "save.txt");
        var copy = Path.Join(root, "save-as.txt");
        await File.WriteAllTextAsync(original, "before\r\n", new UTF8Encoding(true));
        await using var file = await ViewerFile.OpenAsync(original);
        var comparison = ((ContentComparison.Text)await ContentComparison.ScanAsync(file, file)).Result;
        var edit = (await comparison.EditAsync(CompareSide.Left, "after")).Left;
        var written = (ComparisonSave.Saved)await edit.SaveAsync();
        Require(written is { Document.IsModified: false, BackupCleanupPath: null } &&
            (await File.ReadAllBytesAsync(original)).AsSpan().SequenceEqual("\uFEFFafter\r\n"u8),
            "Save must publish the complete original-format bytes and return a clean revision.");
        var savedAgain = (ComparisonSave.Saved)await written.Document.Edit("again", CancellationToken.None).SaveAsync();
        Require(await File.ReadAllTextAsync(original) == "again\r\n", "The next save must use the file identity returned by the previous one.");

        await File.WriteAllTextAsync(original, "other\r\n", new UTF8Encoding(true));
        var next = savedAgain.Document.Edit("unsaved", CancellationToken.None);
        Require(await next.SaveAsync() is ComparisonSave.SourceChanged &&
            await File.ReadAllTextAsync(original) == "other\r\n" && next.IsModified,
            "A same-length external edit must be preserved and leave the comparison revision dirty.");
        Require(await next.SaveAsAsync(copy) is ComparisonSave.Saved { Document.IsModified: false } &&
            await File.ReadAllTextAsync(copy) == "unsaved\r\n",
            "Save As must write the retained revision to a new file after a conflict.");
        Require(await edit.SaveAsAsync(copy) is ComparisonSave.DestinationExists &&
            await File.ReadAllTextAsync(copy) == "unsaved\r\n" && !Directory.EnumerateFiles(root, ".syco-save-*").Any(),
            "Save As must preserve an occupied destination and clean up its staging file.");

        // The original changed on disk since the comparison read it; the person picks it in Save As and confirms Replace.
        var draft = await comparison.EditAsync(CompareSide.Left, "replaced");
        var unconfirmed = new ComparisonSaveTarget.NewFile(original);
        var confirmed = unconfirmed with { ReplacesExisting = true };
        Require((await draft.SaveAsync(unconfirmed, null)).Left is ComparisonSave.DestinationExists &&
            await File.ReadAllTextAsync(original) == "other\r\n",
            "Save As without the confirmed replacement must leave an existing file intact.");
        File.SetAttributes(original, FileAttributes.ReadOnly);
        try
        {
            Require((await draft.SaveAsync(confirmed, null)).Left is ComparisonSave.Failed &&
                await File.ReadAllTextAsync(original) == "other\r\n" && !Directory.EnumerateFiles(root, ".syco-save-*").Any(),
                "A confirmed replacement that Windows refuses must leave the existing file whole and no staging file.");
        }
        finally
        {
            File.SetAttributes(original, FileAttributes.Normal);
        }
        // Another reader holds the file open, as Compare holds the side it shows.
        ComparisonSave replacedSave;
        using (new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            replacedSave = (await draft.SaveAsync(confirmed, null)).Left!;
        Require(replacedSave is ComparisonSave.Saved { Document.IsModified: false } &&
            await File.ReadAllTextAsync(original) == "replaced\r\n" && !Directory.EnumerateFiles(root, ".syco-save-*").Any(),
            "Save As with the confirmed replacement must replace a file that changed on disk and that a reader holds open.");
    }

    private static async Task CheckSaveBothAsync(string root)
    {
        var leftPath = Path.Join(root, "both-left.txt");
        var rightPath = Path.Join(root, "both-right.txt");
        await File.WriteAllTextAsync(leftPath, "one");
        await File.WriteAllBytesAsync(rightPath, [0x63, 0x61, 0x66, 0xe9]);
        await using var left = await ViewerFile.OpenAsync(leftPath);
        await using var right = await ViewerFile.OpenAsync(rightPath);
        var scanned = (ContentComparison.Text)await ContentComparison.ScanAsync(left, right,
            new(RightEncoding: ViewerEncoding.Windows1252));
        var draft = await scanned.Result.EditAsync(CompareSide.Left, "two");
        draft = await draft.EditAsync(CompareSide.Right, "文");
        var original = new ComparisonSaveTarget.Original();
        var check = await draft.SaveAsync(original, original);
        Require(check is { Left: ComparisonSave.Withheld, Right: ComparisonSave.InvalidText { Reason: ComparisonEncoding.Unencodable } } &&
            await File.ReadAllTextAsync(leftPath) == "one", "Save Both must encode both sides before publishing either.");

        draft = await draft.UndoAsync();
        draft = await draft.EditAsync(CompareSide.Right, "cafe");
        await File.WriteAllTextAsync(rightPath, "edit");
        var report = await draft.SaveAsync(original, original);
        var current = draft.ApplySave(report);
        Require(report is { Left: ComparisonSave.Saved, Right: ComparisonSave.SourceChanged } &&
            !current.Left.IsModified && current.Right.IsModified && await File.ReadAllTextAsync(rightPath) == "edit",
            "A partial save must clean only the successful side and keep the failed side's edits.");
        var undone = await current.UndoAsync();
        Require(undone.Left.Text == "two" && undone.Right.Text == "café" && !undone.CanUndo,
            "Undo after a partial save must preserve the successful side and undo the retained edit.");
    }

    private static async Task CheckEditDuringSaveAsync(string root)
    {
        var path = Path.Join(root, "edit-during-save.txt");
        await File.WriteAllTextAsync(path, "one\r\n");
        await using var file = await ViewerFile.OpenAsync(path);
        var scanned = (ContentComparison.Text)await ContentComparison.ScanAsync(file, file);
        var draft = await scanned.Result.EditAsync(CompareSide.Left, "first\nsecond");
        var pending = draft.SaveAsync(new ComparisonSaveTarget.Original(), null);
        var later = draft.EditAsync(CompareSide.Left, "first\nthird");
        var report = await pending;
        var published = draft.ApplySave(report);
        var saved = (await later).ApplySave(report);
        Require(!published.Left.IsModified && saved.Left is { Text: "first\nthird", IsModified: true } &&
            await File.ReadAllTextAsync(path) == "first\r\nsecond\r\n",
            "A later edit result must accept the saved baseline and retain its own unsaved text.");
        var undone = await saved.UndoAsync();
        Require(undone.Left is { Text: "first\nsecond", IsModified: false } && !undone.CanUndo,
            "Undo must reach the saved draft even when saving normalized the line endings.");
    }

    private static async Task CheckDisplayAsync(string root)
    {
        var leftPath = Path.Join(root, "old.txt");
        var rightPath = Path.Join(root, "new.txt");
        await File.WriteAllTextAsync(leftPath, "Start\nold one\n\nKeep 😀\n\nold three\n\nEnd");
        await File.WriteAllTextAsync(rightPath, "Start\nnew one\n\nKeep 🚀\n\nnew three\n\nEnd");
        await using var left = await ViewerFile.OpenAsync(leftPath);
        await using var right = await ViewerFile.OpenAsync(rightPath);
        var comparison = ((ContentComparison.Text)await ContentComparison.ScanAsync(left, right)).Result;
        Require(comparison.Changes is [{ LeftStart: 1, LeftCount: 5, RightStart: 1, RightCount: 5 }] &&
            comparison.Differences is [{ FirstRow: 1, Count: 1 }, { FirstRow: 3, Count: 1 }, { FirstRow: 5, Count: 1 }],
            "Frequent blank lines can join alignment ranges while still appearing equal between display differences.");
        Require(await comparison.GetDifferenceRangesAsync(1) is [{ FirstRow: 0, Count: 7 }],
            "Context that overlaps between differences must show each row once.");
        Require(await comparison.ReadPageAsync(3, 1) is
            [{ Left.Marks: [{ Start: 5, Length: 2 }], Right.Marks: [{ Start: 5, Length: 2 }], Differs: true }],
            "Word highlights must preserve both UTF-16 code units of a changed emoji.");
    }

    private static void CheckRecurringLines()
    {
        var repeated = Enumerable.Range(0, 400).Select(i => i % 2).ToArray();
        int[] left = [2, .. repeated, 3];
        int[] right = [4, .. repeated[..200], 5, .. repeated[200..], 6];
        var (changes, limited) = TextAlignment.Compare(left, right, CancellationToken.None);
        Require(!limited && changes is [{ LeftStart: 0, LeftCount: 1, RightCount: 1 },
            { LeftStart: 201, LeftCount: 0, RightStart: 201, RightCount: 1 },
            { LeftStart: 401, LeftCount: 1, RightStart: 402, RightCount: 1 }],
            "Repeated lines too frequent to anchor must still stay aligned around an insertion.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
