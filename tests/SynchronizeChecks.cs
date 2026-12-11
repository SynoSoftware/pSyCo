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
        var model = new Synchronize(source, request =>
        {
            requests.Add(request);
            return Task.FromResult(true);
        }, new FolderReference(@"C:\Work", identity), @"D:\Backup");

        Check(model.State == SynchronizeState.NotCompared && !model.CanSynchronize && model.CanCompare,
            "A window with both roots did not wait for Compare, or offered Synchronize before it.");

        var comparing = model.CompareAsync();
        await source.Started.Reader.ReadAsync(token);
        source.Send(new SynchronizeFound.Entries([
            Entry("new.txt", SynchronizeDifference.SourceOnly), Entry("same.txt", SynchronizeDifference.Same)]));
        await WaitUntilAsync(() => model.Rows.Count == 1, token);
        Check(model.Rows[0].Action == "Copy" && !model.CanSynchronize,
            "An arriving entry was not listed at once, Same was shown by default, or Synchronize ran before the end.");
        source.Send(new SynchronizeFound.Entries([Entry("old.txt", SynchronizeDifference.DestinationOnly)]));
        source.Send(new SynchronizeFound.Compared(new(1, 10, 0, new MirrorTally(1, 0, 20)), IsListed: true));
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
        Check(model.Rows.Count == 3 && model.ListVersion == version + 1, "Showing Same did not list the same file as a new list.");

        await model.SynchronizeAsync().WaitAsync(token);
        Check(requests is [{ Mirror: true, Destination: @"D:\Backup", Source.Identity: { } passed }] && passed == identity,
            "Synchronize did not start a Mirror of the panel's folder with its identity.");

        var shown = model.Rows;
        comparing = model.CompareAsync();
        await source.Started.Reader.ReadAsync(token);
        Check(ReferenceEquals(model.Rows, shown) && model.CanSynchronize,
            "Compare again removed the shown rows before the new ones arrived.");
        // The entry is sent before the root changes, so it reaches the model as a late reply.
        source.Send(new SynchronizeFound.Entries([Entry("late.txt", SynchronizeDifference.SourceOnly)]));
        model.SetDestination(@"D:\Other");
        source.End();
        await comparing.WaitAsync(token);
        Check(model.Rows.Count == 0 && model.State == SynchronizeState.NotCompared && !model.CanSynchronize,
            "A reply for the old destination was shown, or its comparison stayed after the root changed.");

        comparing = model.CompareAsync();
        await source.Started.Reader.ReadAsync(token);
        source.Send(new SynchronizeFound.Entries([Entry("first.txt", SynchronizeDifference.Changed)]));
        await WaitUntilAsync(() => model.Rows.Count == 1, token);
        model.Stop();
        await comparing.WaitAsync(token);
        Check(model.State == SynchronizeState.Stopped && model.Rows.Count == 1 && !model.CanSynchronize,
            "Stop removed the entries found so far, or offered Synchronize for a partial comparison.");

        comparing = model.CompareAsync();
        await source.Started.Reader.ReadAsync(token);
        source.Send(new SynchronizeFound.Compared(new(0, 0, Conflicts: 2, default), IsListed: true));
        source.End();
        await comparing.WaitAsync(token);
        Check(model.State == SynchronizeState.Compared && !model.CanSynchronize,
            "A comparison with conflicts offered Synchronize.");

        comparing = model.CompareAsync();
        await source.Started.Reader.ReadAsync(token);
        source.Send(new SynchronizeFound.Failed(new EntryEditOutcome.DestinationInsideSource(@"D:\Other")));
        source.End();
        await comparing.WaitAsync(token);
        Check(model.State == SynchronizeState.Failed && model.CanRetry && model.EmptyDetail.Length > 0,
            "A comparison that failed did not say why or offer Retry.");

        comparing = model.CompareAsync();
        await source.Started.Reader.ReadAsync(token);
        model.Close();
        source.Send(new SynchronizeFound.Entries([Entry("closed.txt", SynchronizeDifference.SourceOnly)]));
        source.End();
        await comparing.WaitAsync(token);
        Check(model.Rows.Count == 0, "A reply that arrived after the window closed was shown.");
    }

    private static SynchronizeEntry Entry(string path, SynchronizeDifference difference) => new(path, IsFolder: false,
        difference,
        difference == SynchronizeDifference.DestinationOnly ? null : new SynchronizeSide(10, DateTimeOffset.UnixEpoch),
        difference == SynchronizeDifference.SourceOnly ? null : new SynchronizeSide(20, DateTimeOffset.UnixEpoch));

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
    private sealed class FakeComparison : ISynchronizeSource
    {
        private Channel<SynchronizeFound> _found = Channel.CreateUnbounded<SynchronizeFound>();

        internal Channel<bool> Started { get; } = Channel.CreateUnbounded<bool>();

        internal void Send(SynchronizeFound found) => _found.Writer.TryWrite(found);

        internal void End() => _found.Writer.TryComplete();

        public async IAsyncEnumerable<SynchronizeFound> CompareAsync(string source, string destination,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var found = _found = Channel.CreateUnbounded<SynchronizeFound>();
            Started.Writer.TryWrite(true);
            await foreach (var item in found.Reader.ReadAllAsync(cancellationToken))
                yield return item;
        }
    }
}
