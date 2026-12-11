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
        }
        finally
        {
            folder.Delete(recursive: true);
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
