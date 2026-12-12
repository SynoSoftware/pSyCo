using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>Compares the source tree with the destination tree, as <see cref="FileOperations.CompareTreesAsync"/>
/// does. A delegate, so the checks of <see cref="Synchronize"/> run without disks.</summary>
internal delegate IAsyncEnumerable<TreeComparisonStep> CompareTrees(string source, string destination, bool listSame,
    FileMatch match, CancellationToken cancellationToken);

/// <summary>The roots and the intent that Synchronize hands to File operations.</summary>
/// <param name="Compared">The comparison the person saw, which the Sync or Mirror follows.</param>
internal sealed record SynchronizeRequest(FolderReference Source, string Destination, bool Mirror, ComparedTrees Compared);

/// <summary>
/// Synchronize folders: two roots, the comparison of their trees, the filters of its list, and the
/// start of the Sync or Mirror. Changes go one way, from the source to the destination. A reply
/// that no longer belongs to the shown roots, or that arrives after the window closed, is dropped.
/// </summary>
/// <remarks>Synchronize starts a Sync or Mirror that follows the listed rows and the comparison's rule, and
/// compares again each file that changed after Compare: either tree can change meanwhile. Mirror's question
/// before it deletes gives the counts it finds then.</remarks>
public sealed class Synchronize : INotifyPropertyChanged
{
    // goz `core::work::BUSY`: a comparison says "Comparing…" only once it has run this long, so a
    // quick one changes the window once.
    private static readonly TimeSpan BusyDelay = TimeSpan.FromMilliseconds(300);

    // The rule that the next Synchronize window of this process starts with, as the person last set it.
    private static FileMatch s_match;

    private readonly CompareTrees _compare;
    private readonly Func<SynchronizeRequest, Task<bool>> _start;
    private readonly FolderReference? _panelSource;
    private readonly List<SynchronizeRow> _all = [];
    private ReadCancellation? _request;
    private (string Source, string Destination, bool ListSame, FileMatch Match)? _comparing;
    private IReadOnlyList<SynchronizeRow> _rows = [];
    // Compared or Failed; null while none is shown.
    private TreeComparisonStep? _outcome;
    private long _items;
    private long _contentFiles;
    private ulong _contentBytes;
    private ContentTotal? _contentTotal;
    private FileMatch _match = s_match;
    private bool _isSameListed;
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
    internal Synchronize(CompareTrees compare, Func<SynchronizeRequest, Task<bool>> start,
        FolderReference? panelSource, string destination)
    {
        _compare = compare;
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
        TreeComparisonStep.Compared => SynchronizeState.Compared,
        TreeComparisonStep.Failed => SynchronizeState.Failed,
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
            Raise(nameof(CanSynchronize));
        }
    }

    /// <summary>Same-size files are the same only when their bytes match. Another rule drops the shown comparison,
    /// as Total Commander does, because its rows were found by the other rule.</summary>
    public bool ByContent
    {
        get => _match.ByContent;
        set => SetMatch(_match with { ByContent = value });
    }

    /// <summary>Files with the same size are the same whatever their dates.</summary>
    public bool IgnoreDate
    {
        get => _match.IgnoreDate;
        set => SetMatch(_match with { IgnoreDate = value });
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

    /// <summary>A comparison counts the same files without listing them unless this was on when it
    /// started, so turning it on after such a comparison compares again.</summary>
    public bool ShowSame
    {
        get => _showSame;
        set
        {
            SetFilter(ref _showSame, value);
            var listsSame = _comparing?.ListSame ?? _isSameListed;
            if (_showSame && !listsSame && State is SynchronizeState.Comparing or SynchronizeState.Compared or SynchronizeState.Stopped)
                _ = Work.ObserveAsync(CompareAsync());
        }
    }

    public bool ShowDestinationOnly
    {
        get => _showDestinationOnly;
        set => SetFilter(ref _showDestinationOnly, value);
    }

    public bool IsComparing => _request is not null;

    public bool CanCompare => !_isClosed && !_isStarting && HasRoots;

    /// <summary>The shown comparison is complete, belongs to the roots in the boxes and has no conflict,
    /// and for Mirror every item was compared.</summary>
    public bool CanSynchronize => !_isClosed && !_isStarting && !_isBusyShown && HasRoots &&
        _outcome is TreeComparisonStep.Compared { Totals: { Conflicts: 0 } totals } && (!_mirror || totals.NotCompared == 0);

    public string Summary => _isBusyShown ? Busy() : _outcome switch
    {
        TreeComparisonStep.Compared compared => Describe(compared.Totals),
        // The entries listed before the failure stay, so the reason shows here as well as in the empty list.
        TreeComparisonStep.Failed failed => Strings.Format("synchronize", "failed_summary", Describe(failed.Reason)),
        null when _stopped => Strings.FormatCount("synchronize", "stopped_summary", _items),
        _ => string.Empty
    };

    public string SynchronizeToolTip => _mirror
        ? Strings.Get("synchronize", "start_mirror_tip")
        : Strings.Get("synchronize", "start_tip");

    public string EmptyTitle => State switch
    {
        SynchronizeState.NotCompared => Strings.Get("synchronize", "not_compared"),
        SynchronizeState.Comparing => _isBusyShown ? Strings.Get("synchronize", "comparing") : string.Empty,
        SynchronizeState.Failed => Strings.Get("synchronize", "failed"),
        SynchronizeState.Stopped when _all.Count == 0 => Strings.Get("synchronize", "stopped"),
        _ when _all.Count == 0 => Strings.Get("synchronize", "same_folders"),
        _ => Strings.Get("synchronize", "nothing_shown")
    };

    public string EmptyDetail => State switch
    {
        SynchronizeState.NotCompared => HasRoots ? Strings.Get("synchronize", "compare_detail") : Strings.Get("synchronize", "enter_folders"),
        SynchronizeState.Comparing => string.Empty,
        SynchronizeState.Failed => Describe(((TreeComparisonStep.Failed)_outcome!).Reason),
        SynchronizeState.Stopped when _all.Count == 0 => Strings.Get("synchronize", "stopped_detail"),
        _ when _all.Count == 0 => string.Empty,
        _ => Strings.Get("synchronize", "nothing_shown_detail")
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
        var wanted = (Source: _sourceText.Trim(), Destination: _destinationText.Trim(), ListSame: _showSame, Match: _match);
        if (_request is not null && _comparing == wanted)
            return;

        StopComparison();
        await using var request = new ReadCancellation();
        _request = request;
        _comparing = wanted;
        var replaced = false;
        RaiseActivity();
        _ = Work.ObserveAsync(ShowBusyAsync(request));
        try
        {
            await foreach (var step in _compare(wanted.Source, wanted.Destination, wanted.ListSame, wanted.Match, request.Token)
                               .WithCancellation(request.Token))
            {
                if (_request != request)
                    return;
                if (!replaced)
                {
                    replaced = true;
                    Clear();
                    _isSameListed = wanted.ListSame;
                }
                if (step is TreeComparisonStep.Page page)
                {
                    _items = page.Items;
                    _contentFiles = page.ContentFiles;
                    _contentBytes = page.ContentBytes;
                    _contentTotal = page.ContentTotal;
                    Append(page.Entries);
                    if (_isBusyShown)
                        Raise(nameof(Summary));
                }
                else
                    _outcome = step;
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
        // Every comparison of other roots or another rule is dropped, so the shown rows belong to this rule.
        var compared = new ComparedTrees(_match, [.. _all.Select(static row => row.Entry)]);
        bool started;
        try
        {
            started = await _start(new SynchronizeRequest(reference, _destinationText.Trim(), _mirror, compared));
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
        DropComparison();
    }

    private void SetMatch(FileMatch match)
    {
        if (_isClosed || match == _match)
            return;
        _match = s_match = match;
        Raise(nameof(ByContent));
        Raise(nameof(IgnoreDate));
        DropComparison();
    }

    private void DropComparison()
    {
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
        _items = 0;
        _contentFiles = 0;
        _contentBytes = 0;
        _contentTotal = null;
        _stopped = false;
        ListVersion++;
        _rows = [];
        Raise(nameof(Rows));
    }

    // A batch is bounded by its source, so this pass over it runs inline.
    private void Append(ImmutableArray<TreeEntry> entries)
    {
        if (entries.IsEmpty)
            return;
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
        TreeDifference.SourceOnly => _showSourceOnly,
        TreeDifference.Same => _showSame,
        TreeDifference.DestinationOnly => _showDestinationOnly,
        _ => _showChanged
    };

    // By content's total arrives when its count beside the comparison ends; until then the progress has none.
    private string Busy()
    {
        if (_items == 0)
            return Strings.Get("synchronize", "comparing");
        var compared = Strings.FormatCount("synchronize", "comparing_items", _items);
        if (_contentFiles == 0)
            return compared;
        if (_contentTotal is not { } total)
            return Join(compared, Strings.FormatCount("synchronize", "content_read", _contentFiles, ByteSize.Format(_contentBytes)));
        // Files that grow or appear during the comparison can make the work larger than the count.
        var files = Math.Max(total.Files, _contentFiles);
        var bytes = Math.Max(total.Bytes, _contentBytes);
        return Join(compared, Strings.FormatCount("synchronize", "content_compared", files, _contentFiles,
            ByteSize.Format(_contentBytes), ByteSize.Format(bytes)));
    }

    private string Describe(TreeTotals totals)
    {
        List<string> parts = [];
        if (totals.Conflicts > 0)
            parts.Add(Strings.FormatCount("synchronize", "conflicts", totals.Conflicts));
        parts.Add(totals.CopyFiles == 0 ? Strings.Get("synchronize", "nothing_to_copy")
            : Strings.FormatCount("synchronize", "copy_files", totals.CopyFiles, ByteSize.Format(totals.CopyBytes)));
        if (totals.Unreadable > 0)
            parts.Add(Strings.FormatCount("synchronize", "unreadable", totals.Unreadable));
        var extra = totals.DestinationOnly;
        string? counts = (extra.Files, extra.Folders) switch
        {
            (0, 0) => null,
            (_, 0) => Strings.FormatCount("synchronize", "files", extra.Files),
            (0, _) => Strings.FormatCount("synchronize", "folders", extra.Folders),
            _ => Strings.Format("synchronize", "files_and_folders", Strings.FormatCount("synchronize", "files", extra.Files),
                Strings.FormatCount("synchronize", "folders", extra.Folders))
        };
        if (counts is null)
            parts.Add(_mirror ? Strings.Get("synchronize", "nothing_to_delete") : Strings.Get("synchronize", "no_extra_items"));
        else
        {
            var bytes = ByteSize.Format(extra.Bytes);
            parts.Add(_mirror ? Strings.Format("synchronize", "delete_extra", counts, bytes)
                : Strings.Format("synchronize", "keep_extra", counts, bytes));
        }
        // Mirror's own review refuses a destination it cannot read whole, so it would delete nothing.
        if (totals.NotCompared > 0)
            parts.Add(_mirror ? Strings.FormatCount("synchronize", "not_compared_mirror", totals.NotCompared)
                : Strings.FormatCount("synchronize", "not_compared_items", totals.NotCompared));
        return parts.Aggregate(Join);
    }

    private static string Join(string first, string second) => Strings.Format("synchronize", "parts", first, second);

    // The comparison checks its roots as a whole, so the reasons here are about the two folders.
    private static string Describe(EntryEditOutcome reason) => reason switch
    {
        EntryEditOutcome.DestinationInsideSource => Strings.Get("synchronize", "folders_nested"),
        EntryEditOutcome.UnresolvedPath { Path: var path } => Strings.Format("synchronize", "unresolved", path),
        EntryEditOutcome.Interrupted { Path: var path } => Strings.Format("synchronize", "interrupted", path),
        EntryEditOutcome.Refused { Path: var path, WindowsError: 2 or 3 } => Strings.Format("synchronize", "missing", path),
        EntryEditOutcome.Refused { Path: var path } => Strings.Format("synchronize", "refused", path),
        EntryEditOutcome.InvalidParent { Parent: var path } => Strings.Format("synchronize", "unavailable", path),
        _ => Strings.Get("synchronize", "cannot_compare")
    };

    /// <summary>Announces the window's words and the listed rows' words again after a change of language. Nothing is compared again.</summary>
    internal void RefreshText()
    {
        Raise(nameof(Summary));
        Raise(nameof(SynchronizeToolTip));
        Raise(nameof(EmptyTitle));
        Raise(nameof(EmptyDetail));
        foreach (var row in _rows)
            row.RefreshText();
    }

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
