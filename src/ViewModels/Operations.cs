using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

internal sealed record DeletePrompt(FolderReference Folder, ImmutableArray<FolderEntry> Entries, FileAttributes Attributes)
{
    internal bool HasFolders => (Attributes & FileAttributes.Directory) != 0;
    internal FileAttributes ProtectedAttributes => Attributes & FileOperations.ProtectedAttributes;
    internal DeleteOverlaps? Overlaps { get; init; }

    /// <summary>What the question adds for search results; null for a panel's Delete.</summary>
    internal ResultsDelete? Results { get; init; }
}

/// <summary>The marked entries whose attributes and modified date the Attributes question changes.</summary>
internal sealed record AttributesPrompt(FolderReference Folder, ImmutableArray<FolderEntry> Entries)
{
    internal bool HasFolders => Entries.Any(static entry => entry.IsDirectory);

    /// <returns>True when every entry has <paramref name="attribute"/>, false when none has it, null when some have it.</returns>
    internal bool? Shared(FileAttributes attribute)
    {
        var count = Entries.Count(entry => (entry.Attributes & attribute) != 0);
        return count == 0 ? false : count == Entries.Length ? true : null;
    }
}

/// <summary>What the Delete question adds for search results, which can come from many folders and
/// include rows the person never saw.</summary>
/// <param name="Size">The files' known total size and how many sizes are unknown; null when no file is selected.</param>
/// <param name="HasUnseen">Some rows were not on screen, so Delete waits for the typed <see cref="Word"/>.</param>
/// <param name="Unlisted">Says that matches past the listed rows stay; null when it does not apply.</param>
internal sealed record ResultsDelete(int Folders, string? Size, bool HasUnseen, string? Unlisted)
{
    internal const string Word = "delete";

    internal static bool Confirms(string typed) =>
        string.Equals(typed.Trim(), Word, StringComparison.CurrentCultureIgnoreCase);
}

/// <summary>Search results that one operation request acts on: their entries, and the same entries
/// grouped by the folder that holds them, because each operation has one source folder.</summary>
internal sealed record ResultSelection(ImmutableArray<FolderSelection> Folders, ImmutableArray<FolderEntry> Entries,
    FileAttributes Attributes);

internal sealed record FolderSelection(FolderReference Folder, ImmutableArray<FolderEntry> Entries);

/// <summary>The operations that started for search results, and the folder a Copy or Move goes to.</summary>
internal sealed record ResultOperations(ImmutableArray<OperationFolders> Started, string? Destination);

internal sealed record TransferPrompt(FileOperationKind Kind, FolderReference Folder,
    ImmutableArray<FolderEntry> Entries, string Destination)
{
    /// <summary>How many folders the entries come from; search results can name many.</summary>
    internal int Folders { get; init; } = 1;

    internal string From => Folders > 1 ? $"From {Folders:N0} folders" : $"From {Folder.Path}";

    internal FolderReference? SynchronizationSource => Kind == FileOperationKind.Copy &&
        Entries is [{ IsDirectory: true } entry] && (entry.Attributes & FileAttributes.ReparsePoint) == 0
        ? new FolderReference(Path.Join(Folder.Path, entry.Name), entry.Identity)
        : null;

    internal TransferDestination.Input ReadDestination(string text) =>
        TransferDestination.Read(text, Folder.Path, Destination, Entries is [var entry] ? entry.Name : null);

    internal string InitialDestination => Destination.Length == 0 ? string.Empty
        : Kind == FileOperationKind.Move && Entries is [var entry] ? Path.Join(Destination, entry.Name)
        : Path.EndsInDirectorySeparator(Destination) ? Destination : Destination + Path.DirectorySeparatorChar;
}

internal abstract record TransferOptions(string Destination)
{
    internal sealed record Items(string Destination, ExistingFiles Policy) : TransferOptions(Destination)
    {
        internal NameMask? Filter { get; init; }
    }
    internal sealed record Sync(string Destination) : TransferOptions(Destination);
    internal sealed record Mirror(string Destination) : TransferOptions(Destination);
}

internal readonly record struct PathTransfers(int Started, int Skipped);

internal sealed record RenameDraft(ImmutableArray<RenameRow> Rows, RenameNameLookup Known);

internal sealed record OperationFolders(OperationActivity Activity, FolderReference Source, IEnumerable<FolderEntry>? Taken = null)
{
    internal bool IsSource(FolderReference folder) => (Source.Identity, folder.Identity) is ({ } source, { } current)
        ? source == current : StringComparer.OrdinalIgnoreCase.Equals(folder.Path, Source.Path);

    internal bool Affects(FolderReference folder) => IsSource(folder) ||
        StringComparer.OrdinalIgnoreCase.Equals(folder.Path, Source.Path) ||
        Activity is TransferActivity transfer && transfer.Affects(folder.Path);
}

internal readonly record struct TaskbarProgress(double? Fraction)
{
    internal static TaskbarProgress? Combine(IEnumerable<OperationAmount?> amounts)
    {
        UInt128 done = 0;
        UInt128 total = 0;
        ProgressUnit? unit = null;
        foreach (var amount in amounts)
        {
            if (amount is not { } known || unit is { } current && current != known.Unit)
                return new TaskbarProgress(null);
            unit = known.Unit;
            done += known.Done;
            total += known.Total;
        }

        return unit.HasValue ? new TaskbarProgress((double)done / (double)total) : null;
    }
}

internal sealed class Operations(Commander commander, Task<OpenedFileOperations> opening,
    Func<DeletePrompt, Task<DeleteChoice>> confirmDelete, Func<string, Task> showFailure,
    Func<TransferPrompt, Task<TransferOptions?>>? confirmTransfer = null) : INotifyPropertyChanged
{
    private readonly CancellationTokenSource _closing = new();
    private readonly HashSet<Guid> _resolving = [];
    private readonly Dictionary<OperationId, OperationActivity> _active = [];
    private readonly HashSet<OperationActivity> _running = [];
    private Dictionary<OperationId, OperationTurn> _turns = [];
    private bool _confirming;
    private Task? _shutdown;
    private Task? _queueObserver;
    private bool _taskbarPending;

    internal ObservableCollection<OperationActivity> Items { get; } = [];
    internal OperationQueueSnapshot Queue { get; private set; } = new(0, []);
    internal OperationRecoverySnapshot? Recovery { get; private set; }
    internal TaskbarProgress? Taskbar { get; private set; }
    internal ImmutableDictionary<OperationId, OperationFolders> Taken { get; private set; } =
        ImmutableDictionary<OperationId, OperationFolders>.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;
    internal event Action? RecoveryRequired;
    internal event Action<OperationFolders>? EntriesTaken;
    internal event Action<OperationFolders>? Ended;

    internal Task RestoreAsync() => RestoreSessionAsync();

    internal async Task<ImmutableArray<ExitOperation>> ReadExitAsync()
    {
        if (!opening.IsCompletedSuccessfully || _closing.IsCancellationRequested)
            return [];

        var opened = await opening;
        var snapshot = await Task.Run(opened.Operations.ReadExit);
        return _closing.IsCancellationRequested ? [] : snapshot;
    }

    internal Task ContinueAsync(Guid id, Func<InterruptedOperation, Task<bool>>? confirmDelete = null) =>
        ResolveAsync(id, RecoveryChoice.Continue, confirmDelete);

    internal Task DismissAsync(Guid id) => ResolveAsync(id, RecoveryChoice.Dismiss, confirmDelete: null);

    internal Task<bool> SetPausedAsync(OperationId operation, bool paused) =>
        RequestQueueAsync(session => Task.FromResult(session.SetPaused(operation, paused)));

    internal Task<bool> MoveBeforeAsync(OperationId operation, OperationId? before) =>
        RequestQueueAsync(session => Task.FromResult(session.MoveBefore(operation, before)));

    internal Task StopLaneAsync(OperationLane lane) => RequestQueueAsync(async session =>
    {
        await session.StopLaneAsync(lane).ConfigureAwait(false);
        return true;
    });

    /// <summary>Removes an ended operation and its report from the list. It changes no file.</summary>
    internal void Clear(OperationActivity activity)
    {
        if (activity.HasEnded)
            Items.Remove(activity);
    }

    internal Task DeleteAsync(Tab tab) => RequestAsync(tab, PrepareDeleteAsync);

    /// <summary>Asks how the marked entries' attributes and date change, then starts the change as an operation of the queue.</summary>
    internal Task ChangeAttributesAsync(Tab tab, Func<AttributesPrompt, Task<AttributeChange?>> ask) =>
        RequestAsync(tab, async (selection, token) =>
        {
            if (await ask(new AttributesPrompt(selection.Folder, selection.Entries)) is not { } change ||
                token.IsCancellationRequested || await OpenForNewWorkAsync() is not { } session)
                return null;
            var operation = await Task.Run(() => session.StartChangeAttributes(selection.Folder, selection.Entries, change, token), token);
            return new AttributeActivity(operation) { Source = selection.Folder.Path };
        });

    internal Task<RenameDraft?> CaptureRenameAsync(Tab tab)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested || tab.CaptureSelection() is not { } snapshot)
            return Task.FromResult<RenameDraft?>(null);
        var source = snapshot.Folder.Listing;
        var opposite = ReferenceEquals(tab, commander.Left) ? commander.Right : commander.Left;
        var other = opposite.CaptureSelection()?.Folder.Listing;
        var known = CaptureKnownNames(source, other);
        var folder = source.Folder;
        return Task.Run<RenameDraft?>(() =>
        {
            var rows = ImmutableArray.CreateBuilder<RenameRow>();
            foreach (var entry in snapshot.SelectedEntries(token))
                rows.Add(new(folder, entry));
            return rows.Count == 0 ? null : new RenameDraft(rows.ToImmutable(), known);
        }, token);
    }

    private static RenameNameLookup CaptureKnownNames(FolderListing source, FolderListing? other)
    {
        var path = source.Folder;
        var names = source.CaptureNames();
        var otherPath = other?.Folder;
        var otherNames = other?.CaptureNames();
        return (directory, name) =>
            (StringComparer.OrdinalIgnoreCase.Equals(directory, path) && names(name)) ||
            (otherNames is not null && StringComparer.OrdinalIgnoreCase.Equals(directory, otherPath) && otherNames(name));
    }

    internal Task TransferAsync(Tab tab, FileOperationKind kind)
    {
        if (kind is not (FileOperationKind.Copy or FileOperationKind.Move))
            throw new ArgumentOutOfRangeException(nameof(kind));

        var destination = ReferenceEquals(tab, commander.Left) ? commander.Right.Path : commander.Left.Path;
        return RequestAsync(tab, (selection, token) => PrepareTransferAsync(selection, kind, destination, token));
    }

    /// <summary>
    /// Starts Copy or Move of entries named by path into <paramref name="destination"/>, one operation for
    /// each folder the entries come from. It asks nothing, because a paste has no question: a file that
    /// already exists is asked about in File operations, and a copy into its own folder keeps both.
    /// </summary>
    /// <returns>How many operations started and how many paths were left out because Windows could not
    /// read them; null when nothing could start.</returns>
    internal async Task<PathTransfers?> TransferPathsAsync(FileOperationKind kind, IReadOnlyList<string> paths,
        string destination)
    {
        if (kind is not (FileOperationKind.Copy or FileOperationKind.Move))
            throw new ArgumentOutOfRangeException(nameof(kind));

        var token = _closing.Token;
        if (token.IsCancellationRequested || _confirming || paths.Count == 0)
            return null;

        FileOperations session;
        List<TransferActivity> started;
        int skipped;
        _confirming = true;
        try
        {
            if (await OpenForNewWorkAsync() is not { } opened)
                return null;
            session = opened;
            (started, skipped) = await Task.Run(() => StartTransfers(session, kind, paths, destination, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!token.IsCancellationRequested)
                await showFailure("File operations could not open their recovery folder.");
            return null;
        }
        finally
        {
            _confirming = false;
        }

        foreach (var activity in started)
            _ = Work.ObserveAsync(ObserveAsync(activity, session, new(activity.Source!), token));
        return new(started.Count, skipped);
    }

    /// <summary>Renames the captured rows to the names the Multi-Rename page shows, as an operation of the queue.</summary>
    /// <returns>The batch's report, or null when it did not start or the window closed.</returns>
    internal Task<RenameReport?> RenameAsync(ImmutableArray<RenameRow> rows, ImmutableArray<RenameName> names) =>
        RunRenameAsync(session => session.StartRename(rows, names, _closing.Token),
            rows.IsDefaultOrEmpty ? string.Empty : rows[0].Parent);

    /// <summary>Gives the entries of a finished Multi-Rename batch their old names.</summary>
    internal Task<RenameReport?> UndoRenameAsync(RenameReport report, string folder) =>
        RunRenameAsync(session => session.UndoRename(report, _closing.Token), folder);

    private async Task<RenameReport?> RunRenameAsync(Func<FileOperations, Operation<RenameProgress, RenameReport>> start,
        string folder)
    {
        if (await StartAsync(session => new RenameActivity(start(session)) { Source = folder }) is not var (activity, session))
            return null;
        await ObserveAsync(activity, session, new FolderReference(folder), _closing.Token);
        return activity.Report;
    }

    /// <summary>Compares two folder trees for Synchronize folders.</summary>
    internal async IAsyncEnumerable<TreeComparisonStep> CompareTreesAsync(string source, string destination, bool listSame,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var session = (await RestoreSessionAsync()).Operations;
        // The caller's own await brings each step to the window, so this loop stays off the window's thread.
        await foreach (var step in session.CompareTreesAsync(source, destination, listSame, cancellationToken).ConfigureAwait(false))
            yield return step;
    }

    /// <summary>Starts the Sync or Mirror that Synchronize folders asks for.</summary>
    /// <returns>False when File operations did not accept it, such as while interrupted operations wait.</returns>
    internal async Task<bool> SynchronizeAsync(SynchronizeRequest request)
    {
        var token = _closing.Token;
        var kind = request.Mirror ? FileOperationKind.Mirror : FileOperationKind.Sync;
        if (await StartAsync(session => new TransferActivity(request.Mirror
                    ? session.StartMirror(request.Source, request.Destination, token)
                    : session.StartSync(request.Source, request.Destination, token),
                kind, new TransferDestination.Typed(request.Destination)) { Source = request.Source.Path })
            is not var (activity, session))
            return false;
        _ = Work.ObserveAsync(ObserveAsync(activity, session, request.Source, token));
        return true;
    }

    /// <summary>Starts an operation that asks the person nothing, off the UI thread.</summary>
    /// <returns>Null when File operations did not accept new work or the window is closing.</returns>
    private async Task<(TActivity Activity, FileOperations Session)?> StartAsync<TActivity>(
        Func<FileOperations, TActivity> start) where TActivity : OperationActivity
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested)
            return null;
        try
        {
            if (await OpenForNewWorkAsync() is not { } session)
                return null;
            var activity = await Task.Run(() => start(session), token);
            return token.IsCancellationRequested ? null : (activity, session);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!token.IsCancellationRequested)
                await showFailure("File operations could not open their recovery folder.");
            return null;
        }
    }

    /// <summary>Asks the Copy or Move question once for search results and starts one operation for each
    /// folder they come from. A null <paramref name="destination"/> offers the active panel's folder.</summary>
    /// <param name="selection">Holds at least one folder.</param>
    /// <returns>Null when the person cancelled or nothing could start.</returns>
    internal Task<ResultOperations?> TransferEntriesAsync(FileOperationKind kind, ResultSelection selection, string? destination)
    {
        if (kind is not (FileOperationKind.Copy or FileOperationKind.Move))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (confirmTransfer is not { } confirm)
            return Task.FromResult<ResultOperations?>(null);

        var prompt = new TransferPrompt(kind, selection.Folders[0].Folder, selection.Entries,
            destination ?? commander.ActiveTab.Path) { Folders = selection.Folders.Length };
        return RequestEntriesAsync(async () =>
        {
            if (await confirm(prompt) is not { } options)
                return null;
            if (prompt.ReadDestination(options.Destination) is not TransferDestination.Input.Accepted accepted)
            {
                await showFailure("Enter a valid destination path.");
                return null;
            }
            var choice = new TransferChoice(options, accepted.Destination);
            return new EntriesStart((session, token) => StartEntryTransfers(session, prompt, selection, choice, token),
                accepted.Destination is TransferDestination.Folder folder ? folder.Path : null);
        });
    }

    /// <summary>Asks the Delete question once for search results and starts one Delete for each folder
    /// they come from. Nothing goes to the Recycle Bin.</summary>
    /// <param name="selection">Holds at least one folder.</param>
    /// <returns>Null when the person cancelled or nothing could start.</returns>
    internal Task<ResultOperations?> DeleteEntriesAsync(ResultSelection selection, ResultsDelete facts)
    {
        // Queue holds a Delete by its folder's file identity, which search results lack, so the question
        // has no overlap review and offers Delete only.
        var prompt = new DeletePrompt(selection.Folders[0].Folder, selection.Entries, selection.Attributes) { Results = facts };
        return RequestEntriesAsync(async () => await confirmDelete(prompt) == DeleteChoice.Delete
            ? new EntriesStart((session, token) => StartEntryDeletes(session, selection, token), null)
            : null);
    }

    private async Task<ResultOperations?> RequestEntriesAsync(Func<Task<EntriesStart?>> ask)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested || _confirming)
            return null;

        FileOperations session;
        EntriesStart start;
        ImmutableArray<OperationFolders> started;
        _confirming = true;
        try
        {
            if (opening.IsCompleted && await OpenForNewWorkAsync() is null)
                return null;
            if (await ask() is not { } accepted || token.IsCancellationRequested || await OpenForNewWorkAsync() is not { } opened)
                return null;
            session = opened;
            start = accepted;
            started = await Task.Run(() => accepted.Start(opened, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!token.IsCancellationRequested)
                await showFailure("File operations could not open their recovery folder.");
            return null;
        }
        finally
        {
            _confirming = false;
        }

        foreach (var folders in started)
            _ = Work.ObserveAsync(ObserveAsync(folders.Activity, session, folders.Source, token));
        return started.IsEmpty ? null : new(started, start.Destination);
    }

    private static ImmutableArray<OperationFolders> StartEntryTransfers(FileOperations session, TransferPrompt prompt,
        ResultSelection selection, TransferChoice choice, CancellationToken token)
    {
        var started = ImmutableArray.CreateBuilder<OperationFolders>();
        foreach (var folder in selection.Folders)
        {
            // An operation that started must be observed, so closing stops the loop rather than throwing.
            if (token.IsCancellationRequested)
                break;
            if (prompt.Kind == FileOperationKind.Move && choice.Destination is TransferDestination.Folder target &&
                IsSameFolder(folder.Folder.Path, target.Path))
                continue;
            var activity = StartTransfer(session, prompt with { Folder = folder.Folder, Entries = folder.Entries }, choice, token);
            var taken = choice.Options is TransferOptions.Items { Filter: { } filter } ? filter.TakenFrom(folder.Entries) : folder.Entries;
            started.Add(new(activity, folder.Folder, taken));
        }
        return started.ToImmutable();
    }

    private static ImmutableArray<OperationFolders> StartEntryDeletes(FileOperations session, ResultSelection selection,
        CancellationToken token)
    {
        var started = ImmutableArray.CreateBuilder<OperationFolders>();
        foreach (var folder in selection.Folders)
        {
            // An operation that started must be observed, so closing stops the loop rather than throwing.
            if (token.IsCancellationRequested)
                break;
            var activity = new DeleteActivity(session.StartDelete(folder.Folder, folder.Entries, token))
            {
                Source = folder.Folder.Path
            };
            started.Add(new(activity, folder.Folder, folder.Entries));
        }
        return started.ToImmutable();
    }

    private static (List<TransferActivity> Started, int Skipped) StartTransfers(FileOperations session,
        FileOperationKind kind, IReadOnlyList<string> paths, string destination, CancellationToken token)
    {
        var skipped = 0;
        Dictionary<string, ImmutableArray<FolderEntry>.Builder> folders = new(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var entryPath = Path.TrimEndingDirectorySeparator(path);
            if (Path.GetDirectoryName(entryPath) is not { Length: > 0 } folder || ReadEntry(entryPath) is not { } entry)
            {
                skipped++;
                continue;
            }
            if (!folders.TryGetValue(folder, out var entries))
                folders.Add(folder, entries = ImmutableArray.CreateBuilder<FolderEntry>());
            entries.Add(entry);
        }

        List<TransferActivity> started = [];
        var target = new TransferDestination.Folder(destination);
        foreach (var (folder, entries) in folders)
        {
            var inPlace = IsSameFolder(folder, destination);
            if (inPlace && kind == FileOperationKind.Move)
                continue;
            var selection = new TransferSelection(new FolderReference(folder), target, entries.DrainToImmutable(),
                inPlace ? ExistingFiles.KeepBoth : ExistingFiles.Ask);
            var operation = kind == FileOperationKind.Copy
                ? session.StartCopy(selection, token)
                : session.StartMove(selection, token);
            started.Add(new(operation, kind, target) { Source = folder });
        }
        return (started, skipped);
    }

    /// <summary>Entries moved into the folder that holds them are already where the person wants them,
    /// so a Move skips that folder and a Copy keeps both.</summary>
    private static bool IsSameFolder(string source, string destination) =>
        StringComparer.OrdinalIgnoreCase.Equals(Path.TrimEndingDirectorySeparator(source),
            Path.TrimEndingDirectorySeparator(destination));

    private static FolderEntry? ReadEntry(string path)
    {
        try
        {
            var info = new FileInfo(path);
            // A missing entry reads as -1, not as an exception.
            if ((int)info.Attributes == -1)
                return null;
            var isFolder = (info.Attributes & FileAttributes.Directory) != 0;
            return new(info.Name, info.Attributes, isFolder ? null : info.Length, info.LastWriteTimeUtc);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task RequestAsync(Tab tab, Func<Selection, CancellationToken, Task<OperationActivity?>> prepare)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested || _confirming || tab.CaptureSelection() is not { } snapshot)
            return;

        var folder = snapshot.Folder.Listing.Reference;
        OperationActivity? activity;
        _confirming = true;
        try
        {
            if (opening.IsCompleted && await OpenForNewWorkAsync() is null)
                return;
            var selection = await Task.Run(() => Capture(folder, snapshot, token), token);
            if (token.IsCancellationRequested || selection.Entries.IsEmpty)
                return;
            activity = await prepare(selection, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!token.IsCancellationRequested)
                await showFailure("File operations could not open their recovery folder.");
            return;
        }
        finally
        {
            _confirming = false;
        }

        if (activity is null || token.IsCancellationRequested)
            return;
        var session = (await opening).Operations;
        await ObserveAsync(activity, session, folder, token);
    }

    private async Task ObserveAsync(OperationActivity activity, FileOperations session, FolderReference source,
        CancellationToken token)
    {
        var folders = new OperationFolders(activity, source);
        _active.Add(activity.Id, activity);
        activity.PropertyChanged += OnActivityChanged;
        try
        {
            if (_turns.TryGetValue(activity.Id, out var turn))
                activity.PublishTurn(turn);
            Items.Add(activity);
            _queueObserver ??= Work.ObserveAsync(ObserveQueueAsync(session, token));
            await Task.WhenAll(PublishTakenAsync(), activity.ObserveAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            activity.PropertyChanged -= OnActivityChanged;
            if (_running.Remove(activity))
                ScheduleTaskbar();
            _active.Remove(activity.Id);
            Taken = Taken.Remove(activity.Id);
            if (!token.IsCancellationRequested)
                Ended?.Invoke(folders);
        }

        async Task PublishTakenAsync()
        {
            if (await activity.DetachTakenAsync().WaitAsync(token) is not { } taken || token.IsCancellationRequested)
                return;

            var folder = taken.Folder;
            if (folder.Identity is null && source.Identity is not null &&
                StringComparer.OrdinalIgnoreCase.Equals(source.Path, folder.Path))
                folder = source;
            folders = new(activity, folder, taken.Entries);
            Taken = Taken.Add(activity.Id, folders);
            EntriesTaken?.Invoke(folders);
        }
    }

    private void OnActivityChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is not OperationActivity activity)
            return;
        if (args.PropertyName == nameof(OperationActivity.Turn))
        {
            if (activity.IsRunning ? _running.Add(activity) : _running.Remove(activity))
                ScheduleTaskbar();
        }
        else if (args.PropertyName == nameof(OperationActivity.Overall) && _running.Contains(activity))
            ScheduleTaskbar();
    }

    private void ScheduleTaskbar()
    {
        if (_taskbarPending || _closing.IsCancellationRequested)
            return;
        _taskbarPending = true;
        _ = Work.ObserveAsync(PublishTaskbarAsync());
    }

    private async Task PublishTaskbarAsync()
    {
        await Task.Yield();
        _taskbarPending = false;
        if (!_closing.IsCancellationRequested)
            SetTaskbar(TaskbarProgress.Combine(_running.Select(static activity => activity.Overall)));
    }

    private void SetTaskbar(TaskbarProgress? progress)
    {
        if (Taskbar == progress)
            return;
        Taskbar = progress;
        PropertyChanged?.Invoke(this, new(nameof(Taskbar)));
    }

    private async Task<OperationActivity?> PrepareDeleteAsync(Selection selection, CancellationToken token)
    {
        var prompt = new DeletePrompt(selection.Folder, selection.Entries, selection.Attributes);
        if (opening.IsCompleted)
        {
            if (await OpenForNewWorkAsync() is not { } session)
                return null;
            var overlaps = await Task.Run(() => session.ReviewDeleteAsync(selection.Folder, selection.Entries, token), token);
            prompt = prompt with { Overlaps = overlaps };
        }
        token.ThrowIfCancellationRequested();

        var choice = await confirmDelete(prompt);
        if (choice == DeleteChoice.Cancel || token.IsCancellationRequested)
            return null;

        if (await OpenForNewWorkAsync() is not { } operations)
            return null;
        var operation = await Task.Run(() => choice switch
        {
            DeleteChoice.Queue when prompt.Overlaps is { } review => operations.QueueDelete(review, token),
            DeleteChoice.Delete => operations.StartDelete(selection.Folder, selection.Entries, token),
            _ => throw new InvalidOperationException("The Delete choice is unavailable.")
        }, token);
        return new DeleteActivity(operation) { Source = selection.Folder.Path };
    }

    private async Task<OperationActivity?> PrepareTransferAsync(Selection selection, FileOperationKind kind,
        string destination, CancellationToken token)
    {
        if (confirmTransfer is null)
            return null;

        var prompt = new TransferPrompt(kind, selection.Folder, selection.Entries, destination);
        var options = await confirmTransfer(prompt);
        if (options is null || token.IsCancellationRequested)
            return null;

        var entered = prompt.ReadDestination(options.Destination);
        if (entered is not TransferDestination.Input.Accepted accepted)
        {
            await showFailure("Enter a valid destination path.");
            return null;
        }

        if (await OpenForNewWorkAsync() is not { } session)
            return null;
        return await Task.Run(() => StartTransfer(session, prompt, new TransferChoice(options, accepted.Destination), token), token);
    }

    private static TransferActivity StartTransfer(FileOperations session, TransferPrompt prompt, TransferChoice choice,
        CancellationToken token)
    {
        var destination = choice.Destination;
        if (choice.Options is TransferOptions.Items items)
        {
            var transfer = new TransferSelection(prompt.Folder, destination, prompt.Entries, items.Policy) { Filter = items.Filter };
            var operation = prompt.Kind == FileOperationKind.Copy
                ? session.StartCopy(transfer, token)
                : session.StartMove(transfer, token);
            return new TransferActivity(operation, prompt.Kind, destination) { Source = prompt.Folder.Path };
        }

        if (prompt.SynchronizationSource is not { } source)
            throw new InvalidOperationException("Sync and Mirror require one ordinary folder selected for Copy.");

        return choice.Options switch
        {
            TransferOptions.Sync => new(session.StartSync(source, destination, token), FileOperationKind.Sync, destination)
            {
                Source = source.Path
            },
            TransferOptions.Mirror => new(session.StartMirror(source, destination, token), FileOperationKind.Mirror, destination)
            {
                Source = source.Path
            },
            _ => throw new ArgumentOutOfRangeException(nameof(choice))
        };
    }

    private async Task<OpenedFileOperations> RestoreSessionAsync()
    {
        var token = _closing.Token;
        var opened = await opening.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        if (Recovery is null)
            PublishRecovery(opened.Interrupted);
        return opened;
    }

    private async Task<FileOperations?> OpenForNewWorkAsync()
    {
        var opened = await RestoreSessionAsync();
        if (Recovery is { Operations.IsEmpty: false })
        {
            RecoveryRequired?.Invoke();
            return null;
        }
        return opened.Operations;
    }

    private async Task ResolveAsync(Guid id, RecoveryChoice choice, Func<InterruptedOperation, Task<bool>>? confirmDelete)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested || !_resolving.Add(id))
            return;

        InterruptedOperation record;
        FileOperations session;
        OperationActivity activity;
        try
        {
            session = (await RestoreSessionAsync()).Operations;
            if (Recovery?.Operations.FirstOrDefault(operation => operation.Id == id) is not { } pending)
                return;
            record = pending;

            if (choice == RecoveryChoice.Dismiss)
            {
                var result = await Task.Run(() => session.DismissOperationAsync(id, token), token);
                if (token.IsCancellationRequested)
                    return;
                if (result is InterruptedDismissal.InUse)
                    await showFailure("This interrupted operation is in use.");
                else if (result is InterruptedDismissal.Incomplete)
                    await showFailure("Some renamed items could not get their old names back. They keep their temporary names.");
                else
                    RemoveInterrupted(record);
                return;
            }

            if (record.Kind == FileOperationKind.Delete && (confirmDelete is null || !await confirmDelete(record)))
                return;

            activity = await Task.Run<OperationActivity>(() =>
            {
                if (record.Kind == FileOperationKind.Delete)
                    return new DeleteActivity(session.ContinueDelete(record, token)) { Source = record.Source };
                if (record.Kind == FileOperationKind.Rename)
                    return new RenameActivity(session.ContinueRename(record, token)) { Source = record.Source };
                var destination = record.Destination ?? throw new InvalidDataException("The transfer has no destination.");
                return new TransferActivity(session.ContinueTransfer(record, token), record.Kind,
                    new TransferDestination.Typed(destination)) { Source = record.Source };
            }, token);
            if (token.IsCancellationRequested)
                return;
            RemoveInterrupted(record);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!token.IsCancellationRequested)
                await showFailure("The interrupted operation could not be opened.");
            return;
        }
        finally
        {
            _resolving.Remove(id);
        }

        if (!token.IsCancellationRequested)
            await ObserveAsync(activity, session, new(record.Source), token);
    }

    private void RemoveInterrupted(InterruptedOperation operation)
    {
        if (Recovery is { } recovery)
            PublishRecovery(recovery with { Operations = recovery.Operations.Remove(operation) });
    }

    private void PublishRecovery(OperationRecoverySnapshot snapshot)
    {
        Recovery = snapshot;
        PropertyChanged?.Invoke(this, new(nameof(Recovery)));
    }

    internal Task CloseAsync() => _shutdown ??= CloseCoreAsync();

    private async Task CloseCoreAsync()
    {
        var cancelling = _closing.CancelAsync();
        SetTaskbar(null);
        var wasOpen = opening.IsCompleted;
        var stopping = ShutdownWhenOpenedAsync();
        if (!wasOpen)
        {
            _ = Work.ObserveAsync(stopping);
            await cancelling;
            return;
        }

        try
        {
            await Task.WhenAll(cancelling, stopping).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            _ = Work.ObserveAsync(stopping);
        }
    }

    private async Task ShutdownWhenOpenedAsync()
    {
        try
        {
            var opened = await opening.ConfigureAwait(false);
            await Task.Run(opened.Operations.ShutdownAsync).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (opening.IsCanceled)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Unable to open file operations: {0}", error);
        }
    }

    private async Task<bool> RequestQueueAsync(Func<FileOperations, Task<bool>> request)
    {
        var token = _closing.Token;
        try
        {
            var opened = await RestoreSessionAsync();
            return await Task.Run(() => request(opened.Operations), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task ObserveQueueAsync(FileOperations session, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var queue = await Task.Run(() =>
                {
                    var snapshot = session.ReadQueue();
                    return (Snapshot: snapshot, Turns: snapshot.Turns.ToDictionary(static turn => turn.Id));
                }, token);
                if (token.IsCancellationRequested)
                    return;

                if (Queue.Sequence != queue.Snapshot.Sequence)
                {
                    Queue = queue.Snapshot;
                    _turns = queue.Turns;
                    foreach (var item in _active.Values)
                        item.PublishTurn(_turns.TryGetValue(item.Id, out var turn) ? turn : null);
                    PropertyChanged?.Invoke(this, new(nameof(Queue)));
                }

                await Task.Run(() => session.WaitForQueueChangeAsync(queue.Snapshot.Sequence, token), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private static Selection Capture(FolderReference folder, PanelSnapshot snapshot, CancellationToken token)
    {
        var entries = ImmutableArray.CreateBuilder<FolderEntry>();
        FileAttributes attributes = 0;
        foreach (var entry in snapshot.SelectedEntries(token))
        {
            entries.Add(entry);
            attributes |= entry.Attributes;
        }
        return new(folder, entries.ToImmutable(), attributes);
    }

    private sealed record Selection(FolderReference Folder, ImmutableArray<FolderEntry> Entries, FileAttributes Attributes);
    private sealed record TransferChoice(TransferOptions Options, TransferDestination Destination);
    private sealed record EntriesStart(Func<FileOperations, CancellationToken, ImmutableArray<OperationFolders>> Start,
        string? Destination);
}
