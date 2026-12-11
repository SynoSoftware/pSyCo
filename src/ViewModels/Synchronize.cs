using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// What a synchronization of the compared trees changes. A null part is not known: the comparison
/// that gave it does not count it.
/// </summary>
internal readonly record struct SynchronizeTotals(long? CopyFiles, ulong? CopyBytes, long? Conflicts,
    MirrorTally DestinationOnly);

/// <summary>One delivery of a comparison: entries as they are known, then its outcome.</summary>
internal abstract record SynchronizeFound
{
    private SynchronizeFound() { }

    internal sealed record Entries(ImmutableArray<SynchronizeEntry> Items) : SynchronizeFound;

    /// <param name="IsListed">False when the comparison counts entries without listing them.</param>
    internal sealed record Compared(SynchronizeTotals Totals, bool IsListed) : SynchronizeFound;

    internal sealed record Failed(EntryEditOutcome Reason) : SynchronizeFound;
}

/// <summary>The engine's comparison behind <see cref="Synchronize"/>, so its checks run without disks.</summary>
internal interface ISynchronizeSource
{
    /// <summary>Compares the source tree with the destination tree. It yields entries as they are
    /// known, then one <see cref="SynchronizeFound.Compared"/> or <see cref="SynchronizeFound.Failed"/>,
    /// and ends without either when cancelled.</summary>
    IAsyncEnumerable<SynchronizeFound> CompareAsync(string source, string destination, CancellationToken cancellationToken);
}

/// <summary>The roots and the intent that Synchronize hands to File operations.</summary>
internal sealed record SynchronizeRequest(FolderReference Source, string Destination, bool Mirror);

/// <summary>
/// Synchronize folders: two roots, the comparison of their trees, the filters of its list, and the
/// start of the Sync or Mirror. Changes go one way, from the source to the destination. A reply
/// that no longer belongs to the shown roots, or that arrives after the window closed, is dropped.
/// </summary>
public sealed class Synchronize : INotifyPropertyChanged
{
    // goz `core::work::BUSY`: a comparison says "Comparing…" only once it has run this long, so a
    // quick one changes the window once.
    private static readonly TimeSpan BusyDelay = TimeSpan.FromMilliseconds(300);

    private readonly ISynchronizeSource _source;
    private readonly Func<SynchronizeRequest, Task<bool>> _start;
    private readonly FolderReference? _panelSource;
    private readonly List<SynchronizeRow> _all = [];
    private ReadCancellation? _request;
    private (string Source, string Destination)? _comparing;
    private IReadOnlyList<SynchronizeRow> _rows = [];
    private SynchronizeFound? _outcome;
    private bool _stopped;
    private bool _isBusyShown;
    private bool _isStarting;
    private bool _isClosed;
    private string _sourceText;
    private string _destinationText;
    private bool _mirror;
    private bool _showSourceOnly = true;
    private bool _showChanged = true;
    private bool _showSame;
    private bool _showDestinationOnly = true;

    /// <param name="panelSource">The active panel's folder, with its identity when known. Synchronize
    /// passes the identity while the source box still names this folder.</param>
    internal Synchronize(ISynchronizeSource source, Func<SynchronizeRequest, Task<bool>> start,
        FolderReference? panelSource, string destination)
    {
        _source = source;
        _start = start;
        _panelSource = panelSource;
        _sourceText = panelSource?.Path ?? string.Empty;
        _destinationText = destination;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised when File operations accepted the synchronization, so the window closes.</summary>
    internal event Action? Started;

    /// <summary>The entries the filters let through, in the comparison's order.</summary>
    public IReadOnlyList<SynchronizeRow> Rows => _rows;

    /// <summary>Changes when <see cref="Rows"/> is another list: another comparison or another filter.
    /// A <see cref="Rows"/> change without it adds the entries that just arrived.</summary>
    internal long ListVersion { get; private set; }

    internal string SourceText => _sourceText;
    internal string DestinationText => _destinationText;

    internal SynchronizeState State => _request is not null ? SynchronizeState.Comparing : _outcome switch
    {
        SynchronizeFound.Compared => SynchronizeState.Compared,
        SynchronizeFound.Failed => SynchronizeState.Failed,
        _ when _stopped => SynchronizeState.Stopped,
        _ => SynchronizeState.NotCompared
    };

    public bool Mirror
    {
        get => _mirror;
        set
        {
            if (_isClosed || value == _mirror)
                return;
            _mirror = value;
            // The comparison does not depend on Mirror; only the action of the destination's extra entries does.
            foreach (var row in _all)
                row.SetMirror(value);
            Raise(nameof(Mirror));
            Raise(nameof(Summary));
            Raise(nameof(SynchronizeToolTip));
        }
    }

    public bool ShowSourceOnly
    {
        get => _showSourceOnly;
        set => SetFilter(ref _showSourceOnly, value);
    }

    public bool ShowChanged
    {
        get => _showChanged;
        set => SetFilter(ref _showChanged, value);
    }

    public bool ShowSame
    {
        get => _showSame;
        set => SetFilter(ref _showSame, value);
    }

    public bool ShowDestinationOnly
    {
        get => _showDestinationOnly;
        set => SetFilter(ref _showDestinationOnly, value);
    }

    public bool IsComparing => _request is not null;

    public bool CanCompare => !_isClosed && !_isStarting && HasRoots;

    /// <summary>The shown comparison is complete, belongs to the roots in the boxes and has no conflict.</summary>
    public bool CanSynchronize => !_isClosed && !_isStarting && !_isBusyShown && HasRoots &&
        _outcome is SynchronizeFound.Compared { Totals.Conflicts: null or 0 };

    public string Summary => _isBusyShown ? "Comparing…" : _outcome switch
    {
        SynchronizeFound.Compared compared => Describe(compared.Totals),
        // The entries listed before the failure stay, so the reason shows here as well as in the empty list.
        SynchronizeFound.Failed failed => $"Can't compare. {Describe(failed.Reason)}",
        null when _stopped => $"Stopped. {Count(_all.Count, "item")} compared",
        _ => string.Empty
    };

    public string SynchronizeToolTip => _mirror
        ? "Copy new and changed files, then ask before deleting the destination's extra items (Ctrl+Enter)"
        : "Copy new and changed files and keep the destination's extra items (Ctrl+Enter)";

    public string EmptyTitle => State switch
    {
        SynchronizeState.NotCompared => "Not compared",
        SynchronizeState.Comparing => _isBusyShown ? "Comparing…" : string.Empty,
        SynchronizeState.Failed => "Can't compare",
        SynchronizeState.Compared when _outcome is SynchronizeFound.Compared { IsListed: false } => "No item list",
        SynchronizeState.Stopped when _all.Count == 0 => "Stopped",
        _ when _all.Count == 0 => "The folders are the same",
        _ => "Nothing to show"
    };

    public string EmptyDetail => State switch
    {
        SynchronizeState.NotCompared => HasRoots ? "Compare the folders to see their differences." : "Enter both folders.",
        SynchronizeState.Comparing => string.Empty,
        SynchronizeState.Failed => Describe(((SynchronizeFound.Failed)_outcome!).Reason),
        SynchronizeState.Compared when _outcome is SynchronizeFound.Compared { IsListed: false } =>
            "This comparison counts the items without listing them.",
        SynchronizeState.Stopped when _all.Count == 0 => "Compare again to see the differences.",
        _ when _all.Count == 0 => string.Empty,
        _ => "Turn on more of the filters below."
    };

    public bool CanRetry => State == SynchronizeState.Failed;

    private bool HasRoots => !string.IsNullOrWhiteSpace(_sourceText) && !string.IsNullOrWhiteSpace(_destinationText);

    /// <summary>Another root drops the shown comparison, because it belongs to the other folders.</summary>
    internal void SetSource(string text) => SetRoot(ref _sourceText, text);

    internal void SetDestination(string text) => SetRoot(ref _destinationText, text);

    /// <summary>Compares the roots in the boxes. The shown rows, summary and Synchronize stay until the
    /// new rows arrive. A second Compare of the same roots while one runs keeps the running one.</summary>
    internal async Task CompareAsync()
    {
        if (!CanCompare)
            return;
        var roots = (_sourceText.Trim(), _destinationText.Trim());
        if (_request is not null && _comparing == roots)
            return;

        StopComparison();
        await using var request = new ReadCancellation();
        _request = request;
        _comparing = roots;
        var replaced = false;
        RaiseActivity();
        _ = Work.ObserveAsync(ShowBusyAsync(request));
        try
        {
            await foreach (var found in _source.CompareAsync(roots.Item1, roots.Item2, request.Token)
                               .WithCancellation(request.Token))
            {
                if (_request != request)
                    return;
                if (!replaced)
                {
                    replaced = true;
                    Clear();
                }
                if (found is SynchronizeFound.Entries entries)
                    Append(entries.Items);
                else
                    _outcome = found;
            }
            // A comparison that ends without an outcome was stopped by its owner.
            if (_request == request && replaced && _outcome is null)
                _stopped = true;
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            if (_request == request && replaced)
                _stopped = true;
        }
        finally
        {
            if (_request == request)
            {
                _request = null;
                _comparing = null;
                _isBusyShown = false;
                RaiseOutcome();
            }
        }
    }

    /// <summary>Stops the running comparison. The entries it already listed stay.</summary>
    internal void Stop()
    {
        if (_request is not { } running)
            return;
        // The comparison's own catch records the stop once the source ends.
        running.Cancel();
    }

    /// <summary>Starts the Sync or Mirror of the compared roots. Mirror asks before it deletes, in File operations.</summary>
    internal async Task SynchronizeAsync()
    {
        if (!CanSynchronize || _request is not null)
            return;
        var source = _sourceText.Trim();
        var reference = _panelSource is { } panel && StringComparer.OrdinalIgnoreCase.Equals(panel.Path, source)
            ? panel : new FolderReference(source);
        _isStarting = true;
        RaiseActivity();
        bool started;
        try
        {
            started = await _start(new SynchronizeRequest(reference, _destinationText.Trim(), _mirror));
        }
        finally
        {
            _isStarting = false;
            if (!_isClosed)
                RaiseActivity();
        }
        if (started && !_isClosed)
            Started?.Invoke();
    }

    /// <summary>Cancels the comparison and drops every later reply.</summary>
    internal void Close()
    {
        if (_isClosed)
            return;
        _isClosed = true;
        StopComparison();
    }

    private void SetRoot(ref string root, string text)
    {
        if (_isClosed || text == root)
            return;
        root = text;
        StopComparison();
        if (_outcome is not null || _stopped || _all.Count > 0)
            Clear();
        RaiseOutcome();
    }

    private void SetFilter(ref bool filter, bool value, [CallerMemberName] string name = "")
    {
        if (_isClosed || filter == value)
            return;
        filter = value;
        Raise(name);
        // A filter is the person's choice: the list starts again from the top.
        ListVersion++;
        _rows = _all.Where(Shows).ToArray();
        Raise(nameof(Rows));
        RaiseEmpty();
    }

    private void StopComparison()
    {
        var running = _request;
        _request = null;
        _comparing = null;
        _isBusyShown = false;
        running?.Cancel();
    }

    private async Task ShowBusyAsync(ReadCancellation request)
    {
        try
        {
            await Task.Delay(BusyDelay, request.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_request != request)
            return;
        _isBusyShown = true;
        RaiseActivity();
        Raise(nameof(Summary));
    }

    private void Clear()
    {
        _all.Clear();
        _outcome = null;
        _stopped = false;
        ListVersion++;
        _rows = [];
        Raise(nameof(Rows));
    }

    // A batch is bounded by its source, so this pass over it runs inline.
    private void Append(ImmutableArray<SynchronizeEntry> entries)
    {
        var shown = new List<SynchronizeRow>(_rows.Count + entries.Length);
        shown.AddRange(_rows);
        foreach (var entry in entries)
        {
            var row = new SynchronizeRow(entry, _mirror);
            _all.Add(row);
            if (Shows(row))
                shown.Add(row);
        }
        if (shown.Count == _rows.Count)
            return;
        _rows = shown;
        Raise(nameof(Rows));
    }

    private bool Shows(SynchronizeRow row) => row.Entry.Difference switch
    {
        SynchronizeDifference.SourceOnly => _showSourceOnly,
        SynchronizeDifference.Same => _showSame,
        SynchronizeDifference.DestinationOnly => _showDestinationOnly,
        _ => _showChanged
    };

    private string Describe(SynchronizeTotals totals)
    {
        List<string> parts = [];
        if (totals.Conflicts is > 0)
            parts.Add($"{Count(totals.Conflicts.Value, "conflict")} to resolve first");
        parts.Add(totals.CopyFiles switch
        {
            null => "Files to copy: counted when it runs",
            0 => "Nothing to copy",
            { } files => $"Copy {Count(files, "file")} ({ByteSize.Format(totals.CopyBytes ?? 0)})"
        });
        var extra = totals.DestinationOnly;
        List<string> counts = [];
        if (extra.Files != 0)
            counts.Add(Count(extra.Files, "file"));
        if (extra.Folders != 0)
            counts.Add(Count(extra.Folders, "folder"));
        if (counts.Count == 0)
            parts.Add(_mirror ? "Nothing to delete" : "No extra items");
        else
        {
            var what = $"{string.Join(" and ", counts)} ({ByteSize.Format(extra.Bytes)})";
            parts.Add(_mirror ? $"Delete {what}" : $"Keep {what} not in the source");
        }
        return string.Join(" · ", parts);
    }

    private static string Count(long count, string noun) => count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";

    // The comparison checks its roots as a whole, so the reasons here are about the two folders.
    private static string Describe(EntryEditOutcome reason) => reason switch
    {
        EntryEditOutcome.DestinationInsideSource => "One folder is inside the other. Choose two separate folders.",
        EntryEditOutcome.UnresolvedPath { Path: var path } => $"{path} isn't available, or an item in it changed during the comparison.",
        EntryEditOutcome.Interrupted { Path: var path } => $"{path} stopped answering.",
        EntryEditOutcome.Refused { Path: var path } => $"Windows refused access to {path}.",
        EntryEditOutcome.InvalidParent { Parent: var path } => $"{path} isn't available.",
        _ => "The folders can't be compared."
    };

    private void RaiseActivity()
    {
        Raise(nameof(IsComparing));
        Raise(nameof(CanCompare));
        Raise(nameof(CanSynchronize));
        RaiseEmpty();
    }

    private void RaiseOutcome()
    {
        RaiseActivity();
        Raise(nameof(Summary));
    }

    private void RaiseEmpty()
    {
        Raise(nameof(EmptyTitle));
        Raise(nameof(EmptyDetail));
        Raise(nameof(CanRetry));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new(name));
}

/// <summary>
/// The comparison File operations offers today: it reviews the destination's extra entries and
/// counts them, without a list and without the files to copy.
/// </summary>
internal sealed class MirrorReviewSource(Func<string, string, CancellationToken, Task<MirrorReviewOutcome>> review)
    : ISynchronizeSource
{
    public async IAsyncEnumerable<SynchronizeFound> CompareAsync(string source, string destination,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Off the window's thread from here, so releasing the review never holds the window.
        var outcome = await review(source, destination, cancellationToken).ConfigureAwait(false);
        switch (outcome)
        {
            case MirrorReviewOutcome.Available available:
                var tally = available.Tally;
                available.Dispose();
                yield return new SynchronizeFound.Compared(new(CopyFiles: null, CopyBytes: null, Conflicts: null, tally),
                    IsListed: false);
                break;
            case MirrorReviewOutcome.Unavailable unavailable:
                yield return new SynchronizeFound.Failed(unavailable.Reason);
                break;
        }
    }
}
