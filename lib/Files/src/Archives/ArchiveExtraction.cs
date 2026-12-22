using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Text;

namespace Syno.Files;

/// <summary>Copy the named entries of one archive folder, and everything under the named folders, into
/// <paramref name="Destination"/>.</summary>
/// <param name="Folder">The archive folder the names were selected in, such as "" or "docs\2024".</param>
/// <param name="Policy">What happens to a file of the same name, as in Copy. Ask, and a read-only, hidden or system
/// file under any policy, publish a question.</param>
public sealed record ExtractSelection(OpenedArchive Archive, string Folder, ImmutableArray<string> Names, string Destination,
    ExistingFiles Policy)
{
    /// <summary>Total Commander's "Files to unpack": only the files it takes are written, with the folders that hold them.
    /// Null takes every entry, empty folders too. The recovery record keeps it, so Continue writes the same files.</summary>
    public NameMask? Mask { get; init; }
}

public readonly record struct ExtractProgress(int Files, long Bytes) : IQuestionProgress<ExtractProgress>
{
    internal ImmutableDictionary<TransferQuestionId, TransferQuestion>? PendingQuestions { get; init; }
    /// <summary>Files of the same name that wait for the person: Skip, Keep both or Replace.</summary>
    public ImmutableDictionary<TransferQuestionId, TransferQuestion> Questions =>
        PendingQuestions ?? ImmutableDictionary<TransferQuestionId, TransferQuestion>.Empty;
    internal ImmutableList<string>? HandledEntries { get; init; }
    /// <summary>The sources of answered questions that the copy out is finished with. One that failed is only in the report.</summary>
    public ImmutableList<string> Handled => HandledEntries ?? ImmutableList<string>.Empty;

    ExtractProgress IQuestionProgress<ExtractProgress>.WithQuestions(
        ImmutableDictionary<TransferQuestionId, TransferQuestion>? pending) => this with { PendingQuestions = pending };
}

/// <summary>Observes a copy out and accepts answers to its questions, as <see cref="TransferRun"/> does for Copy. Its report
/// has one part for each archive, in the order they were requested.</summary>
public sealed class ExtractRun : Operation<ExtractProgress, ImmutableArray<ExtractedArchive>>
{
    private readonly TransferAnswers _answers;

    internal ExtractRun(TransferAnswers answers,
        Func<Operation<ExtractProgress, ImmutableArray<ExtractedArchive>>, CancellationToken, Task<ImmutableArray<ExtractedArchive>>> run,
        CancellationToken token, CancellationToken laneToken) : base(run, token, laneToken) => _answers = answers;

    /// <remarks>An accepted answer is applied by the worker. Its outcome appears in the report.</remarks>
    public bool Answer(TransferQuestionId question, TransferDecision decision) => _answers.Answer(this, question, decision);
}

public abstract record ExtractOutcome
{
    private ExtractOutcome() { }

    /// <param name="Name">The name the file was written under; another than the stored one when Keep both numbered it.</param>
    public sealed record Written(string Name) : ExtractOutcome;
    /// <summary>The file of that name already has the entry's size and time.</summary>
    public sealed record AlreadyCurrent : ExtractOutcome;
    /// <summary>The policy or the person's answer kept the file of that name.</summary>
    public sealed record Skipped : ExtractOutcome;
    /// <summary>Something has the name and was kept: a folder, a file that needs a question when no one can be asked,
    /// or a file that another program created or changed while the entry was written.</summary>
    public sealed record NameInUse : ExtractOutcome;
    /// <summary>A link that SharpCompress names with its target is reported, not written. TAR, ZIP, 7z and RAR links
    /// are written as the plan's Stage 6 describes.</summary>
    public sealed record Link : ExtractOutcome;
    public sealed record Unsupported : ExtractOutcome;
    public sealed record Failed(int WindowsError) : ExtractOutcome;
    /// <summary>The archive's data for this entry could not be read.</summary>
    public sealed record ReadFailed(Exception Error) : ExtractOutcome;
    /// <summary>The data read does not match the CRC that the archive stores, so the file was not kept.</summary>
    public sealed record Damaged : ExtractOutcome;
}

/// <param name="Path">The entry's path below the selected archive folder.</param>
public readonly record struct ExtractItem(string Path, ExtractOutcome Outcome);

/// <param name="Failure">Why the work ended early: the archive or the destination could not be opened, or the archive
/// could not be read to its end. The items before it are reported.</param>
public sealed record ExtractReport(ImmutableArray<ExtractItem> Items, bool Stopped, Exception? Failure)
{
    /// <summary>The recovery record could not be written before the first change, so nothing was written; or it could not
    /// be removed after the work ended.</summary>
    public EntryEditOutcome? RecoveryFailure { get; init; }

    /// <summary>The files and links that the selection's mask left out.</summary>
    public int LeftOut { get; init; }
}

/// <summary>One archive's part of a copy out.</summary>
/// <param name="Archive">The archive file.</param>
/// <param name="Destination">The folder that received its entries.</param>
public sealed record ExtractedArchive(string Archive, string Destination, ExtractReport Report);

/// <summary>Writes selected archive entries into a destination folder in one forward pass over the archive.</summary>
/// <remarks>
/// Every output is created from its parent handle, one validated leaf at a time, so no stored name can leave the
/// destination. A file is written under a temporary name and then renamed, so Stop or a failure leaves no partial file.
/// A file of the same name is placed by the Copy policy through <see cref="DestinationNames"/>. An existing folder is
/// merged into. A file that needs a question is written under its temporary name and kept open until the answer, so
/// the pass never waits and a format that reads only forward is read once.
/// Temporary names carry the run's id, which is the recovery record's id, so Continue and Dismiss find what an
/// interrupted run left without a list in the record.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class ArchiveExtraction : IDisposable
{
    private const int FolderCacheLimit = 64;
    private const int BufferSize = 1 << 20;
    private const int FileNotFound = 2;
    private const int PathNotFound = 3;
    private const int FileExists = 80;
    private const int AlreadyExists = 183;
    private static readonly DateTimeOffset FileTimeStart = DateTimeOffset.FromFileTime(0);

    private readonly EntryHandle _destination;
    private readonly ExistingFiles _policy;
    private readonly OperationWork? _work;
    private readonly Action<int, long>? _progress;
    private readonly Func<string, FileAttributes, TransferQuestionId>? _ask;
    private readonly OperationRecovery.Lease? _record;
    private readonly bool _continues;
    private readonly Guid _run;
    private long _temporary;
    private int _leftOut;
    private readonly Dictionary<string, EntryHandle> _folders = new(StringComparer.OrdinalIgnoreCase);
    // Kept for the whole pass, unlike the handles, so a name placed once is never placed again.
    private readonly Dictionary<string, DestinationNames> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<TransferQuestionId, Deferred> _deferred = [];
    // Each file this pass wrote, by its mapped archive path, so a later link to it gets a copy.
    private readonly Dictionary<string, WrittenFile> _written = new(StringComparer.OrdinalIgnoreCase);
    private readonly ImmutableArray<ExtractItem>.Builder _items = ImmutableArray.CreateBuilder<ExtractItem>();
    private readonly byte[] _buffer = new byte[BufferSize];

    /// <param name="work">The scheduled turn; each file is written inside a work period of it. Null runs unscheduled.</param>
    /// <param name="progress">Receives (1, 0) after each written file and (0, bytes) after each written block.</param>
    /// <param name="ask">Publishes a question for an entry path and the existing file's protected attributes. Null
    /// keeps every file that needs a question and reports it as <see cref="ExtractOutcome.NameInUse"/>.</param>
    /// <param name="record">Written before the first change. Null runs without recovery.</param>
    /// <param name="continues">An existing file with the entry's size and time is an output of the interrupted run.</param>
    internal ArchiveExtraction(EntryHandle destination, ExistingFiles policy, OperationWork? work, Action<int, long>? progress,
        Func<string, FileAttributes, TransferQuestionId>? ask, OperationRecovery.Lease? record = null, bool continues = false)
    {
        _destination = destination;
        _policy = policy;
        _work = work;
        _progress = progress;
        _ask = ask;
        _record = record;
        _continues = continues;
        _run = record?.Id ?? Guid.NewGuid();
    }

    internal static string TemporaryPattern(Guid run) => $"~syco-{run:N}-*.part";

    /// <summary>Ends the pass after the first selected entry; a view needs only that one.</summary>
    internal bool FirstEntryOnly { get; init; }

    /// <summary>See <see cref="ExtractSelection.Mask"/>.</summary>
    internal NameMask? Mask { get; init; }

    internal bool HasQuestions => _deferred.Count != 0;
    internal bool Stopped { get; set; }
    internal Exception? Failure { get; set; }

    internal EntryEditOutcome? RecoveryFailure { get; private set; }

    internal ExtractReport Report() =>
        new(_items.ToImmutable(), Stopped, Failure) { RecoveryFailure = RecoveryFailure, LeftOut = _leftOut };

    /// <summary>Reads the archive once and writes each selected entry, or defers it to a question.</summary>
    internal void Pass(Stream archive, IArchiveFormat format, string? password, string folder, IReadOnlyCollection<string> names,
        CancellationToken stop)
    {
        var inner = folder.Trim('\\');
        var selected = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        ArchiveRead read;
        try
        {
            read = format.Read(archive, password, withData: true, (entry, data) =>
            {
                var path = ArchiveCatalog.MapPath(entry.Path, out _);
                if (Relative(path, inner, selected) is not { } relative || !Takes(entry, relative))
                    return;
                Extract(entry, path, relative, data, stop);
                if (FirstEntryOnly)
                    throw new EntryDone();
            }, stop);
        }
        catch (EntryDone)
        {
            return;
        }
        // Stop, or a work period the queue refused because the turn is ending.
        catch (OperationCanceledException)
        {
            Stopped = true;
            return;
        }
        catch (RecordFailedException)
        {
            return;
        }
        Failure = read switch
        {
            ArchiveRead.Incomplete incomplete => incomplete.Error,
            ArchiveRead.NeedsPassword or ArchiveRead.WrongPassword =>
                new UnauthorizedAccessException("The archive's password is missing or wrong."),
            _ => null
        };
    }

    /// <summary>Places a file deferred by a question as the person answered. Call inside a work period.</summary>
    /// <returns>The file's path below the selected archive folder; null when it could not be placed.</returns>
    internal string? Apply(TransferAnswer answer)
    {
        if (!_deferred.Remove(answer.QuestionId, out var deferred))
            return null;
        using (deferred.Parent)
        {
            var outcome = answer.Decision switch
            {
                TransferDecision.Replace => Publish(deferred.File, deferred.Parent, deferred.Existing.Name, deferred.Existing,
                    Protected(deferred.Existing)),
                TransferDecision.KeepBoth => Publish(deferred.File, deferred.Parent,
                    deferred.Names.Number(deferred.Source, name => ReadExisting(deferred.Parent, name)).Name, replaced: null,
                    approved: 0),
                _ => Discard(deferred.File, new ExtractOutcome.Skipped())
            };
            _items.Add(new(deferred.Relative, outcome));
            return outcome is ExtractOutcome.Written or ExtractOutcome.Skipped ? deferred.Relative : null;
        }
    }

    /// <summary>Removes the temporary files of unanswered questions and closes every handle.</summary>
    public void Dispose()
    {
        foreach (var deferred in _deferred.Values)
        {
            Discard(deferred.File);
            deferred.Parent.Dispose();
        }
        _deferred.Clear();
        CloseFolders();
    }

    /// <returns>The path below <paramref name="inner"/>, when its first segment is a selected name.</returns>
    private static string? Relative(string path, string inner, HashSet<string> selected)
    {
        var rest = path;
        if (inner.Length > 0)
        {
            if (path.Length <= inner.Length || path[inner.Length] != '\\' || !path.StartsWith(inner, StringComparison.OrdinalIgnoreCase))
                return null;
            rest = path[(inner.Length + 1)..];
        }
        var end = rest.IndexOf('\\');
        return rest.Length > 0 && selected.Contains(end < 0 ? rest : rest[..end]) ? rest : null;
    }

    /// <returns>False for an entry that <see cref="Mask"/> leaves out. A stored folder is left to the files it holds, so
    /// only the folders that receive a file are created.</returns>
    private bool Takes(StoredEntry entry, string relative)
    {
        if (Mask is not { } mask)
            return true;
        if (entry.Kind == StoredKind.Directory)
            return false;
        var start = 0;
        for (var end = relative.IndexOf('\\'); end >= 0; end = relative.IndexOf('\\', start))
        {
            if (!mask.Includes(relative[start..end], isFolder: true))
                return LeaveOut();
            start = end + 1;
        }
        return mask.Includes(relative[start..], isFolder: false) || LeaveOut();

        bool LeaveOut()
        {
            _leftOut++;
            return false;
        }
    }

    /// <param name="path">The entry's mapped path in the archive.</param>
    private void Extract(StoredEntry entry, string path, string relative, Func<Stream>? data, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        Stream? linkData = null;
        if (entry is { Kind: StoredKind.Link, Link: { } link })
        {
            var (size, open) = LinkOutput(entry.Path, link, stop);
            entry = entry with { Kind = StoredKind.File, Size = size, Crc = null };
            data = () => linkData = open();
        }
        if (entry.Kind is StoredKind.Link or StoredKind.Unsupported)
        {
            _items.Add(new(relative, entry.Kind == StoredKind.Link ? new ExtractOutcome.Link() : new ExtractOutcome.Unsupported()));
            return;
        }
        if (entry.Kind == StoredKind.Directory)
        {
            if (OpenFolder(relative, stop, out var folderError) is null)
                _items.Add(new(relative, new ExtractOutcome.Failed(folderError)));
            return;
        }

        if (_work is { } work && !work.Queue.EnterWorkAsync(work.Turn, stop).AsTask().GetAwaiter().GetResult())
            throw new OperationCanceledException(stop);
        try
        {
            var split = relative.LastIndexOf('\\');
            var folder = split < 0 ? "" : relative[..split];
            var parent = OpenFolder(folder, stop, out var error);
            var outcome = parent is null ? new ExtractOutcome.Failed(error)
                : Place(parent, folder, relative, relative[(split + 1)..], entry, data!, stop);
            if (outcome is ExtractOutcome.Written { Name: var name })
                _written[path] = new(split < 0 ? name : $@"{folder}\{name}", entry.Size);
            if (outcome is not null)
                _items.Add(new(relative, outcome));
        }
        finally
        {
            linkData?.Dispose();
            _work?.Queue.LeaveWork(_work.Value.Turn);
        }
    }

    /// <summary>What a TAR or RAR link is written as, as Total Commander 11.58 writes a TAR link (plan, Stage 6). No
    /// Windows link is created. A link to a file that this pass already wrote gets a copy of that file. Any other link,
    /// such as one to a folder, to a later or unselected file, or outside the archive, becomes a UTF-16 text file that
    /// names its target.</summary>
    /// <param name="stored">The link's path as stored.</param>
    private (long Size, Func<Stream> Open) LinkOutput(string stored, StoredLink link, CancellationToken stop)
    {
        if (LinkTarget(stored, link) is { } target && _written.TryGetValue(target, out var output))
            return (output.Size, () => OpenWritten(output, stop));
        var text = Encoding.Unicode.GetBytes("﻿Link: " + link.Target);
        return (text.Length, () => new MemoryStream(text, writable: false));
    }

    /// <returns>The mapped archive path that the link names; null when it is absolute or leaves the archive.</returns>
    private static string? LinkTarget(string stored, StoredLink link)
    {
        var target = link.Target.Replace('\\', '/');
        if (target.StartsWith('/') || target is [_, ':', ..])
            return null;
        var segments = new List<string>();
        var folder = link.FromRoot ? "" : stored.Replace('\\', '/').TrimEnd('/');
        folder = folder[..Math.Max(folder.LastIndexOf('/'), 0)];
        foreach (var segment in $"{folder}/{target}".Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
                continue;
            if (segment != "..")
                segments.Add(segment);
            else if (segments.Count == 0)
                return null;
            else
                segments.RemoveAt(segments.Count - 1);
        }
        return segments.Count == 0 ? null : ArchiveCatalog.MapPath(string.Join('/', segments), out _);
    }

    /// <exception cref="IOException">The file cannot be opened again.</exception>
    private Stream OpenWritten(WrittenFile output, CancellationToken stop)
    {
        var split = output.Path.LastIndexOf('\\');
        var error = 0;
        if (OpenFolder(split < 0 ? "" : output.Path[..split], stop, out error) is { } parent)
        {
            var opened = parent.OpenChild(output.Path[(split + 1)..], EntryAccess.ReadData);
            if (opened is EntryOpen.Opened { Entry: var file })
                return new WrittenData(file);
            error = ((EntryOpen.Failed)opened).WindowsError;
        }
        throw new IOException($"\"{output.Path}\" cannot be read again for a link to it.", unchecked((int)0x80070000 | error));
    }

    /// <returns>The outcome, or null when the file waits for a question.</returns>
    private ExtractOutcome? Place(EntryHandle parent, string folder, string relative, string name, StoredEntry entry,
        Func<Stream> data, CancellationToken stop)
    {
        if (!_names.TryGetValue(folder, out var names))
            _names.Add(folder, names = new DestinationNames(_policy));
        var source = new TransferEntry(name, TransferKind.File, entry.Size, entry.Modified);
        var placement = names.Reserve(source, name, read: existing => ReadExisting(parent, existing), continues: _continues);
        if (placement is Placement.Replace { Existing: var existing } &&
            (_policy == ExistingFiles.Ask || Protected(existing) != 0))
            return _ask is null ? new ExtractOutcome.NameInUse() : Defer(parent, relative, source, existing, names, entry, data, stop);

        return placement switch
        {
            Placement.Skip => new ExtractOutcome.Skipped(),
            Placement.Current => new ExtractOutcome.AlreadyCurrent(),
            Placement.Replace replace => Write(parent, entry, data, stop, out var replacing) ??
                Publish(replacing!, parent, replace.Existing.Name, replace.Existing, approved: 0),
            Placement.Create create => Write(parent, entry, data, stop, out var creating) ??
                Publish(creating!, parent, create.Name, replaced: null, approved: 0),
            _ => new ExtractOutcome.NameInUse()
        };
    }

    private ExtractOutcome? Defer(EntryHandle parent, string relative, TransferEntry source, TransferEntry existing,
        DestinationNames names, StoredEntry entry, Func<Stream> data, CancellationToken stop)
    {
        // The folder cache may close its handle before the answer, so the question keeps its own.
        if (parent.Reopen(EntryAccess.Traverse) is not EntryOpen.Opened { Entry: var held })
            return new ExtractOutcome.NameInUse();
        if (Write(parent, entry, data, stop, out var file) is { } failed)
        {
            held.Dispose();
            return failed;
        }
        var id = _ask!(relative, Protected(existing));
        _deferred.Add(id, new(relative, source, existing, names, held, file!));
        return null;
    }

    /// <summary>Writes the entry's data to a new temporary file in <paramref name="parent"/>.</summary>
    /// <returns>Null with the open file, or the failure with no file left behind.</returns>
    private ExtractOutcome? Write(EntryHandle parent, StoredEntry entry, Func<Stream> data, CancellationToken stop,
        out EntryHandle? file)
    {
        file = null;
        BeforeChange(stop);
        var created = parent.CreateChildFile($"~syco-{_run:N}-{++_temporary}.part");
        if (created is EntryOpen.Failed failed)
            return new ExtractOutcome.Failed(failed.WindowsError);

        var written = ((EntryOpen.Opened)created).Entry;
        try
        {
            Stream source;
            try
            {
                source = data();
            }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                return new ExtractOutcome.ReadFailed(error);
            }
            using var crc = entry.Crc is null ? null : new Crc32Hasher();
            long offset = 0;
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                int count;
                try
                {
                    count = source.Read(_buffer);
                }
                catch (Exception error) when (error is IOException or InvalidDataException)
                {
                    return new ExtractOutcome.ReadFailed(error);
                }
                if (count == 0)
                    break;
                written.WriteAt(_buffer.AsSpan(0, count), offset);
                crc?.Append(_buffer.AsSpan(0, count));
                offset += count;
                _progress?.Invoke(0, count);
            }
            if (crc is not null && BinaryPrimitives.ReadUInt32BigEndian(crc.Finish()) != entry.Crc)
                return new ExtractOutcome.Damaged();
            // A time Windows cannot store leaves the file with the time of writing.
            if (entry.Modified is { } modified && modified > FileTimeStart)
                written.WriteLastWriteTime(modified);
            file = written;
            return null;
        }
        catch (IOException error)
        {
            return new ExtractOutcome.Failed(error.HResult & 0xFFFF);
        }
        finally
        {
            if (file is null)
                Discard(written);
        }
    }

    /// <summary>Renames the written file to <paramref name="name"/>, or removes it. Closes the file either way.</summary>
    /// <param name="replaced">The file to replace, as observed before writing. Null takes a free name only.</param>
    /// <param name="approved">Protected attributes the person approved replacing; they are cleared first.</param>
    private ExtractOutcome Publish(EntryHandle file, EntryHandle parent, string name, TransferEntry? replaced, FileAttributes approved)
    {
        // The file that the policy chose to replace must still be the one observed, so another program's newer
        // file is kept.
        if (replaced is { } observed && ReadExisting(parent, name) != observed)
            return Discard(file, new ExtractOutcome.NameInUse());
        var attributes = replaced?.Tag?.Attributes ?? 0;
        if (approved != 0 && WriteAttributes(parent, name, attributes & ~approved) is var cleared and not 0)
            return Discard(file, new ExtractOutcome.Failed(cleared));

        var renamed = file.Rename(parent, name, replace: replaced is not null);
        if (renamed != 0)
        {
            if (approved != 0)
                WriteAttributes(parent, name, attributes);
            return Discard(file, renamed is FileExists or AlreadyExists ? new ExtractOutcome.NameInUse() : new ExtractOutcome.Failed(renamed));
        }
        file.Dispose();
        _progress?.Invoke(1, 0);
        return new ExtractOutcome.Written(name);
    }

    private static ExtractOutcome Discard(EntryHandle file, ExtractOutcome outcome)
    {
        Discard(file);
        return outcome;
    }

    /// <summary>Removes a temporary file when its handle closes.</summary>
    private static void Discard(EntryHandle file)
    {
        using (file)
            file.SetClassicDisposition();
    }

    private static FileAttributes Protected(TransferEntry existing) =>
        (existing.Tag?.Attributes ?? 0) & FileOperations.ProtectedAttributes;

    private static int WriteAttributes(EntryHandle parent, string name, FileAttributes attributes)
    {
        if (parent.OpenChild(name, EntryAccess.DeleteWithAttributes) is not EntryOpen.Opened { Entry: var entry })
            return FileNotFound;
        using (entry)
            // Zero leaves the attributes unchanged, so a file without other attributes becomes Normal.
            return entry.WriteAttributes(attributes == 0 ? FileAttributes.Normal : attributes);
    }

    /// <returns>The entry that has <paramref name="name"/> in <paramref name="parent"/>, without following a link;
    /// null when nothing readable has the name.</returns>
    private static TransferEntry? ReadExisting(EntryHandle parent, string name)
    {
        if (parent.OpenChild(name, EntryAccess.Inspect) is not EntryOpen.Opened { Entry: var child })
            return null;
        using (child)
            // Copy out replaces a file link as it replaces a file, and leaves what the link leads to alone.
            return child.ReadTransferEntry(name, out var existing, out var tag) == 0 ? existing with
            {
                Tag = tag,
                Kind = existing.Kind == TransferKind.FileLink ? TransferKind.File : existing.Kind
            } : null;
    }

    /// <returns>The folder below the destination, opened or created one segment at a time; null with the Windows error.</returns>
    private EntryHandle? OpenFolder(string relative, CancellationToken stop, out int error)
    {
        error = 0;
        if (relative.Length == 0)
            return _destination;
        if (_folders.TryGetValue(relative, out var cached))
            return cached;
        if (_folders.Count >= FolderCacheLimit)
            CloseFolders();

        var current = _destination;
        var start = 0;
        while (true)
        {
            var end = relative.IndexOf('\\', start);
            var prefix = end < 0 ? relative : relative[..end];
            if (!_folders.TryGetValue(prefix, out var next))
            {
                var segment = prefix[start..];
                var opened = current.OpenChild(segment, EntryAccess.Traverse);
                if (opened is EntryOpen.Failed { WindowsError: FileNotFound or PathNotFound })
                {
                    BeforeChange(stop);
                    opened = current.CreateChildDirectory(segment, ignoreCase: true, writeThrough: false);
                }
                // Another writer can create the folder between the two calls.
                if (opened is EntryOpen.Failed { WindowsError: FileExists or AlreadyExists })
                    opened = current.OpenChild(segment, EntryAccess.Traverse);
                if (opened is EntryOpen.Failed failed)
                {
                    error = failed.WindowsError;
                    return null;
                }
                next = ((EntryOpen.Opened)opened).Entry;
                _folders.Add(prefix, next);
            }
            if (end < 0)
                return next;
            current = next;
            start = end + 1;
        }
    }

    /// <summary>Writes the recovery record before the first change; ends the pass when it cannot be written.</summary>
    private void BeforeChange(CancellationToken stop)
    {
        if (_record?.BeforeChange(stop) is { } failure)
        {
            RecoveryFailure = failure;
            throw new RecordFailedException();
        }
    }

    /// <summary>Removes the temporary files that an interrupted run left in the destination.</summary>
    /// <returns>False when one could not be removed.</returns>
    internal static bool RemoveTemporary(string destination, IEnumerable<string> names, Guid run)
    {
        var pattern = TemporaryPattern(run);
        // Links are not followed, as the run did not follow them either.
        var below = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        var removed = true;
        try
        {
            var files = Directory.EnumerateFiles(destination, pattern, new EnumerationOptions { AttributesToSkip = 0 });
            foreach (var name in names)
            {
                var folder = Path.Join(destination, name);
                if (Directory.Exists(folder) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0)
                    files = files.Concat(Directory.EnumerateFiles(folder, pattern, below));
            }
            foreach (var file in files)
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    removed = false;
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
            // A destination that is gone holds no temporary file.
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            removed = false;
        }
        return removed;
    }

    private void CloseFolders()
    {
        foreach (var folder in _folders.Values)
            folder.Dispose();
        _folders.Clear();
    }

    private sealed class RecordFailedException : Exception;

    /// <summary>Ends the pass once <see cref="FirstEntryOnly"/> has its entry.</summary>
    private sealed class EntryDone : Exception;

    /// <param name="Path">The written file below the destination, under the name it was written with.</param>
    private readonly record struct WrittenFile(string Path, long Size);

    /// <summary>Reads a file this pass wrote, for a link to it.</summary>
    private sealed class WrittenData(EntryHandle file) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var count = file.ReadAt(buffer, _position);
            _position += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                file.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <param name="File">The entry's data under its temporary name, open until the answer.</param>
    private sealed record Deferred(string Relative, TransferEntry Source, TransferEntry Existing, DestinationNames Names,
        EntryHandle Parent, EntryHandle File);
}
