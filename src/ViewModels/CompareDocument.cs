using System.ComponentModel;
using System.Globalization;
using System.Text;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>The rows on screen of both sides, one line of text per row, the parts that differ and the found text.</summary>
/// <param name="Top">The first row on screen, counted in the rows that show.</param>
/// <param name="DifferingRows">The rows, counted from the page's first row, that differ.</param>
/// <param name="LeftChosen">The rows, counted from the page's first row, whose left line Resync chose or paired.</param>
public sealed record ComparePage(long Top, string Left, string Right, IReadOnlyList<ViewerSpan> LeftMarks,
    IReadOnlyList<ViewerSpan> RightMarks, IReadOnlyList<int> DifferingRows, IReadOnlyList<ViewerSpan> LeftFound,
    IReadOnlyList<ViewerSpan> RightFound, IReadOnlyList<int> LeftChosen, IReadOnlyList<int> RightChosen)
{
    internal static readonly ComparePage Empty = new(0, string.Empty, string.Empty, [], [], [], [], [], [], []);
}

/// <summary>A line that the person types in: the revision it shows, its side and row, and the text it starts with.</summary>
/// <param name="PageRow">The row on screen, counted from the page's first row.</param>
internal sealed record CompareRowEdit(TextComparison Revision, CompareSide Side, int Row, int PageRow, string Text);

/// <summary>
/// What a save did: the sides that another program changed after Compare read them, which were not written, and
/// whether every other requested side was written.
/// </summary>
internal sealed record CompareSaveResult(bool IsSaved, IReadOnlyList<CompareSide> ChangedOnDisk);

/// <summary>
/// One Compare window's document: the two files, the comparison, the caret, the person's changes and the rows on
/// screen. Only the rows the window shows are read and formatted, so a comparison of any size pages as the Viewer
/// does. Edits, merges, Undo, Find and saves go to the session's engine revision; a reply that no longer belongs to
/// the latest request is dropped, and a closed document drops every reply.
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

    private readonly string? _startNotice;
    private readonly Dictionary<(CompareSide, ViewerEncoding), OperationCommand> _encodingCommands = [];
    private CompareTargets.Pair _pair;
    private CompareSession? _session;
    private ContentComparison? _shownResult;
    private ReadCancellation? _open;
    private ReadCancellation? _read;
    // The file that could not be read, or null when the comparison failed; the detail is the engine's or Windows' words.
    private string? _failedPath;
    private string _failureDetail = string.Empty;
    // Why the rows did not change, in the engine's or Windows' words.
    private string? _readFailure;
    private Note? _notice;
    private ViewerNoticeKind _noticeKind;
    private ShownRows? _shown;
    private string _lineText = string.Empty;
    // The sides whose typed line is on its way into its row.
    private readonly List<CompareSide> _entering = [];
    private long[] _pageRows = [];
    private IReadOnlyList<TextComparisonRow> _pageLines = [];
    private long _top;
    private int _rows = 1;
    private long _caret;
    private CompareSide _caretSide;
    private Reveal _reveal;
    private bool _isEditing;
    private CompareChoices _choices = Choices;
    private bool _binary;
    private ViewerEncoding? _leftEncoding;
    private ViewerEncoding? _rightEncoding;
    private string _findText = string.Empty;
    private bool _matchCase;
    private bool _wholeWords;
    private bool _hexBytes;
    private ComparisonTextMatch? _found;
    private BinaryComparisonMatch? _foundBytes;
    // The line that the first Resync chose, until Resync on the other side pairs it; any new revision forgets it.
    private ChosenLine? _chosen;
    private bool _isClosed;

    /// <param name="startNotice">What the start of pSyCo could not use, for a window that a command line opened.</param>
    internal CompareDocument(CompareTargets.Pair pair, string? startNotice = null)
    {
        _pair = pair;
        _startNotice = startNotice;
        Next = new(() => GoToDifference(NextDifference), () => IsShown && NextDifference < NavigableCount);
        Previous = new(() => GoToDifference(PreviousDifference), () => IsShown && PreviousDifference >= 0);
        Retry = new(() => _ = Work.ObserveAsync(OpenAsync()), () => !_isClosed && State == CompareState.Failed);
        CopyToLeft = new(() => _ = Work.ObserveAsync(MergeAsync(CompareSide.Right)), () => CanMergeTo(CompareSide.Left));
        CopyToRight = new(() => _ = Work.ObserveAsync(MergeAsync(CompareSide.Left)), () => CanMergeTo(CompareSide.Right));
        Undo = new(() => _ = Work.ObserveAsync(UndoAsync()), () => CanUndo);
        Redo = new(() => _ = Work.ObserveAsync(RedoAsync()), () => CanRedo);
        Swap = new(SwapSides, () => CanChangeComparison);
        FindNext = new(() => _ = Work.ObserveAsync(FindAsync(backward: false)), () => IsShown && _findText.Length > 0);
        FindPrevious = new(() => _ = Work.ObserveAsync(FindAsync(backward: true)), () => IsShown && _findText.Length > 0);
        ClearResync = new(() => _ = Work.ObserveAsync(ClearResyncAsync()),
            () => IsShown && !IsSaving && (_chosen is not null || Text?.Pairs.IsEmpty == false));
    }

    /// <summary>
    /// The choices that the next Compare window of this process starts with, as the person last set them. The main
    /// window reads them from the view state and saves them with it; a <c>--compare</c> process only reads them.
    /// </summary>
    internal static CompareChoices Choices { get; set; } = CompareChoices.Default;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string LeftPath => _pair.Left;

    public string RightPath => _pair.Right;

    /// <summary>The files' names, each with <c>*</c> before it while it has unsaved changes, as Notepad shows it.</summary>
    public string Title => Strings.Format("compare", "title",
        (IsLeftChanged ? "*" : "") + NameOf(LeftPath), (IsRightChanged ? "*" : "") + NameOf(RightPath));

    internal CompareState State { get; private set; }

    public bool IsShown => !_isClosed && State == CompareState.Shown;

    public string EmptyTitle => State switch
    {
        CompareState.Comparing => Strings.Get("compare", "comparing"),
        CompareState.Failed when _failedPath is { } path => Strings.Format("compare", "read_failed", NameOf(path)),
        CompareState.Failed => Strings.Get("compare", "compare_failed"),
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
                return Session.Result is ContentComparison.Binary
                    ? Strings.Get("compare", "identical")
                    : Strings.Get("compare", "no_differences");
            var at = DifferenceContaining(_caret);
            return at >= 0 ? Strings.Format("compare", "difference_of", at + 1, count)
                : Strings.FormatCount("compare", "differences", count);
        }
    }

    /// <summary>What the last act did or could not do, why the files compare as they do, and what could not be read.</summary>
    public string Notice
    {
        get
        {
            List<string> parts = [];
            if (_notice is not null && Words(_notice) is { Length: > 0 } words)
                parts.Add(words);
            if (_startNotice is not null)
                parts.Add(_startNotice);
            if (_readFailure is not null)
                parts.Add(Strings.Format("compare", "read_again_failed", _readFailure));
            if (IsShown)
            {
                switch (Session.Result)
                {
                    case ContentComparison.Binary binary:
                        parts.Add(binary.Reason switch
                        {
                            BinaryComparisonReason.Requested => Strings.Get("compare", "hex_requested"),
                            BinaryComparisonReason.TextSizeLimit =>
                                Strings.Format("compare", "hex_size_limit", TextComparison.MaxTextBytes / (1024 * 1024)),
                            BinaryComparisonReason.TextLineLimit =>
                                Strings.Format("compare", "hex_line_limit", TextComparison.MaxTextLines),
                            _ => Strings.Get("compare", "hex_binary")
                        });
                        if (binary.Result.Differences.Length < binary.Result.DifferenceCount)
                            parts.Add(Strings.Format("compare", "hex_reach", binary.Result.Differences.Length));
                        break;
                    case ContentComparison.Text { Result.AlignmentLimited: true }:
                        parts.Add(Strings.Get("compare", "alignment_limited"));
                        break;
                }
                // The rules decide which lines differ, so the person reads them beside the result.
                if (Session.Result is ContentComparison.Text)
                {
                    var rule = (_choices.CaseSensitive, _choices.IgnoreRepeatedSpaces) switch
                    {
                        (false, true) => Strings.Get("compare", "ignores_case_and_spaces"),
                        (false, false) => Strings.Get("compare", "ignores_case"),
                        (true, true) => Strings.Get("compare", "ignores_spaces"),
                        _ => null
                    };
                    if (rule is not null)
                        parts.Add(rule);
                }
                // A pair that Resync made overrides the match, so the person sees that it holds.
                if (Text is { Pairs.IsEmpty: false } paired)
                    parts.Add(Strings.FormatCount("compare", "paired_lines", paired.Pairs.Length));
            }
            return string.Join(" ", parts);
        }
    }

    public ViewerNoticeKind NoticeKind => _notice is null ? ViewerNoticeKind.None : _noticeKind;

    /// <summary>The first row on screen, for the scroll bar.</summary>
    public long Top => _top;

    public int Rows => _rows;

    public long MaxTop => Math.Max(0, ShownCount - _rows);

    public bool CanScroll => MaxTop > 0;

    /// <summary>The caret's row on screen, counted from the page's first row, or -1 while it is not on screen.</summary>
    public int CaretPageRow => IsShown ? Array.IndexOf(_pageRows, _caret) : -1;

    public CompareSide CaretSide => _caretSide;

    public bool IsLeftChanged => IsChanged(CompareSide.Left);

    public bool IsRightChanged => IsChanged(CompareSide.Right);

    public bool HasChanges => IsLeftChanged || IsRightChanged;

    public bool IsSaving => _session?.IsSaving == true;

    public bool CanSave => IsShown && HasChanges && !IsSaving;

    public bool CanSaveLeft => IsShown && IsLeftChanged && !IsSaving;

    public bool CanSaveRight => IsShown && IsRightChanged && !IsSaving;

    public bool CanUndo => IsShown && !IsSaving && Text?.CanUndo == true;

    public bool CanRedo => IsShown && !IsSaving && Text?.CanRedo == true;

    /// <summary>Some side of a text comparison takes typing.</summary>
    public bool CanEdit => IsShown && Text is { } text &&
        (text.Left.ReadOnlyReason is null || text.Right.ReadOnlyReason is null);

    /// <summary>Edit mode: the person types in either side and copies differences between them.</summary>
    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            if (value == _isEditing || (value && !CanEdit))
            {
                Raise(nameof(IsEditing));
                return;
            }
            _isEditing = value;
            Raise(nameof(IsEditing));
            RefreshCommands();
        }
    }

    /// <summary>Comparing again reads the files, which would lose unsaved changes, so it waits until there are none.</summary>
    public bool CanChangeComparison => !_isClosed && State != CompareState.Comparing && !HasChanges && !IsSaving;

    public bool CanUseTextOptions => CanChangeComparison && _session?.Result is not ContentComparison.Binary;

    public bool CaseSensitive
    {
        get => _choices.CaseSensitive;
        set
        {
            if (value != _choices.CaseSensitive && CanUseTextOptions)
            {
                Choose(choices => choices with { CaseSensitive = value });
                CompareAgain();
            }
            Raise(nameof(CaseSensitive));
        }
    }

    public bool IgnoreRepeatedSpaces
    {
        get => _choices.IgnoreRepeatedSpaces;
        set
        {
            if (value != _choices.IgnoreRepeatedSpaces && CanUseTextOptions)
            {
                Choose(choices => choices with { IgnoreRepeatedSpaces = value });
                CompareAgain();
            }
            Raise(nameof(IgnoreRepeatedSpaces));
        }
    }

    public bool IsHex => _session is { } session ? session.Result is ContentComparison.Binary : _binary;

    /// <summary>Text would compare files over the limits, or files that hold binary data, as Hex again.</summary>
    public bool CanChooseHex => CanChangeComparison &&
        _session?.Result is not ContentComparison.Binary { Reason: not BinaryComparisonReason.Requested };

    public bool CompareAsHex
    {
        get => IsHex;
        set
        {
            if (value != IsHex && CanChooseHex)
            {
                _binary = value;
                CompareAgain();
            }
            Raise(nameof(CompareAsHex));
        }
    }

    public bool CanChooseEncoding => CanChangeComparison && _session?.Result is not ContentComparison.Binary
    {
        Reason: BinaryComparisonReason.TextSizeLimit or BinaryComparisonReason.TextLineLimit
    };

    /// <summary>The encoding each side is read in, while the files compare as text.</summary>
    public ViewerEncoding? LeftEncoding => _session is { Result: ContentComparison.Text } session ? session.LeftEncoding : null;

    /// <inheritdoc cref="LeftEncoding"/>
    public ViewerEncoding? RightEncoding => _session is { Result: ContentComparison.Text } session ? session.RightEncoding : null;

    public bool OnlyDifferences
    {
        get => _choices.OnlyDifferences;
        set
        {
            if (value == _choices.OnlyDifferences)
                return;
            Choose(choices => choices with { OnlyDifferences = value });
            Raise(nameof(OnlyDifferences));
            ShowPage(Reveal.Match);
        }
    }

    /// <summary>The rows that show around each difference while only differences show.</summary>
    public double Context
    {
        get => _choices.Context;
        set
        {
            var context = double.IsNaN(value) ? _choices.Context
                : (int)Math.Clamp(Math.Round(value), 0, CompareChoices.MaxContext);
            if (context != _choices.Context)
            {
                Choose(choices => choices with { Context = context });
                if (_choices.OnlyDifferences)
                    ShowPage(Reveal.Match);
            }
            Raise(nameof(Context));
        }
    }

    public string FindText
    {
        get => _findText;
        set
        {
            if (value == _findText)
                return;
            _findText = value;
            _found = null;
            _foundBytes = null;
            Raise(nameof(FindText));
            FindNext.Refresh();
            FindPrevious.Refresh();
        }
    }

    public bool MatchCase
    {
        get => _matchCase;
        set
        {
            _matchCase = value;
            Raise(nameof(MatchCase));
        }
    }

    public bool WholeWords
    {
        get => _wholeWords;
        set
        {
            _wholeWords = value;
            Raise(nameof(WholeWords));
        }
    }

    /// <summary>In a Hex comparison, Find looks for bytes typed as hex pairs, such as 4D 5A, as the Viewer's Find does.</summary>
    public bool HexBytes
    {
        get => _hexBytes;
        set
        {
            _hexBytes = value;
            _foundBytes = null;
            Raise(nameof(HexBytes));
            Raise(nameof(CanUseTextFindOptions));
        }
    }

    /// <summary>Match case and Whole words apply, because Find looks for text.</summary>
    public bool CanUseTextFindOptions => !(_hexBytes && IsHex);

    internal bool HasFindQuery => _findText.Length > 0;

    public OperationCommand Next { get; }

    public OperationCommand Previous { get; }

    public OperationCommand Retry { get; }

    public OperationCommand CopyToLeft { get; }

    public OperationCommand CopyToRight { get; }

    public OperationCommand Undo { get; }

    public OperationCommand Redo { get; }

    public OperationCommand Swap { get; }

    public OperationCommand FindNext { get; }

    public OperationCommand FindPrevious { get; }

    /// <summary>Forgets the line that Resync chose and the lines it paired, and aligns the files again.</summary>
    public OperationCommand ClearResync { get; }

    private CompareSession Session => _session ?? throw new InvalidOperationException("No comparison shows.");

    private TextComparison? Text => _session?.Result is ContentComparison.Text text ? text.Result : null;

    private long RowCount => !IsShown ? 0 : Session.Result switch
    {
        ContentComparison.Text text => text.Result.RowCount,
        ContentComparison.Binary binary => binary.Result.RowCount,
        _ => 0
    };

    private long ShownCount => !IsShown ? 0 : _choices.OnlyDifferences ? _shown?.Count ?? 0 : RowCount;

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

    private int NextDifference => DifferencesFrom(_caret);

    private int PreviousDifference
    {
        get
        {
            var at = DifferenceContaining(_caret);
            return at >= 0 ? at - 1 : DifferencesFrom(_caret) - 1;
        }
    }

    internal OperationCommand ChooseEncoding(CompareSide side, ViewerEncoding encoding)
    {
        if (!_encodingCommands.TryGetValue((side, encoding), out var command))
        {
            _encodingCommands[(side, encoding)] = command = new(() =>
            {
                if (side == CompareSide.Left)
                    _leftEncoding = encoding;
                else
                    _rightEncoding = encoding;
                // An encoding is a request to read the file as text, as in the Viewer.
                _binary = false;
                CompareAgain();
            }, () => CanChooseEncoding);
        }
        return command;
    }

    /// <summary>Compares the two files and shows the first difference; a comparison that shows is replaced.</summary>
    internal async Task OpenAsync()
    {
        if (_isClosed)
            return;
        var previous = _open;
        await using var request = new ReadCancellation();
        _open = request;
        previous?.Cancel();
        var old = _session;
        DetachSession();
        SetState(CompareState.Comparing);
        CompareSession? opened = null;
        try
        {
            if (old is not null)
                await old.DisposeAsync();
            var options = new TextComparisonOptions(_leftEncoding, _rightEncoding, _choices.CaseSensitive,
                _choices.IgnoreRepeatedSpaces);
            opened = await CompareSession.OpenAsync(_pair, options, _binary, request.Token);
            if (_open != request)
                return;
            _session = opened;
            opened = null;
            _session.Changed += OnSessionChanged;
            _top = 0;
            _caret = 0;
            if (Text is not { } text || (text.Left.ReadOnlyReason is not null && text.Right.ReadOnlyReason is not null))
                _isEditing = false;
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

    /// <summary>Moves the caret by rows that show, and the page with it when it would leave the screen.</summary>
    internal void MoveCaret(long rows)
    {
        if (!IsShown || ShownCount == 0)
            return;
        var view = Math.Clamp(ViewOf(_caret) + rows, 0, ShownCount - 1);
        SetCaret(RowOf(view), _caretSide);
        if (view < _top)
            ScrollTo(view);
        else if (view >= _top + _rows)
            ScrollTo(view - _rows + 1);
    }

    internal void MoveCaretToStart() => MoveCaret(-ShownCount);

    internal void MoveCaretToEnd() => MoveCaret(ShownCount);

    /// <summary>Puts the caret in a row on screen, on the side the person pointed at.</summary>
    internal void PlaceCaret(CompareSide side, int pageRow)
    {
        if (!IsShown || pageRow < 0 || pageRow >= _pageRows.Length)
            return;
        SetCaret(_pageRows[pageRow], side);
    }

    /// <summary>The side that has the focus has the caret.</summary>
    internal void FocusSide(CompareSide side)
    {
        if (side != _caretSide)
            SetCaret(_caret, side);
    }

    /// <summary>F6: turns edit mode on or off, or says why the files cannot be edited.</summary>
    internal void ToggleEditing()
    {
        if (!IsShown)
            return;
        if (Text is not { } text)
            SetNotice(new Note.HexReadOnly(), ViewerNoticeKind.Warning);
        else if (!CanEdit)
            SetNotice(new Note.ReadOnly(CompareSide.Left, text.Left.ReadOnlyReason!.Value), ViewerNoticeKind.Warning);
        else
            IsEditing = !_isEditing;
    }

    /// <summary>Alt+Left and Alt+Right: copies the caret's difference, or says why it cannot.</summary>
    internal void Copy(CompareSide source)
    {
        var target = Other(source);
        if (!IsShown)
            return;
        if (Text is not { } text)
            SetNotice(new Note.HexReadOnly(), ViewerNoticeKind.Warning);
        else if (!_isEditing)
            SetNotice(new Note.EditToCopy(), ViewerNoticeKind.Warning);
        else if (Document(text, target).ReadOnlyReason is { } reason)
            SetNotice(new Note.ReadOnly(target, reason), ViewerNoticeKind.Warning);
        else if (DifferenceContaining(_caret) < 0)
            SetNotice(new Note.CaretOutsideDifference(), ViewerNoticeKind.Warning);
        else
            (source == CompareSide.Left ? CopyToRight : CopyToLeft).Execute(null);
    }

    /// <summary>Ctrl+Z: undoes the last change, or says why it cannot.</summary>
    internal void UndoChange()
    {
        if (IsShown && Text is null)
            SetNotice(new Note.HexReadOnly(), ViewerNoticeKind.Warning);
        else
            Undo.Execute(null);
    }

    /// <summary>
    /// Ctrl+R: chooses the caret's line on its side. With a line chosen on the other side, pairs the two lines, so they
    /// share a row and the lines before and after them are aligned again; the pairs hold until the text changes.
    /// </summary>
    internal void Resync()
    {
        if (!IsShown)
            return;
        if (Text is not { } text)
        {
            SetNotice(new Note.ResyncNeedsText(), ViewerNoticeKind.Warning);
            return;
        }
        var row = (int)Math.Min(_caret, text.RowCount);
        var line = text.LineAt(_caretSide, row);
        if (row >= text.RowCount || text.LineAt(_caretSide, row + 1) == line)
        {
            SetNotice(new Note.NoLine(_caretSide), ViewerNoticeKind.Warning);
            return;
        }
        if (_chosen is not { } chosen || chosen.Side == _caretSide || !ReferenceEquals(chosen.Revision, text))
        {
            _chosen = new(text, _caretSide, line + 1);
            SetNotice(new Note.LineChosen(_caretSide, line + 1), ViewerNoticeKind.None);
            ClearResync.Refresh();
            ShowPage();
            return;
        }
        _chosen = null;
        var pair = _caretSide == CompareSide.Left ? new TextLinePair(line + 1, chosen.Number) : new(chosen.Number, line + 1);
        _ = Work.ObserveAsync(PairAsync(text, pair));
    }

    private async Task PairAsync(TextComparison text, TextLinePair pair)
    {
        var session = Session;
        try
        {
            if (await session.ResyncAsync(text, pair))
            {
                SetNotice(new Note.Paired(pair), ViewerNoticeKind.None);
                // A pair that holds already gives no new revision, so the page is read again to drop the chosen mark.
                ShowPage();
            }
            else if (_session == session)
                SetNotice(new Note.RowsChanged(), ViewerNoticeKind.Warning);
        }
        catch (Exception error) when (error is ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private async Task ClearResyncAsync()
    {
        var hadChosen = _chosen is not null;
        _chosen = null;
        ClearResync.Refresh();
        if (Text is not { Pairs.IsEmpty: false } text)
        {
            if (hadChosen)
                ShowPage();
            return;
        }
        var session = Session;
        try
        {
            if (!await session.ClearPairsAsync(text) && _session == session)
                SetNotice(new Note.RowsChanged(), ViewerNoticeKind.Warning);
        }
        catch (Exception error) when (error is ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    /// <summary>The line the person types in; null while none is open.</summary>
    internal CompareRowEdit? OpenLine { get; private set; }

    /// <summary>The text of <see cref="OpenLine"/> as typed so far. It counts as an unsaved change before it is in its row.</summary>
    internal string LineText
    {
        get => _lineText;
        set
        {
            if (_lineText == value)
                return;
            var wasTyped = IsLineTyped;
            _lineText = value;
            if (wasTyped != IsLineTyped)
                RaiseChanges();
        }
    }

    private bool IsLineTyped => OpenLine is { } line && _lineText.ReplaceLineEndings("\n") != line.Text;

    private bool IsChanged(CompareSide side) => Text is { } text && Document(text, side).IsModified ||
        IsLineTyped && OpenLine!.Side == side || _entering.Contains(side);

    /// <summary>Opens the caret's line to type in, with <paramref name="typed"/> at its end, or says why that side takes no
    /// typing.</summary>
    internal void BeginEdit(string? typed = null)
    {
        if (OpenLine is not null || ReadCaretLine() is not { } line)
            return;
        _lineText = line.Text + typed;
        OpenLine = line;
        Raise(nameof(OpenLine));
        RaiseChanges();
    }

    /// <summary>Closes the open line and puts its text in its row. Does nothing while no line is open.</summary>
    internal async Task EnterLineAsync()
    {
        if (OpenLine is not { } line)
            return;
        var text = _lineText;
        // Until the row has the text, the side still counts as changed, so Save does not go off under the pointer.
        var isTyped = IsLineTyped;
        if (isTyped)
            _entering.Add(line.Side);
        CloseLine();
        if (!isTyped)
            return;
        try
        {
            await CommitEditAsync(line, text);
        }
        finally
        {
            _entering.Remove(line.Side);
            RaiseChanges();
        }
    }

    /// <summary>Closes the open line without its text.</summary>
    internal void DropLine()
    {
        if (OpenLine is not null)
            CloseLine();
    }

    private void CloseLine()
    {
        OpenLine = null;
        Raise(nameof(OpenLine));
        RaiseChanges();
    }

    private CompareRowEdit? ReadCaretLine()
    {
        if (!IsShown)
            return null;
        if (Text is not { } text)
        {
            SetNotice(new Note.HexReadOnly(), ViewerNoticeKind.Warning);
            return null;
        }
        if (!_isEditing)
        {
            SetNotice(new Note.EditToType(), ViewerNoticeKind.Warning);
            return null;
        }
        if (Document(text, _caretSide).ReadOnlyReason is { } reason)
        {
            SetNotice(new Note.ReadOnly(_caretSide, reason), ViewerNoticeKind.Warning);
            return null;
        }
        var pageRow = CaretPageRow;
        if (pageRow < 0 || !ReferenceEquals(_shownResult, Session.Result) || pageRow >= _pageLines.Count)
            return null;
        var line = _caretSide == CompareSide.Left ? _pageLines[pageRow].Left : _pageLines[pageRow].Right;
        return new(text, _caretSide, (int)_pageRows[pageRow], pageRow, line?.Text.ToString() ?? string.Empty);
    }

    /// <summary>Puts the typed text in the row; the engine aligns the rows again on a worker.</summary>
    private async Task CommitEditAsync(CompareRowEdit edit, string text)
    {
        text = text.ReplaceLineEndings("\n");
        if (text == edit.Text || _session is not { } session || _isClosed)
            return;
        try
        {
            if (await session.EditRowAsync(edit.Revision, edit.Side, edit.Row, text))
                SetNotice(null, ViewerNoticeKind.None);
            else if (_session == session)
                SetNotice(new Note.RowsChanged(), ViewerNoticeKind.Warning);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            if (_session == session)
                SetNotice(new Note.ChangeFailed(edit.Side, error.Message), ViewerNoticeKind.Error);
        }
        catch (Exception error) when (error is ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    /// <summary>Saves the sides that have a target, and says in the status line what happened to each.</summary>
    internal async Task<CompareSaveResult> SaveAsync(ComparisonSaveTarget? left, ComparisonSaveTarget? right)
    {
        if (left is null && right is null)
            return new(true, []);
        if (!IsShown || _session is not { Result: ContentComparison.Text, IsSaving: false } session)
            return new(false, []);
        SetNotice(new Note.Saving(), ViewerNoticeKind.Progress);
        ComparisonSaveReport report;
        try
        {
            report = await session.SaveAsync(left, right);
        }
        // InvalidOperationException includes a session that closed meanwhile.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or OperationCanceledException)
        {
            if (_session == session)
                SetNotice(new Note.SaveFailed(error.Message), ViewerNoticeKind.Error);
            return new(false, []);
        }
        if (_session != session)
            return new(false, []);

        List<CompareSide> changedOnDisk = [];
        var saved = true;
        foreach (var (side, outcome) in new[] { (CompareSide.Left, report.Left), (CompareSide.Right, report.Right) })
        {
            if (outcome is ComparisonSave.SourceChanged)
                changedOnDisk.Add(side);
            else if (outcome is not (null or ComparisonSave.Saved))
                saved = false;
        }
        SetNotice(new Note.Saved(report, session.LeftEncoding, session.RightEncoding), !saved ? ViewerNoticeKind.Error
            : changedOnDisk.Count > 0 ? ViewerNoticeKind.Warning : ViewerNoticeKind.None);
        return new(saved, changedOnDisk);
    }

    /// <summary>Ctrl+S: saves each side with unsaved changes to its own file.</summary>
    internal Task<CompareSaveResult> SaveChangesAsync() => SaveAsync(
        Text?.Left.IsModified == true ? new ComparisonSaveTarget.Original() : null,
        Text?.Right.IsModified == true ? new ComparisonSaveTarget.Original() : null);

    /// <summary>Whether a side has unsaved text once the open line is in its row and the edits and the save that run have ended.</summary>
    internal async Task<bool> HasUnsavedChangesAsync()
    {
        await EnterLineAsync();
        return !_isClosed && _session is { } session && await session.CheckUnsavedChangesAsync();
    }

    internal string PathOf(CompareSide side) => side == CompareSide.Left ? LeftPath : RightPath;

    /// <summary>The names of the files with unsaved changes, for the question that asks to save them.</summary>
    internal string ChangedNames => (IsLeftChanged, IsRightChanged) switch
    {
        (true, true) => Strings.Format("compare", "names_and", NameOf(LeftPath), NameOf(RightPath)),
        (true, false) => NameOf(LeftPath),
        _ => NameOf(RightPath)
    };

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
        DetachSession();
        return session?.DisposeAsync().AsTask() ?? Task.CompletedTask;
    }

    /// <summary>Changes one choice here and for the next window; another open window keeps its own choices.</summary>
    private void Choose(Func<CompareChoices, CompareChoices> change)
    {
        _choices = change(_choices);
        Choices = change(Choices);
    }

    private void CompareAgain()
    {
        if (!CanChangeComparison)
            return;
        _ = Work.ObserveAsync(OpenAsync());
    }

    private void SwapSides()
    {
        _pair = new(_pair.Right, _pair.Left);
        (_leftEncoding, _rightEncoding) = (_rightEncoding, _leftEncoding);
        CompareAgain();
    }

    private bool CanMergeTo(CompareSide target) =>
        _isEditing && IsShown && !IsSaving && Text is { } text && Document(text, target).ReadOnlyReason is null &&
        DifferenceContaining(_caret) >= 0;

    private async Task MergeAsync(CompareSide source)
    {
        if (!CanMergeTo(Other(source)) || Text is not { } text)
            return;
        var session = Session;
        try
        {
            if (await session.MergeAsync(text, source, text.Differences[DifferenceContaining(_caret)]))
                SetNotice(new Note.CopiedTo(Other(source)), ViewerNoticeKind.None);
            else if (_session == session)
                SetNotice(new Note.RowsChanged(), ViewerNoticeKind.Warning);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            if (_session == session)
                SetNotice(new Note.CopyFailed(Other(source), error.Message), ViewerNoticeKind.Error);
        }
        catch (Exception error) when (error is ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private async Task UndoAsync()
    {
        if (!CanUndo)
            return;
        var session = Session;
        try
        {
            await session.UndoAsync();
            if (_session == session)
                SetNotice(new Note.Undid(), ViewerNoticeKind.None);
        }
        catch (Exception error) when (error is ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private async Task RedoAsync()
    {
        if (!CanRedo)
            return;
        var session = Session;
        try
        {
            await session.RedoAsync();
            if (_session == session)
                SetNotice(new Note.Redid(), ViewerNoticeKind.None);
        }
        catch (Exception error) when (error is ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private async Task FindAsync(bool backward)
    {
        if (!IsShown || _findText.Length == 0)
            return;
        if (Session.Result is ContentComparison.Binary binary)
        {
            await FindBytesAsync(binary.Result, backward);
            return;
        }
        if (Text is not { } text)
            return;
        if (_findText.Length > ViewerFile.MaxFindTextLength)
        {
            SetNotice(new Note.FindLimit(), ViewerNoticeKind.Warning);
            return;
        }
        var session = Session;
        var query = new TextFindQuery(_findText, _matchCase, _wholeWords);
        var direction = backward ? ViewerFindDirection.Backward : ViewerFindDirection.Forward;
        var caret = _found is { } last && last.Row == _caret && last.Side == _caretSide
            ? After(last)
            : new ComparisonCaret(_caretSide, (int)Math.Min(_caret, text.RowCount), backward ? int.MaxValue : 0);
        // Find searches every line; a match in a row that "Show only differences" hides is passed over.
        var seen = new HashSet<ComparisonTextMatch>();
        try
        {
            while (true)
            {
                var match = await session.FindAsync(text, query, caret, direction);
                if (_session != session || _isClosed)
                    return;
                if (match is not { } found || (!IsRowShown(found.Row) && !seen.Add(found)))
                {
                    SetNotice(new Note.NotFound(_findText), ViewerNoticeKind.Warning);
                    return;
                }
                if (!IsRowShown(found.Row))
                {
                    caret = After(found);
                    continue;
                }
                _found = found;
                SetNotice(null, ViewerNoticeKind.None);
                SetCaret(found.Row, found.Side);
                ShowPage(Reveal.Match);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // A newer search or a new revision replaced this one.
        }
        catch (ObjectDisposedException)
        {
        }

        ComparisonCaret After(ComparisonTextMatch match) =>
            new(match.Side, match.Row, backward ? match.Mark.Start : match.Mark.Start + match.Mark.Length);
    }

    /// <summary>
    /// Find in a Hex comparison: hex pairs, or text in each file's own encoding, from the caret's row, then in the
    /// other side. The engine reads the files a block at a time on a worker, so a file of any size never loads whole.
    /// </summary>
    private async Task FindBytesAsync(BinaryComparison binary, bool backward)
    {
        ViewerHexPattern? pattern = null;
        if (_hexBytes && !ViewerHexPattern.TryParse(_findText, out pattern))
        {
            SetNotice(new Note.HexPairs(), ViewerNoticeKind.Warning);
            return;
        }
        if (pattern is null && _findText.Length > ViewerFile.MaxFindTextLength)
        {
            SetNotice(new Note.FindLimit(), ViewerNoticeKind.Warning);
            return;
        }
        var session = Session;
        var query = new TextFindQuery(_findText, _matchCase, _wholeWords);
        var direction = backward ? ViewerFindDirection.Backward : ViewerFindDirection.Forward;
        // Backward includes the caret's row, as text Find includes the caret's line.
        var (side, offset) = _foundBytes is { } last && last.Row == _caret && last.Side == _caretSide
            ? (last.Side, backward ? last.Start : last.End)
            : (_caretSide, (_caret + (backward ? 1 : 0)) * ViewerHexRow.Width);
        var seen = new HashSet<BinaryComparisonMatch>();
        try
        {
            while (true)
            {
                var (from, at) = (side, offset);
                var match = await session.FindAsync(binary, (shown, token) => pattern is not null
                    ? shown.FindAsync(pattern, from, at, direction, token)
                    : shown.FindAsync(query, from, at, direction, token));
                if (_session != session || _isClosed)
                    return;
                if (match is not { } found || (!IsRowShown(found.Row) && !seen.Add(found)))
                {
                    SetNotice(new Note.NotFound(_findText), ViewerNoticeKind.Warning);
                    return;
                }
                if (!IsRowShown(found.Row))
                {
                    (side, offset) = (found.Side, backward ? found.Start : found.End);
                    continue;
                }
                _foundBytes = found;
                SetNotice(null, ViewerNoticeKind.None);
                SetCaret(found.Row, found.Side);
                ShowPage(Reveal.Match);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // A newer search or another comparison replaced this one.
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_session == session)
                SetNotice(new Note.FindFailed(error.Message), ViewerNoticeKind.Error);
        }
    }

    private void GoToDifference(int index)
    {
        if (index < 0 || index >= NavigableCount)
            return;
        SetCaret(DifferenceAt(index).First, _caretSide);
        ShowPage(Reveal.Difference);
    }

    private void SetCaret(long row, CompareSide side)
    {
        _caret = row;
        _caretSide = side;
        Raise(nameof(CaretPageRow));
        Raise(nameof(CaretSide));
        Raise(nameof(Summary));
        RefreshCommands();
    }

    private (long First, long Count) DifferenceAt(int index) => Session.Result switch
    {
        ContentComparison.Text text => (text.Result.Differences[index].FirstRow, text.Result.Differences[index].Count),
        ContentComparison.Binary binary => (binary.Result.Differences[index].FirstRow, binary.Result.Differences[index].RowCount),
        _ => throw new InvalidOperationException()
    };

    /// <returns>How many differences start at or before <paramref name="row"/>.</returns>
    private int DifferencesFrom(long row)
    {
        var low = 0;
        var high = NavigableCount;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (DifferenceAt(middle).First <= row)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    private int DifferenceContaining(long row)
    {
        if (!IsShown)
            return -1;
        var index = DifferencesFrom(row) - 1;
        if (index < 0)
            return -1;
        var (first, count) = DifferenceAt(index);
        return row < first + count ? index : -1;
    }

    private long RowOf(long view) => _choices.OnlyDifferences && _shown is { } shown ? shown.RowAt(view) : view;

    private long ViewOf(long row) => _choices.OnlyDifferences && _shown is { } shown ? shown.NearestView(row) : row;

    private bool IsRowShown(long row) => !_choices.OnlyDifferences || _shown is not { } shown || shown.ViewOf(row) >= 0;

    private void ShowPage(Reveal reveal = Reveal.None)
    {
        if (reveal > _reveal)
            _reveal = reveal;
        _ = Work.ObserveAsync(ReadPageAsync());
    }

    private async Task ReadPageAsync()
    {
        if (_isClosed || _session is not { } session)
            return;
        var previous = _read;
        await using var request = new ReadCancellation();
        _read = request;
        previous?.Cancel();
        var result = session.Result;
        var found = _found;
        var foundBytes = _foundBytes;
        var chosen = _chosen;
        try
        {
            var context = _choices.Context;
            var shown = !_choices.OnlyDifferences ? _shown
                : _shown is { } known && known.Matches(result, context) ? known
                : await ShownRows.ReadAsync(result, context, request.Token);
            if (_read != request)
                return;
            _shown = shown;
            ApplyReveal();
            _top = Math.Clamp(_top, 0, MaxTop);
            var segments = Segments(_top, _rows);
            var read = result switch
            {
                ContentComparison.Text text => await TextPageAsync(text.Result, segments, found, chosen, request.Token),
                ContentComparison.Binary binary => await HexPageAsync(binary.Result, segments, foundBytes, request.Token),
                _ => new PageRead(ComparePage.Empty, [], [])
            };
            if (_read != request)
                return;
            _shownResult = result;
            _pageRows = read.Rows;
            _pageLines = read.Lines;
            // Rows that move under an open line would put its text in another row.
            _ = Work.ObserveAsync(EnterLineAsync());
            Page = read.Page with { Top = _top };
            Raise(nameof(Page));
            Raise(nameof(CaretPageRow));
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
            _readFailure = error.Message;
            Raise(nameof(Notice));
        }
        finally
        {
            if (_read == request)
                _read = null;
        }
    }

    private void ApplyReveal()
    {
        var reveal = _reveal;
        _reveal = Reveal.None;
        if (reveal == Reveal.None || ShownCount == 0)
            return;
        var view = ViewOf(_caret);
        if (reveal == Reveal.Difference || view < _top || view >= _top + _rows)
            _top = view - ContextRows;
    }

    /// <summary>The runs of comparison rows that the rows on screen show, each at most a page long.</summary>
    private List<(long First, int Count)> Segments(long top, int rows)
    {
        List<(long First, int Count)> segments = [];
        var end = Math.Min(ShownCount, top + rows);
        for (var view = top; view < end;)
        {
            var run = _choices.OnlyDifferences && _shown is { } shown ? shown.RunFrom(view) : end - view;
            var count = (int)Math.Min(run, end - view);
            segments.Add((RowOf(view), count));
            view += count;
        }
        return segments;
    }

    private static async Task<PageRead> TextPageAsync(TextComparison text, List<(long First, int Count)> segments,
        ComparisonTextMatch? found, ChosenLine? chosen, CancellationToken token)
    {
        List<TextComparisonRow> lines = [];
        List<long> rows = [];
        foreach (var (first, count) in segments)
        {
            var part = await text.ReadPageAsync((int)first, count, token).ConfigureAwait(false);
            lines.AddRange(part);
            for (var row = 0; row < part.Count; row++)
                rows.Add(first + row);
        }
        var width = Math.Max(text.Left.Lines.Length, text.Right.Lines.Length).ToString(CultureInfo.InvariantCulture).Length;
        var left = new SidePage();
        var right = new SidePage();
        List<int> differing = [];
        List<int> leftChosen = [];
        List<int> rightChosen = [];
        // Resync makes few pairs, so a set of them costs nothing per row.
        var pairs = text.Pairs.IsEmpty ? null : text.Pairs.ToHashSet();
        var chosenLine = chosen is { } line && ReferenceEquals(line.Revision, text) ? line : null;
        for (var row = 0; row < lines.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            var (leftLine, rightLine) = (lines[row].Left, lines[row].Right);
            if (lines[row].Differs)
                differing.Add(row);
            if (leftLine is { } a && rightLine is { } b && pairs?.Contains(new(a.Number, b.Number)) == true)
            {
                leftChosen.Add(row);
                rightChosen.Add(row);
            }
            else if (chosenLine is { } choice &&
                     (choice.Side == CompareSide.Left ? leftLine : rightLine)?.Number == choice.Number)
                (choice.Side == CompareSide.Left ? leftChosen : rightChosen).Add(row);
            var match = found is { } at && at.Row == rows[row] ? at : (ComparisonTextMatch?)null;
            left.AddLine(leftLine, width, match is { Side: CompareSide.Left } ? match.Value.Mark : null);
            right.AddLine(rightLine, width, match is { Side: CompareSide.Right } ? match.Value.Mark : null);
        }
        return new(new(0, left.Text, right.Text, left.Marks, right.Marks, differing, left.Found, right.Found, leftChosen,
            rightChosen), [.. rows], lines);
    }

    private static async Task<PageRead> HexPageAsync(BinaryComparison binary, List<(long First, int Count)> segments,
        BinaryComparisonMatch? found, CancellationToken token)
    {
        var left = new SidePage();
        var right = new SidePage();
        List<int> differing = [];
        List<long> rows = [];
        foreach (var (first, count) in segments)
        {
            var page = await binary.ReadPageAsync(first, count, token).ConfigureAwait(false);
            for (var row = 0; row < page.Count; row++)
            {
                if (page[row].ChangedBytes != 0)
                    differing.Add(rows.Count);
                rows.Add(first + row);
                left.AddHex(page[row].Left, page[row].ChangedBytes, found is { Side: CompareSide.Left } ? found : null);
                right.AddHex(page[row].Right, page[row].ChangedBytes, found is { Side: CompareSide.Right } ? found : null);
            }
        }
        return new(new(0, left.Text, right.Text, left.Marks, right.Marks, differing, left.Found, right.Found, [], []),
            [.. rows], []);
    }

    private void OnSessionChanged(object? sender, EventArgs args)
    {
        if (_isClosed || !ReferenceEquals(sender, _session))
            return;
        // A Save As moves a side to its new file, and comparing again reads that file.
        if (Text is { } text)
            _pair = new(text.Left.Path, text.Right.Path);
        foreach (var name in new[]
                 {
                     nameof(LeftPath), nameof(RightPath), nameof(IsSaving), nameof(CanUndo), nameof(CanRedo), nameof(Summary),
                 })
            Raise(name);
        RaiseChanges();
        if (!ReferenceEquals(_session!.Result, _shownResult))
        {
            _found = null;
            _chosen = null;
            ClearResync.Refresh();
            ShowPage();
        }
    }

    /// <summary>Raises what depends on whether a side has unsaved changes.</summary>
    private void RaiseChanges()
    {
        foreach (var name in new[]
                 {
                     nameof(Title), nameof(IsLeftChanged), nameof(IsRightChanged), nameof(HasChanges), nameof(CanSave),
                     nameof(CanSaveLeft), nameof(CanSaveRight), nameof(CanChangeComparison), nameof(CanUseTextOptions),
                     nameof(CanChooseHex), nameof(CanChooseEncoding),
                 })
            Raise(name);
        RefreshCommands();
    }

    private void DetachSession()
    {
        if (_session is { } session)
            session.Changed -= OnSessionChanged;
        _session = null;
        _shownResult = null;
        _shown = null;
        _found = null;
        _foundBytes = null;
        _chosen = null;
        _pageRows = [];
        _pageLines = [];
    }

    private void Fail(Exception error)
    {
        _failedPath = error is ComparisonReadException read ? read.Path : null;
        _failureDetail = error.Message;
        SetState(CompareState.Failed);
    }

    private void SetState(CompareState state)
    {
        State = state;
        if (state != CompareState.Shown)
        {
            _ = Work.ObserveAsync(EnterLineAsync());
            Page = ComparePage.Empty;
        }
        foreach (var name in new[]
                 {
                     nameof(IsShown), nameof(EmptyTitle), nameof(EmptyDetail), nameof(CanRetry), nameof(Summary),
                     nameof(Notice), nameof(Page), nameof(LeftPath), nameof(RightPath), nameof(Title),
                     nameof(IsLeftChanged), nameof(IsRightChanged), nameof(HasChanges), nameof(IsSaving), nameof(CanSave),
                     nameof(CanSaveLeft), nameof(CanSaveRight), nameof(CanUndo), nameof(CanRedo), nameof(CanEdit), nameof(IsEditing),
                     nameof(CanChangeComparison), nameof(CanUseTextOptions), nameof(IsHex), nameof(CanChooseHex),
                     nameof(CompareAsHex), nameof(CanChooseEncoding), nameof(LeftEncoding), nameof(RightEncoding),
                     nameof(CaretPageRow), nameof(CanUseTextFindOptions),
                 })
            Raise(name);
        RefreshCommands();
    }

    private void RefreshCommands()
    {
        foreach (var command in new[]
                 {
                     Next, Previous, Retry, CopyToLeft, CopyToRight, Undo, Redo, Swap, FindNext, FindPrevious, ClearResync,
                 })
            command.Refresh();
        foreach (var command in _encodingCommands.Values)
            command.Refresh();
    }

    private void SetNotice(Note? notice, ViewerNoticeKind kind)
    {
        _notice = notice;
        _noticeKind = kind;
        Raise(nameof(Notice));
        Raise(nameof(NoticeKind));
    }

    /// <summary>Raises the text properties again after a change of language. <see cref="NoticeKind"/> is raised too,
    /// because the window words it with a function that runs again only when it changes.</summary>
    internal void RefreshText()
    {
        foreach (var name in new[]
                 {
                     nameof(Title), nameof(EmptyTitle), nameof(Summary), nameof(Notice), nameof(NoticeKind),
                 })
            Raise(name);
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new(name));

    private static ComparisonText Document(TextComparison text, CompareSide side) => side == CompareSide.Left ? text.Left : text.Right;

    private static CompareSide Other(CompareSide side) => side == CompareSide.Left ? CompareSide.Right : CompareSide.Left;

    /// <summary>The side as a sentence names it after its start, "left" in English.</summary>
    private static string SideName(CompareSide side) =>
        side == CompareSide.Left ? Strings.Get("compare", "left") : Strings.Get("compare", "right");

    /// <summary>The side as a sentence starts with it, "Left" in English.</summary>
    private static string SideStart(CompareSide side) =>
        side == CompareSide.Left ? Strings.Get("compare", "left_start") : Strings.Get("compare", "right_start");

    private static string Words(Note note) => note switch
    {
        Note.HexReadOnly => Strings.Get("compare", "hex_read_only"),
        Note.RowsChanged => Strings.Get("compare", "rows_changed"),
        Note.EditToCopy => Strings.Get("compare", "edit_to_copy"),
        Note.CaretOutsideDifference => Strings.Get("compare", "caret_outside_difference"),
        Note.EditToType => Strings.Get("compare", "edit_to_type"),
        Note.ReadOnly readOnly => ReadOnlyText(readOnly.Side, readOnly.Reason),
        Note.ChangeFailed failed => Strings.Format("compare", "change_failed", SideName(failed.Side), failed.Detail),
        Note.Saving => Strings.Get("compare", "saving"),
        Note.SaveFailed failed => Strings.Format("compare", "save_failed", failed.Detail),
        Note.Saved saved => string.Join(" ",
            SaveWords(CompareSide.Left, saved.Report.Left, saved.LeftEncoding)
                .Concat(SaveWords(CompareSide.Right, saved.Report.Right, saved.RightEncoding))),
        Note.CopiedTo { Target: CompareSide.Left } => Strings.Get("compare", "copied_to_left"),
        Note.CopiedTo => Strings.Get("compare", "copied_to_right"),
        Note.CopyFailed failed => Strings.Format("compare", "copy_failed", SideName(failed.Target), failed.Detail),
        Note.Undid => Strings.Get("compare", "undid"),
        Note.Redid => Strings.Get("compare", "redid"),
        Note.FindLimit => Strings.Format("viewer", "find_limit", ViewerFile.MaxFindTextLength),
        Note.NotFound missing => Strings.Format("viewer", "not_found", missing.Text),
        Note.HexPairs => Strings.Get("viewer", "hex_pairs"),
        Note.FindFailed failed => Strings.Format("compare", "find_failed", failed.Detail),
        Note.ResyncNeedsText => Strings.Get("compare", "resync_needs_text"),
        Note.NoLine { Side: CompareSide.Left } => Strings.Get("compare", "no_left_line"),
        Note.NoLine => Strings.Get("compare", "no_right_line"),
        Note.LineChosen { Side: CompareSide.Left } chosen => Strings.Format("compare", "left_line_chosen", chosen.Number),
        Note.LineChosen chosen => Strings.Format("compare", "right_line_chosen", chosen.Number),
        Note.Paired paired => Strings.Format("compare", "lines_paired", paired.Pair.Left, paired.Pair.Right),
        _ => string.Empty
    };

    /// <summary>What a save did to one side, and a temporary file it left behind.</summary>
    private static IEnumerable<string> SaveWords(CompareSide side, ComparisonSave? outcome, ViewerEncoding encoding)
    {
        if (outcome is null)
            yield break;
        yield return outcome switch
        {
            ComparisonSave.Saved { BackupCleanupPath: { } backup } =>
                Strings.Format("compare", "saved_backup", SideStart(side), backup),
            ComparisonSave.Saved => Strings.Format("compare", "saved", SideStart(side)),
            ComparisonSave.SourceChanged => Strings.Format("compare", "changed_on_disk", SideStart(side)),
            ComparisonSave.SourceUnverifiable => Strings.Format("compare", "unverifiable", SideName(side)),
            ComparisonSave.DestinationExists exists =>
                Strings.Format("compare", "destination_exists", NameOf(exists.Path), SideName(side)),
            ComparisonSave.Failed failed => Strings.Format("compare", "side_save_failed", SideName(side), failed.Error.Message),
            ComparisonSave.InvalidText { Reason: ComparisonEncoding.Unencodable } =>
                Strings.Format("compare", "unencodable", SideStart(side), ViewerDocument.NameOf(encoding)),
            ComparisonSave.InvalidText { Reason: ComparisonEncoding.SizeLimit } =>
                Strings.Format("compare", "too_large_to_save", SideStart(side), ComparisonText.MaxEditableBytes / (1024 * 1024)),
            ComparisonSave.InvalidText { Reason: ComparisonEncoding.ReadOnly readOnly } => ReadOnlyText(side, readOnly.Reason),
            ComparisonSave.Withheld => Strings.Format("compare", "withheld", SideStart(side), SideName(Other(side))),
            ComparisonSave.RecoveryRequired { StagingPath: { } staged } recovery =>
                Strings.Format("compare", "recovery_staged", SideName(side), recovery.BackupPath, staged),
            ComparisonSave.RecoveryRequired recovery => Strings.Format("compare", "recovery", SideName(side), recovery.BackupPath),
            ComparisonSave.Cancelled => Strings.Format("compare", "save_cancelled", SideName(side)),
            _ => Strings.Format("compare", "not_saved", SideStart(side))
        };
        if (outcome.StagingCleanupPath is { } staging)
            yield return Strings.Format("compare", "temporary_not_deleted", staging);
    }

    private static string ReadOnlyText(CompareSide side, TextReadOnlyReason reason) => reason switch
    {
        TextReadOnlyReason.SizeLimit =>
            Strings.Format("compare", "read_only_size", SideStart(side), ComparisonText.MaxEditableBytes / (1024 * 1024)),
        TextReadOnlyReason.IncompatibleEncoding => Strings.Format("compare", "read_only_encoding", SideStart(side)),
        _ => Strings.Format("compare", "read_only_line_break", SideStart(side))
    };

    private static string NameOf(string path) => Path.GetFileName(path) is { Length: > 0 } name ? name : path;

    /// <summary>What the status line says, kept as facts; <see cref="Words"/> words it when it is read.</summary>
    private abstract record Note
    {
        private Note() { }

        internal sealed record HexReadOnly : Note;
        /// <summary>The rows changed after the person aimed an edit or a copy at them, so nothing changed.</summary>
        internal sealed record RowsChanged : Note;
        internal sealed record EditToCopy : Note;
        internal sealed record CaretOutsideDifference : Note;
        internal sealed record EditToType : Note;
        internal sealed record ReadOnly(CompareSide Side, TextReadOnlyReason Reason) : Note;
        /// <param name="Detail">The engine's own words.</param>
        internal sealed record ChangeFailed(CompareSide Side, string Detail) : Note;
        internal sealed record Saving : Note;
        /// <param name="Detail">The engine's or Windows' own words.</param>
        internal sealed record SaveFailed(string Detail) : Note;
        /// <param name="LeftEncoding">The encoding the left side saves in; a side it cannot hold is not saved.</param>
        internal sealed record Saved(ComparisonSaveReport Report, ViewerEncoding LeftEncoding, ViewerEncoding RightEncoding) : Note;
        internal sealed record CopiedTo(CompareSide Target) : Note;
        /// <param name="Detail">The engine's own words.</param>
        internal sealed record CopyFailed(CompareSide Target, string Detail) : Note;
        internal sealed record Undid : Note;
        internal sealed record Redid : Note;
        internal sealed record FindLimit : Note;
        internal sealed record NotFound(string Text) : Note;
        internal sealed record HexPairs : Note;
        /// <param name="Detail">Windows' own words.</param>
        internal sealed record FindFailed(string Detail) : Note;
        internal sealed record ResyncNeedsText : Note;
        /// <summary>The caret's row has no line on its side, so Resync has nothing to choose.</summary>
        internal sealed record NoLine(CompareSide Side) : Note;
        /// <param name="Number">The line's number, from one.</param>
        internal sealed record LineChosen(CompareSide Side, int Number) : Note;
        internal sealed record Paired(TextLinePair Pair) : Note;
    }

    /// <summary>The line that Resync chose on one side of a revision, numbered from one.</summary>
    private sealed record ChosenLine(TextComparison Revision, CompareSide Side, int Number);

    private enum Reveal
    {
        None,
        /// <summary>The caret's row shows, below the rows above it, if it is not on screen already.</summary>
        Match,
        /// <summary>The caret's row shows below the rows above it.</summary>
        Difference
    }

    private sealed record PageRead(ComparePage Page, long[] Rows, IReadOnlyList<TextComparisonRow> Lines);

    /// <summary>The rows that "Show only differences" shows: each difference with its context rows, in order.</summary>
    private sealed class ShownRows
    {
        private readonly ContentComparison _result;
        private readonly int _context;
        private readonly long[] _firsts;
        private readonly long[] _counts;
        // The row on screen where each range starts.
        private readonly long[] _starts;

        private ShownRows(ContentComparison result, int context, List<(long First, long Count)> ranges)
        {
            _result = result;
            _context = context;
            _firsts = new long[ranges.Count];
            _counts = new long[ranges.Count];
            _starts = new long[ranges.Count];
            for (var index = 0; index < ranges.Count; index++)
            {
                _firsts[index] = ranges[index].First;
                _counts[index] = ranges[index].Count;
                _starts[index] = Count;
                Count += ranges[index].Count;
            }
        }

        internal long Count { get; }

        internal static async Task<ShownRows> ReadAsync(ContentComparison result, int context, CancellationToken token)
        {
            switch (result)
            {
                case ContentComparison.Text text:
                    var ranges = await text.Result.GetDifferenceRangesAsync(context, token).ConfigureAwait(false);
                    return new(result, context, [.. ranges.Select(static range => ((long)range.FirstRow, (long)range.Count))]);
                case ContentComparison.Binary binary:
                    return await Task.Run(() =>
                    {
                        List<(long First, long Count)> joined = [];
                        foreach (var difference in binary.Result.Differences)
                        {
                            token.ThrowIfCancellationRequested();
                            var first = Math.Max(0, difference.FirstRow - context);
                            var end = Math.Min(binary.Result.RowCount, difference.FirstRow + difference.RowCount + context);
                            if (joined.Count > 0 && first <= joined[^1].First + joined[^1].Count)
                                joined[^1] = (joined[^1].First, end - joined[^1].First);
                            else
                                joined.Add((first, end - first));
                        }
                        return new ShownRows(result, context, joined);
                    }, token).ConfigureAwait(false);
                default:
                    return new(result, context, []);
            }
        }

        internal bool Matches(ContentComparison result, int context) => ReferenceEquals(result, _result) && context == _context;

        internal long RowAt(long view)
        {
            var index = Last(_starts, view);
            return index < 0 ? 0 : _firsts[index] + view - _starts[index];
        }

        /// <returns>The rows on screen from <paramref name="view"/> to the end of its range.</returns>
        internal long RunFrom(long view)
        {
            var index = Last(_starts, view);
            return index < 0 ? 0 : _counts[index] - (view - _starts[index]);
        }

        /// <returns>The row on screen that shows <paramref name="row"/>, or -1 when it is hidden.</returns>
        internal long ViewOf(long row)
        {
            var index = Last(_firsts, row);
            return index >= 0 && row < _firsts[index] + _counts[index] ? _starts[index] + row - _firsts[index] : -1;
        }

        /// <returns>The row on screen that shows <paramref name="row"/>, or else the next row that shows.</returns>
        internal long NearestView(long row)
        {
            var view = ViewOf(row);
            if (view >= 0)
                return view;
            var next = Last(_firsts, row) + 1;
            return next < _starts.Length ? _starts[next] : Math.Max(0, Count - 1);
        }

        // The last index whose value is at most the one asked for, or -1.
        private static int Last(long[] values, long value)
        {
            var low = 0;
            var high = values.Length;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                if (values[middle] <= value)
                    low = middle + 1;
                else
                    high = middle;
            }
            return low - 1;
        }
    }

    /// <summary>One side's rows on screen: a line per row, and the marked and found parts as positions in that text.</summary>
    private sealed class SidePage
    {
        // ViewerHexRow's layout: the address, two spaces, 16 hex pairs with an extra space after the eighth, two spaces, the characters.
        private const int HexTail = 3 * ViewerHexRow.Width + 4;

        private readonly StringBuilder _text = new();
        private readonly List<ViewerSpan> _marks = [];
        private readonly List<ViewerSpan> _found = [];
        private int _rowCount;

        internal string Text => _text.ToString();

        internal IReadOnlyList<ViewerSpan> Marks => _marks;

        internal IReadOnlyList<ViewerSpan> Found => _found;

        /// <summary>Adds "12: text", or an empty row where this file has no line.</summary>
        internal void AddLine(TextComparisonLine? line, int numberWidth, TextMark? found)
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
                Add(_marks, mark);
            if (found is { } match)
                Add(_found, match);

            void Add(List<ViewerSpan> spans, TextMark mark)
            {
                var end = Math.Min(mark.Start + mark.Length, shown);
                if (mark.Start < end)
                    spans.Add(new(start + mark.Start, end - mark.Start));
            }
        }

        /// <param name="changed">Bit zero stands for the row's first byte.</param>
        /// <param name="found">The bytes that Find found in this side, in this row or beyond it.</param>
        internal void AddHex(ViewerHexRow? row, ushort changed, BinaryComparisonMatch? found)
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
                _marks.Add(new(HexColumn(column), 2));
                _marks.Add(new(start + address + HexTail + column, 1));
            }
            if (found is not { } match)
                return;
            var first = Math.Max(match.Start, present.Offset) - present.Offset;
            var last = Math.Min(match.End, present.Offset + present.ByteCount) - present.Offset - 1;
            if (first > last)
                return;
            _found.Add(new(HexColumn((int)first), HexColumn((int)last) + 2 - HexColumn((int)first)));
            _found.Add(new(start + address + HexTail + (int)first, (int)(last - first) + 1));

            int HexColumn(int column) => start + address + 2 + 3 * column + column / 8;
        }

        private void StartRow()
        {
            if (_rowCount > 0)
                _text.Append('\n');
            _rowCount++;
        }
    }
}
