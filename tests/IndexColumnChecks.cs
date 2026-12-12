using System.Collections.Concurrent;
using System.Collections.Immutable;
using Syno.Files;
using Syno.Index;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

/// <summary>
/// The panel columns the index fills, on real temporary folders and a fake index: no writes asked while their columns are
/// hidden, values filled into the shown rows in place, the count of missing values and its reason, and a late answer for
/// a folder the tab left dropped.
/// </summary>
static class IndexColumnChecks
{
    internal static async Task CheckAsync()
    {
        var root = Directory.CreateTempSubdirectory("pSyCo-IndexColumns-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var main = root.CreateSubdirectory("main").FullName;
        var other = root.CreateSubdirectory("other").FullName;
        Directory.CreateDirectory(Path.Join(main, "docs"));
        Directory.CreateDirectory(Path.Join(main, "unindexed"));
        await File.WriteAllTextAsync(Path.Join(main, "log.txt"), "log", deadline.Token);
        await File.WriteAllTextAsync(Path.Join(main, "quiet.txt"), "quiet", deadline.Token);
        await File.WriteAllTextAsync(Path.Join(other, "x.txt"), "x", deadline.Token);

        var asked = new ConcurrentQueue<bool>();
        TaskCompletionSource<IndexOutcome<IndexedFolderSizes>>? held = null;
        var heldAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new Engine(new Folders(index: null), (folder, names, writes, _) =>
        {
            if (folder == other)
                return Task.FromResult<IndexOutcome<IndexedFolderSizes>>(
                    new IndexOutcome<IndexedFolderSizes>.Failed(new(IndexFailureKind.Unavailable, "Stopped.")));
            if (names is null)
                asked.Enqueue(writes);
            if (Volatile.Read(ref held) is { } hold)
            {
                heldAsked.TrySetResult();
                return hold.Task;
            }
            IndexedFolderSize[] entries = writes
                ? [new("docs", 40, 2, 0, new SearchWrites(3, 4096, false)), new("log.txt", 3, null, null, new SearchWrites(7, null, false))]
                : [new("docs", 40, 2, 0)];
            return Task.FromResult<IndexOutcome<IndexedFolderSizes>>(
                new IndexOutcome<IndexedFolderSizes>.Available(new(entries, (ulong)entries.Length, true, false)));
        });
        var commander = new Commander(new ViewState { LeftFolder = main, RightFolder = other }, engine);
        var tab = commander.Left;
        try
        {
            var sized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.SizesChanged += (_, _) => sized.TrySetResult();
            await tab.NavigateAsync(main).WaitAsync(deadline.Token);
            await sized.Task.WaitAsync(deadline.Token);
            var rows = tab.Rows.ToDictionary(row => row.Name);
            Check(asked.All(writes => !writes) && rows["docs"].FilesText == 2.ToString("N0") &&
                rows["log.txt"].WritesText.Length == 0 && tab.IndexGap is null,
                "Hidden index columns asked for writes, the counts did not come with the size, or a missing count showed.");
            Check(rows["log.txt"].Created is not null && rows["log.txt"].CreatedText.Length > 0,
                "A file's row did not carry the date the folder's read gave it.");

            var listed = tab.Rows;
            var filled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var counted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.ValuesChanged += (_, changed) =>
            {
                if (changed.Any(row => row.Name == "log.txt"))
                    filled.TrySetResult();
            };
            tab.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(Tab.IndexGap) && tab.IndexGap is not null)
                    counted.TrySetResult();
            };
            tab.Columns = Shown("Writes");
            await Task.WhenAll(filled.Task, counted.Task).WaitAsync(deadline.Token);
            Check(ReferenceEquals(listed, tab.Rows) && asked.Last() && rows["log.txt"].WritesText == 7.ToString("N0") &&
                rows["log.txt"].WrittenText.Length == 0 && rows["docs"].WrittenText.Length > 0 &&
                rows["quiet.txt"].WritesText.Length == 0,
                "A shown Writes column did not ask for writes, or the writes did not fill the listed rows in place.");
            Check(tab.IndexGap is { Entries: 1, Failure: null, IsPending: false },
                "The panel did not count the one folder the index left without writes.");

            var byWrites = new EntrySort(EntryColumn.Writes);
            var mostFirst = byWrites with { Descending = true };
            Check(byWrites.Compare(rows["docs"], rows["log.txt"]) < 0 && mostFirst.Compare(rows["docs"], rows["log.txt"]) > 0 &&
                byWrites.Compare(rows["quiet.txt"], rows["log.txt"]) > 0 && mostFirst.Compare(rows["quiet.txt"], rows["log.txt"]) > 0,
                "A sort by Writes did not put the entries without writes last in both directions.");

            var hold = new TaskCompletionSource<IndexOutcome<IndexedFolderSizes>>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref held, hold);
            tab.Columns = Shown("Writes", "Files");
            await heldAsked.Task.WaitAsync(deadline.Token);
            Volatile.Write(ref held, null);
            var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(Tab.IndexGap) && tab.IndexGap?.Failure is not null)
                    failed.TrySetResult();
            };
            await tab.NavigateAsync(other).WaitAsync(deadline.Token);
            hold.SetResult(new IndexOutcome<IndexedFolderSizes>.Available(
                new([new("log.txt", 3, null, null, new SearchWrites(99, null, false))], 1, true, false)));
            await failed.Task.WaitAsync(deadline.Token);
            Check(rows["log.txt"].WritesText == 7.ToString("N0"), "A late answer for a folder the tab left changed its rows.");
            Check(tab.IndexGap is { Entries: 1, Failure.Kind: IndexFailureKind.Unavailable },
                "An index that does not answer did not count the entries left without writes, or did not say why.");
        }
        finally
        {
            commander.Close();
            root.Delete(recursive: true);
        }
    }

    private static PanelColumns Shown(params string[] ids) =>
        new([], ids.ToImmutableDictionary(id => id, _ => true, StringComparer.Ordinal));

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
