using System.ComponentModel;
using System.Globalization;
using System.Text;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>The rows on screen of both sides, one line of text per row, and the parts that differ.</summary>
/// <param name="DifferingRows">The rows, counted from the page's first row, that differ.</param>
public sealed record ComparePage(string Left, string Right, IReadOnlyList<ViewerSpan> LeftMarks,
    IReadOnlyList<ViewerSpan> RightMarks, IReadOnlyList<int> DifferingRows)
{
    internal static readonly ComparePage Empty = new(string.Empty, string.Empty, [], [], []);
}

/// <summary>
/// One Compare window's document: the two files, the comparison and the rows on screen. Only the
/// rows the window shows are read and formatted, so a comparison of any size pages as the Viewer
/// does. A reply that no longer belongs to the latest request is dropped; a closed document drops
/// every reply.
/// </summary>
public sealed class CompareDocument : INotifyPropertyChanged
{
    // A row shows at most this much of a line, because the text block lays out every character it holds.
    private const int MaxShownLineLength = 4096;
    // Written as numbers: the compiler ends a line at these two characters, also inside a literal.
    private const char LineSeparator = (char)0x2028;
    private const char ParagraphSeparator = (char)0x2029;
    private const char Replacement = (char)0xFFFD;
    // Rows above a difference that Next and Previous show, so the difference shows where it starts.
    private const int ContextRows = 3;

    private readonly CompareTargets.Pair _pair;
    private readonly string? _startNotice;
    private CompareSession? _session;
    private ReadCancellation? _open;
    private ReadCancellation? _read;
    private string _failureTitle = string.Empty;
    private string _failureDetail = string.Empty;
    private string? _readFailure;
    private long _top;
    private int _rows = 1;
    private int _difference = -1;
    private bool _isClosed;

    /// <param name="startNotice">What the start of pSyCo could not use, for a window that a command line opened.</param>
    internal CompareDocument(CompareTargets.Pair pair, string? startNotice = null)
    {
        _pair = pair;
        _startNotice = startNotice;
        Next = new(() => GoToDifference(_difference + 1), () => IsShown && _difference + 1 < NavigableCount);
        Previous = new(() => GoToDifference(_difference - 1), () => IsShown && _difference > 0);
        Retry = new(() => _ = Work.ObserveAsync(OpenAsync()), () => !_isClosed && State == CompareState.Failed);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string LeftPath => _pair.Left;

    public string RightPath => _pair.Right;

    public string Title => $"{NameOf(_pair.Left)} – {NameOf(_pair.Right)} – Compare";

    internal CompareState State { get; private set; }

    public bool IsShown => !_isClosed && State == CompareState.Shown;

    public string EmptyTitle => State switch
    {
        CompareState.Comparing => "Comparing…",
        CompareState.Failed => _failureTitle,
        _ => string.Empty
    };

    public string EmptyDetail => State == CompareState.Failed ? _failureDetail : string.Empty;

    public bool CanRetry => State == CompareState.Failed;

    public ComparePage Page { get; private set; } = ComparePage.Empty;

    public string Summary
    {
        get
        {
            if (!IsShown)
                return string.Empty;
            var count = DifferenceCount;
            if (count == 0)
                // Text compares lines with the rules below, so equal text is not proof of equal bytes.
                return Session.Result is ContentComparison.Binary ? "The files are identical" : "No differences found";
            return _difference >= 0 ? $"Difference {_difference + 1:N0} of {count:N0}"
                : count == 1 ? "1 difference" : $"{count:N0} differences";
        }
    }

    /// <summary>Why the files compare as they do, and what could not be read or used.</summary>
    public string Notice
    {
        get
        {
            List<string> parts = [];
            if (_startNotice is not null)
                parts.Add(_startNotice);
            if (_readFailure is not null)
                parts.Add(_readFailure);
            if (IsShown)
            {
                switch (Session.Result)
                {
                    case ContentComparison.Binary binary:
                        parts.Add(binary.Reason switch
                        {
                            BinaryComparisonReason.TextSizeLimit =>
                                $"Compared as Hex, because a file is larger than {TextComparison.MaxTextBytes / (1024 * 1024)} MB.",
                            BinaryComparisonReason.TextLineLimit =>
                                $"Compared as Hex, because a file has more than {TextComparison.MaxTextLines:N0} lines.",
                            _ => "Compared as Hex, because a file holds binary data."
                        });
                        if (binary.Result.Differences.Length < binary.Result.DifferenceCount)
                            parts.Add($"Next and Previous reach the first {binary.Result.Differences.Length:N0} differences.");
                        break;
                    case ContentComparison.Text { Result.AlignmentLimited: true }:
                        parts.Add("The files differ in many places, so some rows may pair lines that do not match.");
                        break;
                }
                // The engine's default rules decide which lines differ, so the person reads them beside the result.
                if (Session.Result is ContentComparison.Text)
                    parts.Add("Case and repeated spaces are ignored.");
            }
            return string.Join(" ", parts);
        }
    }

    /// <summary>The first row on screen, for the scroll bar.</summary>
    public long Top => _top;

    public int Rows => _rows;

    public long RowCount => !IsShown ? 0 : Session.Result switch
    {
        ContentComparison.Text text => text.Result.RowCount,
        ContentComparison.Binary binary => binary.Result.RowCount,
        _ => 0
    };

    public long MaxTop => Math.Max(0, RowCount - _rows);

    public bool CanScroll => MaxTop > 0;

    public OperationCommand Next { get; }

    public OperationCommand Previous { get; }

    public OperationCommand Retry { get; }

    private CompareSession Session => _session ?? throw new InvalidOperationException("No comparison shows.");

    private long DifferenceCount => Session.Result switch
    {
        ContentComparison.Text text => text.Result.Differences.Length,
        ContentComparison.Binary binary => binary.Result.DifferenceCount,
        _ => 0
    };

    // A Hex comparison keeps a bounded list of its differences and counts the rest.
    private int NavigableCount => !IsShown ? 0 : Session.Result switch
    {
        ContentComparison.Text text => text.Result.Differences.Length,
        ContentComparison.Binary binary => binary.Result.Differences.Length,
        _ => 0
    };

    /// <summary>Compares the two files and shows the first difference.</summary>
    internal async Task OpenAsync()
    {
        if (_isClosed || _session is not null)
            return;
        var previous = _open;
        await using var request = new ReadCancellation();
        _open = request;
        previous?.Cancel();
        SetState(CompareState.Comparing);
        CompareSession? opened = null;
        try
        {
            opened = await CompareSession.OpenAsync(_pair, cancellationToken: request.Token);
            if (_open != request)
                return;
            _session = opened;
            opened = null;
            _top = 0;
            _difference = -1;
            SetState(CompareState.Shown);
            if (NavigableCount > 0)
                GoToDifference(0);
            else
                ShowPage();
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (_open == request)
                Fail(error);
        }
        finally
        {
            if (opened is not null)
                await opened.DisposeAsync();
            if (_open == request)
                _open = null;
        }
    }

    /// <summary>The window's height in rows.</summary>
    internal void Resize(int rows)
    {
        rows = Math.Clamp(rows, 1, ViewerFile.MaxPageRows);
        if (rows == _rows)
            return;
        _rows = rows;
        _top = Math.Min(_top, MaxTop);
        ShowPage();
    }

    internal void ScrollRows(long delta) => ScrollTo(_top + delta);

    internal void ScrollPages(int delta) => ScrollTo(_top + (long)delta * Math.Max(1, _rows - 1));

    internal void ScrollTo(long top)
    {
        if (!IsShown)
            return;
        top = Math.Clamp(top, 0, MaxTop);
        if (top == _top)
            return;
        _top = top;
        ShowPage();
    }

    /// <summary>Cancels the comparison and every read, and releases the files; nothing shows afterwards.</summary>
    internal Task CloseAsync()
    {
        if (_isClosed)
            return Task.CompletedTask;
        _isClosed = true;
        _open?.Cancel();
        _open = null;
        _read?.Cancel();
        _read = null;
        var session = _session;
        _session = null;
        return session?.DisposeAsync().AsTask() ?? Task.CompletedTask;
    }

    private void GoToDifference(int index)
    {
        if (index < 0 || index >= NavigableCount)
            return;
        _difference = index;
        var first = Session.Result switch
        {
            ContentComparison.Text text => text.Result.Differences[index].FirstRow,
            ContentComparison.Binary binary => binary.Result.Differences[index].FirstRow,
            _ => 0
        };
        _top = Math.Clamp(first - ContextRows, 0, MaxTop);
        Raise(nameof(Summary));
        Next.Refresh();
        Previous.Refresh();
        ShowPage();
    }

    private void ShowPage() => _ = Work.ObserveAsync(ReadPageAsync());

    private async Task ReadPageAsync()
    {
        if (_isClosed || _session is not { } session)
            return;
        var previous = _read;
        await using var request = new ReadCancellation();
        _read = request;
        previous?.Cancel();
        try
        {
            var page = session.Result switch
            {
                ContentComparison.Text text => await TextPageAsync(text.Result, (int)_top, _rows, request.Token),
                ContentComparison.Binary binary => await HexPageAsync(binary.Result, _top, _rows, request.Token),
                _ => ComparePage.Empty
            };
            if (_read != request)
                return;
            Page = page;
            Raise(nameof(Page));
            if (_readFailure is not null)
            {
                _readFailure = null;
                Raise(nameof(Notice));
            }
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The rows that show stay, as gozler-ui keeps them, and the status line says why they did not change.
            if (_read != request)
                return;
            _readFailure = $"Couldn't read the files again. {error.Message}";
            Raise(nameof(Notice));
        }
        finally
        {
            if (_read == request)
                _read = null;
        }
    }

    private static async Task<ComparePage> TextPageAsync(TextComparison text, int top, int rows, CancellationToken token)
    {
        var page = await text.ReadPageAsync(top, rows, token).ConfigureAwait(false);
        var width = Math.Max(text.Left.Lines.Length, text.Right.Lines.Length).ToString(CultureInfo.InvariantCulture).Length;
        var left = new SidePage();
        var right = new SidePage();
        List<int> differing = [];
        for (var row = 0; row < page.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            if (page[row].Differs)
                differing.Add(row);
            left.AddLine(page[row].Left, width);
            right.AddLine(page[row].Right, width);
        }
        return new(left.Text, right.Text, left.Marks, right.Marks, differing);
    }

    private static async Task<ComparePage> HexPageAsync(BinaryComparison binary, long top, int rows, CancellationToken token)
    {
        var page = await binary.ReadPageAsync(top, rows, token).ConfigureAwait(false);
        var left = new SidePage();
        var right = new SidePage();
        List<int> differing = [];
        for (var row = 0; row < page.Count; row++)
        {
            if (page[row].ChangedBytes != 0)
                differing.Add(row);
            left.AddHex(page[row].Left, page[row].ChangedBytes);
            right.AddHex(page[row].Right, page[row].ChangedBytes);
        }
        return new(left.Text, right.Text, left.Marks, right.Marks, differing);
    }

    private void Fail(Exception error)
    {
        var path = error is ComparisonReadException read ? read.Path : null;
        _failureTitle = path is null ? "Couldn't compare the files" : $"Couldn't read {NameOf(path)}";
        _failureDetail = error.Message;
        SetState(CompareState.Failed);
    }

    private void SetState(CompareState state)
    {
        State = state;
        if (state != CompareState.Shown)
            Page = ComparePage.Empty;
        foreach (var name in new[]
                 {
                     nameof(IsShown), nameof(EmptyTitle), nameof(EmptyDetail), nameof(CanRetry), nameof(Summary),
                     nameof(Notice), nameof(Page),
                 })
            Raise(name);
        Next.Refresh();
        Previous.Refresh();
        Retry.Refresh();
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new(name));

    private static string NameOf(string path) => Path.GetFileName(path) is { Length: > 0 } name ? name : path;

    /// <summary>One side's rows on screen: a line per row, and the marked parts as positions in that text.</summary>
    private sealed class SidePage
    {
        // ViewerHexRow's layout: the address, two spaces, 16 hex pairs with an extra space after the eighth, two spaces, the characters.
        private const int HexTail = 3 * ViewerHexRow.Width + 4;

        private readonly StringBuilder _text = new();
        private readonly List<ViewerSpan> _marks = [];
        private int _rowCount;

        internal string Text => _text.ToString();

        internal IReadOnlyList<ViewerSpan> Marks => _marks;

        /// <summary>Adds "12: text", or an empty row where this file has no line.</summary>
        internal void AddLine(TextComparisonLine? line, int numberWidth)
        {
            StartRow();
            if (line is not { } present)
                return;
            _text.Append(present.Number.ToString(CultureInfo.InvariantCulture).PadLeft(numberWidth)).Append(": ");
            var start = _text.Length;
            var text = present.Text.Span;
            var shown = Math.Min(text.Length, MaxShownLineLength);
            // A control character would break the row or draw nothing; each one becomes one visible character,
            // so the marks keep their positions.
            foreach (var character in text[..shown])
                _text.Append(character is < ' ' and not '\t' or '\u0085' or LineSeparator or ParagraphSeparator ? Replacement : character);
            if (shown < text.Length)
                _text.Append('…');
            foreach (var mark in present.Marks)
            {
                var end = Math.Min(mark.Start + mark.Length, shown);
                if (mark.Start < end)
                    _marks.Add(new(start + mark.Start, end - mark.Start));
            }
        }

        /// <param name="changed">Bit zero stands for the row's first byte.</param>
        internal void AddHex(ViewerHexRow? row, ushort changed)
        {
            StartRow();
            if (row is not { } present)
                return;
            var start = _text.Length;
            _text.Append(present.Text);
            var address = present.Text.Length - present.ByteCount - HexTail;
            for (var column = 0; column < present.ByteCount; column++)
            {
                if ((changed & (1 << column)) == 0)
                    continue;
                _marks.Add(new(start + address + 2 + 3 * column + column / 8, 2));
                _marks.Add(new(start + address + HexTail + column, 1));
            }
        }

        private void StartRow()
        {
            if (_rowCount > 0)
                _text.Append('\n');
            _rowCount++;
        }
    }
}
