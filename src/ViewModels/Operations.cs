using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;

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
/// <param name="Folder">The folder that holds the entries; for search results, the folder that holds them all.</param>
internal sealed record AttributesPrompt(FolderReference Folder, ImmutableArray<FolderEntry> Entries)
{
    internal bool HasFolders => Entries.Any(static entry => entry.IsDirectory);

    /// <summary>How many folders the entries come from; search results can name many.</summary>
    internal int Folders { get; init; } = 1;

    /// <summary>The entry under the panel's cursor when the command started, whose date the dialog can copy; null without one.</summary>
    internal FolderEntry? Cursor { get; init; }

    /// <returns>True when every entry has <paramref name="attribute"/>, false when none has it, null when some have it.</returns>
    internal bool? Shared(FileAttributes attribute)
    {
        var count = Entries.Count(entry => (entry.Attributes & attribute) != 0);
        return count == 0 ? false : count == Entries.Length ? true : null;
    }
}

/// <summary>The marked entries that Create checksums reads; marked folders are read with all their files.</summary>
/// <param name="Folder">The folder that holds the entries; for search results, the folder that holds them all.</param>
/// <param name="Sources">The entries by the folder that holds each, as the Create takes them.</param>
internal sealed record ChecksumPrompt(FolderReference Folder, ImmutableArray<FolderEntry> Entries, ImmutableArray<SourceFolder> Sources)
{
    /// <summary>The one checksum file for all, as Total Commander names it: after the one marked entry, or else
    /// after the folder that holds the entries, in that folder.</summary>
    internal string SinglePath(ChecksumKind kind)
    {
        var stem = Entries is [var entry]
            ? entry.IsDirectory || Path.GetFileNameWithoutExtension(entry.Name).Length == 0 ? entry.Name : Path.GetFileNameWithoutExtension(entry.Name)
            : Path.GetFileName(Path.TrimEndingDirectorySeparator(Folder.Path)) is { Length: > 0 } leaf ? leaf : Folder.Path[..1];
        return Path.Join(Folder.Path, stem + kind.Extension());
    }
}

/// <summary>What the Delete question adds for search results, which can come from many folders and
/// include rows the person never saw.</summary>
/// <param name="Size">The files' known total size and how many sizes are unknown; null when no file is selected.</param>
/// <param name="HasUnseen">Some rows were not on screen, so Delete waits for the typed <see cref="Word"/>.</param>
/// <param name="Unlisted">Says that matches past the listed rows stay; null when it does not apply.</param>
internal sealed record ResultsDelete(int Folders, string? Size, bool HasUnseen, string? Unlisted)
{
    internal static string Word => Strings.Get("operations", "delete_word");

    internal static bool Confirms(string typed) =>
        string.Equals(typed.Trim(), Word, StringComparison.CurrentCultureIgnoreCase);
}

/// <summary>Search results that one operation request acts on: their entries, and the same entries
/// grouped by the folder that holds them.</summary>
/// <param name="Files">The entries that are not directories.</param>
/// <param name="UnknownSizes">The files whose size is not known.</param>
/// <param name="Bytes">The total of the known file sizes.</param>
internal sealed record ResultSelection(ImmutableArray<SourceFolder> Folders, ImmutableArray<FolderEntry> Entries,
    FileAttributes Attributes, int Files, int UnknownSizes, ulong Bytes)
{
    /// <summary>Groups entries by the folder that holds them, and counts them.</summary>
    internal sealed class Builder
    {
        private readonly Dictionary<string, ImmutableArray<FolderEntry>.Builder> _folders = new(StringComparer.OrdinalIgnoreCase);
        private readonly ImmutableArray<FolderEntry>.Builder _entries = ImmutableArray.CreateBuilder<FolderEntry>();
        private FileAttributes _attributes;
        private int _files, _unknownSizes;
        private ulong _bytes;

        internal void Add(string folder, FolderEntry entry)
        {
            if (!_folders.TryGetValue(folder, out var group))
                _folders.Add(folder, group = ImmutableArray.CreateBuilder<FolderEntry>());
            group.Add(entry);
            _entries.Add(entry);
            _attributes |= entry.Attributes;
            if (entry.IsDirectory)
                return;
            _files++;
            if (entry.Size is { } size)
                _bytes += (ulong)size;
            else
                _unknownSizes++;
        }

        /// <returns>The selection; null when no entry was added.</returns>
        internal ResultSelection? Build()
        {
            if (_folders.Count == 0)
                return null;
            ImmutableArray<SourceFolder> groups =
                [.. _folders.Select(static pair => new SourceFolder(new FolderReference(pair.Key), pair.Value.ToImmutable()))];
            return new(groups, _entries.ToImmutable(), _attributes, _files, _unknownSizes, _bytes);
        }
    }
}

/// <summary>The operations that started for search results, and the folder a Copy or Move goes to.</summary>
internal sealed record ResultOperations(ImmutableArray<OperationFolders> Started, string? Destination);

internal sealed record TransferPrompt(FileOperationKind Kind, FolderReference Folder,
    ImmutableArray<FolderEntry> Entries, string Destination)
{
    /// <summary>The entries by the folder that holds each; search results can come from many.</summary>
    internal required ImmutableArray<SourceFolder> Sources { get; init; }

    /// <summary>Asks what a selection of the entries does at its destination, off the UI thread; null when nobody can tell.</summary>
    internal Func<TransferSelection, CancellationToken, Task<TransferAnswer>>? ReadFacts { get; init; }

    /// <summary>Another transfer runs or waits, so this one can wait for it.</summary>
    internal bool HasOthers { get; init; }

    /// <summary>The settings of the waiting operation that the person edits; null for a new one.</summary>
    internal TransferOptions.Items? Edited { get; init; }

    /// <summary>The folder below which "Keep folders" keeps each entry's folder path: the searched folder for rows in a
    /// panel, the folder that holds all the entries for Search results.</summary>
    internal string? RelativeBase { get; init; }

    /// <summary>Entries from several folders can keep their folder paths at the destination.</summary>
    internal bool OffersKeepFolders => Sources.Length > 1 && RelativeBase is not null;

    /// <summary>The entries go to the folder that holds them, as Shift+F5 asks, so a single entry needs a new name.</summary>
    internal bool IsSameFolder => StringComparer.OrdinalIgnoreCase.Equals(
        Path.TrimEndingDirectorySeparator(Destination), Path.TrimEndingDirectorySeparator(Folder.Path));

    // Sync or Mirror into the folder that holds the source would treat that folder as the copy.
    internal FolderReference? SynchronizationSource => Kind == FileOperationKind.Copy && !IsSameFolder &&
        Entries is [{ IsDirectory: true } entry] && (entry.Attributes & FileAttributes.ReparsePoint) == 0
        ? new FolderReference(Path.Join(Folder.Path, entry.Name), entry.Identity)
        : null;

    internal TransferDestination.Input ReadDestination(string text) =>
        TransferDestination.Read(text, Folder.Path, Destination, Entries is [var entry] ? entry.Name : null);

    internal string InitialDestination => Destination.Length == 0 ? string.Empty
        : (Kind == FileOperationKind.Move || IsSameFolder) && Entries is [var entry] ? Path.Join(Destination, entry.Name)
        : Path.EndsInDirectorySeparator(Destination) ? Destination : Destination + Path.DirectorySeparatorChar;
}

internal abstract record TransferOptions(string Destination)
{
    /// <summary>What the dialog said that the transfer does; null when it was not known yet.</summary>
    internal TransferCost? Cost { get; init; }

    /// <summary>The transfer goes before the others in the queue.</summary>
    internal bool RunNow { get; init; }

    internal sealed record Items(string Destination, ExistingFiles Policy) : TransferOptions(Destination)
    {
        internal NameMask? Filter { get; init; }
        /// <summary>Each entry keeps its folder path below <see cref="TransferPrompt.RelativeBase"/>.</summary>
        internal bool KeepFolders { get; init; }
        internal bool Verify { get; init; }
        /// <summary>The entries that go; null for all entries of the prompt.</summary>
        internal ImmutableArray<SourceFolder>? Sources { get; init; }
        /// <summary>The places of the entries that the person left out, for the next Edit.</summary>
        internal ImmutableArray<int> Unticked { get; init; } = [];
        internal TransferClaim? Claim { get; init; }
    }
    internal sealed record Sync(string Destination) : TransferOptions(Destination);
    internal sealed record Mirror(string Destination) : TransferOptions(Destination);
}

/// <summary>What a transfer was started with.</summary>
/// <param name="Rule">What happens to existing files. Sync and Mirror replace what differs.</param>
/// <param name="Filter">The filter as the person wrote it; null without one.</param>
/// <param name="Cost">What the dialog said that the transfer does; null when it was not known.</param>
internal sealed record TransferTerms(ExistingFiles Rule, string? Filter, TransferCost? Cost)
{
    /// <summary>The question and its answer, for Edit; null when no question fits the transfer, as for a retry of single files.</summary>
    internal (TransferPrompt Prompt, TransferOptions.Items Answer)? Asked { get; init; }
}

internal readonly record struct PathTransfers(int Started, int Skipped);

internal sealed record RenameDraft(ImmutableArray<RenameRow> Rows, RenameNameLookup Known);

/// <param name="Sources">The folders the operation reads; a Copy, Move or Delete of search results reads many.</param>
internal sealed record OperationFolders(OperationActivity Activity, ImmutableArray<FolderReference> Sources)
{
    /// <summary>The entries the operation took, by folder; null until it takes them.</summary>
    internal TakenEntries? Taken { get; init; }

    internal bool IsSource(FolderReference folder) => Sources.Any(source => IsSame(source, folder));

    internal bool Affects(FolderReference folder) => IsSource(folder) ||
        Sources.Any(source => StringComparer.OrdinalIgnoreCase.Equals(folder.Path, source.Path)) ||
        Activity is TransferActivity transfer && transfer.Affects(folder.Path);

    /// <summary>The entries the operation took from <paramref name="folder"/>; null until it takes them.</summary>
    internal IEnumerable<FolderEntry>? TakenIn(FolderReference folder) =>
        Taken?.Folders.Where(source => IsSame(source.Folder, folder)).SelectMany(static source => source.Entries);

    /// <summary>The path of every entry the operation took.</summary>
    internal IEnumerable<string> TakenPaths => Taken?.Folders.SelectMany(static source =>
        source.Entries.Select(entry => Path.Join(source.Folder.Path, entry.Name))) ?? [];

    private static bool IsSame(FolderReference source, FolderReference folder) => (source.Identity, folder.Identity) is
        ({ } held, { } current) ? held == current : StringComparer.OrdinalIgnoreCase.Equals(folder.Path, source.Path);
}

internal readonly record struct TaskbarProgress(double? Fraction)
{
    internal static TaskbarProgress? Combine(IEnumerable<OperationAmount?> amounts) =>
        amounts.Any() ? new TaskbarProgress(OperationAmount.Sum(amounts)?.Fraction) : null;
}

internal sealed partial class Operations(Commander commander, Task<OpenedFileOperations> opening,
    Func<DeletePrompt, Task<DeleteChoice>> confirmDelete, Func<string, Task> showFailure,
    Func<TransferPrompt, Task<TransferOptions?>>? confirmTransfer = null) : INotifyPropertyChanged
{
    private readonly CancellationTokenSource _closing = new();
    private readonly HashSet<Guid> _resolving = [];
    private readonly Dictionary<OperationId, OperationActivity> _active = [];
    private readonly HashSet<OperationActivity> _advancing = [];
    private Dictionary<OperationId, OperationTurn> _turns = [];
    private bool _confirming;
    private Task? _shutdown;
    private Task? _queueObserver;
    private bool _taskbarPending;
    // How many times each lane started to work after it stood still, by OperationLane.
    private readonly int[] _laneRuns = new int[2];

    internal ObservableCollection<OperationActivity> Items { get; } = [];
    /// <summary>
    /// The run of a lane that works now or worked last; 0 before its first. The operations with this
    /// <see cref="OperationActivity.LaneRun"/> are those that worked together since the lane last stood still.
    /// </summary>
    internal int LaneRun(OperationLane lane) => _laneRuns[(int)lane];
    internal OperationQueueSnapshot Queue { get; private set; } = new(0, []);
    internal OperationRecoverySnapshot? Recovery { get; private set; }
    internal TaskbarProgress? Taskbar { get; private set; }
    internal ImmutableDictionary<OperationId, OperationFolders> Taken { get; private set; } =
        ImmutableDictionary<OperationId, OperationFolders>.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;
    internal event Action<OperationFolders>? EntriesTaken;
    internal event Action<OperationFolders>? Ended;
    /// <summary>A Multi-Rename batch or its Undo ended; its report names each rename it made on the disk.</summary>
    internal event Action<RenameReport>? Renamed;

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

    internal Task DeleteAsync(Tab tab) => tab.CaptureSelection() is ResultSnapshot results
        ? DeleteResultsAsync(tab, results)
        : RequestAsync(tab, PrepareDeleteAsync);

    /// <summary>Asks how the marked entries' attributes and date change, then starts the change as an operation of the queue.
    /// Rows of search results change each entry in its own folder.</summary>
    internal Task ChangeAttributesAsync(Tab tab, Func<AttributesPrompt, Task<AttributeChange?>> ask)
    {
        var cursor = tab.Current?.Entry;
        return RequestAsync(tab, async (selection, token) =>
        {
            var prompt = new AttributesPrompt(selection.Folder, selection.Entries) { Cursor = cursor, Folders = selection.Sources.Length };
            if (await ask(prompt) is not { } change || token.IsCancellationRequested)
                return null;
            var session = (await RestoreSessionAsync()).Operations;
            var operation = await Task.Run(() => session.StartChangeAttributes(selection.Sources, change, token), token);
            return new AttributeActivity(operation)
            {
                Source = selection.Folder.Path, Subject = OperationSubject.Of(selection.Sources)
            };
        });
    }

    /// <summary>Asks how to write the checksums of the marked entries, then starts the Create as an operation of the queue.</summary>
    internal Task CreateChecksumsAsync(Tab tab, Func<ChecksumPrompt, Task<ChecksumCreation?>> ask) =>
        RequestAsync(tab, async (selection, token) =>
        {
            if (await ask(new ChecksumPrompt(selection.Folder, selection.Entries, selection.Sources)) is not { } request ||
                token.IsCancellationRequested)
                return null;
            var session = (await RestoreSessionAsync()).Operations;
            var operation = await Task.Run(() => session.StartCreateChecksums(request, token), token);
            return new ChecksumCreateActivity(operation)
            {
                Source = selection.Folder.Path, Subject = OperationSubject.Of(selection.Sources)
            };
        });

    /// <summary>
    /// Verifies the marked checksum files as one operation of the queue, and hands its activity to
    /// <paramref name="show"/> with the checksum file's name, or how many it reads, to list the outcomes as they
    /// arrive. Marked entries whose name is not a checksum file's are left out, as Total Commander leaves them out.
    /// </summary>
    internal Task VerifyChecksumsAsync(Tab tab, Action<ChecksumVerifyActivity, string> show) =>
        RequestAsync(tab, async (selection, token) =>
        {
            ImmutableArray<ChecksumSource> sources = [.. selection.Sources.SelectMany(static source => source.Entries
                .Where(static entry => !entry.IsDirectory && ChecksumKinds.FromFileName(entry.Name) is not null)
                .Select(entry => new ChecksumSource.Listed(Path.Join(source.Folder.Path, entry.Name))))];
            if (sources.IsEmpty)
            {
                await showFailure(Strings.Get("operations", "select_checksum_file"));
                return null;
            }
            var session = (await RestoreSessionAsync()).Operations;
            var operation = await Task.Run(() => session.StartVerifyChecksums(sources, token), token);
            var activity = new ChecksumVerifyActivity(operation)
            {
                Source = selection.Folder.Path,
                Subject = sources[0] is ChecksumSource.Listed first
                    ? new OperationSubject(Path.GetFileName(first.ChecksumFile), sources.Length - 1) : null
            };
            show(activity, sources is [ChecksumSource.Listed only] ? Path.GetFileName(only.ChecksumFile)
                : Strings.Format("operations", "checksum_files", sources.Length));
            return activity;
        });

    /// <summary>
    /// Checks one file against the checksum in <paramref name="clipboard"/> as one operation of the queue, and
    /// hands its activity to <paramref name="show"/> with the file's name and the checksum. A text without a checksum
    /// starts nothing and says why.
    /// </summary>
    internal async Task VerifyPastedChecksumAsync(Tab tab, ClipboardTextRead clipboard,
        Action<ChecksumVerifyActivity, string, string> show)
    {
        if (clipboard is ClipboardTextRead.Busy)
        {
            await showFailure(Strings.Get("shell", "clipboard_busy"));
            return;
        }
        var read = PastedChecksum.Read((clipboard as ClipboardTextRead.Found)?.Text);
        if (read is PastedChecksum.Refused refused)
        {
            await showFailure(refused.Reason);
            return;
        }
        var checksum = (PastedChecksum.Found)read;
        await RequestAsync(tab, async (selection, token) =>
        {
            if (selection.Entries is not [{ IsDirectory: false } file])
            {
                await showFailure(Strings.Get("operations", "select_one_file"));
                return null;
            }
            var session = (await RestoreSessionAsync()).Operations;
            ImmutableArray<ChecksumSource> sources =
                [new ChecksumSource.Typed(Path.Join(selection.Sources[0].Folder.Path, file.Name), checksum.Value, checksum.Kinds)];
            var operation = await Task.Run(() => session.StartVerifyChecksums(sources, token), token);
            var activity = new ChecksumVerifyActivity(operation)
            {
                Source = selection.Folder.Path, Subject = new OperationSubject(file.Name, 0)
            };
            show(activity, file.Name, checksum.Value);
            return activity;
        });
    }

    internal Task<RenameDraft?> CaptureRenameAsync(Tab tab)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested || tab.CaptureSelection() is not { } snapshot)
            return Task.FromResult<RenameDraft?>(null);
        // Rows from below the folder lie in folders whose names no panel lists, so the preview knows only the
        // folders that the panels show; the rename itself checks every name.
        var source = (snapshot as FolderSnapshot)?.Folder.Listing;
        var other = (commander.OtherTab.CaptureSelection() as FolderSnapshot)?.Folder.Listing;
        var known = CaptureKnownNames(source, other);
        return Task.Run<RenameDraft?>(() =>
        {
            var rows = ImmutableArray.CreateBuilder<RenameRow>();
            foreach (var row in snapshot.SelectedRows(token))
                rows.Add(new(row.Folder, row.Entry));
            return rows.Count == 0 ? null : new RenameDraft(rows.ToImmutable(), known);
        }, token);
    }

    private static RenameNameLookup CaptureKnownNames(FolderListing? source, FolderListing? other)
    {
        var path = source?.Folder;
        var names = source?.CaptureNames();
        var otherPath = other?.Folder;
        var otherNames = other?.CaptureNames();
        return (directory, name) =>
            (names is not null && StringComparer.OrdinalIgnoreCase.Equals(directory, path) && names(name)) ||
            (otherNames is not null && StringComparer.OrdinalIgnoreCase.Equals(directory, otherPath) && otherNames(name));
    }

    internal Task TransferAsync(Tab tab, FileOperationKind kind)
    {
        if (kind is not (FileOperationKind.Copy or FileOperationKind.Move))
            throw new ArgumentOutOfRangeException(nameof(kind));
        // An archive is read only: Copy out of it unpacks, and nothing moves out of it.
        if (tab.Archive is not null)
            return kind == FileOperationKind.Copy ? CopyOutAsync(tab) : Task.CompletedTask;

        var destination = commander.DefaultDestination;
        return tab.CaptureSelection() is ResultSnapshot results
            ? TransferResultsAsync(tab, results, kind, destination)
            : RequestAsync(tab, (selection, token) => PrepareTransferAsync(selection, kind, destination, token));
    }

    /// <summary>
    /// Copy or Move of one entry named by its full path, such as a folder of the folder tree: the panel's question and the
    /// same request. It offers the folder of the side that is not active, as for the panel's selection; while the tree
    /// covers that side, that is the folder of the panel under the tree.
    /// </summary>
    internal async Task TransferEntryAsync(string path, FileOperationKind kind)
    {
        if (kind is not (FileOperationKind.Copy or FileOperationKind.Move))
            throw new ArgumentOutOfRangeException(nameof(kind));
        var destination = commander.DefaultDestination;
        if (await CaptureEntryAsync(path) is { } selection)
            await RequestAsync(_ => selection, (selected, token) => PrepareTransferAsync(selected, kind, destination, token));
    }

    /// <summary>Delete of one entry named by its full path, such as a folder of the folder tree: the panel's question and
    /// the same request.</summary>
    internal async Task DeleteEntryAsync(string path)
    {
        if (await CaptureEntryAsync(path) is { } selection)
            await RequestAsync(_ => selection, PrepareDeleteAsync);
    }

    /// <returns>The entry as the folder that holds it lists it; null, after saying so, when it no longer exists.</returns>
    private async Task<Selection?> CaptureEntryAsync(string path)
    {
        var entryPath = Path.TrimEndingDirectorySeparator(path);
        if (Path.GetDirectoryName(entryPath) is not { Length: > 0 } parent)
            return null;
        if (await Task.Run(() => ReadEntry(entryPath)) is not { } entry)
        {
            await showFailure(Strings.Format("panel", "source_changed", Path.GetFileName(entryPath)));
            return null;
        }
        var folder = new FolderReference(parent);
        return new Selection(folder, [entry], entry.Attributes, [new SourceFolder(folder, [entry])]);
    }

    /// <summary>
    /// Copy or Move of rows from below a panel's folder, such as Find in folder's results or the branch view. They
    /// take the Search page's route: one question, and one operation for every folder the rows lie in. A Move takes
    /// its rows out of the panel's list.
    /// </summary>
    private async Task TransferResultsAsync(Tab tab, ResultSnapshot snapshot, FileOperationKind kind, string destination)
    {
        if (await GroupResultsAsync(snapshot) is not { } selection ||
            await TransferEntriesAsync(kind, selection, destination, tab.Search?.Folder ?? tab.Path) is not { } started)
            return;
        if (kind == FileOperationKind.Move)
            tab.TakeResults(started.Started);
    }

    /// <summary>Delete of rows from below a panel's folder, by the Search page's route. It takes its rows out of the
    /// panel's list.</summary>
    /// <remarks>Every marked row was marked in the panel, as in a folder, so the question asks no typed word.</remarks>
    private async Task DeleteResultsAsync(Tab tab, ResultSnapshot snapshot)
    {
        if (await GroupResultsAsync(snapshot) is not { } selection ||
            await DeleteEntriesAsync(selection, new ResultsDelete(selection.Folders.Length,
                ByteSize.Total(selection.Files, selection.UnknownSizes, selection.Bytes),
                HasUnseen: false, Unlisted: null)) is not { } started)
            return;
        tab.TakeResults(started.Started);
    }

    /// <returns>The selected rows grouped by the folder that holds each; null when no row is selected.</returns>
    private async Task<ResultSelection?> GroupResultsAsync(ResultSnapshot snapshot)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested || _confirming)
            return null;
        try
        {
            return await Task.Run(() => GroupResults(snapshot, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
    }

    private static ResultSelection? GroupResults(ResultSnapshot snapshot, CancellationToken token)
    {
        ResultSelection.Builder builder = new();
        foreach (var row in snapshot.SelectedRows(token))
            builder.Add(row.Folder, row.Entry);
        return builder.Build();
    }

    /// <summary>Copies the panel's selection into its own folder, as Total Commander's Shift+F5 does: the question offers
    /// a single entry's name to change, and a name left as it is gets a number. Search results copy within the one folder
    /// that holds them.</summary>
    internal Task CopyToSameFolderAsync(Tab tab) => RequestAsync(tab, async (selection, token) =>
    {
        if (selection.Sources.Length != 1)
        {
            await showFailure(Strings.Get("operations", "one_folder_only"));
            return null;
        }
        return await PrepareTransferAsync(selection, FileOperationKind.Copy, selection.Folder.Path, token);
    });

    /// <summary>
    /// Starts one Copy or Move of entries named by path into <paramref name="destination"/>, from whatever
    /// folders they come. It asks nothing, because a paste has no question: a file that already exists is
    /// asked about in File operations, and a copy into its own folder keeps both.
    /// </summary>
    /// <returns>How many operations started, 0 or 1, and how many paths were left out because Windows could
    /// not read them; null when nothing could start.</returns>
    internal async Task<PathTransfers?> TransferPathsAsync(FileOperationKind kind, IReadOnlyList<string> paths,
        string destination)
    {
        if (kind is not (FileOperationKind.Copy or FileOperationKind.Move))
            throw new ArgumentOutOfRangeException(nameof(kind));

        var token = _closing.Token;
        if (token.IsCancellationRequested || paths.Count == 0)
            return null;

        FileOperations session;
        OperationFolders? started;
        int skipped;
        try
        {
            session = (await RestoreSessionAsync()).Operations;
            (started, skipped) = await Task.Run(() => StartTransfer(session, kind, paths, destination, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!token.IsCancellationRequested)
                await showFailure(Strings.Get("operations", "recovery_folder_failed"));
            return null;
        }

        if (started is null)
            return new(0, skipped);
        _ = Work.ObserveAsync(ObserveAsync(started.Activity, session, started.Sources, token));
        return new(1, skipped);
    }

    /// <summary>Renames the captured rows to the names the Multi-Rename page shows, as an operation of the queue.</summary>
    /// <returns>The batch's report, or null when it did not start or the window closed.</returns>
    internal Task<RenameReport?> RenameAsync(ImmutableArray<RenameRow> rows, ImmutableArray<RenameName> names) =>
        RunRenameAsync(session => session.StartRename(rows, names, _closing.Token),
            rows.IsDefaultOrEmpty ? string.Empty : rows[0].Parent);

    /// <summary>Gives the entries of a finished Multi-Rename batch their old names.</summary>
    internal Task<RenameReport?> UndoRenameAsync(RenameReport report, string folder) =>
        RunRenameAsync(session => session.UndoRename(report, _closing.Token), folder);

    /// <summary>Runs a Multi-Rename batch or its Undo and publishes its report through <see cref="Renamed"/>.</summary>
    private async Task<RenameReport?> RunRenameAsync(Func<FileOperations, Operation<RenameProgress, RenameReport>> start,
        string folder)
    {
        if (await StartAsync(session => new RenameActivity(start(session)) { Source = folder }) is not var (activity, session))
            return null;
        await ObserveAsync(activity, session, [new FolderReference(folder)], _closing.Token);
        if (activity.Report is { } report && !_closing.IsCancellationRequested)
            Renamed?.Invoke(report);
        return activity.Report;
    }

    /// <summary>Compares two folder trees for Synchronize folders.</summary>
    internal async IAsyncEnumerable<TreeComparisonStep> CompareTreesAsync(string source, string destination, bool listSame,
        FileMatch match, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var session = (await RestoreSessionAsync()).Operations;
        // The caller's own await brings each step to the window, so this loop stays off the window's thread.
        await foreach (var step in session.CompareTreesAsync(source, destination, listSame, match, cancellationToken).ConfigureAwait(false))
            yield return step;
    }

    /// <summary>Starts the Sync or Mirror that Synchronize folders asks for.</summary>
    /// <returns>False when the window is closing or the recovery folder cannot be used.</returns>
    internal async Task<bool> SynchronizeAsync(SynchronizeRequest request)
    {
        var token = _closing.Token;
        var kind = request.Mirror ? FileOperationKind.Mirror : FileOperationKind.Sync;
        if (await StartAsync(session => new TransferActivity(request.Mirror
                    ? session.StartMirror(request.Source, request.Destination, request.Compared, token)
                    : session.StartSync(request.Source, request.Destination, request.Compared, token),
                kind, new TransferDestination.Typed(request.Destination))
            {
                Source = request.Source.Path, Subject = OperationSubject.OfPath(request.Source.Path)
            })
            is not var (activity, session))
            return false;
        _ = Work.ObserveAsync(ObserveAsync(activity, session, [request.Source], token));
        return true;
    }

    /// <summary>Starts an operation that asks the person nothing, off the UI thread.</summary>
    /// <returns>Null when the window is closing or the recovery folder cannot be used.</returns>
    private async Task<(TActivity Activity, FileOperations Session)?> StartAsync<TActivity>(
        Func<FileOperations, TActivity> start) where TActivity : OperationActivity
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested)
            return null;
        try
        {
            var session = (await RestoreSessionAsync()).Operations;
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
                await showFailure(Strings.Get("operations", "recovery_folder_failed"));
            return null;
        }
    }

    /// <summary>Asks the Copy or Move question once for search results and starts one operation for every
    /// folder they come from. A null <paramref name="destination"/> offers the active panel's folder.</summary>
    /// <param name="selection">Holds at least one folder.</param>
    /// <param name="relativeBase">The folder below which "Keep folders" keeps the entries' folder paths; null takes the
    /// folder that holds every entry.</param>
    /// <returns>Null when the person cancelled or nothing could start.</returns>
    internal async Task<ResultOperations?> TransferEntriesAsync(FileOperationKind kind, ResultSelection selection, string? destination,
        string? relativeBase = null)
    {
        if (kind is not (FileOperationKind.Copy or FileOperationKind.Move))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (confirmTransfer is not { } confirm)
            return null;

        var prompt = WithFacts(new TransferPrompt(kind, selection.Folders[0].Folder, selection.Entries,
            destination ?? commander.ActiveTab.Path)
        {
            Sources = selection.Folders,
            RelativeBase = relativeBase ?? SourceFolder.CommonFolder(selection.Folders.Select(static source => source.Folder.Path))
        });
        var runsNow = false;
        var started = await RequestEntriesAsync(async () =>
        {
            if (await confirm(prompt) is not { } options)
                return null;
            runsNow = options.RunNow;
            if (prompt.ReadDestination(options.Destination) is not TransferDestination.Input.Accepted accepted)
            {
                await showFailure(Strings.Get("operations", "invalid_destination"));
                return null;
            }
            var choice = new TransferChoice(options, accepted.Destination);
            return new EntriesStart((session, token) => StartEntryTransfers(session, prompt, choice, token),
                accepted.Destination is TransferDestination.Folder folder ? folder.Path : null);
        });
        if (runsNow && started is { Started: [{ Activity: var activity }, ..] })
            _ = Work.ObserveAsync(RunFirstAsync(activity));
        return started;
    }

    /// <summary>Asks the Delete question once for search results and starts one Delete for every folder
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
            if (await ask() is not { } accepted || token.IsCancellationRequested)
                return null;
            session = (await RestoreSessionAsync()).Operations;
            start = accepted;
            started = await Task.Run(() => accepted.Start(session, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!token.IsCancellationRequested)
                await showFailure(Strings.Get("operations", "recovery_folder_failed"));
            return null;
        }
        finally
        {
            _confirming = false;
        }

        foreach (var folders in started)
            _ = Work.ObserveAsync(ObserveAsync(folders.Activity, session, folders.Sources, token));
        return started.IsEmpty ? null : new(started, start.Destination);
    }

    /// <returns>The one Copy or Move of every folder's entries; empty when a Move would leave every entry where it is.</returns>
    private static ImmutableArray<OperationFolders> StartEntryTransfers(FileOperations session, TransferPrompt prompt,
        TransferChoice choice, CancellationToken token)
    {
        // A Move that keeps folder paths sends a folder's entries below the destination, not into it.
        var keepsFolders = choice.Options is TransferOptions.Items { KeepFolders: true };
        ImmutableArray<SourceFolder> sources = [.. choice.SourcesOf(prompt).Where(source => prompt.Kind != FileOperationKind.Move ||
            keepsFolders || choice.Destination is not TransferDestination.Folder target ||
            !IsSameFolder(source.Folder.Path, target.Path))];
        if (sources.IsEmpty)
            return [];
        var activity = StartTransfer(session, prompt, sources, choice, token);
        var filter = (choice.Options as TransferOptions.Items)?.Filter;
        return [Started(activity, sources, filter)];
    }

    private static ImmutableArray<OperationFolders> StartEntryDeletes(FileOperations session, ResultSelection selection,
        CancellationToken token)
    {
        var sources = selection.Folders;
        var activity = new DeleteActivity(session.StartDelete(sources, token))
        {
            Source = SourceFolder.CommonFolder(sources.Select(static source => source.Folder.Path)),
            Subject = OperationSubject.Of(sources)
        };
        return [Started(activity, sources, filter: null)];
    }

    /// <summary>The operation of search results with the entries it takes, which their list strikes through at once.</summary>
    private static OperationFolders Started(OperationActivity activity, ImmutableArray<SourceFolder> sources, NameMask? filter) =>
        new(activity, [.. sources.Select(static source => source.Folder)])
        {
            Taken = new([.. sources.Select(source => source with { Entries = filter?.TakenFrom(source.Entries) ?? source.Entries })])
        };

    /// <returns>The started Copy or Move, null when no path is left to transfer, and how many paths Windows could not read.</returns>
    private static (OperationFolders? Started, int Skipped) StartTransfer(FileOperations session,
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

        // The engine numbers an entry copied into its own folder whatever the policy, so one policy serves every folder.
        ImmutableArray<SourceFolder> sources = [.. folders
            .Where(folder => kind == FileOperationKind.Copy || !IsSameFolder(folder.Key, destination))
            .Select(static folder => new SourceFolder(new FolderReference(folder.Key), folder.Value.DrainToImmutable()))];
        if (sources.IsEmpty)
            return (null, skipped);
        var prompt = new TransferPrompt(kind, sources[0].Folder, [.. sources.SelectMany(static source => source.Entries)], destination)
        {
            Sources = sources, RelativeBase = SourceFolder.CommonFolder(sources.Select(static source => source.Folder.Path))
        };
        var choice = new TransferChoice(new TransferOptions.Items(prompt.InitialDestination, ExistingFiles.Ask),
            new TransferDestination.Folder(destination));
        var activity = StartTransfer(session, prompt, sources, choice, token);
        return (new OperationFolders(activity, [.. sources.Select(static source => source.Folder)]), skipped);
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

    private Task RequestAsync(Tab tab, Func<Selection, CancellationToken, Task<OperationActivity?>> prepare) =>
        // An archive folder is read only; its commands that write are off, and this keeps a late request out.
        tab.CaptureSelection() is { } captured && captured is not FolderSnapshot { Folder.Archive: not null }
            ? RequestAsync(token => Capture(captured, token), prepare)
            : Task.CompletedTask;

    /// <param name="capture">Reads the entries to act on, off the window's thread.</param>
    private async Task RequestAsync(Func<CancellationToken, Selection> capture,
        Func<Selection, CancellationToken, Task<OperationActivity?>> prepare)
    {
        var token = _closing.Token;
        if (token.IsCancellationRequested || _confirming)
            return;

        Selection selection;
        OperationActivity? activity;
        _confirming = true;
        try
        {
            selection = await Task.Run(() => capture(token), token);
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
                await showFailure(Strings.Get("operations", "recovery_folder_failed"));
            return;
        }
        finally
        {
            _confirming = false;
        }

        if (activity is null || token.IsCancellationRequested)
            return;
        var session = (await opening).Operations;
        await ObserveAsync(activity, session, [.. selection.Sources.Select(static source => source.Folder)], token);
    }

    private async Task ObserveAsync(OperationActivity activity, FileOperations session, ImmutableArray<FolderReference> sources,
        CancellationToken token)
    {
        var folders = new OperationFolders(activity, sources);
        _active.Add(activity.Id, activity);
        activity.PropertyChanged += OnActivityChanged;
        try
        {
            if (_turns.TryGetValue(activity.Id, out var turn))
                activity.PublishTurn(turn);
            if (activity.IsAdvancing && _advancing.Add(activity))
                ScheduleTaskbar();
            // An operation that starts in a lane that stands still starts a run of that lane; one that starts beside
            // others joins theirs. An operation of an earlier session worked in none.
            if (!activity.IsRestored)
            {
                var lane = activity.Lane;
                if (!Items.Any(other => !other.HasEnded && other.Lane == lane))
                    _laneRuns[(int)lane]++;
                activity.LaneRun = _laneRuns[(int)lane];
            }
            Items.Add(activity);
            _queueObserver ??= Work.ObserveAsync(ObserveQueueAsync(session, token));
            await Task.WhenAll(PublishTakenAsync(), activity.ObserveAsync(token));
            _ = Work.ObserveAsync(FindHoldersAsync(activity, session));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            activity.PropertyChanged -= OnActivityChanged;
            if (_advancing.Remove(activity))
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

            var identified = new TakenEntries([.. taken.Folders.Select(Identify)]);
            folders = new(activity, [.. identified.Folders.Select(static folder => folder.Folder)]) { Taken = identified };
            Taken = Taken.Add(activity.Id, folders);
            EntriesTaken?.Invoke(folders);
        }

        // A continued operation names its folders by path; the folder the window captured also holds the identity.
        SourceFolder Identify(SourceFolder taken)
        {
            if (taken.Folder.Identity is not null)
                return taken;
            foreach (var source in sources)
            {
                if (source.Identity is not null && StringComparer.OrdinalIgnoreCase.Equals(source.Path, taken.Folder.Path))
                    return taken with { Folder = source };
            }
            return taken;
        }
    }

    private void OnActivityChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is not OperationActivity activity)
            return;
        if (args.PropertyName == nameof(OperationActivity.IsAdvancing))
        {
            if (activity.IsAdvancing ? _advancing.Add(activity) : _advancing.Remove(activity))
                ScheduleTaskbar();
        }
        else if (args.PropertyName == nameof(OperationActivity.Overall) && _advancing.Contains(activity))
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
            SetTaskbar(TaskbarProgress.Combine(_advancing.Select(static activity => activity.Overall)));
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
            var session = (await RestoreSessionAsync()).Operations;
            var overlaps = await Task.Run(() => session.ReviewDeleteAsync(selection.Folder, selection.Entries, token), token);
            prompt = prompt with { Overlaps = overlaps };
        }
        token.ThrowIfCancellationRequested();

        var choice = await confirmDelete(prompt);
        if (choice == DeleteChoice.Cancel || token.IsCancellationRequested)
            return null;

        var operations = (await RestoreSessionAsync()).Operations;
        var operation = await Task.Run(() => choice switch
        {
            DeleteChoice.Queue when prompt.Overlaps is { } review => operations.QueueDelete(review, token),
            DeleteChoice.Delete => operations.StartDelete(selection.Folder, selection.Entries, token),
            _ => throw new InvalidOperationException("The Delete choice is unavailable.")
        }, token);
        return new DeleteActivity(operation) { Source = selection.Folder.Path, Subject = OperationSubject.Of(selection.Entries) };
    }

    private async Task<OperationActivity?> PrepareTransferAsync(Selection selection, FileOperationKind kind,
        string destination, CancellationToken token)
    {
        if (confirmTransfer is null)
            return null;

        var prompt = WithFacts(new TransferPrompt(kind, selection.Folder, selection.Entries, destination) { Sources = selection.Sources });
        var options = await confirmTransfer(prompt);
        if (options is null || token.IsCancellationRequested)
            return null;

        var entered = prompt.ReadDestination(options.Destination);
        if (entered is not TransferDestination.Input.Accepted accepted)
        {
            await showFailure(Strings.Get("operations", "invalid_destination"));
            return null;
        }

        var session = (await RestoreSessionAsync()).Operations;
        var choice = new TransferChoice(options, accepted.Destination);
        var activity = await Task.Run(() => StartTransfer(session, prompt, choice.SourcesOf(prompt), choice, token), token);
        if (options.RunNow)
            _ = Work.ObserveAsync(RunFirstAsync(activity));
        return activity;
    }

    /// <param name="sources">The folders of the entries; Sync and Mirror use the prompt's one folder.</param>
    private static TransferActivity StartTransfer(FileOperations session, TransferPrompt prompt,
        ImmutableArray<SourceFolder> sources, TransferChoice choice, CancellationToken token) =>
        StartTransfer(session, prompt, sources, choice, replaces: null, token)!;

    /// <param name="replaces">The Copy or Move that has not started and whose place the new one takes.</param>
    /// <returns>Null when the one to replace has started or ended.</returns>
    private static TransferActivity? StartTransfer(FileOperations session, TransferPrompt prompt,
        ImmutableArray<SourceFolder> sources, TransferChoice choice, OperationId? replaces, CancellationToken token)
    {
        var destination = choice.Destination;
        if (choice.Options is TransferOptions.Items items)
        {
            var transfer = new TransferSelection(sources, destination, items.Policy)
            {
                Filter = items.Filter,
                RelativeBase = items.KeepFolders ? prompt.RelativeBase : null,
                Verify = items.Verify,
                Claim = items.Claim
            };
            var operation = replaces is { } earlier ? session.Replace(earlier, transfer, prompt.Kind, token)
                : prompt.Kind == FileOperationKind.Copy ? session.StartCopy(transfer, token) : session.StartMove(transfer, token);
            if (operation is null)
                return null;
            return new TransferActivity(operation, prompt.Kind, destination)
            {
                Source = SourceFolder.CommonFolder(sources.Select(static source => source.Folder.Path)),
                Subject = OperationSubject.Of(sources),
                Terms = new(items.Policy, items.Filter?.Text.Trim(), items.Cost) { Asked = (prompt with { ReadFacts = null, Edited = null }, items) }
            };
        }

        if (prompt.SynchronizationSource is not { } source)
            throw new InvalidOperationException("Sync and Mirror require one ordinary folder selected for Copy.");
        var terms = new TransferTerms(ExistingFiles.UpdateChanged, Filter: null, choice.Options.Cost);

        return choice.Options switch
        {
            TransferOptions.Sync => new(session.StartSync(source, destination, token), FileOperationKind.Sync, destination)
            {
                Source = source.Path, Subject = OperationSubject.OfPath(source.Path), Terms = terms
            },
            TransferOptions.Mirror => new(session.StartMirror(source, destination, token), FileOperationKind.Mirror, destination)
            {
                Source = source.Path, Subject = OperationSubject.OfPath(source.Path), Terms = terms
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
        {
            PublishRecovery(opened.Interrupted);
            foreach (var left in opened.Left)
                _ = Work.ObserveAsync(ObserveAsync(ReadLeft(left), opened.Operations, [], token));
        }
        return opened;
    }

    private static TransferActivity ReadLeft(LeftTransfer left) => new(left.Run, left.Kind, new TransferDestination.Folder(left.Destination))
    {
        IsRestored = true, Source = left.Source, Subject = OperationSubject.Of(left.Entries), Terms = new(left.Rule, left.Filter, Cost: null)
    };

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
                    await showFailure(Strings.Get("operations", "interrupted_in_use"));
                else if (result is InterruptedDismissal.Incomplete)
                    await showFailure(Strings.Get("operations", "rename_undo_incomplete"));
                else
                    RemoveInterrupted(record);
                return;
            }

            if (record.Kind == FileOperationKind.Delete && (confirmDelete is null || !await confirmDelete(record)))
                return;
            // The record never holds an archive's password, so Continue asks again.
            string? password = null;
            if (record.Kind == FileOperationKind.Extract)
            {
                if (await ReadPasswordAsync(record.Source, token) is not { } known)
                    return;
                password = known.Password;
            }

            activity = await Task.Run<OperationActivity>(() =>
            {
                if (record.Kind == FileOperationKind.Extract)
                    return new ExtractActivity(session.ContinueExtract(record, password, token), record.Destination ?? string.Empty)
                    {
                        Source = record.Source, Subject = OperationSubject.OfPath(record.Source)
                    };
                if (record.Kind == FileOperationKind.Delete)
                    return new DeleteActivity(session.ContinueDelete(record, token)) { Source = record.Source };
                if (record.Kind == FileOperationKind.Rename)
                    return new RenameActivity(session.ContinueRename(record, token)) { Source = record.Source };
                var destination = record.Destination ?? throw new InvalidDataException("The transfer has no destination.");
                // The record of a Copy or a Move holds the folder of its entries, not their names.
                return new TransferActivity(session.ContinueTransfer(record, token), record.Kind,
                    new TransferDestination.Typed(destination))
                {
                    Source = record.Source,
                    Subject = record.Kind is FileOperationKind.Sync or FileOperationKind.Mirror
                        ? OperationSubject.OfPath(record.Source) : null
                };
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
                await showFailure(Strings.Get("operations", "interrupted_open_failed"));
            return;
        }
        finally
        {
            _resolving.Remove(id);
        }

        if (!token.IsCancellationRequested)
            await ObserveAsync(activity, session, [new(record.Source)], token);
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
        var givenUp = _givenUp.ToArray();
        // Before the saved list was read, it stays as it is.
        LeftFiles[]? left = Recovery is null ? null : [.. Items.OfType<TransferActivity>().Select(static transfer =>
            transfer is { HasEnded: false, Earlier: TransferActivity earlier } ? earlier.LeftTo(transfer) : transfer.Left)];
        try
        {
            var opened = await opening.ConfigureAwait(false);
            await Task.Run(async () =>
            {
                foreach (var (earlier, entries) in givenUp)
                    earlier.Release(opened.Operations, entries);
                var closing = opened.Operations.ShutdownAsync();
                // An operation that hangs must not take the time that the list needs.
                await Task.WhenAny(closing, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
                if (left is not null)
                    opened.Operations.SaveLeft(left);
                await closing.ConfigureAwait(false);
            }).ConfigureAwait(false);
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

    /// <summary>The selected entries; rows of Find in folder, the branch view or duplicates are grouped by the folder that
    /// holds each, and named from the folder that holds them all.</summary>
    private static Selection Capture(PanelSnapshot snapshot, CancellationToken token)
    {
        if (snapshot is not FolderSnapshot folders)
        {
            if (GroupResults((ResultSnapshot)snapshot, token) is not { } results)
                return new(default, [], 0, []);
            var common = SourceFolder.CommonFolder(results.Folders.Select(static source => source.Folder.Path));
            return new(new FolderReference(common), results.Entries, results.Attributes, results.Folders);
        }
        var folder = folders.Folder.Listing.Reference;
        var entries = ImmutableArray.CreateBuilder<FolderEntry>();
        FileAttributes attributes = 0;
        foreach (var row in folders.SelectedRows(token))
        {
            entries.Add(row.Entry);
            attributes |= row.Entry.Attributes;
        }
        var selected = entries.ToImmutable();
        return new(folder, selected, attributes, [new SourceFolder(folder, selected)]);
    }

    /// <param name="Folder">The folder that holds the entries; for rows of many folders, the folder that holds them all.</param>
    /// <param name="Sources">The entries by the folder that holds each, each folder once.</param>
    private sealed record Selection(FolderReference Folder, ImmutableArray<FolderEntry> Entries, FileAttributes Attributes,
        ImmutableArray<SourceFolder> Sources);

    private sealed record TransferChoice(TransferOptions Options, TransferDestination Destination)
    {
        /// <summary>The entries that go, by the folder that holds each.</summary>
        internal ImmutableArray<SourceFolder> SourcesOf(TransferPrompt prompt) => (Options as TransferOptions.Items)?.Sources ?? prompt.Sources;
    }
    private sealed record EntriesStart(Func<FileOperations, CancellationToken, ImmutableArray<OperationFolders>> Start,
        string? Destination);
}
