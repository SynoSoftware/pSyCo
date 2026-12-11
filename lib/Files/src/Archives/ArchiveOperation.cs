using System.Collections.Immutable;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SharpCompress.Common;
using SharpCompress.Writers;
using SharpCompress.Writers.SevenZip;

namespace Syno.Files;

public readonly record struct ArchiveProgress(int Files, long Bytes);

/// <summary>Create a new archive at <paramref name="Target"/> from the captured selection. Selected folders bring
/// everything under them, with paths relative to <paramref name="Folder"/>.</summary>
public sealed record ArchiveCreation(FolderReference Folder, ImmutableArray<FolderEntry> Entries, string Target, ArchiveFormat Format);

public abstract record ArchiveWrite
{
    private ArchiveWrite() { }

    public sealed record Written : ArchiveWrite;
    /// <summary>Something already has the target's name. Nothing was replaced.</summary>
    public sealed record NameInUse : ArchiveWrite;
    /// <summary>The archive was not written: <paramref name="Path"/> failed while it was read, or the target could not be written.</summary>
    public sealed record Failed(string Path, int HResult) : ArchiveWrite;
    public sealed record Stopped : ArchiveWrite;
}

/// <summary>A source left out of the archive because it could not be opened, such as a file another program writes.</summary>
public readonly record struct ArchiveSkip(string Path, int HResult);

public sealed record ArchiveCreateReport(int Files, long Bytes, ImmutableArray<ArchiveSkip> Skipped, ArchiveWrite Result);

/// <summary>Creates archives and copies entries out of them, each as one turn in the Transfers lane.</summary>
/// <param name="closing">Cancelled when the engine closes, so a copy out stopped by Exit keeps its recovery record.</param>
[SupportedOSPlatform("windows")]
internal sealed class ArchiveOperation(OperationQueue queue, OperationRecovery? recovery = null, CancellationToken closing = default)
{
    internal Operation<ArchiveProgress, ArchiveCreateReport> Create(ArchiveCreation request, CancellationToken token,
        CancellationToken laneToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Format == ArchiveFormat.Rar)
            throw new ArgumentException("RAR archives can be read, not created.", nameof(request));
        return new((operation, stop) => RunAsync(request, operation, stop), token, laneToken);
    }

    /// <summary>Tests the opened archive: reads every file it holds and checks what the format can check. It writes nothing.</summary>
    internal Operation<ArchiveProgress, ArchiveTestReport> Test(OpenedArchive archive, CancellationToken token,
        CancellationToken laneToken)
    {
        ArgumentNullException.ThrowIfNull(archive);
        return new((operation, stop) => TestAsync(archive, operation, stop), token, laneToken);
    }

    internal ExtractRun Extract(ExtractSelection selection, CancellationToken token, CancellationToken laneToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.Names.IsDefaultOrEmpty)
            throw new ArgumentException("A copy out needs at least one selected name.", nameof(selection));
        var answers = new TransferAnswers();
        return new ExtractRun(answers, (operation, stop) => ExtractAsync(selection, answers, operation, stop), token, laneToken);
    }

    /// <summary>Claims the saved copy out and runs it again from the start of the archive.</summary>
    /// <param name="password">The archive's password; the record never holds it.</param>
    internal ExtractRun Continue(OperationRecovery recovery, Guid id, string? password, CancellationToken token,
        CancellationToken laneToken)
    {
        var answers = new TransferAnswers();
        return new ExtractRun(answers, (operation, stop) => ContinueAsync(recovery, id, password, answers, operation, stop),
            token, laneToken);
    }

    /// <summary>For Dismiss: removes what an interrupted copy out left under a temporary name, then its record.</summary>
    /// <returns>False when a temporary file or the record could not be removed; the record then stays.</returns>
    internal static bool Restore(OperationRecovery.Lease lease)
    {
        var saved = (OperationRecovery.Saved.Extract)lease.Intent;
        return ArchiveExtraction.RemoveTemporary(saved.Destination.Path, saved.Names, lease.Id) &&
            lease.Finish(new ExtractReport([], Stopped: false, Failure: null)).RecoveryFailure is null;
    }

    /// <summary>Admits the work on the devices of the source folder.</summary>
    private async Task<ArchiveCreateReport> RunAsync(ArchiveCreation request, Operation<ArchiveProgress, ArchiveCreateReport> operation,
        CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return new(0, 0, [], new ArchiveWrite.Stopped());
        var devices = ReadDevices(request.Folder.Path, out var error);
        if (devices is null)
            return new(0, 0, [], new ArchiveWrite.Failed(request.Folder.Path, error));

        var id = queue.Enqueue(OperationLane.Transfers, devices, operation.Id);
        return await queue.RunAsync(id, (work, stop) => Task.FromResult(new Writer(request, work, Publisher(operation)).Run(stop)),
            token).ConfigureAwait(false);
    }

    /// <summary>Admits the Test on the devices of the archive's folder.</summary>
    private async Task<ArchiveTestReport> TestAsync(OpenedArchive archive, Operation<ArchiveProgress, ArchiveTestReport> operation,
        CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return new(0, 0, 0, [], Stopped: true, Failure: null);
        var devices = ReadDevices(Path.GetDirectoryName(archive.Path) ?? archive.Path, out var error);
        if (devices is null)
            return new(0, 0, 0, [], Stopped: false, Marshal.GetExceptionForHR(error));

        var id = queue.Enqueue(OperationLane.Transfers, devices, operation.Id);
        return await queue.RunAsync(id, (work, stop) => Task.FromResult(Test(archive, work, Publisher(operation), stop)), token)
            .ConfigureAwait(false);

        static ArchiveTestReport Test(OpenedArchive archive, OperationWork work, Action<int, long> publish, CancellationToken stop)
        {
            try
            {
                return archive.Test(work, publish, stop);
            }
            catch (Exception failed) when (failed is IOException or UnauthorizedAccessException)
            {
                return new(0, 0, 0, [], Stopped: false, failed);
            }
        }
    }

    private async Task<ExtractReport> ExtractAsync(ExtractSelection selection, TransferAnswers answers,
        Operation<ExtractProgress, ExtractReport> operation, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return new([], Stopped: true, Failure: null);
        using var places = Places.Open(selection.Archive.Path, selection.Destination, out var failure);
        if (places is null)
            return new([], Stopped: false, failure);
        if (recovery is not null && CheckLocation(recovery, places.Destination, selection.Destination) is { } overlap)
            return new([], Stopped: false, Failure: null) { RecoveryFailure = overlap };

        var job = new OperationRecovery.Saved.Extract(new(selection.Archive.Path, places.ArchiveIdentity), places.ArchiveVolume.Id,
            new(selection.Destination, places.DestinationIdentity), places.DestinationVolume.Id, selection.Folder.Trim('\\'),
            selection.Names, selection.Policy);
        using var record = recovery?.PrepareExtract(job, closing);
        record?.ObserveRecord(operation.SetRecoveryRecord);
        var report = await RunAsync(job, places, record, continues: false, _ => new ArchiveOpening.Opened(selection.Archive),
            answers, operation, token).ConfigureAwait(false);
        return record?.Finish(report) ?? report;
    }

    private async Task<ExtractReport> ContinueAsync(OperationRecovery recovery, Guid id, string? password, TransferAnswers answers,
        Operation<ExtractProgress, ExtractReport> operation, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return new([], Stopped: true, Failure: null);
        if (recovery.Claim(id, FileOperationKind.Extract, closing, out var claimed) is { } unreadable)
            return new([], Stopped: false, Failure: null) { RecoveryFailure = unreadable };
        using var record = claimed!;
        record.ObserveRecord(operation.SetRecoveryRecord);
        var job = (OperationRecovery.Saved.Extract)record.Intent;
        using var places = Places.Open(job.Source.Path, job.Destination.Path, out var failure);
        if (places is null)
            return new([], Stopped: false, failure);
        if (places.ArchiveIdentity != job.Source.Identity || places.DestinationIdentity != job.Destination.Identity)
            return new([], Stopped: false, new IOException("The archive or the destination is no longer the one that the copy out used."));

        ArchiveExtraction.RemoveTemporary(job.Destination.Path, job.Names, record.Id);
        // The catalog is read again inside the turn, which costs one more pass over the archive.
        var report = await RunAsync(job, places, record, continues: true, stop => Archives.Open(job.Source.Path, password, stop),
            answers, operation, token).ConfigureAwait(false);
        return record.Finish(report);
    }

    /// <summary>Runs one copy out in the Transfers lane on the devices of the archive and of the destination.</summary>
    /// <param name="open">Gives the opened archive inside the turn.</param>
    private async Task<ExtractReport> RunAsync(OperationRecovery.Saved.Extract job, Places places, OperationRecovery.Lease? record,
        bool continues, Func<CancellationToken, ArchiveOpening> open, TransferAnswers answers,
        Operation<ExtractProgress, ExtractReport> operation, CancellationToken token)
    {
        var id = queue.Enqueue(OperationLane.Transfers, places.ArchiveVolume.Devices.Concat(places.DestinationVolume.Devices),
            operation.Id);
        try
        {
            return await queue.RunAsync(id, async (work, stop) =>
            {
                using var extraction = new ArchiveExtraction(places.Destination, job.Policy, work,
                    (files, bytes) => operation.Update((files, bytes),
                        static (progress, change) => progress with { Files = progress.Files + change.files, Bytes = progress.Bytes + change.bytes }),
                    (relative, attributes) => answers.Ask(operation, new TransferItem.Conflict(
                        Path.Join(job.Source.Path, job.Folder, relative), Path.Join(job.Destination.Path, relative),
                        TransferConflict.Replacement), canReplace: true, attributes), record, continues);
                try
                {
                    var opening = open(stop);
                    if (opening is not ArchiveOpening.Opened { Archive: var archive })
                    {
                        extraction.Failure = OpeningFailure(opening);
                        return extraction.Report();
                    }
                    archive.Pass(extraction, job.Folder, job.Names, stop);
                    if (!extraction.Stopped && extraction.RecoveryFailure is null)
                        await ApplyAnswersAsync(extraction, answers, work, stop).ConfigureAwait(false);
                }
                // Stop, or a work period the queue refused because the turn is ending.
                catch (OperationCanceledException)
                {
                    extraction.Stopped = true;
                }
                catch (Exception failed) when (failed is IOException or UnauthorizedAccessException)
                {
                    extraction.Failure = failed;
                }
                // Disposing the extraction removes the files of unanswered questions.
                return extraction.Report();
            }, token).ConfigureAwait(false);
        }
        finally
        {
            answers.Close(operation);
        }
    }

    private static Exception OpeningFailure(ArchiveOpening opening) => opening switch
    {
        ArchiveOpening.NeedsPassword => new UnauthorizedAccessException("The archive needs its password."),
        ArchiveOpening.WrongPassword => new UnauthorizedAccessException("The archive's password is wrong."),
        ArchiveOpening.NotArchive => new InvalidDataException("The file is no longer an archive that pSyCo can read."),
        ArchiveOpening.Failed failed => failed.Error,
        _ => new InvalidOperationException()
    };

    private static EntryEditOutcome? CheckLocation(OperationRecovery recovery, EntryHandle destination, string path) =>
        destination.ReadResolvedPath() is { } resolved ? recovery.CheckLocation(resolved) : new EntryEditOutcome.UnresolvedPath(path);

    /// <summary>The archive and the destination of one copy out: what identifies them and the devices that admit the work.</summary>
    private sealed class Places : IDisposable
    {
        private Places(EntryHandle destination, EntryIdentity archiveIdentity, OperationVolume archiveVolume,
            EntryIdentity destinationIdentity, OperationVolume destinationVolume)
        {
            Destination = destination;
            ArchiveIdentity = archiveIdentity;
            ArchiveVolume = archiveVolume;
            DestinationIdentity = destinationIdentity;
            DestinationVolume = destinationVolume;
        }

        internal EntryHandle Destination { get; }
        internal EntryIdentity ArchiveIdentity { get; }
        internal OperationVolume ArchiveVolume { get; }
        internal EntryIdentity DestinationIdentity { get; }
        internal OperationVolume DestinationVolume { get; }

        public void Dispose() => Destination.Dispose();

        internal static Places? Open(string archive, string destination, out Exception? failure)
        {
            failure = null;
            if (EntryHandle.OpenParent(Path.GetDirectoryName(archive) ?? archive) is not EntryOpen.Opened { Entry: var folder })
            {
                failure = new FileNotFoundException("The archive's folder cannot be opened.", archive);
                return null;
            }
            EntryIdentity archiveIdentity;
            OperationVolume? archiveVolume;
            using (folder)
            {
                archiveVolume = OperationVolume.Read(folder);
                if (folder.OpenChild(Path.GetFileName(archive), EntryAccess.Inspect) is not EntryOpen.Opened { Entry: var file })
                {
                    failure = new FileNotFoundException("The archive cannot be opened.", archive);
                    return null;
                }
                using (file)
                {
                    if (file.ReadIdentity(out archiveIdentity) is var error and not 0)
                    {
                        failure = Marshal.GetExceptionForHR(unchecked((int)0x80070000 | error));
                        return null;
                    }
                }
            }

            var opened = EntryHandle.OpenParent(destination, EntryAccess.Traverse);
            if (opened is EntryOpen.Failed refused)
            {
                failure = Marshal.GetExceptionForHR(unchecked((int)0x80070000 | refused.WindowsError));
                return null;
            }
            var held = ((EntryOpen.Opened)opened).Entry;
            var destinationVolume = OperationVolume.Read(held);
            if (archiveVolume is null || destinationVolume is null || held.ReadIdentity(out var destinationIdentity) != 0)
            {
                held.Dispose();
                failure = new DirectoryNotFoundException("The volume of the archive or of the destination cannot be read.");
                return null;
            }
            return new(held, archiveIdentity, archiveVolume, destinationIdentity, destinationVolume);
        }
    }

    /// <summary>Waits for each question's answer with the turn set aside, then applies it inside a work period.</summary>
    private static async Task ApplyAnswersAsync(ArchiveExtraction extraction, TransferAnswers answers, OperationWork work,
        CancellationToken stop)
    {
        while (extraction.HasQuestions)
        {
            if (!answers.Ready.TryRead(out var answer))
            {
                var ready = answers.Ready.WaitToReadAsync(stop).AsTask();
                // Set aside, the turn lets other transfers use the disks while the person decides.
                if (!ready.IsCompleted)
                    work.Queue.WaitForAnswer(work.Turn);
                if (!await ready.ConfigureAwait(false) || !answers.Ready.TryRead(out answer))
                    return;
                work.Queue.ResumeAnswered(work.Turn);
            }
            if (!await work.Queue.EnterWorkAsync(work.Turn, stop).ConfigureAwait(false))
                throw new OperationCanceledException(stop);
            try
            {
                extraction.Apply(answer);
            }
            finally
            {
                work.Queue.LeaveWork(work.Turn);
            }
        }
    }

    /// <returns>The devices that hold <paramref name="folder"/>; null with the HRESULT when it cannot be opened.</returns>
    private static IEnumerable<DeviceId>? ReadDevices(string folder, out int error)
    {
        error = 0;
        var opened = EntryHandle.OpenParent(folder);
        if (opened is EntryOpen.Failed failure)
        {
            error = unchecked((int)0x80070000 | failure.WindowsError);
            return null;
        }
        using var handle = ((EntryOpen.Opened)opened).Entry;
        if (OperationVolume.Read(handle) is { } volume)
            return volume.Devices;
        error = unchecked((int)0x80070002);
        return null;
    }

    private static Action<int, long> Publisher<TReport>(Operation<ArchiveProgress, TReport> operation) =>
        (files, bytes) => operation.Update((files, bytes),
            static (progress, change) => new(progress.Files + change.files, progress.Bytes + change.bytes));

    private sealed class Writer(ArchiveCreation request, OperationWork work, Action<int, long> publish)
    {
        private const int BufferSize = 1 << 20;
        private readonly ImmutableArray<ArchiveSkip>.Builder _skipped = ImmutableArray.CreateBuilder<ArchiveSkip>();
        private int _files;
        private long _bytes;

        internal ArchiveCreateReport Run(CancellationToken stop)
        {
            var target = Path.GetFullPath(request.Target);
            if (Path.Exists(target))
                return Report(new ArchiveWrite.NameInUse());

            var staging = Path.Join(Path.GetDirectoryName(target)!, $"~syco-{Guid.NewGuid():N}.tmp");
            try
            {
                var items = SelectionWalk.List(request.Folder.Path, request.Entries,
                    (folder, error) => _skipped.Add(new(folder, error.HResult)), stop);
                using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16))
                {
                    if (request.Format == ArchiveFormat.Zip)
                        WriteZip(output, items, stop);
                    else if (request.Format == ArchiveFormat.SevenZip)
                        WriteSevenZip(output, items, stop);
                    else
                        WriteTar(output, items, stop);
                }
                File.Move(staging, target, overwrite: false);
                return Report(new ArchiveWrite.Written());
            }
            catch (OperationCanceledException)
            {
                TryDelete(staging);
                return Report(new ArchiveWrite.Stopped());
            }
            catch (SourceReadException failed)
            {
                TryDelete(staging);
                return Report(new ArchiveWrite.Failed(failed.Path, failed.HResult));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SharpCompressException)
            {
                TryDelete(staging);
                return Report(Path.Exists(target) ? new ArchiveWrite.NameInUse() : new ArchiveWrite.Failed(target, error.HResult));
            }
        }

        private ArchiveCreateReport Report(ArchiveWrite result) => new(_files, _bytes, _skipped.ToImmutable(), result);

        private void WriteZip(Stream output, List<SelectionWalk.Item> items, CancellationToken stop)
        {
            using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var item in items)
            {
                stop.ThrowIfCancellationRequested();
                var name = item.Relative.Replace('\\', '/');
                if (item.IsDirectory)
                {
                    zip.CreateEntry(name + "/").LastWriteTime = ZipTime(Directory.GetLastWriteTime(item.Path));
                    continue;
                }
                Read(item, stop, source =>
                {
                    var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                    entry.LastWriteTime = ZipTime(File.GetLastWriteTime(item.Path));
                    using var data = entry.Open();
                    source.CopyTo(data, BufferSize);
                });
            }
        }

        /// <summary>Writes non-solid 7z with LZMA2, which SharpCompress 0.50 supports.</summary>
        private void WriteSevenZip(Stream output, List<SelectionWalk.Item> items, CancellationToken stop)
        {
            using var writer = WriterFactory.OpenWriter(output, ArchiveType.SevenZip,
                new SevenZipWriterOptions(CompressionType.LZMA2) { LeaveStreamOpen = true });
            foreach (var item in items)
            {
                stop.ThrowIfCancellationRequested();
                var name = item.Relative.Replace('\\', '/');
                if (item.IsDirectory)
                {
                    writer.WriteDirectory(name, Directory.GetLastWriteTime(item.Path));
                    continue;
                }
                Read(item, stop, source => writer.Write(name, source, File.GetLastWriteTime(item.Path)));
            }
        }

        // A ZIP stores local times from 1980 on; an earlier time gets the format's first one.
        private static DateTimeOffset ZipTime(DateTime time) => time.Year < 1980 ? new DateTime(1980, 1, 1) : time;

        private void WriteTar(Stream output, List<SelectionWalk.Item> items, CancellationToken stop)
        {
            using var gzip = request.Format == ArchiveFormat.TarGzip ? new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true) : null;
            using var writer = new TarWriter(gzip ?? output, TarEntryFormat.Pax, leaveOpen: true);
            foreach (var item in items)
            {
                stop.ThrowIfCancellationRequested();
                var name = item.Relative.Replace('\\', '/');
                if (item.IsDirectory)
                {
                    writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, name + "/")
                    {
                        ModificationTime = Directory.GetLastWriteTimeUtc(item.Path)
                    });
                    continue;
                }
                Read(item, stop, source => writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = source, ModificationTime = File.GetLastWriteTimeUtc(item.Path)
                }));
            }
        }

        /// <summary>Opens one source inside the turn, refusing other writers so it cannot change while it is read.</summary>
        /// <remarks>A source that cannot be opened is skipped. A failure after its entry started fails the archive, because
        /// neither format can take back a partly written entry.</remarks>
        private void Read(SelectionWalk.Item item, CancellationToken stop, Action<Stream> write)
        {
            if (!work.Queue.EnterWorkAsync(work.Turn, stop).AsTask().GetAwaiter().GetResult())
                throw new OperationCanceledException(stop);
            try
            {
                FileStream file;
                try
                {
                    file = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    _skipped.Add(new(item.Path, error.HResult));
                    return;
                }
                using (file)
                    write(new SourceStream(file, item.Path, count =>
                    {
                        _bytes += count;
                        publish(0, count);
                    }, stop));
                _files++;
                publish(1, 0);
            }
            finally
            {
                work.Queue.LeaveWork(work.Turn);
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A temporary name that cannot be removed holds no part of any target.
            }
        }
    }

    private sealed class SourceReadException : Exception
    {
        internal SourceReadException(string path, int hresult)
        {
            Path = path;
            HResult = hresult;
        }

        internal string Path { get; }
    }

    /// <summary>A source file that reports each read and observes Stop between reads.</summary>
    private sealed class SourceStream(FileStream file, string path, Action<int> read, CancellationToken stop) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => file.Length;
        public override long Position { get => file.Position; set => file.Position = value; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            stop.ThrowIfCancellationRequested();
            int count;
            try
            {
                count = file.Read(buffer);
            }
            catch (IOException error)
            {
                throw new SourceReadException(path, error.HResult);
            }
            read(count);
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin) => file.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
