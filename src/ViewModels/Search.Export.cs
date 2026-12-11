using Syno.Files;
using Syno.Index;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>Export of the whole answer, every match and not only the listed rows, to a file.</summary>
public sealed partial class Search
{
    private ReadCancellation? _export;
    private ExportReport? _exportReport;

    /// <summary>The running export's progress, or the last export's result.</summary>
    public string ExportStatus => _exportReport switch
    {
        null => string.Empty,
        { Outcome: { } outcome, Name: var name } => Describe(outcome, name),
        { Rows: { } rows, Name: var name } => Strings.Format("export", "exporting_rows", name, rows),
        { Name: var name } => Strings.Format("export", "exporting", name)
    };

    public bool IsExportError => _exportReport?.Outcome is SearchExportOutcome.SearchFailed or SearchExportOutcome.WriteFailed
        or { CleanupFailure: not null };

    public bool IsExporting => _export is not null;

    public bool CanExport => _export is null && State == SearchState.Found;

    /// <summary>Writes every match of the shown search, in the shown order, to
    /// <paramref name="destination"/>, which the person already agreed to replace.</summary>
    internal async Task ExportAsync(string destination, SearchExportFormat format, IReadOnlyList<SearchExportColumn> columns)
    {
        if (_isClosed || !CanExport)
            return;
        var query = _answer!.Query;
        var name = Path.GetFileName(destination);
        await using var export = new ReadCancellation();
        _export = export;
        SetExportReport(null);
        RaiseExporting();
        var progress = new Progress<ulong>(rows =>
        {
            if (_export == export)
                SetExportReport(new ExportReport(name, rows, null));
        });
        _ = Work.ObserveAsync(ShowExportingAsync(export, name));

        SearchExportOutcome outcome;
        try
        {
            outcome = await _source.ExportAsync(query, new SearchExport(destination, format, columns, _order, Overwrite: true),
                progress, export.Token);
        }
        finally
        {
            if (_export == export)
                _export = null;
            RaiseExporting();
        }
        if (!_isClosed)
            SetExportReport(new ExportReport(name, null, outcome));
    }

    /// <summary>Stops the running export; the engine deletes its partial file.</summary>
    internal void CancelExport() => _export?.Cancel();

    // A short export shows only its result, so "Exporting…" does not flash.
    private async Task ShowExportingAsync(ReadCancellation export, string name)
    {
        try
        {
            await Task.Delay(QuietDelay, export.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_export == export && _exportReport is null)
            SetExportReport(new ExportReport(name, null, null));
    }

    private void SetExportReport(ExportReport? report)
    {
        if (_exportReport == report)
            return;
        _exportReport = report;
        Raise(nameof(ExportStatus));
        Raise(nameof(IsExportError));
    }

    private void RaiseExporting()
    {
        Raise(nameof(IsExporting));
        Raise(nameof(CanExport));
    }

    private static string Describe(SearchExportOutcome outcome, string name)
    {
        var result = outcome switch
        {
            SearchExportOutcome.Indexed done => Joined(Exported(done.Rows, name), Describe(done.Coverage)),
            SearchExportOutcome.Filesystem done => Joined(Exported(done.Rows, name),
                done.FirstFailure is { } failure ? Strings.Format("export", "read_failed", failure.Folder) : string.Empty,
                done.IndexOnlyColumns != SearchFields.None ? Strings.Get("export", "index_only_columns") : string.Empty),
            SearchExportOutcome.SearchFailed failed => Strings.Format("export", "search_failed", Describe(failed.Index)),
            SearchExportOutcome.WriteFailed failed => Strings.Format("export", "write_failed", name, failed.Error.Message),
            _ => Strings.Get("export", "cancelled")
        };
        return outcome.CleanupFailure is { } cleanup
            ? Joined(result, Strings.Format("export", "cleanup_failed", Path.GetFileName(cleanup.Folder)))
            : result;
    }

    private static string Exported(ulong rows, string name) => Strings.FormatCount("export", "exported", (long)rows, name);

    private static string Joined(params string[] parts) => string.Join(" · ", parts.Where(part => part.Length > 0));

    /// <summary>The export the status line tells of: its file's name, then the rows written so far, or how it ended.</summary>
    private sealed record ExportReport(string Name, ulong? Rows, SearchExportOutcome? Outcome);
}
