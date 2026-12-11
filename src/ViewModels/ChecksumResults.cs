using System.ComponentModel;
using Syno.Files;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// The list of one Verify checksums operation: a row for each listed file as its outcome arrives, the
/// totals, and the filter that shows only the problems. Rows that arrived stay when the operation stops
/// or fails, so one unreadable file never hides the others.
/// </summary>
public sealed class ChecksumResults : INotifyPropertyChanged
{
    private readonly string _folder;
    private readonly List<ChecksumRow> _all = [];
    private readonly ChecksumTally _tally = new();
    private IReadOnlyList<ChecksumRow> _rows = [];
    private bool _problemsOnly;
    private RunState _run;

    /// <param name="folder">The folder of the checksum files; the list names the files below it by their relative path.</param>
    internal ChecksumResults(string folder) => _folder = folder;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The rows the filter lets through, in the order the operation checked them.</summary>
    public IReadOnlyList<ChecksumRow> Rows => _rows;

    /// <summary>Changes when <see cref="Rows"/> is another list, because the filter changed. A <see cref="Rows"/>
    /// change without it adds the rows that just arrived.</summary>
    internal long ListVersion { get; private set; }

    public bool ProblemsOnly
    {
        get => _problemsOnly;
        set
        {
            if (value == _problemsOnly)
                return;
            _problemsOnly = value;
            Raise(nameof(ProblemsOnly));
            ListVersion++;
            _rows = _all.Where(Shows).ToArray();
            Raise(nameof(Rows));
            RaiseEmpty();
        }
    }

    public bool IsRunning => _run == RunState.Running;

    /// <summary>The worst outcome found, or <see cref="ChecksumState.NotChecked"/> for a run that stopped or failed
    /// with no worse outcome; null while it runs.</summary>
    public ChecksumState? Verdict => _run == RunState.Running ? null
        : _tally.Worst is { } worst and not ChecksumState.Matches ? worst
        : _run == RunState.Complete ? ChecksumState.Matches : ChecksumState.NotChecked;

    public string Summary
    {
        get
        {
            var totals = _tally.ToString();
            return _run switch
            {
                RunState.Running => totals.Length == 0 ? "Reading the checksum file…" : $"Checking… {totals}",
                RunState.Stopped => totals.Length == 0 ? "Stopped before any file was checked." : $"Stopped. {totals}",
                RunState.Failed => totals.Length == 0 ? "Verify could not finish." : $"Verify could not finish. {totals}",
                _ when _tally.Count == 0 => "The checksum file lists no files.",
                _ => _tally.Problems == 0 ? $"All {_tally.Count:N0} files match." : totals
            };
        }
    }

    public string EmptyTitle => _run switch
    {
        RunState.Running => _all.Count == 0 ? "Reading…" : string.Empty,
        _ when _all.Count != 0 => "No problems",
        RunState.Complete => "No files listed",
        _ => "Nothing checked"
    };

    public string EmptyDetail => _run switch
    {
        RunState.Running => string.Empty,
        _ when _all.Count != 0 => "Every listed file matches. Clear Problems only to see them.",
        RunState.Complete => "The checksum file has no line with a checksum.",
        RunState.Stopped => "Verify stopped before it checked a file.",
        _ => "Verify could not finish. File operations has its report."
    };

    /// <summary>Adds the outcomes past the ones already listed. <paramref name="checks"/> is the operation's whole
    /// list so far, in its order.</summary>
    internal void Show(IReadOnlyList<ChecksumCheck> checks)
    {
        if (checks.Count <= _all.Count)
            return;
        var shown = new List<ChecksumRow>(_rows.Count + checks.Count - _all.Count);
        shown.AddRange(_rows);
        for (var index = _all.Count; index < checks.Count; index++)
        {
            var row = new ChecksumRow(checks[index], _folder);
            _all.Add(row);
            _tally.Add(row.State);
            if (Shows(row))
                shown.Add(row);
        }
        if (shown.Count != _rows.Count)
        {
            _rows = shown;
            Raise(nameof(Rows));
        }
        Raise(nameof(Summary));
        RaiseEmpty();
    }

    /// <summary>Lists what the final report adds and shows the outcome. A null report means the operation failed.</summary>
    internal void End(ChecksumVerifyReport? report)
    {
        if (_run != RunState.Running)
            return;
        if (report is not null)
            Show(report.Checks);
        _run = report switch
        {
            null => RunState.Failed,
            { Stopped: true } => RunState.Stopped,
            _ => RunState.Complete
        };
        Raise(nameof(IsRunning));
        Raise(nameof(Verdict));
        Raise(nameof(Summary));
        RaiseEmpty();
    }

    private bool Shows(ChecksumRow row) => !_problemsOnly || row.State != ChecksumState.Matches;

    private void RaiseEmpty()
    {
        Raise(nameof(EmptyTitle));
        Raise(nameof(EmptyDetail));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new(name));

    private enum RunState { Running, Complete, Stopped, Failed }
}

/// <summary>One listed file and what Verify found for it.</summary>
public sealed class ChecksumRow
{
    internal ChecksumRow(ChecksumCheck check, string folder)
    {
        Check = check;
        State = StateOf(check.Outcome);
        var below = folder.TrimEnd('\\') + "\\";
        Name = check.Path.StartsWith(below, StringComparison.OrdinalIgnoreCase) ? check.Path[below.Length..] : check.Path;
    }

    internal ChecksumCheck Check { get; }
    public ChecksumState State { get; }
    public string StateText => Words(State);
    public string Name { get; }
    public string Detail => State == ChecksumState.Matches ? string.Empty : OperationText.Reason(Check.Outcome);
    public string LineText => Check.Line == 0 ? string.Empty : Check.Line.ToString("N0");
    internal int Line => Check.Line;

    // A list row's accessible name is its item's text.
    public override string ToString() => Detail.Length == 0 ? $"{StateText} {Name}" : $"{StateText} {Name}. {Detail}";

    internal static ChecksumState StateOf(ChecksumOutcome outcome) => outcome switch
    {
        ChecksumOutcome.Match => ChecksumState.Matches,
        ChecksumOutcome.Mismatch => ChecksumState.Different,
        ChecksumOutcome.Missing => ChecksumState.Missing,
        ChecksumOutcome.ReadFailed => ChecksumState.ReadFailed,
        _ => ChecksumState.NotChecked
    };

    internal static string Words(ChecksumState state) => state switch
    {
        ChecksumState.Matches => "OK",
        ChecksumState.Different => "Different",
        ChecksumState.Missing => "Missing",
        ChecksumState.ReadFailed => "Can't read",
        _ => "Not checked"
    };
}

/// <summary>Counts Verify's outcomes as they arrive, for the window's totals and the operation's status line.</summary>
internal sealed class ChecksumTally
{
    private readonly int[] _counts = new int[Enum.GetValues<ChecksumState>().Length];

    internal int Count { get; private set; }
    internal int Problems => Count - _counts[(int)ChecksumState.Matches];

    /// <summary>The first state in <see cref="ChecksumState"/>'s order that any outcome has; null before the first.</summary>
    internal ChecksumState? Worst
    {
        get
        {
            for (var state = 0; state < _counts.Length; state++)
            {
                if (_counts[state] != 0)
                    return (ChecksumState)state;
            }
            return null;
        }
    }

    internal void Add(ChecksumState state)
    {
        _counts[(int)state]++;
        Count++;
    }

    /// <summary>Such as "1,204 OK · 2 different · 1 missing"; empty before the first outcome.</summary>
    public override string ToString()
    {
        if (Count == 0)
            return string.Empty;
        List<string> parts = [$"{_counts[(int)ChecksumState.Matches]:N0} OK"];
        foreach (var state in new[] { ChecksumState.Different, ChecksumState.Missing, ChecksumState.ReadFailed, ChecksumState.NotChecked })
        {
            if (_counts[(int)state] is var count and not 0)
                parts.Add($"{count:N0} {Words(state)}");
        }
        return string.Join(" · ", parts);
    }

    private static string Words(ChecksumState state) => state switch
    {
        ChecksumState.Different => "different",
        ChecksumState.Missing => "missing",
        ChecksumState.ReadFailed => "can't be read",
        _ => "not checked"
    };
}
