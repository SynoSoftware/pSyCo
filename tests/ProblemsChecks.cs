using System.Collections.Concurrent;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

/// <summary>
/// The files that a Copy did not do are listed until each one is settled: a retry, a skip, its Undo and a Replace change exactly
/// the files they name.
/// </summary>
static class ProblemsChecks
{
    internal static void Check()
    {
        Check(Problem.PlaceBelow(@"D:\Photos", @"D:\Photos 2025\May") == @"D:\Photos 2025\May" &&
              Problem.PlaceBelow(@"D:\Photos", @"D:\Photos\May") == "May" && Problem.PlaceBelow(@"D:\", @"D:\May") == "May" &&
              Problem.PlaceBelow(@"D:\Photos", @"D:\photos") == "photos",
            "The Folder column cut a folder that only starts with the source's name, or did not shorten one below it.");
        // The app calls Problems on the UI thread only, so the checks run on one thread too.
        var previous = SynchronizationContext.Current;
        var thread = new OneThread();
        SynchronizationContext.SetSynchronizationContext(thread);
        try
        {
            thread.Run(CheckAnswersAsync);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static async Task CheckAnswersAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-Problems-");
        var left = root.CreateSubdirectory("left").FullName;
        var right = root.CreateSubdirectory("right").FullName;
        var source = Directory.CreateDirectory(Path.Join(left, "docs")).FullName;
        var target = Directory.CreateDirectory(Path.Join(right, "docs")).FullName;
        foreach (var name in new[] { "a.txt", "b.txt" })
        {
            File.WriteAllText(Path.Join(source, name), "new " + name);
            File.WriteAllText(Path.Join(target, name), "old");
        }
        var busy = Path.Join(source, "busy.txt");
        File.WriteAllText(busy, "busy");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var commander = new Commander(TabChecks.Opened(left, right), new Engine(new Folders(index: null)));
        var opening = FileOperations.OpenAsync(Path.Join(root.FullName, "recovery"), cancellationToken: deadline.Token);
        var operations = new Operations(commander, opening, _ => Task.FromResult(DeleteChoice.Delete),
            message => throw new InvalidOperationException(message),
            prompt => Task.FromResult<TransferOptions?>(new TransferOptions.Items(prompt.InitialDestination, ExistingFiles.Ask)));
        var problems = new Problems(operations);
        var remained = 0;
        problems.Remained += () => remained++;
        var holder = new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            Check(await commander.Left.NavigateAsync(left) && await commander.Right.NavigateAsync(right), "The fixture folders did not open.");
            commander.Left.SetMarksAndFocus([], commander.Left.Rows.Single(static row => row.Name == "docs"));
            var copy = operations.TransferAsync(commander.Left, FileOperationKind.Copy);
            await WaitAsync(() => problems.Left.Count == 3 && remained == 1);
            Check(File.ReadAllText(Path.Join(target, "a.txt")) == "old", "The Copy replaced a file before the person answered.");
            CheckGroups([.. problems.Left], source);

            var held = Find("busy.txt");
            Check(held.Takes(ProblemAnswer.Retry) && !held.Takes(ProblemAnswer.Replace) && !Find("a.txt").Takes(ProblemAnswer.Retry),
                "A problem offered an answer that does not fit it.");
            await problems.AnswerAsync(ProblemAnswer.Retry, [held]);
            await WaitAsync(() => Find("busy.txt") is { HasFailedAgain: true, Pressed: null });
            Check(problems.Left.Count == 3 && Find("busy.txt").Key == held.Key && remained == 1,
                "A retry that failed again lost the file, listed it twice, or opened the page again.");

            holder.Dispose();
            await problems.AnswerAsync(ProblemAnswer.Retry, [Find("busy.txt")]);
            await WaitAsync(() => problems.Left.Count == 2);
            Check(File.ReadAllText(Path.Join(target, "busy.txt")) == "busy", "A file counted as done, but the retry did not copy it.");

            await problems.AnswerAsync(ProblemAnswer.Skip, [Find("a.txt")]);
            Check(problems.Left.Count == 1 && problems.NextUndo is [{ Name: "a.txt" }], "Skip did not take only its own file away.");
            await problems.UndoAsync(problems.NextUndo);
            await WaitAsync(() => problems.Left.Count == 2 && Find("a.txt") is { Question: not null, Pressed: null });
            Check(File.ReadAllText(Path.Join(target, "a.txt")) == "old", "Undo of a Skip replaced the file instead of asking again.");

            await problems.AnswerAsync(ProblemAnswer.Replace, problems.Left);
            await WaitAsync(() => problems.Left.Count == 0);
            Check(File.ReadAllText(Path.Join(target, "a.txt")) == "new a.txt" && File.ReadAllText(Path.Join(target, "b.txt")) == "new b.txt" &&
                problems.Settled.Count == 3 && problems.Settled.All(static settled => !settled.IsSkipped),
                "Replace left a file as it was, or a settled file was counted as skipped.");
            await copy.WaitAsync(deadline.Token);

            // A Delete lists what it left as a Copy does, and Retry on its row deletes exactly that.
            var shell = new MainViewModel(() => { }, commander, (_, _) => { }, _ => Task.FromResult<string?>(null));
            var lanes = new OperationLanes(operations, problems, shell, _ => Task.FromResult(false), _ => Task.FromResult(false));
            holder = new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.None);
            commander.Left.SetMarksAndFocus([], commander.Left.Rows.Single(static row => row.Name == "docs"));
            var delete = operations.DeleteAsync(commander.Left);
            await WaitAsync(() => problems.Left.Any(static problem => problem.Name == "busy.txt"));
            await delete.WaitAsync(deadline.Token);
            held = Find("busy.txt");
            Check(held is { Reason: ProblemReason.InUse, Origin: DeleteActivity } && held.Takes(ProblemAnswer.Retry) && !held.Takes(ProblemAnswer.Replace) &&
                !File.Exists(Path.Join(source, "a.txt")), "A Delete did not list the file that a program holds, or offered an answer that does not fit it.");

            shell.Show(PageId.Operations);
            lanes.OpenTab(OperationLane.Deletes);
            lanes.Select(OperationLane.Deletes, [.. lanes.Deletes]);
            OperationActivity? shown = null;
            lanes.FilesRequested += operation => shown = operation;
            Check(lanes.Retry.CanExecute(null) && lanes.ShowFiles.CanExecute(null) && !lanes.Edit.CanExecute(null),
                "The row of a Delete that left a file did not offer Retry and Show files.");
            lanes.ShowFiles.Execute(null);
            Check(shown == held.Origin, "Show files asked for the files of another operation.");
            await problems.AnswerAsync(ProblemAnswer.Skip, [held]);
            Check(problems.Left.Count == 0 && !lanes.Retry.CanExecute(null) && problems.NextUndo is [{ Name: "busy.txt" }],
                "A skipped file of a Delete stayed in the list, or no Undo was offered for it.");
            await problems.UndoAsync(problems.NextUndo);
            Check(Find("busy.txt").Takes(ProblemAnswer.Retry) && lanes.Retry.CanExecute(null), "Undo did not bring back a skipped file of a Delete.");
            await problems.AnswerAsync(ProblemAnswer.Retry, [held]);
            await WaitAsync(() => Find("busy.txt") is { HasFailedAgain: true, Pressed: null });

            holder.Dispose();
            lanes.Retry.Execute(null);
            await WaitAsync(() => problems.Left.Count == 0);
            Check(!File.Exists(busy), "A file counted as deleted, but the retry left it.");
            Check(remained == 1, "A Delete that left a file opened the page.");
        }
        finally
        {
            holder.Dispose();
            try
            {
                await operations.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                commander.Left.Close();
                commander.Right.Close();
                root.Delete(recursive: true);
            }
        }

        Problem Find(string name) => problems.Left.Single(problem => problem.Name == name);

        async Task WaitAsync(Func<bool> isReached)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            problems.Changed += Look;
            problems.Remained += Look;
            try
            {
                Look();
                await reached.Task.WaitAsync(deadline.Token);
            }
            finally
            {
                problems.Changed -= Look;
                problems.Remained -= Look;
            }

            void Look()
            {
                if (isReached())
                    reached.TrySetResult();
            }
        }
    }

    private static void CheckGroups(Problem[] left, string source)
    {
        var all = ProblemsSnapshot.Build(left, string.Empty);
        Check(all.Groups[(int)ProblemReason.InUse].Files is [{ Name: "busy.txt" }] && all.Groups[(int)ProblemReason.Exists].Files.Length == 2,
            "A problem stands under the wrong reason.");
        var found = ProblemsSnapshot.Build(left, "A.TXT");
        Check(found is { Found: [{ Name: "a.txt" }], Left: 3 }, "Find missed a file, kept another one, or hid how many problems there are.");

        Check(ProblemFolder.Build(all.Found) is [{ File: null, Count: 3 } folder] && folder.Path == source && folder.Name == "docs" &&
            folder.CountOf(ProblemReason.Exists) == 2 && folder.CountOf(ProblemReason.InUse) == 1 && folder.Children.Length == 3,
            "The folder grid miscounted a folder, or gave a line to a folder that holds nothing but one other.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class OneThread : SynchronizationContext
    {
        private readonly BlockingCollection<Action> _posted = [];

        public override void Post(SendOrPostCallback callback, object? state) => _posted.Add(() => callback(state));

        /// <summary>Runs the work and what it posts on this thread, until the work ends.</summary>
        internal void Run(Func<Task> work)
        {
            var task = work();
            task.ContinueWith(_ => _posted.Add(static () => { }), TaskScheduler.Default);
            while (!task.IsCompleted)
                _posted.Take()();
            task.GetAwaiter().GetResult();
        }
    }
}
