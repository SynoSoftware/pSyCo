using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using Syno.Files;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>A run of characters in <see cref="ViewerDocument.PageText"/> that shows as selected.</summary>
public readonly record struct ViewerSpan(int Start, int Length);

/// <summary>A file inside an archive. The Viewer first writes it into a folder of its own below <paramref name="ViewFolder"/>.</summary>
/// <param name="Entry">The file's path in the archive, such as "docs\a.txt".</param>
internal sealed record ArchiveFile(OpenedArchive Archive, string Entry, string ViewFolder);

/// <summary>
/// One Viewer window's document: the open file, the mode and encoding the page shows in, the page
/// on screen and the selection. The page is read at a byte position, and only the rows the window
/// shows are read, so a file of any size opens at once. A reply that no longer belongs to the
/// latest request is dropped; a closed document drops every reply. With several files, as from
/// marked files, Next file and Previous file show the others in the same window.
/// </summary>
public sealed class ViewerDocument : INotifyPropertyChanged
{
    // gozler-ui's threshold: "Reading…" and the other progress words show only for work that has
    // not answered in 300 ms, so a quick read changes the window once.
    private static readonly TimeSpan QuietDelay = TimeSpan.FromMilliseconds(300);
    private const int TabWidth = 8;

    // Find opens with what was looked for last, in any Viewer.
    private static string s_lastFind = string.Empty;

    private readonly ImmutableArray<string> _files;
    private int _fileIndex;
    private string _path;
    private readonly ArchiveFile? _archiveFile;
    // The copy of the archive's file that the Viewer reads; removed when the Viewer closes.
    private ViewCopy? _copy;
    private long? _unpacked;
    private readonly Func<string, Task<bool>> _putOnClipboard;
    private readonly Dictionary<ViewerEncoding, OperationCommand> _encodingCommands = [];
    private ViewerFile? _file;
    // The open or page read whose result shows next, and the Find or Copy that runs.
    private ReadCancellation? _read;
    private ReadCancellation? _task;
    private int _pendingRows;
    private bool _isScrolling;
    private bool _isClosed;
    private bool _isReading;
    private string? _taskLabel;
    private string? _notice;
    private ViewerNoticeKind _noticeKind;
    private string _failureTitle = string.Empty;
    private string _failureDetail = string.Empty;

    // The shown page. Mode and encoding change only with the page that shows them.
    private ViewerMode _mode;
    private ViewerEncoding _encoding;
    private long _top;
    private int _topRow;
    private IReadOnlyList<ViewerTextLine> _lines = [];
    private IReadOnlyList<ViewerHexRow> _hexRows = [];
    private bool _reachesEnd;
    private bool _hasPage;
    private List<DisplayRow> _displayRows = [];

    private bool _wrap = true;
    private int _rows = 1;
    private int _columns = 80;

    private ViewerMatch? _selection;
    private bool _isAllSelected;
    private long? _anchor;

    private string _findText;
    private bool _matchCase;
    private bool _wholeWords;
    private bool _hexBytes;

    /// <param name="path">The file; for <paramref name="archiveFile"/>, its path below the archive file, which names it.</param>
    internal ViewerDocument(string path, Func<string, Task<bool>> putOnClipboard, ArchiveFile? archiveFile = null)
        : this([path], 0, putOnClipboard, archiveFile)
    {
    }

    /// <param name="files">The files Next file and Previous file move through; <paramref name="index"/> is the one shown first.</param>
    internal ViewerDocument(ImmutableArray<string> files, int index, Func<string, Task<bool>> putOnClipboard,
        ArchiveFile? archiveFile = null)
    {
        _files = files;
        _fileIndex = Math.Clamp(index, 0, files.Length - 1);
        _path = files[_fileIndex];
        _archiveFile = archiveFile;
        _putOnClipboard = putOnClipboard;
        Name = FileNameOf(_path);
        _findText = s_lastFind;
        Reload = new(() => _ = Work.ObserveAsync(OpenAsync()), () => !_isClosed);
        NextFile = new(() => ShowFile(_fileIndex + 1), () => !_isClosed && _fileIndex < _files.Length - 1);
        PreviousFile = new(() => ShowFile(_fileIndex - 1), () => !_isClosed && _fileIndex > 0);
        Copy = new(() => _ = Work.ObserveAsync(CopyAsync()), () => HasSelection);
        SelectAll = new(() => SetSelection(null, all: true), IsShown);
        FindNext = new(() => _ = Work.ObserveAsync(FindAsync(ViewerFindDirection.Forward)), CanFind);
        FindPrevious = new(() => _ = Work.ObserveAsync(FindAsync(ViewerFindDirection.Backward)), CanFind);
        ShowText = new(() => ShowMode(ViewerMode.Text), IsShown);
        ShowHex = new(() => ShowMode(ViewerMode.Hex), IsShown);
        ToggleWrap = new(SwitchWrap, () => IsShown() && _mode == ViewerMode.Text);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get; private set; }

    public string Title => _files.Length > 1 ? $"{Name} ({_fileIndex + 1} of {_files.Length}) – View" : $"{Name} – View";

    /// <summary>"Text" or "Hex" while a page shows.</summary>
    public string ModeName => !IsPageShown ? string.Empty : _mode == ViewerMode.Hex ? "Hex" : "Text";

    public ViewerState State { get; private set; }

    public bool IsPageShown => State == ViewerState.Shown;

    public string EmptyTitle => State switch
    {
        ViewerState.Opening => _unpacked is { } bytes ? $"Unpacking… {ByteSize.Format(bytes)}"
            : _isReading ? "Reading…" : string.Empty,
        ViewerState.Failed => _failureTitle,
        _ => string.Empty
    };

    public string EmptyDetail => State == ViewerState.Failed ? _failureDetail : string.Empty;

    public bool CanRetry => State == ViewerState.Failed;

    public ViewerMode Mode => _mode;

    public bool IsText => IsPageShown && _mode == ViewerMode.Text;

    public bool IsHex => IsPageShown && _mode == ViewerMode.Hex;

    public bool Wrap => _wrap;

    public ViewerEncoding Encoding => _encoding;

    public string EncodingName => IsText ? NameOf(_encoding) : string.Empty;

    public string SizeText => _file is { } file && IsPageShown ? $"{file.Length:N0} bytes" : string.Empty;

    /// <summary>"Top", a percentage or "End" in Text; the first row's offset in Hex.</summary>
    public string PositionText => _file is not { } file || !IsPageShown ? string.Empty
        : _mode == ViewerMode.Hex ? _top.ToString(file.Length >= 1L << 32 ? "X16" : "X8")
        : IsAtStart ? "Top"
        : ShowsEnd ? "End"
        : $"{VisibleStart * 100 / Math.Max(1, file.Length)}%";

    /// <summary>The rows on screen, one per line of text.</summary>
    public string PageText { get; private set; } = string.Empty;

    /// <summary>The selected parts of <see cref="PageText"/>; changes with it.</summary>
    public IReadOnlyList<ViewerSpan> Highlights { get; private set; } = [];

    /// <summary>The scroll bar maps to the byte position, so a jump reaches any part of a file of any size.</summary>
    public double ScrollValue => _file is { Length: > 0 } file ? (double)VisibleStart / file.Length : 0;

    public double ScrollViewport => _file is { Length: > 0 } file ? (double)(VisibleEnd - VisibleStart) / file.Length : 1;

    /// <summary>False while the whole file shows, as Notepad's scroll bar is.</summary>
    public bool CanScroll => IsShown() && !(IsAtStart && ShowsEnd);

    public string Notice => _isReading && IsPageShown ? "Reading…" : _taskLabel ?? _notice ?? string.Empty;

    public ViewerNoticeKind NoticeKind => _isReading && IsPageShown || _taskLabel is not null
        ? ViewerNoticeKind.Progress
        : _notice is null ? ViewerNoticeKind.None : _noticeKind;

    public string FindText
    {
        get => _findText;
        set
        {
            if (_findText == value)
                return;
            _findText = value;
            Raise(nameof(FindText));
            FindNext.Refresh();
            FindPrevious.Refresh();
        }
    }

    public bool MatchCase
    {
        get => _matchCase;
        set => Set(ref _matchCase, value, nameof(MatchCase));
    }

    public bool WholeWords
    {
        get => _wholeWords;
        set => Set(ref _wholeWords, value, nameof(WholeWords));
    }

    /// <summary>Hex bytes, such as "4D 5A", turn Match case and Whole words off.</summary>
    public bool HexBytes
    {
        get => _hexBytes;
        set
        {
            if (Set(ref _hexBytes, value, nameof(HexBytes)))
                Raise(nameof(CanUseTextOptions));
        }
    }

    public bool CanUseTextOptions => !_hexBytes;

    /// <summary>Opens the file again and reads its length again, as Total Commander's F2 does; Retry runs it too.</summary>
    public OperationCommand Reload { get; }

    /// <summary>Shows the next of the files, as Total Commander's N; the last file has none.</summary>
    public OperationCommand NextFile { get; }

    public OperationCommand PreviousFile { get; }

    public OperationCommand Copy { get; }

    public OperationCommand SelectAll { get; }

    public OperationCommand FindNext { get; }

    public OperationCommand FindPrevious { get; }

    public OperationCommand ShowText { get; }

    public OperationCommand ShowHex { get; }

    public OperationCommand ToggleWrap { get; }

    internal bool HasFindQuery => _findText.Length > 0;

    /// <summary>Progress shows, so Escape stops that work instead of closing the window.</summary>
    internal bool IsBusy => _isReading && IsPageShown || _taskLabel is not null;

    private bool HasSelection => IsShown() && EffectiveSelection is { } selection && selection.End > selection.Start;

    private ViewerMatch? EffectiveSelection => _isAllSelected && _file is { } file
        ? new ViewerMatch(StartOf(file, _mode, _encoding), file.Length)
        : _selection;

    private bool IsAtStart => _file is { } file &&
        (_mode == ViewerMode.Hex ? _top == 0 : _topRow == 0 && _top <= file.GetTextStart(_encoding));

    private bool ShowsEnd => _reachesEnd &&
        (_mode == ViewerMode.Hex ? _hexRows.Count <= _rows : _displayRows.Count <= _topRow + _rows);

    private long VisibleStart
    {
        get
        {
            if (_mode == ViewerMode.Hex || _topRow >= _displayRows.Count)
                return _top;
            var row = _displayRows[_topRow];
            return _lines[row.Line].GetByteOffset(row.Start);
        }
    }

    private long VisibleEnd
    {
        get
        {
            if (_mode == ViewerMode.Hex)
            {
                var count = Math.Min(_rows, _hexRows.Count);
                return count == 0 ? _top : _hexRows[count - 1].Offset + _hexRows[count - 1].ByteCount;
            }
            var index = Math.Min(_displayRows.Count, _topRow + _rows) - 1;
            if (index < _topRow)
                return _top;
            var row = _displayRows[index];
            var line = _lines[row.Line];
            return row.End == line.Text.Length ? line.End : line.GetByteOffset(row.End);
        }
    }

    private Position Here => new(_top, _topRow);

    internal OperationCommand ChooseEncoding(ViewerEncoding encoding)
    {
        if (!_encodingCommands.TryGetValue(encoding, out var command))
            _encodingCommands[encoding] = command = new(() => Choose(encoding), IsShown);
        return command;
    }

    internal static string NameOf(ViewerEncoding encoding) => encoding switch
    {
        ViewerEncoding.Ansi => "ANSI",
        ViewerEncoding.Oem => "OEM",
        ViewerEncoding.Utf8 => "UTF-8",
        ViewerEncoding.Utf16LittleEndian => "UTF-16 LE",
        ViewerEncoding.Utf16BigEndian => "UTF-16 BE",
        _ => ViewerEncodings.OtherCodePages.FirstOrDefault(page => page.Encoding == encoding).Name ?? encoding.ToString()
    };

    /// <summary>Opens the file, or opens it again at the place, mode and encoding that show.</summary>
    /// <remarks>The old page stays readable, and the old file open, until the file has opened again.</remarks>
    internal async Task OpenAsync()
    {
        if (_isClosed)
            return;
        // Retry after a failure also opens at the place the page showed.
        var hadShown = _hasPage;
        var showedEnd = hadShown && ShowsEnd;
        var at = Here;
        var (mode, encoding) = (_mode, _encoding);

        var previous = _read;
        await using var request = new ReadCancellation();
        _read = request;
        previous?.Cancel();
        _pendingRows = 0;
        _ = Work.ObserveAsync(ShowReadingAsync(request));
        ViewerFile? opened = null;
        var verb = "open";
        try
        {
            if (_archiveFile is { } packed && _copy is null)
            {
                verb = "unpack";
                if (await UnpackAsync(packed, request) is not { } copy)
                    return;
                if (copy.File is not { } copied)
                {
                    _ = Work.ObserveAsync(Task.Run(copy.Remove));
                    Fail(verb, new InvalidDataException(copy.Report.Items is [{ Outcome: ExtractOutcome.Damaged }]
                        ? "The file is damaged in the archive." : copy.Report.Failure?.Message ?? "The file could not be written."));
                    return;
                }
                _copy = copy;
                _path = copied;
                verb = "open";
            }
            opened = await ViewerFile.OpenAsync(_path, request.Token);
            if (_read != request)
                return;
            var old = _file;
            var file = _file = opened;
            opened = null;
            if (old is not null)
                _ = Work.ObserveAsync(old.DisposeAsync().AsTask());

            verb = "read";
            if (!hadShown)
                (mode, encoding) = (file.Format.Mode, file.Format.Encoding);
            var page = !hadShown ? await ReadPageAsync(file, mode, encoding, new(StartOf(file, mode, encoding), 0), request.Token)
                : showedEnd ? await EndPageAsync(file, mode, encoding, request.Token)
                : await ReadPageAsync(file, mode, encoding, at with { Top = Math.Min(at.Top, file.Length) }, request.Token);
            if (_read != request)
                return;
            SetState(ViewerState.Shown);
            Apply(page);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_read == request)
                Fail(verb, error);
        }
        finally
        {
            if (opened is not null)
                await opened.DisposeAsync();
            if (_read == request)
            {
                _read = null;
                SetReading(false);
            }
        }
    }

    /// <summary>The window's size in rows and in columns of the monospace font.</summary>
    internal void Resize(int rows, int columns)
    {
        rows = Math.Clamp(rows, 1, ViewerFile.MaxPageRows - 1);
        columns = Math.Max(1, columns);
        if (rows == _rows && columns == _columns)
            return;
        _rows = rows;
        _columns = columns;
        if (!IsShown())
            return;
        var (mode, encoding, at) = (_mode, _encoding, Here);
        Jump((file, token) => ReadPageAsync(file, mode, encoding, at, token));
    }

    /// <summary>Moves by rows: positive down. Moves that arrive while a read runs add up, so held keys advance.</summary>
    internal void ScrollRows(int delta)
    {
        if (!IsShown() || delta == 0)
            return;
        _pendingRows += delta;
        if (!_isScrolling)
            _ = Work.ObserveAsync(ScrollPendingAsync());
    }

    internal void ScrollPages(int pages) => ScrollRows(pages * _rows);

    internal void GoToStart()
    {
        var (mode, encoding) = (_mode, _encoding);
        Jump((file, token) => ReadPageAsync(file, mode, encoding, new(StartOf(file, mode, encoding), 0), token));
    }

    internal void GoToEnd()
    {
        var (mode, encoding) = (_mode, _encoding);
        Jump((file, token) => EndPageAsync(file, mode, encoding, token));
    }

    /// <summary>Shows the place at a fraction of the file's length; in Text, the first line at or after it.</summary>
    internal void ScrollTo(double fraction)
    {
        var (mode, encoding) = (_mode, _encoding);
        Jump((file, token) =>
        {
            var offset = (long)(Math.Clamp(fraction, 0, 1) * file.Length);
            return mode == ViewerMode.Hex
                ? ReadPageAsync(file, mode, encoding, new(Math.Min(offset - offset % ViewerHexRow.Width, MaxHexTop(file)), 0), token)
                : TextPageAtAsync(file, encoding, offset, token);
        });
    }

    /// <summary>
    /// Shows the place that <paramref name="text"/> names, as Total Commander's Lister goes to a line or an offset:
    /// a line number in Text, a byte offset in Hex or with "0x" in either mode, or a percent of the file such as "50%".
    /// A place past the end shows the end and says so.
    /// </summary>
    /// <returns>False when the text names no place; a notice then says what Go to takes.</returns>
    internal bool GoTo(string text)
    {
        if (!IsShown() || _file is not { } file)
            return false;
        switch (ViewerTarget.Read(text, _mode))
        {
            case ViewerTarget.Percent { Value: > 100d }:
                GoToEnd();
                SetNotice("The file ends at 100%. This is its end.", ViewerNoticeKind.Warning);
                return true;
            case ViewerTarget.Percent percent:
                SetNotice(null, ViewerNoticeKind.None);
                ScrollTo(percent.Value / 100);
                return true;
            case ViewerTarget.Offset { Bytes: var bytes } when bytes >= file.Length:
                GoToEnd();
                SetNotice($"The file has {file.Length:N0} bytes, so offset {bytes:N0} is past its end. This is its end.",
                    ViewerNoticeKind.Warning);
                return true;
            case ViewerTarget.Offset offset:
                SetNotice(null, ViewerNoticeKind.None);
                Jump((shown, token) => PageAtMatchAsync(shown, new ViewerMatch(offset.Bytes, offset.Bytes), token));
                return true;
            case ViewerTarget.Line line:
                _ = Work.ObserveAsync(GoToLineAsync(line.Number));
                return true;
            default:
                SetNotice(_mode == ViewerMode.Hex
                    ? "Type an offset, such as 4096 or 0x1000, or a percent, such as 50%."
                    : "Type a line number, an offset such as 0x1000, or a percent, such as 50%.", ViewerNoticeKind.Warning);
                return false;
        }
    }

    /// <summary>Counts lines from the start of the file off the window thread, with progress that Escape stops.</summary>
    private async Task GoToLineAsync(long number)
    {
        if (!IsShown() || _file is not { } file)
            return;
        var encoding = _encoding;
        var previous = _task;
        await using var request = new ReadCancellation();
        _task = request;
        previous?.Cancel();
        SetNotice(null, ViewerNoticeKind.None);
        _ = Work.ObserveAsync(ShowTaskAsync(request, "Going to the line…"));
        try
        {
            var (start, lines) = await FindLineAsync(file, encoding, number, request.Token);
            // A count that ends after another encoding or mode was chosen counted other text, so it shows nothing.
            if (_task != request || _file != file || _mode != ViewerMode.Text || _encoding != encoding)
                return;
            if (start is { } top)
            {
                Jump((shown, token) => ReadPageAsync(shown, ViewerMode.Text, encoding, new(top, 0), token));
                return;
            }
            GoToEnd();
            SetNotice($"The file has {lines:N0} lines, so line {number:N0} is past its end. This is its end.",
                ViewerNoticeKind.Warning);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_task == request)
                SetNotice($"Windows couldn’t read {Name}: {Describe(error)}", ViewerNoticeKind.Error);
        }
        finally
        {
            if (_task == request)
            {
                _task = null;
                SetTaskLabel(null);
            }
        }
    }

    /// <summary>
    /// The byte position where line <paramref name="number"/> starts, counting from 1. A line longer than one read
    /// comes in parts, and only a part that ends with a line break ends the line.
    /// </summary>
    /// <returns>A null start, with the file's number of lines, when the file has fewer lines.</returns>
    private static async Task<(long? Start, long Lines)> FindLineAsync(ViewerFile file, ViewerEncoding encoding, long number,
        CancellationToken token)
    {
        long from = file.GetTextStart(encoding);
        if (from >= file.Length && number > 1)
            return (null, 0);
        // The line that starts at the position read next.
        long line = 1;
        while (line < number && from < file.Length)
        {
            var parts = await file.ReadTextPageAsync(from, ViewerFile.MaxPageRows, encoding, token);
            if (parts.Count == 0)
                break;
            foreach (var part in parts)
            {
                if (part.ContentEnd == part.End)
                    continue;
                // A line break that ends the file starts no line after it.
                if (part.End >= file.Length)
                    return (null, line);
                if (++line == number)
                    return (part.End, 0);
            }
            from = parts[^1].End;
        }
        if (line == number)
            return (from, 0);
        return (null, line);
    }

    /// <summary>Puts the anchor of a selection at a cell of the page; Shift extends the selection to it.</summary>
    /// <remarks>In Hex a click clears the selection, because only Find selects bytes there.</remarks>
    internal void PressAt(int row, double column, bool extend)
    {
        if (!IsShown())
            return;
        if (_mode == ViewerMode.Hex)
        {
            _anchor = null;
            SetSelection(null, all: false);
            return;
        }
        if (TextOffsetAt(row, column) is not { } point)
            return;
        if (extend && (_anchor ?? _selection?.Start) is { } anchor)
        {
            SelectBetween(anchor, point);
            return;
        }
        _anchor = point;
        SetSelection(null, all: false);
    }

    internal void DragTo(int row, double column)
    {
        if (IsShown() && _mode == ViewerMode.Text && _anchor is { } anchor && TextOffsetAt(row, column) is { } point)
            SelectBetween(anchor, point);
    }

    /// <summary>Stops a read or a Find or Copy whose progress shows.</summary>
    /// <returns>False when nothing showed progress, so Escape closes the window.</returns>
    internal bool CancelWork()
    {
        if (!IsBusy)
            return false;
        if (_isReading && IsPageShown)
        {
            _read?.Cancel();
            _read = null;
            _pendingRows = 0;
            SetReading(false);
        }
        if (_task is { } task)
        {
            task.Cancel();
            _task = null;
            SetTaskLabel(null);
        }
        return true;
    }

    /// <summary>Cancels every read and closes the file; nothing shows afterwards.</summary>
    internal Task CloseAsync()
    {
        if (_isClosed)
            return Task.CompletedTask;
        _isClosed = true;
        _read?.Cancel();
        _read = null;
        _task?.Cancel();
        _task = null;
        _pendingRows = 0;
        var file = _file;
        _file = null;
        var copy = _copy;
        _copy = null;
        return CloseFileAsync(file, copy);
    }

    /// <summary>
    /// Shows another of the files from its start, in the mode and encoding its first bytes suggest, as a new Viewer
    /// would. The page of the file before stays until the other file has opened.
    /// </summary>
    private void ShowFile(int index)
    {
        if (_isClosed || index < 0 || index >= _files.Length || index == _fileIndex)
            return;
        _task?.Cancel();
        _task = null;
        SetTaskLabel(null);
        SetNotice(null, ViewerNoticeKind.None);
        _fileIndex = index;
        _path = _files[index];
        Name = FileNameOf(_path);
        _hasPage = false;
        _selection = null;
        _anchor = null;
        _isAllSelected = false;
        if (IsShown())
            Render();
        Raise(nameof(Name));
        Raise(nameof(Title));
        NextFile.Refresh();
        PreviousFile.Refresh();
        _ = Work.ObserveAsync(OpenAsync());
    }

    private static string FileNameOf(string path) => System.IO.Path.GetFileName(path) is { Length: > 0 } name ? name : path;

    private static async Task CloseFileAsync(ViewerFile? file, ViewCopy? copy)
    {
        if (file is not null)
            await file.DisposeAsync();
        if (copy is not null)
            await Task.Run(copy.Remove);
    }

    /// <summary>Writes the archive's file into a folder of its own, showing the bytes written while it works.</summary>
    /// <returns>Null when a newer request or Close replaced this one; the copy is then removed.</returns>
    private async Task<ViewCopy?> UnpackAsync(ArchiveFile packed, ReadCancellation request)
    {
        SetUnpacked(0);
        try
        {
            var progress = new Progress<long>(bytes =>
            {
                if (_read == request)
                    SetUnpacked(bytes);
            });
            var copy = await packed.Archive.ExtractForViewAsync(packed.Entry, packed.ViewFolder, progress, request.Token);
            if (_read == request)
                return copy;
            _ = Work.ObserveAsync(Task.Run(copy.Remove));
            return null;
        }
        finally
        {
            SetUnpacked(null);
        }
    }

    private void SetUnpacked(long? bytes)
    {
        if (_unpacked == bytes)
            return;
        _unpacked = bytes;
        Raise(nameof(EmptyTitle));
    }

    private bool IsShown() => !_isClosed && _file is not null && IsPageShown;

    private bool CanFind() => IsShown() && _findText.Length > 0;

    private static long StartOf(ViewerFile file, ViewerMode mode, ViewerEncoding encoding) =>
        mode == ViewerMode.Text ? file.GetTextStart(encoding) : 0;

    private long MaxHexTop(ViewerFile file)
    {
        var rows = (file.Length + ViewerHexRow.Width - 1) / ViewerHexRow.Width;
        return Math.Max(0, rows - _rows) * ViewerHexRow.Width;
    }

    private void Jump(Func<ViewerFile, CancellationToken, Task<Page>> read)
    {
        if (!IsShown())
            return;
        _pendingRows = 0;
        _ = Work.ObserveAsync(ShowAsync(read));
    }

    private async Task ScrollPendingAsync()
    {
        _isScrolling = true;
        try
        {
            while (_pendingRows != 0 && IsShown())
            {
                var delta = _pendingRows;
                _pendingRows = 0;
                if (!await ShowAsync((file, token) => MovedAsync(file, delta, token)))
                    return;
            }
        }
        finally
        {
            _isScrolling = false;
        }
    }

    /// <returns>True when this read's page shows.</returns>
    private async Task<bool> ShowAsync(Func<ViewerFile, CancellationToken, Task<Page>> read)
    {
        if (!IsShown() || _file is not { } file)
            return false;
        var previous = _read;
        await using var request = new ReadCancellation();
        _read = request;
        previous?.Cancel();
        _ = Work.ObserveAsync(ShowReadingAsync(request));
        try
        {
            var page = await read(file, request.Token);
            if (_read != request)
                return false;
            Apply(page);
            return true;
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_read == request)
                Fail("read", error);
            return false;
        }
        finally
        {
            if (_read == request)
            {
                _read = null;
                SetReading(false);
            }
        }
    }

    private async Task ShowReadingAsync(ReadCancellation request)
    {
        try
        {
            await Task.Delay(QuietDelay, request.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_read == request)
            SetReading(true);
    }

    private async Task<Page> ReadPageAsync(ViewerFile file, ViewerMode mode, ViewerEncoding encoding, Position at,
        CancellationToken token)
    {
        if (mode == ViewerMode.Hex)
        {
            var rows = await file.ReadHexPageAsync(at.Top, _rows, token);
            var end = rows.Count == 0 ? at.Top : rows[^1].Offset + rows[^1].ByteCount;
            return new(mode, encoding, at with { TopRow = 0 }, [], rows, end >= file.Length);
        }
        // One line more than the rows, so Page Down finds its next top in the page that shows.
        var count = Math.Min(ViewerFile.MaxPageRows, _rows + 1);
        var lines = await ReadLinesAsync(file, encoding, at.Top, count, token);
        return new(mode, encoding, at, lines, [], lines.Count < count || lines[^1].End >= file.Length);
    }

    /// <summary>Reads whole lines; the engine may return a short page, so it continues from the last line.</summary>
    internal static async Task<IReadOnlyList<ViewerTextLine>> ReadLinesAsync(ViewerFile file, ViewerEncoding encoding,
        long from, int count, CancellationToken token)
    {
        var lines = new List<ViewerTextLine>(count);
        while (lines.Count < count && from < file.Length)
        {
            var part = await file.ReadTextPageAsync(from, count - lines.Count, encoding, token);
            if (part.Count == 0)
                break;
            lines.AddRange(part);
            from = part[^1].End;
        }
        return lines;
    }

    private async Task<Page> TextPageAtAsync(ViewerFile file, ViewerEncoding encoding, long offset, CancellationToken token)
    {
        var top = await file.TextStartAtOrAfterAsync(offset, encoding, token);
        return top >= file.Length
            ? await BackAsync(file, encoding, file.Length, _rows, token)
            : await ReadPageAsync(file, ViewerMode.Text, encoding, new(top, 0), token);
    }

    private Task<Page> EndPageAsync(ViewerFile file, ViewerMode mode, ViewerEncoding encoding, CancellationToken token) =>
        mode == ViewerMode.Hex
            ? ReadPageAsync(file, mode, encoding, new(MaxHexTop(file), 0), token)
            : BackAsync(file, encoding, file.Length, _rows, token);

    /// <summary>Shows the page whose top is <paramref name="rows"/> rows above the line that starts at
    /// <paramref name="from"/>, or the file's start.</summary>
    private async Task<Page> BackAsync(ViewerFile file, ViewerEncoding encoding, long from, int rows,
        CancellationToken token)
    {
        var first = file.GetTextStart(encoding);
        var start = from;
        var count = 0;
        while (count < rows && start > first)
        {
            var previous = await file.PreviousTextStartAsync(start, encoding, token);
            if (previous >= start)
                break;
            start = previous;
            count++;
        }
        IReadOnlyList<ViewerTextLine> lines = count == 0 ? [] : await ReadLinesAsync(file, encoding, start, count, token);
        var displayRows = BuildRows(lines);
        if (displayRows.Count == 0)
            return await ReadPageAsync(file, ViewerMode.Text, encoding, new(Math.Min(start, file.Length), 0), token);
        var row = displayRows[Math.Max(0, displayRows.Count - rows)];
        return await ReadPageAsync(file, ViewerMode.Text, encoding, new(lines[row.Line].Start, row.RowInLine), token);
    }

    // Runs synchronously up to its first read, so it moves from the page that shows when it starts.
    private Task<Page> MovedAsync(ViewerFile file, int delta, CancellationToken token)
    {
        var (mode, encoding) = (_mode, _encoding);
        if (mode == ViewerMode.Hex)
        {
            var top = Math.Clamp(_top + delta * (long)ViewerHexRow.Width, 0, Math.Max(_top, MaxHexTop(file)));
            return ReadPageAsync(file, mode, encoding, new(top, 0), token);
        }
        if (delta < 0)
            return -delta <= _topRow
                ? ReadPageAsync(file, mode, encoding, Here with { TopRow = _topRow + delta }, token)
                : BackAsync(file, encoding, _top, -delta - _topRow, token);
        if (_displayRows.Count == 0)
            return ReadPageAsync(file, mode, encoding, Here, token);
        var target = _topRow + delta;
        if (_reachesEnd)
            target = Math.Min(target, Math.Max(_topRow, _displayRows.Count - _rows));
        var row = _displayRows[Math.Min(target, _displayRows.Count - 1)];
        return ReadPageAsync(file, mode, encoding, new(_lines[row.Line].Start, row.RowInLine), token);
    }

    /// <summary>Shows a match's row at the top of the page.</summary>
    private async Task<Page> PageAtMatchAsync(ViewerFile file, ViewerMatch match, CancellationToken token)
    {
        var (mode, encoding) = (_mode, _encoding);
        if (mode == ViewerMode.Hex)
        {
            var top = Math.Min(match.Start - match.Start % ViewerHexRow.Width, MaxHexTop(file));
            return await ReadPageAsync(file, mode, encoding, new(top, 0), token);
        }
        var next = await file.TextStartAtOrAfterAsync(match.Start, encoding, token);
        var lineStart = next == match.Start ? next : await file.PreviousTextStartAsync(next, encoding, token);
        var lines = await ReadLinesAsync(file, encoding, lineStart, 1, token);
        var rowInLine = 0;
        if (lines.Count == 1)
        {
            var at = lines[0].GetTextOffset(match.Start);
            foreach (var row in BuildRows(lines))
            {
                if (row.Start <= at)
                    rowInLine = row.RowInLine;
            }
        }
        return await ReadPageAsync(file, mode, encoding, new(lineStart, rowInLine), token);
    }

    private void Apply(Page page)
    {
        if (page.Mode != _mode)
        {
            // Hex shows bytes, not characters, so a part of the text does not carry over; Select all does.
            _selection = null;
            _anchor = null;
        }
        _mode = page.Mode;
        _encoding = page.Encoding;
        _top = page.At.Top;
        _lines = page.Lines;
        _hexRows = page.HexRows;
        _reachesEnd = page.ReachesEnd;
        _hasPage = true;
        Relayout(page.At.TopRow);
    }

    private void Relayout(int topRow)
    {
        _displayRows = _mode == ViewerMode.Text ? BuildRows(_lines) : [];
        var topLineRows = 0;
        while (topLineRows < _displayRows.Count && _displayRows[topLineRows].Line == 0)
            topLineRows++;
        _topRow = Math.Clamp(topRow, 0, Math.Max(0, topLineRows - 1));
        Render();
    }

    private void Render()
    {
        var text = new StringBuilder();
        List<ViewerSpan> highlights = [];
        var selection = EffectiveSelection;
        if (_mode == ViewerMode.Text)
        {
            var end = Math.Min(_displayRows.Count, _topRow + _rows);
            for (var index = _topRow; index < end; index++)
            {
                if (index > _topRow)
                    text.Append('\n');
                var row = _displayRows[index];
                if (selection is { } selected)
                    AddTextHighlight(highlights, row, selected, text.Length);
                text.Append(row.Text);
            }
        }
        else
        {
            var end = Math.Min(_hexRows.Count, _rows);
            for (var index = 0; index < end; index++)
            {
                if (index > 0)
                    text.Append('\n');
                if (selection is { } selected)
                    AddHexHighlights(highlights, _hexRows[index], selected, text.Length);
                text.Append(_hexRows[index].Text);
            }
        }
        PageText = text.ToString();
        Highlights = highlights;
        Raise(nameof(PageText));
        Raise(nameof(Mode));
        Raise(nameof(ModeName));
        Raise(nameof(IsText));
        Raise(nameof(IsHex));
        Raise(nameof(Encoding));
        Raise(nameof(EncodingName));
        Raise(nameof(SizeText));
        Raise(nameof(PositionText));
        Raise(nameof(ScrollValue));
        Raise(nameof(ScrollViewport));
        Raise(nameof(CanScroll));
        RefreshCommands();
    }

    private void AddTextHighlight(List<ViewerSpan> highlights, DisplayRow row, ViewerMatch selection, int offset)
    {
        var line = _lines[row.Line];
        if (selection.End <= line.Start || selection.Start >= line.End)
            return;
        var first = selection.Start <= line.Start ? 0 : line.GetTextOffset(selection.Start);
        var last = selection.End >= line.ContentEnd ? line.Text.Length : line.GetTextOffset(selection.End, roundUp: true);
        var from = Math.Max(first, row.Start);
        var to = Math.Min(last, row.End);
        if (from >= to)
            return;
        var start = DisplayIndex(row, line.Text, from);
        highlights.Add(new(offset + start, DisplayIndex(row, line.Text, to) - start));
    }

    // Follows the engine's row layout in ViewerHexRow: the address, two spaces, 16 hex pairs with a
    // gap after the eighth, two spaces, then one character per byte.
    private static void AddHexHighlights(List<ViewerSpan> highlights, ViewerHexRow row, ViewerMatch selection, int offset)
    {
        var from = Math.Max(selection.Start, row.Offset);
        var to = Math.Min(selection.End, row.Offset + row.ByteCount);
        if (from >= to)
            return;
        var first = (int)(from - row.Offset);
        var last = (int)(to - row.Offset) - 1;
        var characters = 3 * ViewerHexRow.Width + 4;
        var address = row.Text.Length - row.ByteCount - characters;
        var hexStart = address + 2 + 3 * first + first / 8;
        var hexEnd = address + 2 + 3 * last + last / 8 + 2;
        highlights.Add(new(offset + hexStart, hexEnd - hexStart));
        highlights.Add(new(offset + address + characters + first, last - first + 1));
    }

    /// <summary>Splits lines into rows of the window's width when wrapping, expands tabs to the next
    /// multiple of 8 columns and shows control characters as their Unicode pictures.</summary>
    private List<DisplayRow> BuildRows(IReadOnlyList<ViewerTextLine> lines)
    {
        List<DisplayRow> rows = [];
        var display = new StringBuilder();
        for (var index = 0; index < lines.Count; index++)
        {
            var text = lines[index].Text;
            var start = 0;
            var column = 0;
            var rowInLine = 0;
            display.Clear();
            for (var at = 0; at < text.Length; at++)
            {
                var ch = text[at];
                var width = CellWidth(ch, column);
                if (_wrap && column > 0 && column + width > _columns)
                {
                    rows.Add(new(index, rowInLine++, start, at, display.ToString()));
                    display.Clear();
                    start = at;
                    column = 0;
                    width = CellWidth(ch, column);
                }
                if (ch == '\t')
                    display.Append(' ', width);
                else
                    display.Append(ch < ' ' ? (char)(0x2400 + ch) : ch == '\x7f' ? '␡' : ch);
                column += width;
            }
            rows.Add(new(index, rowInLine, start, text.Length, display.ToString()));
        }
        return rows;
    }

    private static int CellWidth(char ch, int column) =>
        ch == '\t' ? TabWidth - column % TabWidth : char.IsLowSurrogate(ch) ? 0 : 1;

    private static int DisplayIndex(DisplayRow row, string text, int index)
    {
        var column = 0;
        var display = 0;
        for (var at = row.Start; at < index; at++)
        {
            var width = CellWidth(text[at], column);
            column += width;
            display += text[at] == '\t' ? width : 1;
        }
        return display;
    }

    /// <summary>The byte offset of the character boundary nearest to a cell of the page.</summary>
    private long? TextOffsetAt(int visibleRow, double column)
    {
        var last = Math.Min(_displayRows.Count, _topRow + _rows) - 1;
        if (last < _topRow)
            return null;
        var row = _displayRows[Math.Clamp(_topRow + visibleRow, _topRow, last)];
        var line = _lines[row.Line];
        var index = row.End;
        if (visibleRow < 0)
            index = row.Start;
        else if (_topRow + visibleRow <= last)
        {
            var cell = 0;
            for (var at = row.Start; at < row.End; at++)
            {
                var width = CellWidth(line.Text[at], cell);
                if (width > 0 && column < cell + width / 2.0)
                {
                    index = at;
                    break;
                }
                cell += width;
            }
        }
        return line.GetByteOffset(index);
    }

    private void SelectBetween(long anchor, long point) =>
        SetSelection(anchor == point ? null : new ViewerMatch(Math.Min(anchor, point), Math.Max(anchor, point)), all: false);

    private void SetSelection(ViewerMatch? selection, bool all)
    {
        if (selection == _selection && all == _isAllSelected)
            return;
        _selection = selection;
        _isAllSelected = all;
        if (all)
            _anchor = null;
        Render();
    }

    private void ShowMode(ViewerMode mode)
    {
        if (!IsShown() || mode == _mode)
            return;
        var at = VisibleStart;
        var encoding = _encoding;
        Jump((file, token) => mode == ViewerMode.Hex
            ? ReadPageAsync(file, mode, encoding, new(Math.Min(at - at % ViewerHexRow.Width, MaxHexTop(file)), 0), token)
            : TextPageAtAsync(file, encoding, at, token));
    }

    /// <summary>Shows Text in another encoding, also from Hex, from the first line at or after the shown byte.</summary>
    private void Choose(ViewerEncoding encoding)
    {
        if (!IsShown() || encoding == _encoding && _mode == ViewerMode.Text)
            return;
        var at = VisibleStart;
        Jump((file, token) => TextPageAtAsync(file, encoding, at, token));
    }

    private void SwitchWrap()
    {
        if (!IsShown() || _mode != ViewerMode.Text)
            return;
        _wrap = !_wrap;
        Raise(nameof(Wrap));
        Relayout(0);
    }

    private async Task FindAsync(ViewerFindDirection direction)
    {
        if (!CanFind() || _file is not { } file)
            return;
        var text = _findText;
        ViewerHexPattern? pattern = null;
        if (_hexBytes && !ViewerHexPattern.TryParse(text, out pattern))
        {
            SetNotice("Type pairs of hex digits, such as 4D 5A.", ViewerNoticeKind.Warning);
            return;
        }
        if (!_hexBytes && text.Length > ViewerFile.MaxFindTextLength)
        {
            SetNotice($"Find takes up to {ViewerFile.MaxFindTextLength:N0} characters.", ViewerNoticeKind.Warning);
            return;
        }
        s_lastFind = text;
        var (mode, encoding) = (_mode, _encoding);
        var selection = _isAllSelected ? null : _selection;
        var from = direction == ViewerFindDirection.Forward
            ? selection?.End ?? VisibleStart
            : selection?.Start ?? VisibleStart;

        var previous = _task;
        await using var request = new ReadCancellation();
        _task = request;
        previous?.Cancel();
        SetNotice(null, ViewerNoticeKind.None);
        _ = Work.ObserveAsync(ShowTaskAsync(request, "Searching…"));
        try
        {
            var match = pattern is not null
                ? await file.FindHexAsync(pattern, from, direction, request.Token)
                : await file.FindTextAsync(text, from, direction, _matchCase, _wholeWords, encoding, request.Token);
            // A search that ends after another encoding or mode was chosen read other text, so it shows nothing.
            if (_task != request || _file != file || _mode != mode || _encoding != encoding)
                return;
            if (match is not { } found)
            {
                SetNotice($"Couldn’t find “{text}”.", ViewerNoticeKind.Warning);
                return;
            }
            _anchor = found.Start;
            _selection = found;
            _isAllSelected = false;
            if (found.Start >= VisibleStart && found.End <= VisibleEnd)
                Render();
            else
                Jump((shown, token) => PageAtMatchAsync(shown, found, token));
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_task == request)
                SetNotice($"Windows couldn’t read {Name}: {Describe(error)}", ViewerNoticeKind.Error);
        }
        finally
        {
            if (_task == request)
            {
                _task = null;
                SetTaskLabel(null);
            }
        }
    }

    /// <summary>Reads the selected bytes off the window thread and puts their text on the clipboard.</summary>
    private async Task CopyAsync()
    {
        if (!HasSelection || _file is not { } file || EffectiveSelection is not { } selection)
            return;
        var all = _isAllSelected;
        var (mode, encoding) = (_mode, _encoding);

        var previous = _task;
        await using var request = new ReadCancellation();
        _task = request;
        previous?.Cancel();
        SetNotice(null, ViewerNoticeKind.None);
        _ = Work.ObserveAsync(ShowTaskAsync(request, "Copying…"));
        try
        {
            var copy = all
                ? await file.ReadCopyAsync(mode, encoding, request.Token)
                : await file.ReadCopyAsync(mode, selection.Start, selection.End, encoding, request.Token);
            if (_task != request)
                return;
            var limit = $"{ViewerFile.MaxCopyCharacters / (1024.0 * 1024.0):0.0} MB";
            switch (copy)
            {
                case ViewerCopy.Ready ready:
                    if (!await _putOnClipboard(ready.Text) && _task == request)
                        SetNotice("Another program is using the clipboard. Try again in a moment.", ViewerNoticeKind.Error);
                    break;
                case ViewerCopy.TooLarge when all:
                    SetNotice($"{Name} is too large to copy. Copy takes files up to {limit} as text.", ViewerNoticeKind.Warning);
                    break;
                case ViewerCopy.TooLarge:
                    SetNotice($"The selection is too large to copy. Copy takes up to {limit} of text.", ViewerNoticeKind.Warning);
                    break;
                case ViewerCopy.FileChanged:
                    SetNotice($"{Name} changed since it was opened. Press F2 to read it again.", ViewerNoticeKind.Warning);
                    break;
            }
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_task == request)
                SetNotice($"Windows couldn’t read {Name}: {Describe(error)}", ViewerNoticeKind.Error);
        }
        finally
        {
            if (_task == request)
            {
                _task = null;
                SetTaskLabel(null);
            }
        }
    }

    private async Task ShowTaskAsync(ReadCancellation request, string label)
    {
        try
        {
            await Task.Delay(QuietDelay, request.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_task == request)
            SetTaskLabel(label);
    }

    // Windows' own words for the failure, such as "Access is denied.", when it is a Windows error.
    internal static string Describe(Exception error) =>
        ((uint)error.HResult & 0xFFFF0000u) == 0x80070000u
            ? new Win32Exception(error.HResult & 0xFFFF).Message
            : error.Message;

    private void Fail(string verb, Exception error)
    {
        _failureTitle = $"Windows couldn’t {verb} {Name}";
        _failureDetail = Describe(error);
        _pendingRows = 0;
        SetState(ViewerState.Failed);
    }

    private void SetState(ViewerState state)
    {
        var changed = State != state;
        State = state;
        if (changed)
        {
            Raise(nameof(State));
            Raise(nameof(IsPageShown));
            Raise(nameof(ModeName));
            Raise(nameof(CanRetry));
        }
        Raise(nameof(EmptyTitle));
        Raise(nameof(EmptyDetail));
        RaiseNotice();
        RefreshCommands();
    }

    private void SetReading(bool reading)
    {
        if (_isReading == reading)
            return;
        _isReading = reading;
        Raise(nameof(EmptyTitle));
        RaiseNotice();
    }

    private void SetTaskLabel(string? label)
    {
        if (_taskLabel == label)
            return;
        _taskLabel = label;
        RaiseNotice();
    }

    private void SetNotice(string? notice, ViewerNoticeKind kind)
    {
        if (_notice == notice && _noticeKind == kind)
            return;
        _notice = notice;
        _noticeKind = kind;
        RaiseNotice();
    }

    private void RaiseNotice()
    {
        Raise(nameof(Notice));
        Raise(nameof(NoticeKind));
    }

    private void RefreshCommands()
    {
        Copy.Refresh();
        SelectAll.Refresh();
        FindNext.Refresh();
        FindPrevious.Refresh();
        ShowText.Refresh();
        ShowHex.Refresh();
        ToggleWrap.Refresh();
        foreach (var command in _encodingCommands.Values)
            command.Refresh();
    }

    private bool Set(ref bool field, bool value, string name)
    {
        if (field == value)
            return false;
        field = value;
        Raise(name);
        return true;
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new(name));

    /// <summary>A place in the file: the start of a line or hex row, and the row within a wrapped line.</summary>
    private readonly record struct Position(long Top, int TopRow);

    private sealed record Page(ViewerMode Mode, ViewerEncoding Encoding, Position At,
        IReadOnlyList<ViewerTextLine> Lines, IReadOnlyList<ViewerHexRow> HexRows, bool ReachesEnd);

    /// <summary>One row on screen: a line, or the part of a wrapped line from Start to End in its text.</summary>
    private readonly record struct DisplayRow(int Line, int RowInLine, int Start, int End, string Text);
}

/// <summary>A place that Go to names: a line in Text, a byte offset, or a percent of the file.</summary>
internal abstract record ViewerTarget
{
    private ViewerTarget() { }

    /// <param name="Number">Counted from 1.</param>
    internal sealed record Line(long Number) : ViewerTarget;
    internal sealed record Offset(long Bytes) : ViewerTarget;
    internal sealed record Percent(double Value) : ViewerTarget;

    /// <summary>
    /// "50%" is a percent and "0x1F00" an offset in either mode; a plain number is a line in Text and an offset in
    /// Hex, as the position in the status line shows. Null for text that names no place.
    /// </summary>
    internal static ViewerTarget? Read(string text, ViewerMode mode)
    {
        var place = text.Trim();
        if (place.EndsWith('%'))
            return double.TryParse(place[..^1], NumberStyles.Float, CultureInfo.CurrentCulture, out var percent) &&
                   double.IsFinite(percent) && percent >= 0 ? new Percent(percent) : null;
        if (place.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(place[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) &&
                   hex >= 0 ? new Offset(hex) : null;
        if (!long.TryParse(place, NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var number))
            return null;
        return mode == ViewerMode.Hex ? new Offset(number) : number >= 1 ? new Line(number) : null;
    }
}
