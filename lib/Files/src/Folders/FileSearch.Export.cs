using System.Diagnostics;
using Syno.Index;

namespace Syno.Files;

public sealed record SearchExport(string Destination, SearchExportFormat Format, IReadOnlyList<SearchExportColumn> Columns,
    SearchSort Order = default, bool Overwrite = false);

public abstract record SearchExportOutcome
{
    public sealed record Indexed(ulong Rows, SearchCoverage Coverage, SearchFallback? Fallback = null) : SearchExportOutcome;
    public sealed record Filesystem(ulong Rows, FolderReadFailure? FirstFailure, ulong UnfollowedLinks,
        SearchFields IndexOnlyColumns, IndexFailure? IndexFailure, SearchCoverage? IndexCoverage) : SearchExportOutcome;
    public sealed record SearchFailed(IndexFailure Index, SearchFallback? Fallback) : SearchExportOutcome;
    public sealed record WriteFailed(Exception Error) : SearchExportOutcome;
    public sealed record Cancelled : SearchExportOutcome;

    public FolderReadFailure? CleanupFailure { get; init; }
}

public sealed partial class FileSearch
{
    public Task<SearchExportOutcome> ExportAsync(SearchQuery query, SearchExport export, IProgress<ulong>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(export);
        ArgumentNullException.ThrowIfNull(export.Columns);
        if (!Path.IsPathFullyQualified(export.Destination))
            throw new ArgumentException("An export requires an absolute destination.", nameof(export));
        var captured = export with { Columns = export.Columns.ToArray() };
        return Task.Run(() => WriteExportAsync(query, captured, progress, cancellationToken));
    }

    private async Task<SearchExportOutcome> WriteExportAsync(SearchQuery query, SearchExport export, IProgress<ulong>? progress,
        CancellationToken token)
    {
        string? staging = null;
        FolderReadFailure? cleanup = null;
        SearchExportOutcome outcome;
        try
        {
            token.ThrowIfCancellationRequested();
            var destination = Path.GetFullPath(export.Destination);
            if (!export.Overwrite && Path.Exists(destination))
                return new SearchExportOutcome.WriteFailed(new IOException("The export destination already exists."));
            var directory = Path.GetDirectoryName(destination) ??
                throw new ArgumentException("The export destination must be a file.", nameof(export));
            var stagingName = "." + Path.GetRandomFileName() + ".tmp";
            var path = Path.Join(directory, stagingName);
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536,
                FileOptions.SequentialScan))
            {
                staging = path;
                using var writer = new SearchExportWriter(output, export.Format, export.Columns);
                outcome = await ExportRowsAsync(query, export.Order, writer, stagingName, progress, token).ConfigureAwait(false);
            }
            if (outcome is SearchExportOutcome.Indexed or SearchExportOutcome.Filesystem)
            {
                token.ThrowIfCancellationRequested();
                File.Move(path, destination, export.Overwrite);
                staging = null;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            outcome = new SearchExportOutcome.Cancelled();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExportWriteException)
        {
            outcome = new SearchExportOutcome.WriteFailed(error is ExportWriteException write ? write.Error : error);
        }

        finally
        {
            if (staging is not null)
            {
                try { File.Delete(staging); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    cleanup = new(staging, error);
                }
            }
        }
        return cleanup is null ? outcome : outcome with { CleanupFailure = cleanup };
    }

    private async Task<SearchExportOutcome> ExportRowsAsync(SearchQuery query, SearchSort order, SearchExportWriter writer,
        string stagingName, IProgress<ulong>? progress, CancellationToken token)
    {
        ulong written = 0;
        var reported = Stopwatch.GetTimestamp();
        DiskOpening? disk = null;
        IndexFailure? indexFailure = null;
        SearchCoverage? indexCoverage = null;
        var first = true;
        var scopedCoverage = true;
        try
        {
            if (_index is { } index)
            {
                var result = await index.StreamSearchAsync(query, order, writer.Fields, ConsumeAsync, IndexTimeout, token)
                    .ConfigureAwait(false);
                if (result is IndexOutcome<SearchStream>.Available { Value: { Ended: true } stream })
                {
                    var coverage = scopedCoverage ? stream.Coverage : stream.Coverage with { HasIncompleteCoverage = true };
                    return new SearchExportOutcome.Indexed(written, coverage, (disk as DiskOpening.Blocked)?.Reason);
                }
                indexFailure = (result as IndexOutcome<SearchStream>.Failed)?.Failure;
                if (result is IndexOutcome<SearchStream>.Available partial)
                    indexCoverage = scopedCoverage ? partial.Value.Coverage : partial.Value.Coverage with { HasIncompleteCoverage = true };
                if (indexFailure is not null && written != 0)
                    return new SearchExportOutcome.SearchFailed(indexFailure, Fallback: null);
            }
            else
                indexFailure = new(IndexFailureKind.Unavailable, "The index is unavailable.");

            disk ??= await OpenFilesystemAsync(query, (int)SearchRange.Limit, writer.Fields, token).ConfigureAwait(false);
            if (disk is DiskOpening.Blocked blocked)
                return new SearchExportOutcome.SearchFailed(indexFailure ??
                    new(IndexFailureKind.Refused, "The index could not cover the selected scope."), blocked.Reason);

            var local = (DiskOpening.Ready)disk;
            var page = local.Page;
            while (true)
            {
                Write(page.Rows, token);
                if (!page.HasMore)
                    return new SearchExportOutcome.Filesystem(written, page.FirstFailure, page.UnfollowedLinks,
                        local.Search.UnavailableFields, indexFailure, indexCoverage);
                page = await local.Search.ReadNextAsync(token).ConfigureAwait(false);
            }
        }
        finally
        {
            if (disk is DiskOpening.Ready ready)
                await ready.Search.DisposeAsync().ConfigureAwait(false);
        }

        async ValueTask<bool> ConsumeAsync(SearchChunk chunk, CancellationToken cancellationToken)
        {
            if (first)
            {
                first = false;
                if (query.Scope is { } scope)
                {
                    scopedCoverage = chunk.Coverage.IsUsable && await _index!.CheckCoverageAsync(scope, !query.DirectChildren,
                        CoverageTimeout, cancellationToken).ConfigureAwait(false) is IndexOutcome<bool>.Available { Value: true };
                    if (!scopedCoverage)
                    {
                        disk = await OpenFilesystemAsync(query, (int)SearchRange.Limit, writer.Fields, cancellationToken)
                            .ConfigureAwait(false);
                        if (disk is DiskOpening.Ready)
                            return false;
                    }
                }
            }
            Write(chunk.Rows, cancellationToken);
            return true;
        }

        void Write(IReadOnlyList<SearchRow> rows, CancellationToken cancellationToken)
        {
            try
            {
                foreach (var row in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (row.Path is not { } path || Path.GetFileName(path.AsSpan()).Equals(stagingName, StringComparison.Ordinal))
                        continue;
                    writer.Write(row);
                    written++;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new ExportWriteException(error);
            }
            if (progress is not null && Stopwatch.GetElapsedTime(reported) >= TimeSpan.FromMilliseconds(500))
            {
                progress.Report(written);
                reported = Stopwatch.GetTimestamp();
            }
        }
    }

    private sealed class ExportWriteException(Exception error) : Exception(error.Message, error)
    {
        internal Exception Error { get; } = error;
    }
}
