using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Files;

namespace Syno.SyCo.ViewModels;

/// <summary>
/// A checksum the person copied, as Verify from clipboard reads it: the first word of the text that is a checksum of
/// a known length, such as the checksum at the start of a sha256sum line. The kinds are the ones of that length,
/// and the file matches when any of them gives the checksum.
/// </summary>
internal abstract record PastedChecksum
{
    // A checksum line is short; a longer text is not read past this, so a large clipboard costs nothing.
    private const int MaxReadChars = 4096;
    private static readonly char[] Separators = [' ', '\t', '\r', '\n', ':', '=', '*', '(', ')'];

    private PastedChecksum() { }

    internal sealed record Found(string Value, ImmutableArray<ChecksumKind> Kinds) : PastedChecksum;

    /// <summary>The text holds no checksum, so nothing starts; the reason says so.</summary>
    internal sealed record Refused(PastedChecksumProblem Problem) : PastedChecksum
    {
        internal string Reason => Problem switch
        {
            PastedChecksumProblem.NoText => Strings.Get("checksum_results", "no_text"),
            _ => Strings.Get("checksum_results", "no_checksum")
        };
    }

    internal static PastedChecksum Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new Refused(PastedChecksumProblem.NoText);
        var start = text.Length > MaxReadChars ? text[..MaxReadChars] : text;
        foreach (var word in start.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            var digits = word.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? word[2..] : word;
            if (digits.Length == 0 || !digits.All(char.IsAsciiHexDigit))
                continue;
            ImmutableArray<ChecksumKind> kinds = [.. ChecksumKinds.WithDigits(digits.Length).Where(static kind => kind.IsSupported())];
            if (!kinds.IsEmpty)
                return new Found(digits.ToLowerInvariant(), kinds);
        }
        return new Refused(PastedChecksumProblem.NoChecksum);
    }
}

/// <summary>
/// The list of one Verify checksums operation: a row for each listed file as its outcome arrives, the
/// totals, and the filter that shows only the problems. Rows that arrived stay when the operation stops
/// or fails, so one unreadable file never hides the others.
/// </summary>
public sealed class ChecksumResults : INotifyPropertyChanged
{
    private readonly string _folder;
    private readonly string? _expected;
    private readonly List<ChecksumRow> _all = [];
    private readonly ChecksumTally _tally = new();
    private IReadOnlyList<ChecksumRow> _rows = [];
    private bool _problemsOnly;
    private RunState _run;
    // What the last Select found: the files it marked, null when the panel had left the folder; null before a Select.
    private (int? Marked, int Problems)? _selected;

    /// <param name="folder">The folder of the checksum files; the list names the files below it by their relative path.</param>
    /// <param name="expected">For one file checked against a pasted checksum: that checksum, which the outcome shows beside the file's.</param>
    internal ChecksumResults(string folder, string? expected = null)
    {
        _folder = folder;
        _expected = expected;
    }

    /// <summary>The folder of the checksum files, whose panel Select marks the files with problems in.</summary>
    internal string Folder => _folder;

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
                RunState.Running => totals.Length == 0
                    ? Strings.Get("checksum_results", "reading")
                    : Strings.Format("checksum_results", "checking", totals),
                RunState.Stopped => totals.Length == 0
                    ? Strings.Get("checksum_results", "stopped_none")
                    : Strings.Format("checksum_results", "stopped", totals),
                RunState.Failed => totals.Length == 0
                    ? Strings.Get("checksum_results", "failed")
                    : Strings.Format("checksum_results", "failed_totals", totals),
                _ when _expected is not null && _all is [{ State: ChecksumState.Matches or ChecksumState.Different } only] =>
                    only.State == ChecksumState.Matches
                        ? Strings.Format("checksum_results", "pasted_matches", only.Detail)
                        : Strings.Format("checksum_results", "pasted_differs", only.Detail),
                _ when _tally.Count == 0 => Strings.Get("checksum_results", "no_files"),
                _ => _tally.Problems == 0 ? Strings.Format("checksum_results", "all_match", _tally.Count) : totals
            };
        }
    }

    public string EmptyTitle => _run switch
    {
        RunState.Running => _all.Count == 0 ? Strings.Get("checksum_results", "reading_title") : string.Empty,
        _ when _all.Count != 0 => Strings.Get("checksum_results", "no_problems_title"),
        RunState.Complete => Strings.Get("checksum_results", "no_files_title"),
        _ => Strings.Get("checksum_results", "nothing_checked_title")
    };

    public string EmptyDetail => _run switch
    {
        RunState.Running => string.Empty,
        _ when _all.Count != 0 => Strings.Get("checksum_results", "no_problems_detail"),
        RunState.Complete => Strings.Get("checksum_results", "no_files_detail"),
        RunState.Stopped => Strings.Get("checksum_results", "stopped_detail"),
        _ => Strings.Get("checksum_results", "failed_detail")
    };

    /// <summary>Raises the texts again in the current language, the rows' included; the rows and the filter stay.</summary>
    internal void RefreshText()
    {
        foreach (var row in _all)
            row.RefreshText();
        Raise(nameof(Summary));
        Raise(nameof(SelectNotice));
        RaiseEmpty();
    }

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
            var row = new ChecksumRow(checks[index], _folder, _expected);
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
        Raise(nameof(HasProblems));
        RaiseEmpty();
    }

    /// <summary>A file was different, missing, unreadable or not checked, so Previous, Next and Select have a problem to act on.</summary>
    public bool HasProblems => _tally.Problems > 0;

    /// <summary>
    /// The shown problem after <paramref name="from"/> in the list's order, or before it; from no row or a row the
    /// filter hides, the first or the last problem. Null when no problem lies that way.
    /// </summary>
    internal ChecksumRow? NextProblem(ChecksumRow? from, bool forward)
    {
        var start = from is null ? -1 : IndexOf(from);
        if (start < 0)
            start = forward ? -1 : _rows.Count;
        for (var index = start + (forward ? 1 : -1); index >= 0 && index < _rows.Count; index += forward ? 1 : -1)
        {
            if (_rows[index].State != ChecksumState.Matches)
                return _rows[index];
        }
        return null;
    }

    /// <summary>What the last Select marked, or why it marked nothing; empty before a Select.</summary>
    public string SelectNotice => _selected switch
    {
        null => string.Empty,
        ({ } marked, var problems) when marked == problems => Strings.Format("checksum_results", "selected_all", marked),
        ({ } marked, var problems) => Strings.Format("checksum_results", "selected_some", marked, problems),
        _ => Strings.Format("checksum_results", "panel_moved", Folder)
    };

    /// <summary>
    /// Marks the files with problems in the panel the Verify started from, as Total Commander does, when that panel still
    /// shows their folder. Files below that folder and missing files have no row there, so the notice counts them.
    /// </summary>
    internal void SelectProblems(Tab panel)
    {
        var names = ProblemNames(out var problems);
        _selected = (panel.MarkOnly(Folder, names), problems);
        Raise(nameof(SelectNotice));
    }

    /// <summary>The names of the files with problems that lie in <see cref="Folder"/> itself, which a panel of that folder lists.</summary>
    internal IReadOnlySet<string> ProblemNames(out int problems)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        problems = 0;
        foreach (var row in _all)
        {
            // A line of the checksum file that holds no checksum names the checksum file itself.
            if (row.State == ChecksumState.Matches || row.Check.Path == row.Check.ListedIn)
                continue;
            problems++;
            if (!row.Name.Contains('\\') && !Path.IsPathRooted(row.Name))
                names.Add(row.Name);
        }
        return names;
    }

    private int IndexOf(ChecksumRow row)
    {
        for (var index = 0; index < _rows.Count; index++)
        {
            if (ReferenceEquals(_rows[index], row))
                return index;
        }
        return -1;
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

/// <summary>
/// One listed file and what Verify found for it. Its texts are made when read; the list's owner calls
/// <see cref="RefreshText"/> after a change of language.
/// </summary>
public sealed class ChecksumRow : INotifyPropertyChanged
{
    private readonly string? _expected;

    /// <param name="expected">The pasted checksum the file was checked against; null for a file a checksum file lists.</param>
    internal ChecksumRow(ChecksumCheck check, string folder, string? expected = null)
    {
        Check = check;
        State = StateOf(check.Outcome);
        var below = folder.TrimEnd('\\') + "\\";
        Name = check.Path.StartsWith(below, StringComparison.OrdinalIgnoreCase) ? check.Path[below.Length..] : check.Path;
        _expected = expected;
    }

    internal ChecksumCheck Check { get; }
    public ChecksumState State { get; }
    public string StateText => Words(State);
    public string Name { get; }

    public string Detail => (_expected, Check) switch
    {
        ({ } pasted, { Outcome: ChecksumOutcome.Match, Kind: { } kind }) =>
            Strings.Format("checksum_results", "kind_checksum", KindName(kind), pasted),
        ({ } pasted, { Outcome: ChecksumOutcome.Mismatch mismatch }) =>
            Strings.Format("checksum_results", "clipboard_and_file", pasted, mismatch.Actual),
        _ when State == ChecksumState.Matches => string.Empty,
        _ => OperationText.Reason(Check.Outcome)
    };

    public string LineText => Check.Line == 0 ? string.Empty : Check.Line.ToString("N0");
    internal int Line => Check.Line;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void RefreshText()
    {
        PropertyChanged?.Invoke(this, new(nameof(StateText)));
        PropertyChanged?.Invoke(this, new(nameof(Detail)));
    }

    // A list row's accessible name is its item's text.
    public override string ToString() => Detail is { Length: > 0 } detail
        ? Strings.Format("checksum_results", "row_with_detail", StateText, Name, detail)
        : Strings.Format("checksum_results", "row", StateText, Name);

    internal static ChecksumState StateOf(ChecksumOutcome outcome) => outcome switch
    {
        ChecksumOutcome.Match => ChecksumState.Matches,
        ChecksumOutcome.Mismatch => ChecksumState.Different,
        ChecksumOutcome.Missing => ChecksumState.Missing,
        ChecksumOutcome.ReadFailed => ChecksumState.ReadFailed,
        _ => ChecksumState.NotChecked
    };

    internal static string KindName(ChecksumKind kind) => kind switch
    {
        ChecksumKind.Crc32 => "CRC32",
        ChecksumKind.Md5 => "MD5",
        ChecksumKind.Sha1 => "SHA1",
        ChecksumKind.Sha256 => "SHA256",
        ChecksumKind.Sha384 => "SHA384",
        ChecksumKind.Sha512 => "SHA512",
        ChecksumKind.Sha3_256 => "SHA3-256",
        ChecksumKind.Sha3_384 => "SHA3-384",
        ChecksumKind.Sha3_512 => "SHA3-512",
        _ => "BLAKE3"
    };

    internal static string Words(ChecksumState state) => state switch
    {
        ChecksumState.Matches => Strings.Get("checksum_results", "state_matches"),
        ChecksumState.Different => Strings.Get("checksum_results", "state_different"),
        ChecksumState.Missing => Strings.Get("checksum_results", "state_missing"),
        ChecksumState.ReadFailed => Strings.Get("checksum_results", "state_read_failed"),
        _ => Strings.Get("checksum_results", "state_not_checked")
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
        List<string> parts = [Strings.FormatCount("checksum_results", "tally_matches", _counts[(int)ChecksumState.Matches])];
        foreach (var state in new[] { ChecksumState.Different, ChecksumState.Missing, ChecksumState.ReadFailed, ChecksumState.NotChecked })
        {
            if (_counts[(int)state] is var count and not 0)
                parts.Add(Counted(state, count));
        }
        return string.Join(" · ", parts);
    }

    private static string Counted(ChecksumState state, int count) => state switch
    {
        ChecksumState.Different => Strings.FormatCount("checksum_results", "tally_different", count),
        ChecksumState.Missing => Strings.FormatCount("checksum_results", "tally_missing", count),
        ChecksumState.ReadFailed => Strings.FormatCount("checksum_results", "tally_read_failed", count),
        _ => Strings.FormatCount("checksum_results", "tally_not_checked", count)
    };
}
