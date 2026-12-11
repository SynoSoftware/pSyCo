using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.ViewModels;

/// <summary>Synchronize folders' lasting rules, driven through a fake comparison so no disk is read.</summary>
static class SynchronizeChecks
{
    internal static async Task CheckAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var identity = new FileIdentity(Guid.NewGuid(), 7);
        List<SynchronizeRequest> requests = [];
        var source = new FakeComparison();
        var model = new Synchronize(source.CompareAsync, request =>
        {
            requests.Add(request);
            return Task.FromResult(true);
        }, new FolderReference(@"C:\Work", identity), @"D:\Backup");

        Check(model.State == SynchronizeState.NotCompared && !model.CanSynchronize && model.CanCompare,
            "A window with both roots did not wait for Compare, or offered Synchronize before it.");

        var comparing = model.CompareAsync();
        Check(!await source.Started.Reader.ReadAsync(token), "A comparison listed the same files while Same was off.");
        source.Send(Page(Entry("new.txt", TreeDifference.SourceOnly), Entry("same.txt", TreeDifference.Same)));
        await WaitUntilAsync(() => model.Rows.Count == 1, token);
        Check(model.Rows[0].Action == "Copy" && !model.CanSynchronize,
            "An arriving entry was not listed at once, Same was shown by default, or Synchronize ran before the end.");
        source.Send(Page(Entry("old.txt", TreeDifference.DestinationOnly)));
        source.Send(new TreeComparisonStep.Compared(Totals(conflicts: 0)));
        source.End();
        await comparing.WaitAsync(token);
        Check(model.State == SynchronizeState.Compared && model.CanSynchronize && model.Rows.Count == 2 &&
              model.Rows[1].Action == "Keep" && model.Summary.Contains("Keep 1 file", StringComparison.Ordinal),
            "A complete comparison did not offer Synchronize or keep the destination's extra file.");

        model.Mirror = true;
        Check(model.Rows[1].Action == "Delete" && model.Summary.Contains("Delete 1 file", StringComparison.Ordinal) &&
              model.CanSynchronize, "Mirror did not turn the extra file into a deletion in the list and the totals.");

        var version = model.ListVersion;
        model.ShowSame = true;
        Check(await source.Started.Reader.ReadAsync(token) && model.ListVersion > version,
            "Showing Same after a comparison that only counted the same files did not compare again to list them.");
        source.Send(Page(Entry("new.txt", TreeDifference.SourceOnly), Entry("same.txt", TreeDifference.Same),
            Entry("old.txt", TreeDifference.DestinationOnly)));
        source.Send(new TreeComparisonStep.Compared(Totals(conflicts: 0)));
        source.End();
        await WaitUntilAsync(() => model.State == SynchronizeState.Compared, token);
        Check(model.Rows.Count == 3, "Showing Same did not list the same file.");

        await model.SynchronizeAsync().WaitAsync(token);
        Check(requests is [{ Mirror: true, Destination: @"D:\Backup", Source.Identity: { } passed, Compared.Entries.Count: 3 }] &&
              passed == identity,
            "Synchronize did not start a Mirror of the panel's folder with its identity and the listed entries.");

        var shown = model.Rows;
        comparing = model.CompareAsync();
        await source.Started.Reader.ReadAsync(token);
        Check(ReferenceEquals(model.Rows, shown) && model.CanSynchronize,
            "Compare again removed the shown rows before the new ones arrived.");
        // The entry is sent before the root changes, so it reaches the model as a late reply.
        source.Send(Page(Entry("late.txt", TreeDifference.SourceOnly)));
        model.SetDestination(@"D:\Other");
        source.End();
        await comparing.WaitAsync(token);
        Check(model.Rows.Count == 0 && model.State == SynchronizeState.NotCompared && !model.CanSynchronize,
            "A reply for the old destination was shown, or its comparison stayed after the root changed.");

        comparing = model.CompareAsync();
        await source.Started.Reader.ReadAsync(token);
        source.Send(Page(Entry("first.txt", TreeDifference.Changed)));
        await WaitUntilAsync(() => model.Rows.Count == 1, token);
        model.Stop();
        await comparing.WaitAsync(token);
        Check(model.State == SynchronizeState.Stopped && model.Rows.Count == 1 && !model.CanSynchronize,
            "Stop removed the entries found so far, or offered Synchronize for a partial comparison.");

        comparing = model.CompareAsync();
        await source.Started.Reader.ReadAsync(token);
        source.Send(new TreeComparisonStep.Compared(Totals(conflicts: 2)));
        source.End();
        await comparing.WaitAsync(token);
        Check(model.State == SynchronizeState.Compared && !model.CanSynchronize,
            "A comparison with conflicts offered Synchronize.");

        comparing = model.CompareAsync();
        await source.Started.Reader.ReadAsync(token);
        source.Send(new TreeComparisonStep.Failed(new EntryEditOutcome.DestinationInsideSource(@"D:\Other")));
        source.End();
        await comparing.WaitAsync(token);
        Check(model.State == SynchronizeState.Failed && model.CanRetry && model.EmptyDetail.Length > 0,
            "A comparison that failed did not say why or offer Retry.");

        model.ByContent = true;
        Check(model.State == SynchronizeState.NotCompared,
            "Another rule kept the comparison that the earlier rule found, so Synchronize could act on it.");
        // The rule is remembered for the next window of the process, so the checks after this one start from the default.
        model.ByContent = false;

        comparing = model.CompareAsync();
        await source.Started.Reader.ReadAsync(token);
        model.Close();
        source.Send(Page(Entry("closed.txt", TreeDifference.SourceOnly)));
        source.End();
        await comparing.WaitAsync(token);
        Check(model.Rows.Count == 0, "A reply that arrived after the window closed was shown.");
    }

    private static TreeComparisonStep.Page Page(params TreeEntry[] entries) => new([.. entries], entries.Length);

    private static TreeTotals Totals(long conflicts) =>
        new(CopyFiles: 1, CopyBytes: 10, Same: 1, conflicts, NotCompared: 0, new MirrorTally(1, 0, 20));

    private static TreeEntry Entry(string path, TreeDifference difference) => new(path, IsFolder: false, difference,
        difference == TreeDifference.DestinationOnly ? null : new TreeSide(10, DateTimeOffset.UnixEpoch),
        difference == TreeDifference.SourceOnly ? null : new TreeSide(20, DateTimeOffset.UnixEpoch));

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

    /// <summary>A comparison that delivers what the check sends, one comparison at a time.</summary>
    private sealed class FakeComparison
    {
        private Channel<TreeComparisonStep> _found = Channel.CreateUnbounded<TreeComparisonStep>();

        /// <summary>Each comparison that starts, with whether it lists the same files.</summary>
        internal Channel<bool> Started { get; } = Channel.CreateUnbounded<bool>();

        internal void Send(TreeComparisonStep found) => _found.Writer.TryWrite(found);

        internal void End() => _found.Writer.TryComplete();

        internal async IAsyncEnumerable<TreeComparisonStep> CompareAsync(string source, string destination, bool listSame,
            FileMatch match, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var found = _found = Channel.CreateUnbounded<TreeComparisonStep>();
            Started.Writer.TryWrite(listSame);
            await foreach (var item in found.Reader.ReadAllAsync(cancellationToken))
                yield return item;
        }
    }
}
