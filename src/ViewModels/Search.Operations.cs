using System.Collections.Immutable;
using Syno.Files;
using Syno.Index;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// Copy to folder, Move to folder and Delete of the selected results, and the rows that Moves and
/// Deletes have taken. <see cref="Operations"/> owns what waiting and running operations take. This
/// list also keeps its own accepted requests until they end, and the entries that each ended Move or
/// Delete removed from the disk until its next answer, because the index lists a moved or deleted file
/// until its journal applies the change.
/// </summary>
public sealed partial class Search
{
    private readonly Operations? _operations;
    private readonly TakenPaths _taken = new();
    private readonly Dictionary<OperationId, OperationFolders> _kept = [];
    private long _takenVersion;
    private bool _isReplacingTaken;

    /// <summary>The folder the last Copy or Move went to, offered to the next one.</summary>
    private string? _destination;

    /// <summary>The selected entries are read and not all gone, so Copy to folder, Move to folder and
    /// Delete can act on them.</summary>
    public bool CanOperate => _operations is not null && CanCopy;

    internal Task CopyToFolderAsync() => TransferAsync(FileOperationKind.Copy);

    internal Task MoveToFolderAsync() => TransferAsync(FileOperationKind.Move);

    /// <summary>Deletes the selected entries permanently after one question that names their count and
    /// size. When some selected rows are not on screen, the question waits for a typed word.</summary>
    internal async Task DeleteAsync()
    {
        if (_operations is not { } operations || !CanOperate || _answer is not { } answer)
            return;
        var rows = Targets;
        var unlisted = rows.Length == answer.Slots.Length && answer.Total > (ulong)answer.Slots.Length
            ? Strings.Format("search", "delete_unlisted", answer.Slots.Length, answer.Total)
            : null;
        var hasUnseen = HasUnseen(rows);
        if (await CaptureAsync(rows) is not { } targets || _isClosed)
            return;
        var selection = targets.Selection;
        var started = await operations.DeleteEntriesAsync(selection,
            new ResultsDelete(selection.Folders.Length,
                ByteSize.Total(selection.Files, selection.UnknownSizes, selection.Bytes), hasUnseen, unlisted));
        if (started is not null && !_isClosed)
            Take(started.Started, targets.Paths);
    }

    private async Task TransferAsync(FileOperationKind kind)
    {
        if (_operations is not { } operations || !CanOperate)
            return;
        if (await CaptureAsync(Targets) is not { } targets || _isClosed)
            return;
        var started = await operations.TransferEntriesAsync(kind, targets.Selection, _destination);
        if (started is null || _isClosed)
            return;
        _destination = started.Destination ?? _destination;
        if (kind == FileOperationKind.Move)
            Take(started.Started, targets.Paths);
    }

    /// <returns>True when a row of <paramref name="rows"/> is not among the rows the table shows.</returns>
    private bool HasUnseen(ResultRow[] rows)
    {
        if (rows.Length > _realized.Count)
            return true;
        foreach (var row in rows)
        {
            if (!_realized.Contains(row))
                return true;
        }
        return false;
    }

    /// <summary>The entries of <paramref name="rows"/> that are read, not gone and not taken, grouped by
    /// the folder that holds them.</summary>
    /// <returns>Null when no entry is left to act on.</returns>
    private async Task<ResultTargets?> CaptureAsync(ResultRow[] rows)
    {
        // A row holds another entry once a newer snapshot is read into it, so the entries are copied
        // here, on the thread that fills the rows; the pass over them runs off it.
        var entries = new SearchRow?[rows.Length];
        for (var index = 0; index < rows.Length; index++)
            entries[index] = rows[index].Entry;
        var taken = _taken.Snapshot;
        return await Task.Run(() => ResultTargets.Capture(entries, taken));
    }

    /// <summary>Strikes the accepted entries through at once, before the operations publish what they
    /// took, so no second request takes them.</summary>
    private void Take(ImmutableArray<OperationFolders> started, TakenPaths.Set paths)
    {
        foreach (var folders in started)
        {
            // An operation can end before this list hears that it started, and then its end has passed unchecked.
            if (_kept.TryAdd(folders.Activity.Id, folders) && folders.Activity.HasEnded && folders.Taken is { } taken)
                _ = Work.ObserveAsync(KeepGoneAsync(folders, taken));
        }
        ShowTaken(() => _taken.Add(paths));
        PublishTaken();
    }

    private void OnEntriesTaken(OperationFolders folders) => PublishTaken();

    private void OnOperationEnded(OperationFolders folders)
    {
        if (folders.Taken is not { } taken || _answer is null)
        {
            _kept.Remove(folders.Activity.Id);
            PublishTaken();
            return;
        }
        _kept[folders.Activity.Id] = folders;
        PublishTaken();
        _ = Work.ObserveAsync(KeepGoneAsync(folders, taken));
    }

    /// <summary>Keeps struck through only the entries that the ended operation removed from the disk, until the next
    /// answer. An entry it refused, skipped or did not reach shows plain at once; the index is not asked, because it
    /// may still list the removed entries.</summary>
    private async Task KeepGoneAsync(OperationFolders folders, TakenEntries taken)
    {
        var gone = await Task.Run(() => Gone(taken));
        // A new answer or the list's end has released the operation while the disk was read.
        if (_isClosed || ReferenceEquals(gone, taken) ||
            !_kept.TryGetValue(folders.Activity.Id, out var kept) || !ReferenceEquals(kept, folders))
            return;
        if (gone.Folders.IsEmpty)
            _kept.Remove(folders.Activity.Id);
        else
            _kept[folders.Activity.Id] = folders with { Taken = gone };
        PublishTaken();
    }

    /// <returns>The entries of <paramref name="taken"/> that are no longer on the disk; <paramref name="taken"/> itself
    /// when all are gone.</returns>
    private static TakenEntries Gone(TakenEntries taken)
    {
        var allGone = true;
        var folders = ImmutableArray.CreateBuilder<SourceFolder>(taken.Folders.Length);
        foreach (var source in taken.Folders)
        {
            var entries = source.Entries.RemoveAll(entry => Path.Exists(Path.Join(source.Folder.Path, entry.Name)));
            allGone &= entries.Length == source.Entries.Length;
            if (!entries.IsEmpty)
                folders.Add(source with { Entries = entries });
        }
        return allGone ? taken : new TakenEntries(folders.ToImmutable());
    }

    /// <summary>A new answer lists what the index holds now, so the rows of ended operations are released.</summary>
    private void ReleaseEnded()
    {
        var ended = _kept.Where(static item => item.Value.Activity.HasEnded).Select(static item => item.Key).ToArray();
        if (ended.Length == 0)
            return;
        foreach (var id in ended)
            _kept.Remove(id);
        PublishTaken();
    }

    /// <summary>Builds the taken paths again off the UI thread. A burst of operation events builds
    /// them once, and a build that a newer change outdated is built again.</summary>
    private void PublishTaken()
    {
        _takenVersion++;
        if (_isReplacingTaken || _operations is null || _isClosed)
            return;
        _isReplacingTaken = true;
        _ = Work.ObserveAsync(ReplaceTakenAsync(_operations));
    }

    private async Task ReplaceTakenAsync(Operations operations)
    {
        try
        {
            while (!_isClosed)
            {
                await Task.Yield();
                var version = _takenVersion;
                OperationFolders[] sources = [.. operations.Taken.Values.Where(static folders => folders.Taken is not null)
                    .Concat(_kept.Values).DistinctBy(static folders => folders.Activity.Id)];
                var paths = await Task.Run(() => PathsOf(sources));
                if (_isClosed)
                    return;
                if (version == _takenVersion)
                {
                    ShowTaken(() => _taken.Replace(paths));
                    return;
                }
            }
        }
        finally
        {
            _isReplacingTaken = false;
        }
    }

    private static TakenPaths.Set PathsOf(OperationFolders[] sources) =>
        new(new HashSet<string>(sources.SelectMany(static folders => folders.TakenPaths), StringComparer.OrdinalIgnoreCase));

    /// <summary>Applies a change of the taken paths. The rows on screen whose look changes are told;
    /// the others read it when they show. The selection leaves taken rows out.</summary>
    private void ShowTaken(Action change)
    {
        var shown = _realized.OfType<ResultRow>().Where(static row => row.Entry?.Path is not null).ToArray();
        var before = Array.ConvertAll(shown, static row => row.IsTaken);
        change();
        for (var index = 0; index < shown.Length; index++)
        {
            if (shown[index].IsTaken != before[index])
                shown[index].PublishTaken();
        }

        if (_taken.IsEmpty || _selected.Length == 0)
        {
            PublishSelection();
            return;
        }
        var selectable = Array.FindAll(_selected, static row => !row.IsTaken);
        if (selectable.Length == 0)
        {
            ReplaceSelection(null);
            return;
        }
        if (selectable.Length < _selected.Length)
        {
            _selected = selectable;
            _selectedWindows = [.. selectable.Select(static row => row.Position / WindowRows)];
        }
        PublishSelection();
    }

    private void StopObservingOperations()
    {
        if (_operations is { } operations)
        {
            operations.EntriesTaken -= OnEntriesTaken;
            operations.Ended -= OnOperationEnded;
        }
        _kept.Clear();
        _taken.Clear();
    }

    /// <param name="Paths">Every captured path, which a Move or Delete strikes through when it is accepted.</param>
    private sealed record ResultTargets(ResultSelection Selection, TakenPaths.Set Paths)
    {
        /// <returns>Null when no entry is left to act on.</returns>
        internal static ResultTargets? Capture(SearchRow?[] rows, ImmutableArray<TakenPaths.Set> taken)
        {
            ResultSelection.Builder builder = new();
            HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                if (row is not { Path: { } path } || TakenPaths.Contains(taken, path))
                    continue;
                // A drive's root has no folder that holds it, so no operation takes it.
                var entryPath = Path.TrimEndingDirectorySeparator(path);
                // Without the ending separator, the path is also the folder above the entries below it.
                if (Path.GetDirectoryName(entryPath) is not { Length: > 0 } folder || !paths.Add(entryPath))
                    continue;

                var entry = new FolderEntry(Path.GetFileName(entryPath),
                    row.IsDirectory ? (row.Attributes ?? 0) | FileAttributes.Directory : row.Attributes ?? FileAttributes.Normal,
                    row.IsDirectory || row.Bytes is not { } size ? null : (long)Math.Min(size, long.MaxValue), row.Modified);
                builder.Add(folder, entry);
            }

            return builder.Build() is { } selection ? new(selection, new TakenPaths.Set(paths)) : null;
        }
    }
}
