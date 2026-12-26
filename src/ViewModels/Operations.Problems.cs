using System.Collections.Immutable;
using System.Diagnostics;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

internal sealed partial class Operations
{
    private readonly Dictionary<OperationActivity, HashSet<string>> _givenUp = [];

    /// <summary>Starts a run that does items of a Copy or Move again, also while that run still works or waits for answers.</summary>
    /// <param name="earlier">A run whose <see cref="TransferActivity.CanRetry"/> is true.</param>
    /// <param name="existing">The rule for the files that the items meet; null keeps the rule of the earlier run.</param>
    /// <param name="asAdministrator">Has Windows ask for permission and does the items with administrator rights.</param>
    /// <returns>False when it could not start; the items then stay with the earlier run.</returns>
    internal async Task<bool> RetryAsync(TransferActivity earlier, IReadOnlyCollection<TransferItem> items, ExistingFiles? existing, bool asAdministrator)
    {
        var token = _closing.Token;
        var entries = items.Select(static item => item.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = await Task.Run(() => FoldersOf(earlier.Source, entries));
        if (await StartAsync(session => earlier.Retry(session, items, existing, asAdministrator ? StartAsAdministrator : null, token)) is not var (activity, engine))
            return false;
        // First, because the end of the new run gives back what it did not reach.
        earlier.LetGo(entries);
        _ = Work.ObserveAsync(ObserveAsync(activity, engine, folders, token));
        _ = Work.ObserveAsync(FindHoldersAsync(earlier, engine));
        return true;
    }

    /// <summary>Starts a run that deletes entries that an ended Delete left.</summary>
    /// <returns>False when it could not start; the entries then stay with the earlier run.</returns>
    internal async Task<bool> RetryAsync(DeleteActivity earlier, ImmutableArray<BlockedEntry> entries, bool asAdministrator)
    {
        if (!await FinishAsync(earlier, entries, asAdministrator ? StartAsAdministrator : null))
            return false;
        _ = Work.ObserveAsync(FindHoldersAsync(earlier));
        return true;
    }

    private static Process? StartAsAdministrator(string key) => AdministratorProgram.Start(StartRequest.RetryArgument, key);

    /// <summary>Gives up items that a Copy, Move or Delete could not do. It changes no file. The engine hears of it when the window
    /// closes, because until then the person can take them back, and the next session still has to offer them.</summary>
    internal void GiveUp(OperationActivity earlier, IReadOnlySet<string> entries)
    {
        if (!_givenUp.TryGetValue(earlier, out var given))
            _givenUp.Add(earlier, given = new(StringComparer.OrdinalIgnoreCase));
        given.UnionWith(entries);
        earlier.LetGo(entries);
        _ = Work.ObserveAsync(FindHoldersAsync(earlier));
    }

    /// <summary>Takes back items after <see cref="GiveUp"/>, or after a <see cref="RetryAsync"/> that did not reach them.</summary>
    internal void TakeBack(OperationActivity earlier, IReadOnlyList<string> entries)
    {
        if (_givenUp.TryGetValue(earlier, out var given))
            given.ExceptWith(entries);
        earlier.TakeBack(entries);
        _ = Work.ObserveAsync(FindHoldersAsync(earlier));
    }

    private async Task FindHoldersAsync(OperationActivity earlier) =>
        await FindHoldersAsync(earlier, (await RestoreSessionAsync()).Operations);

    /// <summary>Finds the programs that use files an operation could not do, in one search for all of them.</summary>
    /// <returns>For each file the names of its programs, none when no program was found; null when the window is closing.</returns>
    internal async Task<IReadOnlyList<string>[]?> FindProgramsAsync(ImmutableArray<BlockedEntry> blocked)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested)
            return null;
        try
        {
            var session = (await RestoreSessionAsync()).Operations;
            var found = await FindHoldersAsync(session, blocked, token);
            return await Task.Run(() =>
            {
                var programs = new List<string>[blocked.Length];
                for (var index = 0; index < programs.Length; index++)
                    programs[index] = [];
                foreach (var holder in found.Holders?.Holders ?? [])
                {
                    foreach (var hold in holder.Holds)
                    {
                        if (!programs[hold.Item].Contains(holder.Name))
                            programs[hold.Item].Add(holder.Name);
                    }
                }
                return programs;
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
    }
}
