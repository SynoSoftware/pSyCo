using Syno.Files;
using Syno.Index;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>Export of the whole answer, every match and not only the listed rows, to a file.</summary>
public sealed partial class Search
{
    private ReadCancellation? _export;
    private string _exportStatus = string.Empty;
    private bool _isExportError;

    /// <summary>The running export's progress, or the last export's result.</summary>
    public string ExportStatus => _exportStatus;

    public bool IsExportError => _isExportError;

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
        SetExportStatus(string.Empty, isError: false);
        RaiseExporting();
        var progress = new Progress<ulong>(rows =>
        {
            if (_export == export)
                SetExportStatus($"Exporting to {name}… {rows:N0} rows", isError: false);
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
            SetExportStatus(Describe(outcome, name), outcome is SearchExportOutcome.SearchFailed or SearchExportOutcome.WriteFailed
                || outcome.CleanupFailure is not null);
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
        if (_export == export && _exportStatus.Length == 0)
            SetExportStatus($"Exporting to {name}…", isError: false);
    }

    private void SetExportStatus(string status, bool isError)
    {
        if (_exportStatus == status && _isExportError == isError)
            return;
        _exportStatus = status;
        _isExportError = isError;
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
                done.FirstFailure is { } failure ? $"Couldn't read {failure.Folder}" : string.Empty,
                done.IndexOnlyColumns != SearchFields.None ? "Some columns are empty outside the index" : string.Empty),
            SearchExportOutcome.SearchFailed failed => $"Couldn't export: {Describe(failed.Index)}",
            SearchExportOutcome.WriteFailed failed => $"Couldn't write {name}: {failed.Error.Message}",
            _ => "Export cancelled"
        };
        return outcome.CleanupFailure is { } cleanup
            ? $"{result} · The partial file {Path.GetFileName(cleanup.Folder)} couldn't be deleted"
            : result;
    }

    private static string Exported(ulong rows, string name) =>
        rows == 1 ? $"Exported 1 row to {name}" : $"Exported {rows:N0} rows to {name}";

    private static string Joined(params string[] parts) => string.Join(" · ", parts.Where(part => part.Length > 0));
}
