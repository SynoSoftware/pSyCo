using System.Buffers.Binary;
using System.Collections.Immutable;

namespace Syno.Files;

/// <summary>What a Test of one archive read and which entries are damaged.</summary>
/// <param name="Files">Files read to their end, damaged ones included.</param>
/// <param name="Unchecked">Files read to their end that no checksum covers, because the archive stores none, as TAR does.
/// A damage in them shows only when it breaks the reading.</param>
/// <param name="Problems">Each file that is <see cref="ExtractOutcome.Damaged"/> or <see cref="ExtractOutcome.ReadFailed"/>,
/// by its path in the archive.</param>
/// <param name="Failure">Why reading ended before the archive's end. The entries before it were tested.</param>
public sealed record ArchiveTestReport(int Files, long Bytes, int Unchecked, ImmutableArray<ExtractItem> Problems, bool Stopped,
    Exception? Failure);

/// <summary>Reads every file of an archive once, as an extraction that writes nothing, and checks each file's data against
/// the CRC that the archive stores.</summary>
/// <remarks>SharpCompress checks RAR CRCs itself and reports a mismatch as a read failure. TAR stores no checksum; a TGZ's
/// gzip checksum covers the whole stream, so a damage there ends the reading.</remarks>
internal static class ArchiveTest
{
    private const int BufferSize = 1 << 20;

    /// <param name="work">The scheduled turn; each file is read inside a work period of it.</param>
    /// <param name="progress">Receives (1, 0) after each file and (0, bytes) after each block.</param>
    internal static ArchiveTestReport Run(Stream archive, IArchiveFormat format, string? password, OperationWork? work,
        Action<int, long> progress, CancellationToken stop)
    {
        var problems = ImmutableArray.CreateBuilder<ExtractItem>();
        var buffer = new byte[BufferSize];
        int files = 0, uncovered = 0;
        long bytes = 0;
        ArchiveRead read;
        try
        {
            read = format.Read(archive, password, withData: true, (entry, data) =>
            {
                if (entry.Kind != StoredKind.File || data is null)
                    return;
                if (work is { } active && !active.Queue.EnterWorkAsync(active.Turn, stop).AsTask().GetAwaiter().GetResult())
                    throw new OperationCanceledException(stop);
                try
                {
                    var outcome = Check(entry, data, buffer, count =>
                    {
                        bytes += count;
                        progress(0, count);
                    }, stop);
                    files++;
                    progress(1, 0);
                    if (outcome is not null)
                        problems.Add(new(ArchiveCatalog.MapPath(entry.Path, out _), outcome));
                    else if (format.Format == ArchiveFormat.Tar)
                        uncovered++;
                }
                finally
                {
                    work?.Queue.LeaveWork(work.Value.Turn);
                }
            }, stop);
        }
        // Stop, or a work period the queue refused because the turn is ending.
        catch (OperationCanceledException)
        {
            return new(files, bytes, uncovered, problems.ToImmutable(), Stopped: true, Failure: null);
        }
        var failure = read switch
        {
            ArchiveRead.Incomplete incomplete => incomplete.Error,
            ArchiveRead.NeedsPassword or ArchiveRead.WrongPassword =>
                new UnauthorizedAccessException("The archive's password is missing or wrong."),
            _ => null
        };
        return new(files, bytes, uncovered, problems.ToImmutable(), Stopped: false, failure);
    }

    /// <returns>Null when the data reads to its end and matches its stored CRC.</returns>
    private static ExtractOutcome? Check(StoredEntry entry, Func<Stream> data, byte[] buffer, Action<int> read,
        CancellationToken stop)
    {
        using var crc = entry.Crc is null ? null : new Crc32Hasher();
        try
        {
            var source = data();
            int count;
            while ((count = source.Read(buffer)) > 0)
            {
                stop.ThrowIfCancellationRequested();
                crc?.Append(buffer.AsSpan(0, count));
                read(count);
            }
        }
        catch (Exception error) when (SharpCompressFormat.IsDamage(error))
        {
            return new ExtractOutcome.ReadFailed(error);
        }
        return crc is not null && BinaryPrimitives.ReadUInt32BigEndian(crc.Finish()) != entry.Crc
            ? new ExtractOutcome.Damaged() : null;
    }
}
