using Syno.SyCo.ViewModels;

/// <summary>The Compare window's lasting rules, on real temporary files: it opens on the first difference,
/// Next and Previous move between differences, and the summary names the one that shows.</summary>
static class CompareDocumentChecks
{
    internal static async Task CheckAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var folder = Directory.CreateTempSubdirectory("psyco-compare-");
        try
        {
            var left = Path.Combine(folder.FullName, "left.txt");
            var right = Path.Combine(folder.FullName, "right.txt");
            var lines = Enumerable.Range(0, 30).Select(n => $"line {n}").ToArray();
            await File.WriteAllTextAsync(left, string.Join("\r\n", lines), token);
            lines[5] = "changed 5";
            lines[20] = "changed 20";
            await File.WriteAllTextAsync(right, string.Join("\r\n", lines), token);

            var compare = new CompareDocument(new(left, right));
            compare.Resize(10);
            await compare.OpenAsync().WaitAsync(token);
            await WaitUntilAsync(() => compare.Page.Left.StartsWith(" 3: line 2", StringComparison.Ordinal), token);
            Check(compare.Summary == "Difference 1 of 2" && compare.Top == 2 && compare.Page.DifferingRows is [3] &&
                  compare.Page.RightMarks.Count > 0 && compare.Next.CanExecute(null) && !compare.Previous.CanExecute(null),
                "Compare did not open on the first difference with the rows above it.");

            compare.Next.Execute(null);
            await WaitUntilAsync(() => compare.Page.Left.StartsWith("18: line 17", StringComparison.Ordinal), token);
            Check(compare.Summary == "Difference 2 of 2" && !compare.Next.CanExecute(null) && compare.Previous.CanExecute(null),
                "Next did not show the second difference, or offered a third.");

            await compare.CloseAsync().WaitAsync(token);
            Check(!compare.IsShown && compare.Summary.Length == 0, "A closed Compare still showed its comparison.");

            await CheckChangesAsync(folder.FullName, token);
            await CheckResyncAsync(folder.FullName, token);
            CheckChoicesKept();
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>A merge changes the other side and marks it changed, Undo restores it, and a save never writes
    /// over a file that another program changed or loses the changes when it fails.</summary>
    private static async Task CheckChangesAsync(string folder, CancellationToken token)
    {
        var left = Path.Combine(folder, "edit-left.txt");
        var right = Path.Combine(folder, "edit-right.txt");
        await File.WriteAllTextAsync(left, "one\r\ntwo\r\nthree\r\n", token);
        await File.WriteAllTextAsync(right, "one\r\nsecond line\r\nthree\r\n", token);

        var compare = new CompareDocument(new(left, right));
        try
        {
            compare.Resize(10);
            await compare.OpenAsync().WaitAsync(token);
            await WaitUntilAsync(() => compare.Page.Right.Contains("second line", StringComparison.Ordinal), token);
            compare.IsEditing = true;
            Check(compare.IsEditing && compare.CopyToRight.CanExecute(null),
                "Edit mode did not offer Copy right on the first difference.");

            compare.CopyToRight.Execute(null);
            await WaitUntilAsync(() => compare.IsRightChanged && compare.Page.Right.Contains("2: two", StringComparison.Ordinal), token);
            Check(!compare.IsLeftChanged && compare.Summary == "No differences found" && compare.Title.StartsWith("edit-left.txt – *edit-right.txt", StringComparison.Ordinal),
                "Copy right did not put the left lines in the right file, or did not mark only the right side changed.");

            compare.Undo.Execute(null);
            await WaitUntilAsync(() => !compare.IsRightChanged && compare.Page.Right.Contains("second line", StringComparison.Ordinal), token);
            Check(compare.Summary == "Difference 1 of 1" && !compare.CanUndo, "Undo did not restore the right file's text.");

            compare.CopyToRight.Execute(null);
            await WaitUntilAsync(() => compare.IsRightChanged, token);
            await using (new FileStream(right, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var failed = await compare.SaveAsync(null, new Syno.Files.ComparisonSaveTarget.Original()).WaitAsync(token);
                Check(!failed.IsSaved && failed.ChangedOnDisk.Count == 0 && compare.IsRightChanged &&
                      compare.Notice.StartsWith("Couldn’t save right.", StringComparison.Ordinal),
                    "A failed save did not keep the right side changed and say why it failed.");
            }

            await File.WriteAllTextAsync(right, "written by another program", token);
            var changed = await compare.SaveAsync(null, new Syno.Files.ComparisonSaveTarget.Original()).WaitAsync(token);
            Check(changed.ChangedOnDisk is [Syno.Files.CompareSide.Right] && compare.IsRightChanged &&
                  await File.ReadAllTextAsync(right, token) == "written by another program",
                "A save wrote over a file that another program changed, instead of asking.");
        }
        finally
        {
            await compare.CloseAsync().WaitAsync(token);
        }
    }

    /// <summary>Resync chooses a line on one side, then pairs it with a line on the other side; Clear forgets the pair.</summary>
    private static async Task CheckResyncAsync(string folder, CancellationToken token)
    {
        var left = Path.Combine(folder, "resync-left.txt");
        var right = Path.Combine(folder, "resync-right.txt");
        await File.WriteAllTextAsync(left, "one\r\ntwo\r\nthree\r\n", token);
        await File.WriteAllTextAsync(right, "zero\r\none\r\ntwo\r\nthree\r\n", token);

        var compare = new CompareDocument(new(left, right));
        try
        {
            compare.Resize(10);
            await compare.OpenAsync().WaitAsync(token);
            // The right file's first line has no partner, so the left "one" shows in the second row.
            await WaitUntilAsync(() => compare.Page.Left.Contains("1: one", StringComparison.Ordinal), token);
            compare.PlaceCaret(Syno.Files.CompareSide.Left, 1);
            compare.Resync();
            await WaitUntilAsync(() => compare.Page.LeftChosen is [1], token);
            Check(compare.Page.RightChosen.Count == 0 && compare.ClearResync.CanExecute(null),
                "Resync did not mark the chosen left line, or offered nothing to clear.");

            compare.PlaceCaret(Syno.Files.CompareSide.Right, 0);
            compare.Resync();
            await WaitUntilAsync(() => compare.Page.LeftChosen is [0] && compare.Page.RightChosen is [0], token);
            Check(compare.Page.Left.StartsWith("1: one", StringComparison.Ordinal) &&
                  compare.Page.Right.StartsWith("1: zero", StringComparison.Ordinal),
                "Resync did not show the two chosen lines in one row.");

            compare.ClearResync.Execute(null);
            await WaitUntilAsync(() => compare.Page.LeftChosen.Count == 0 && compare.Page.Right.StartsWith("1: zero", StringComparison.Ordinal) &&
                !compare.Page.Left.StartsWith("1: one", StringComparison.Ordinal), token);
            Check(!compare.ClearResync.CanExecute(null), "Clear resync stayed on after it forgot the pair.");
        }
        finally
        {
            await compare.CloseAsync().WaitAsync(token);
        }
    }

    /// <summary>The next Compare window starts with the choices the person set in the last one.</summary>
    private static void CheckChoicesKept()
    {
        var saved = CompareDocument.Choices;
        try
        {
            _ = new CompareDocument(new("a.txt", "b.txt")) { OnlyDifferences = true, Context = 5 };
            var next = new CompareDocument(new("c.txt", "d.txt"));
            Check(next.OnlyDifferences && next.Context == 5 && CompareDocument.Choices.Context == 5,
                "A new Compare window did not start with the choices set in the last one.");
        }
        finally
        {
            CompareDocument.Choices = saved;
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
