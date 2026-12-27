using Syno.Files;

/// <summary>The files that a rule kept stand in the list again after a restart, and the person can still replace them.</summary>
internal static class LeftChecks
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Left-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        try
        {
            var from = root.CreateSubdirectory("from").FullName;
            var to = root.CreateSubdirectory("to").FullName;
            var recovery = Path.Join(root.FullName, "recovery");
            var now = DateTime.UtcNow;
            foreach (var name in new[] { "a.txt", "b.txt" })
            {
                File.WriteAllText(Path.Join(from, name), "source " + name);
                File.WriteAllText(Path.Join(to, name), "newer");
                File.SetLastWriteTimeUtc(Path.Join(from, name), now.AddDays(-2));
                File.SetLastWriteTimeUtc(Path.Join(to, name), now.AddDays(-1));
            }

            var session = await FileOperations.OpenAsync(recovery, cancellationToken: token);
            var copy = session.Operations.StartCopy(new(from, to, [Entry("a.txt"), Entry("b.txt")], ExistingFiles.UpdateNewer), token);
            await copy.Completion.WaitAsync(token);
            var kept = copy.ReadProgress().Progress.Failures;
            Check(session.Left.IsEmpty && kept.Count == 2 && kept.All(static failure => failure.Kept is not null), "The rule did not keep two newer files.");
            // The person skipped b.txt.
            // A retry of a.txt had not ended when the window closed, and then it did nothing.
            var retry = session.Operations.Retry(copy, [kept.Single(static failure => IsFirst(failure.Item.Source)).Item], new CancellationToken(true));
            Check(await session.Operations.ShutdownAsync(), "The first session did not close.");
            session.Operations.SaveLeft([new(copy, static _ => false), new(copy, IsFirst) { Retry = retry }]);

            session = await FileOperations.OpenAsync(recovery, cancellationToken: token);
            Check(session.Interrupted.Operations.IsEmpty && session.Left is [{ Kind: FileOperationKind.Copy, Rule: ExistingFiles.UpdateNewer } only] &&
                  only.Source == from && only.Destination == to, "The next session did not get the list, or offered to continue the copy.");
            var left = session.Left[0].Run;
            await left.Completion.WaitAsync(token);
            var again = left.ReadProgress().Progress.Failures.Single();
            Check(left.CanRetry && again.Kept is { IsSameDate: false } && kept.Contains(again), "A kept file came back as something else.");
            var report = await session.Operations.Retry(left, [again.Item], token, ExistingFiles.UpdateChanged).Completion.WaitAsync(token);
            Check(report.Counts.Completed == 1 && File.ReadAllText(Path.Join(to, "a.txt")) == "source a.txt" && File.ReadAllText(Path.Join(to, "b.txt")) == "newer",
                "The kept file could not be replaced after a restart, or another one was.");
            await session.Operations.ShutdownAsync();
            session.Operations.SaveLeft([]);
            // Another version, or a damaged disk, can leave any of these. File operations must start all the same.
            foreach (var damaged in new string?[] { null, "", "[{}]", "[null]", "{", """[{"Transfer":{"Items":[null]},"Sizes":[null]}]""" })
            {
                if (damaged is not null)
                    File.WriteAllText(Path.Join(recovery, "left.json"), damaged);
                session = await FileOperations.OpenAsync(recovery, cancellationToken: token);
                Check(session.Left.IsEmpty, "A finished or damaged list came back.");
                await session.Operations.ShutdownAsync();
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine("PASS: the files that a rule kept are listed again after a restart, and can still be replaced.");
    }

    private static bool IsFirst(string source) => source.EndsWith("a.txt", StringComparison.Ordinal);

    private static FolderEntry Entry(string name) => new(name, FileAttributes.Normal, null, null);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
