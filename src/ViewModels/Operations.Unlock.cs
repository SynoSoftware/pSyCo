using System.Collections.Immutable;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

internal sealed partial class Operations
{
    // The ended operations whose items are being freed now, so a second press starts nothing.
    private readonly HashSet<OperationActivity> _unlocking = [];

    /// <summary>Shows the programs that use items and carries out what the person chooses, until the dialog closes.</summary>
    internal Func<UnlockPlan, Task>? ShowUnlock { get; init; }

    /// <summary>Lists the programs that use the marked entries or anything below them, and frees the ones the person chooses.
    /// It deletes and moves nothing.</summary>
    internal Task UnlockAsync(Tab tab) => RequestAsync(tab, async (selection, token) =>
    {
        if (ShowUnlock is not { } show)
            return null;
        var items = await Task.Run(() => new ItemsInUse([.. selection.Sources.SelectMany(static source => source.Entries
            .Select(entry => Path.Join(source.Folder.Path, entry.Name))).Select(static path => new BlockedEntry(path, path, IsInUse: false))]), token);
        var plan = new UnlockPlan(items, selection.Folder.Path);
        var session = (await RestoreSessionAsync()).Operations;
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(token);
        var searching = SearchAsync();
        await show(plan);
        await closed.CancelAsync();
        await searching;
        return null;

        async Task SearchAsync()
        {
            try
            {
                plan.Show(await FindHoldersAsync(session, items.Asked, closed.Token));
            }
            catch (OperationCanceledException) when (closed.IsCancellationRequested)
            {
            }
        }
    });

    /// <summary>Frees the items that an ended Delete or Move left, then deletes or moves them. It asks nothing when every
    /// program keeps running and loses nothing.</summary>
    internal async Task UnlockAsync(OperationActivity activity)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested || activity.InUse is not { Holders: { } report } items || !_unlocking.Add(activity))
            return;
        try
        {
            if (items.IsDirect)
            {
                var released = await UnlockAllAsync(report.Holders, token);
                var freed = await Task.Run(() => items.FreedBy(released.Contains), token);
                var isFinished = !freed.IsEmpty && await FinishAsync(activity, freed);
                if (released.Count == report.Holders.Length)
                {
                    if (isFinished)
                        activity.PublishInUse(null);
                    return;
                }
                // The dialog lists only the programs that still use what is left.
                await SearchAgainAsync(activity, items, isFinished ? freed : []);
                if (activity.InUse is not { Holders: not null } left)
                    return;
                items = left;
            }
            if (ShowUnlock is not { } show)
                return;

            var plan = new UnlockPlan(activity, items, free => FinishAsync(activity, free));
            await show(plan);
            if (plan.HasReleased || !plan.Done.IsEmpty)
                await SearchAgainAsync(activity, items, plan.Done);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            _unlocking.Remove(activity);
        }
    }

    /// <summary>Publishes the items that no later run took over, and finds their programs again: one that was released can use
    /// them again.</summary>
    private async Task SearchAgainAsync(OperationActivity activity, ItemsInUse before, ImmutableArray<BlockedEntry> takenOver)
    {
        var left = await Task.Run(() => new ItemsInUse([.. before.Asked.Except(takenOver)]));
        activity.PublishInUse(left.Asked.IsEmpty ? null : left);
        await FindHoldersAsync(activity, (await RestoreSessionAsync()).Operations);
    }

    /// <summary>Finds the programs that kept an ended operation from finishing, once and in the background.</summary>
    private async Task FindHoldersAsync(OperationActivity activity, FileOperations session)
    {
        var token = _closing.Token;
        if (activity.InUse is not { Holders: null } items)
            return;
        try
        {
            var found = await FindHoldersAsync(session, items.Asked, token);
            if (!token.IsCancellationRequested && ReferenceEquals(activity.InUse, items))
                activity.PublishInUse(found);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private static Task<ItemsInUse> FindHoldersAsync(FileOperations session, ImmutableArray<BlockedEntry> asked, CancellationToken token) =>
        Task.Run(async () => new ItemsInUse(asked, await session.FindHoldersAsync([.. asked.Select(static entry => entry.Path)], token)
            .ConfigureAwait(false)), token);

    /// <returns>The programs that let go; it stops at the first that does not.</returns>
    private static async Task<HashSet<Holder>> UnlockAllAsync(ImmutableArray<Holder> holders, CancellationToken token)
    {
        var released = new HashSet<Holder>(ReferenceEqualityComparer.Instance);
        foreach (var holder in holders)
        {
            if (await HolderRelease.ReleaseAsync(ReleaseOrder.For(holder, ReleaseWay.Unlock), token) is not ReleaseOutcome.Released)
                break;
            released.Add(holder);
        }
        return released;
    }

    /// <summary>Starts the run that deletes or moves the freed items of an ended operation.</summary>
    /// <returns>False when it could not start; the items then stay with the ended operation.</returns>
    /// <param name="asAdministrator">Starts the process that deletes the items with administrator rights; null for an ordinary run.</param>
    private async Task<bool> FinishAsync(OperationActivity ended, ImmutableArray<BlockedEntry> items, StartAsAdministrator? asAdministrator = null)
    {
        var token = _closing.Token;
        ImmutableArray<string> entries = [.. items.Select(static item => item.Entry)];
        var folders = await Task.Run(() => FoldersOf(ended.Source, entries));
        if (await StartAsync<OperationActivity>(session => ended switch
            {
                DeleteActivity { Report: { } report } => new DeleteActivity(session.FinishDelete(report, items, token, asAdministrator))
                {
                    Source = ended.Source, Subject = ended.Subject, Finishes = items.Length, Earlier = ended, TakenOverEntries = entries
                },
                TransferActivity { Report: { } report } move => new TransferActivity(session.FinishMove(report, items, token),
                    FileOperationKind.Move, move.Target)
                {
                    Source = ended.Source, Subject = ended.Subject, Finishes = items.Length, Earlier = ended, TakenOverEntries = entries
                },
                _ => throw new InvalidOperationException("Only a Delete or a Move leaves items to finish.")
            }) is not var (activity, engine))
            return false;
        ended.LetGo(entries.ToHashSet(StringComparer.OrdinalIgnoreCase));
        _ = Work.ObserveAsync(ObserveAsync(activity, engine, folders, token));
        return true;
    }

    /// <summary>Every folder from the operation's own folder down to the items: the run also removes the folders above an item
    /// that it empties.</summary>
    private static ImmutableArray<FolderReference> FoldersOf(string? source, IEnumerable<string> entries)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var folder = Path.GetDirectoryName(entry);
            while (folder is not null && folders.Add(folder) && !StringComparer.OrdinalIgnoreCase.Equals(folder, source))
                folder = Path.GetDirectoryName(folder);
        }
        return [.. folders.Select(static folder => new FolderReference(folder))];
    }
}
