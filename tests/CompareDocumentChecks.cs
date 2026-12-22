using Syno.SyCo;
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
            await CheckOpenLineAsync(folder.FullName, token);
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

            var choice = SaveChoice.Cancel;
            var questions = 0;
            var copy = Path.Combine(folder, "edit-copy.txt");
            var saves = new CompareSaves(compare, new(_ =>
            {
                questions++;
                return Task.FromResult(choice);
            }, path => Task.FromResult(path == right), _ => Task.FromResult<string?>(copy)));
            Check(!await saves.SettleAsync().WaitAsync(token) && questions == 1 && compare.IsRightChanged,
                "Cancel in the question before the close let the window close, or lost the changes.");
            choice = SaveChoice.Save;
            Check(await saves.SettleAsync().WaitAsync(token) && questions == 2 && !compare.IsRightChanged &&
                  await File.ReadAllTextAsync(right, token) == "written by another program" &&
                  await File.ReadAllTextAsync(copy, token) == "one\r\ntwo\r\nthree\r\n",
                "Save before the close did not put the changes in the file the person chose, or wrote over another program's text.");
        }
        finally
        {
            await compare.CloseAsync().WaitAsync(token);
        }
    }

    /// <summary>The line that is still being typed counts as an unsaved change, so Save is on and Exit asks about it.</summary>
    private static async Task CheckOpenLineAsync(string folder, CancellationToken token)
    {
        var left = Path.Combine(folder, "type-left.txt");
        var right = Path.Combine(folder, "type-right.txt");
        await File.WriteAllTextAsync(left, "one\r\ntwo\r\nthree\r\n", token);
        await File.WriteAllTextAsync(right, "one\r\nsecond\r\nthree\r\n", token);

        var compare = new CompareDocument(new(left, right));
        try
        {
            compare.Resize(10);
            await compare.OpenAsync().WaitAsync(token);
            await WaitUntilAsync(() => compare.Page.Left.Contains("two", StringComparison.Ordinal), token);
            compare.IsEditing = true;
            compare.FocusSide(Syno.Files.CompareSide.Left);
            compare.BeginEdit();
            Check(compare.OpenLine is { Text: "two" } && !compare.CanSave, "An open line without a change turned Save on.");

            compare.LineText = "typed";
            Check(compare.CanSave && compare.CanSaveLeft && !compare.CanSaveRight && compare.Title.StartsWith('*'),
                "A line that is being typed did not count as an unsaved change of its side.");
            compare.DropLine();
            Check(compare.OpenLine is null && !compare.CanSave && !await compare.HasUnsavedChangesAsync().WaitAsync(token),
                "A line dropped with Esc still counted as a change.");

            compare.BeginEdit();
            compare.LineText = "typed";
            Check(await compare.HasUnsavedChangesAsync().WaitAsync(token) && compare.OpenLine is null && compare.CanSaveLeft,
                "The question before Exit did not see the line that was still being typed.");
            Check((await compare.SaveChangesAsync().WaitAsync(token)).IsSaved &&
                  await File.ReadAllTextAsync(left, token) == "one\r\ntyped\r\nthree\r\n", "Save did not write the typed line.");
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
