using System.Collections.Immutable;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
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

/// <summary>A source left out of the archive.</summary>
/// <param name="HResult">Why it could not be opened, such as a file another program writes; null for a link to a folder,
/// which is not followed.</param>
public readonly record struct ArchiveSkip(string Path, int? HResult);

/// <param name="Target">The archive's path, as the request named it.</param>
public sealed record ArchiveCreateReport(string Target, int Files, long Bytes, ImmutableArray<ArchiveSkip> Skipped, ArchiveWrite Result);

/// <summary>Creates archives and copies entries out of them, each as one turn in the Transfers lane.</summary>
/// <param name="closing">Cancelled when the engine closes, so a copy out stopped by Exit keeps its recovery record.</param>
internal sealed class ArchiveOperation(OperationQueue queue, OperationRecovery? recovery = null, CancellationToken closing = default)
{
    /// <summary>Writes each requested archive in turn, in one turn on the devices of every source folder.</summary>
    internal Operation<ArchiveProgress, ImmutableArray<ArchiveCreateReport>> Create(ImmutableArray<ArchiveCreation> requests,
        CancellationToken token, CancellationToken laneToken)
    {
        if (requests.IsDefaultOrEmpty)
            throw new ArgumentException("Pack needs at least one archive to write.", nameof(requests));
        if (requests.Any(static request => request.Format == ArchiveFormat.Rar))
            throw new ArgumentException("RAR archives can be read, not created.", nameof(requests));
        return new((operation, stop) => RunAsync(requests, operation, stop), token, laneToken);
    }

    /// <summary>Tests the opened archive: reads every file it holds and checks what the format can check. It writes nothing.</summary>
    internal Operation<ArchiveProgress, ArchiveTestReport> Test(OpenedArchive archive, CancellationToken token,
        CancellationToken laneToken)
    {
        ArgumentNullException.ThrowIfNull(archive);
        var kept = archive.Keep();
        return new(async (operation, stop) =>
        {
            using (kept)
                return await TestAsync(archive, operation, stop).ConfigureAwait(false);
        }, token, laneToken);
    }

    /// <summary>Copies out of each selected archive in turn, in one turn on the devices of every archive and destination.
    /// An archive that cannot be opened or read is reported, and the others still run.</summary>
    internal ExtractRun Extract(ImmutableArray<ExtractSelection> selections, CancellationToken token, CancellationToken laneToken)
    {
        if (selections.IsDefaultOrEmpty)
            throw new ArgumentException("A copy out needs at least one archive.", nameof(selections));
        if (selections.Any(static selection => selection.Names.IsDefaultOrEmpty))
            throw new ArgumentException("A copy out needs at least one selected name.", nameof(selections));
        var answers = new TransferAnswers();
        var kept = selections.Select(static selection => selection.Archive.Keep()).ToArray();
        return new ExtractRun(answers, (operation, stop) => ExtractAsync(selections, kept, answers, operation, stop), token, laneToken);
    }

    /// <summary>Claims the saved copy out and runs it again from the start of the archive.</summary>
    /// <param name="password">The archive's password; the record never holds it.</param>
    internal ExtractRun Continue(OperationRecovery recovery, InterruptedOperation interrupted, string? password,
        CancellationToken token, CancellationToken laneToken)
    {
        var answers = new TransferAnswers();
        return new ExtractRun(answers, (operation, stop) => ContinueAsync(recovery, interrupted, password, answers, operation, stop),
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

    /// <summary>Admits the work on the devices of the source folders. A folder that cannot be opened fails only its archives.</summary>
    private async Task<ImmutableArray<ArchiveCreateReport>> RunAsync(ImmutableArray<ArchiveCreation> requests,
        Operation<ArchiveProgress, ImmutableArray<ArchiveCreateReport>> operation, CancellationToken token)
    {
        var reports = new ArchiveCreateReport?[requests.Length];
        if (token.IsCancellationRequested)
            return Reports();
        var devices = new List<DeviceId>();
        var files = new UsedFiles();
        var folders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < requests.Length; index++)
        {
            var folder = requests[index].Folder.Path;
            if (!folders.TryGetValue(folder, out var error))
            {
                if (ReadDevices(folder, names: null, files, out error) is { } read)
                    devices.AddRange(read);
                folders.Add(folder, error);
            }
            if (error != 0)
                reports[index] = new(requests[index].Target, 0, 0, [], new ArchiveWrite.Failed(folder, error));
        }
        if (devices.Count == 0)
            return Reports();
        foreach (var target in requests.Select(static request => request.Target))
        {
            if (Path.GetDirectoryName(target) is { } parent && EntryHandle.OpenParent(parent) is EntryOpen.Opened { Entry: var folder })
            {
                using (folder)
                    files.Change(UsedFiles.PathOf(folder, parent), [Path.GetFileName(target)]);
            }
        }

        var id = queue.Enqueue(OperationLane.Transfers, devices, operation.Id, files);
        return await queue.RunAsync(id, (work, stop) =>
        {
            var publish = Publisher(operation);
            for (var index = 0; index < requests.Length; index++)
            {
                if (reports[index] is null && !stop.IsCancellationRequested)
                    reports[index] = new Writer(requests[index], work, publish).Run(stop);
            }
            return Task.FromResult(Reports());
        }, token).ConfigureAwait(false);

        // An archive that Stop reached before its start was not written.
        ImmutableArray<ArchiveCreateReport> Reports() =>
            [.. reports.Select((report, index) => report ?? new(requests[index].Target, 0, 0, [], new ArchiveWrite.Stopped()))];
    }

    /// <summary>Admits the Test on the devices of the archive's folder.</summary>
    private async Task<ArchiveTestReport> TestAsync(OpenedArchive archive, Operation<ArchiveProgress, ArchiveTestReport> operation,
        CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return new(0, 0, 0, [], Stopped: true, Failure: null);
        var files = new UsedFiles();
        var devices = ReadDevices(Path.GetDirectoryName(archive.FilePath) ?? archive.FilePath, [Path.GetFileName(archive.FilePath)], files,
            out var error);
        if (devices is null)
            return new(0, 0, 0, [], Stopped: false, Marshal.GetExceptionForHR(error));

        var id = queue.Enqueue(OperationLane.Transfers, devices, operation.Id, files);
        return await queue.RunAsync(id, (work, stop) => Task.FromResult(Test(archive, work, Publisher(operation), stop)), token)
            .ConfigureAwait(false);

        static ArchiveTestReport Test(OpenedArchive archive, OperationWork work, Action<int, long> publish, CancellationToken stop)
        {
            try
            {
                return archive.Test(work, publish, stop);
            }
            catch (Exception failed) when (failed is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return new(0, 0, 0, [], Stopped: false, failed);
            }
        }
    }

    /// <remarks>Each archive gets its own recovery record, written before its first change and finished when it ends, so
    /// the record format holds one archive. Exit keeps the record of the archive in progress; the archives after it have
    /// none, as they have changed nothing.</remarks>
    /// <param name="kept">Keeps each archive's copy until the run ends.</param>
    private async Task<ImmutableArray<ExtractedArchive>> ExtractAsync(ImmutableArray<ExtractSelection> selections, IDisposable[] kept,
        TransferAnswers answers, Operation<ExtractProgress, ImmutableArray<ExtractedArchive>> operation, CancellationToken token)
    {
        var reports = new ExtractReport?[selections.Length];
        var parts = new List<Part>(selections.Length);
        var records = 0;
        try
        {
            for (var index = 0; index < selections.Length && !token.IsCancellationRequested; index++)
            {
                var selection = selections[index];
                var places = Places.Open(selection.Archive.FilePath, selection.Destination, out var failure);
                if (places is null)
                {
                    reports[index] = new([], Stopped: false, failure);
                    continue;
                }
                if (recovery is not null && CheckLocation(recovery, places.Destination, selection.Destination) is { } overlap)
                {
                    places.Dispose();
                    reports[index] = new([], Stopped: false, Failure: null) { RecoveryFailure = overlap };
                    continue;
                }
                // The record names the archive where the person sees it. An archive inside another names no file on disk, so
                // its Continue reports that the archive cannot be opened, and Dismiss still removes what the run left.
                var job = new OperationRecovery.Saved.Extract(new(selection.Archive.Path, places.ArchiveIdentity),
                    places.ArchiveVolume.Id, new(selection.Destination, places.DestinationIdentity), places.DestinationVolume.Id,
                    selection.Folder.Trim('\\'), selection.Names, selection.Policy) { Mask = selection.Mask };
                var record = recovery?.PrepareExtract(job, closing);
                record?.ObserveRecord(PublishRecord);
                parts.Add(new(index, job, places, record, _ => new ArchiveOpening.Opened(selection.Archive)));
            }
            if (parts.Count != 0)
            {
                var finished = await RunAsync(parts, continues: false, answers, operation, token).ConfigureAwait(false);
                for (var index = 0; index < parts.Count; index++)
                    reports[parts[index].Index] = finished[index];
            }
        }
        finally
        {
            foreach (var part in parts)
            {
                part.Places.Dispose();
                part.Record?.Dispose();
            }
            foreach (var hold in kept)
                hold.Dispose();
        }
        // An archive that Stop reached before its start wrote nothing.
        return [.. selections.Select((selection, index) => new ExtractedArchive(selection.Archive.Path, selection.Destination,
            reports[index] ?? new([], Stopped: true, Failure: null)))];

        // The operation has a record while any of its archives has one.
        void PublishRecord(bool exists)
        {
            records += exists ? 1 : -1;
            operation.SetRecoveryRecord(records > 0);
        }
    }

    private async Task<ImmutableArray<ExtractedArchive>> ContinueAsync(OperationRecovery recovery, InterruptedOperation interrupted,
        string? password, TransferAnswers answers, Operation<ExtractProgress, ImmutableArray<ExtractedArchive>> operation,
        CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return Report(new([], Stopped: true, Failure: null));
        if (recovery.Claim(interrupted.Id, FileOperationKind.Extract, closing, out var claimed) is { } unreadable)
            return Report(new([], Stopped: false, Failure: null) { RecoveryFailure = unreadable });
        using var record = claimed!;
        record.ObserveRecord(operation.SetRecoveryRecord);
        var job = (OperationRecovery.Saved.Extract)record.Intent;
        using var places = Places.Open(job.Source.Path, job.Destination.Path, out var failure);
        if (places is null)
            return Report(new([], Stopped: false, failure));
        if (places.ArchiveIdentity != job.Source.Identity || places.DestinationIdentity != job.Destination.Identity)
            return Report(new([], Stopped: false,
                new IOException("The archive or the destination is no longer the one that the copy out used.")));

        ArchiveExtraction.RemoveTemporary(job.Destination.Path, job.Names, record.Id);
        // The catalog is read again inside the turn, which costs one more pass over the archive.
        var part = new Part(0, job, places, record, stop => Archives.Open(job.Source.Path, password, stop));
        return Report((await RunAsync([part], continues: true, answers, operation, token).ConfigureAwait(false))[0]);

        // The list of interrupted operations names the record's archive and destination.
        ImmutableArray<ExtractedArchive> Report(ExtractReport report) =>
            [new(interrupted.Source, interrupted.Destination ?? string.Empty, report)];
    }

    /// <summary>Copies out of each part's archive in turn, in one turn in the Transfers lane on the devices of every
    /// archive and destination. Each part's record is finished as soon as its archive ends.</summary>
    /// <returns>The report of each part, in the order of <paramref name="parts"/>.</returns>
    private async Task<ExtractReport[]> RunAsync(IReadOnlyList<Part> parts, bool continues, TransferAnswers answers,
        Operation<ExtractProgress, ImmutableArray<ExtractedArchive>> operation, CancellationToken token)
    {
        var files = new UsedFiles();
        foreach (var (_, job, places, _, _) in parts)
        {
            files.Read(places.ArchiveFolder, [Path.GetFileName(job.Source.Path)]);
            files.Change(UsedFiles.PathOf(places.Destination, job.Destination.Path));
        }
        var id = queue.Enqueue(OperationLane.Transfers,
            parts.SelectMany(static part => part.Places.ArchiveVolume.Devices.Concat(part.Places.DestinationVolume.Devices)),
            operation.Id, files);
        try
        {
            return await queue.RunAsync(id, async (work, stop) =>
            {
                var reports = new ExtractReport[parts.Count];
                for (var index = 0; index < parts.Count; index++)
                {
                    var part = parts[index];
                    var report = stop.IsCancellationRequested ? new ExtractReport([], Stopped: true, Failure: null)
                        : await CopyOutAsync(part, continues, answers, operation, work, stop).ConfigureAwait(false);
                    reports[index] = part.Record?.Finish(report) ?? report;
                }
                return reports;
            }, token).ConfigureAwait(false);
        }
        finally
        {
            answers.Close(operation);
        }
    }

    /// <summary>Copies out of one archive and applies the answers to its questions before the next archive starts.</summary>
    private static async Task<ExtractReport> CopyOutAsync(Part part, bool continues, TransferAnswers answers,
        Operation<ExtractProgress, ImmutableArray<ExtractedArchive>> operation, OperationWork work, CancellationToken stop)
    {
        var job = part.Job;
        using var extraction = new ArchiveExtraction(part.Places.Destination, job.Policy, work,
            (files, bytes) => operation.Update((files, bytes),
                static (progress, change) => progress with { Files = progress.Files + change.files, Bytes = progress.Bytes + change.bytes }),
            (relative, attributes) => answers.Ask(operation, new TransferItem.Conflict(SourceOf(relative),
                Path.Join(job.Destination.Path, relative), TransferConflict.Replacement), canReplace: true, attributes),
            part.Record, continues) { Mask = job.Mask };
        try
        {
            var opening = part.Open(stop);
            if (opening is not ArchiveOpening.Opened { Archive: var archive })
            {
                extraction.Failure = OpeningFailure(opening);
                return extraction.Report();
            }
            archive.Pass(extraction, job.Folder, job.Names, stop);
            if (!extraction.Stopped && extraction.RecoveryFailure is null)
                await ApplyAnswersAsync(extraction, answers, work, placed => operation.Update(SourceOf(placed),
                    static (progress, handled) => progress with { HandledEntries = progress.Handled.Add(handled) }), stop).ConfigureAwait(false);
        }
        // Stop, or a work period the queue refused because the turn is ending.
        catch (OperationCanceledException)
        {
            extraction.Stopped = true;
        }
        // A damaged archive ends only its own part, so the archives after it still run.
        catch (Exception failed) when (failed is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            extraction.Failure = failed;
        }
        // Disposing the extraction removes the files of unanswered questions.
        return extraction.Report();

        string SourceOf(string relative) => Path.Join(job.Source.Path, job.Folder, relative);
    }

    /// <summary>One archive of a copy out and the places it holds until the run ends.</summary>
    /// <param name="Index">The archive's place in the request.</param>
    /// <param name="Open">Gives the opened archive inside the turn.</param>
    private sealed record Part(int Index, OperationRecovery.Saved.Extract Job, Places Places, OperationRecovery.Lease? Record,
        Func<CancellationToken, ArchiveOpening> Open);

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
        /// <summary>The archive's folder, as <see cref="UsedFiles.PathOf"/> names it.</summary>
        internal required string ArchiveFolder { get; init; }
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
            string archiveFolder;
            using (folder)
            {
                archiveFolder = UsedFiles.PathOf(folder, Path.GetDirectoryName(archive) ?? archive);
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
            return new(held, archiveIdentity, archiveVolume, destinationIdentity, destinationVolume) { ArchiveFolder = archiveFolder };
        }
    }

    /// <summary>Waits for each question's answer with the turn set aside, then applies it inside a work period.</summary>
    /// <param name="handled">Takes the path of each file that was placed or left out as the answer said.</param>
    private static async Task ApplyAnswersAsync(ArchiveExtraction extraction, TransferAnswers answers, OperationWork work,
        Action<string> handled, CancellationToken stop)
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
                if (extraction.Apply(answer) is { } relative)
                    handled(relative);
            }
            finally
            {
                work.Queue.LeaveWork(work.Turn);
            }
        }
    }

    /// <summary>Notes in <paramref name="files"/> that the operation reads <paramref name="names"/> in the folder.</summary>
    /// <returns>The devices that hold <paramref name="folder"/>; null with the HRESULT when it cannot be opened.</returns>
    private static IEnumerable<DeviceId>? ReadDevices(string folder, IEnumerable<string>? names, UsedFiles files, out int error)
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
        {
            files.Read(UsedFiles.PathOf(handle, folder), names);
            return volume.Devices;
        }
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
                    (folder, error) => _skipped.Add(new(folder, error.HResult)), link => _skipped.Add(new(link, null)), stop);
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

        private ArchiveCreateReport Report(ArchiveWrite result) => new(request.Target, _files, _bytes, _skipped.ToImmutable(), result);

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
