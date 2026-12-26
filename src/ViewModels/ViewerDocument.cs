using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.ViewModels;

/// <summary>A run of characters in <see cref="ViewerDocument.PageText"/> that shows as selected.</summary>
public readonly record struct ViewerSpan(int Start, int Length);

/// <summary>The archive that the Viewer's files lie in. The Viewer writes the file it shows into a folder of its own below
/// <paramref name="ViewFolder"/>, and removes it when it shows another file or closes.</summary>
internal sealed record ViewedArchive(OpenedArchive Archive, string ViewFolder);

/// <summary>What the Viewer's Picture mode shows: a picture, which the window decodes, a PDF's page, or why neither shows.</summary>
internal abstract record ViewerPicture
{
    private ViewerPicture() { }

    /// <param name="Path">The file on disk the window decodes: the file, or its copy from an archive.</param>
    internal sealed record Image(string Path) : ViewerPicture;

    /// <param name="Index">The page shown, counted from 0.</param>
    internal sealed record Pages(PdfPages Document, int Index) : ViewerPicture;

    /// <summary>Windows could not show the file as a picture; Text and Hex still show it.</summary>
    internal sealed record Failed(InspectorNote Note) : ViewerPicture;
}

/// <summary>
/// One Viewer window's document: the open file, the mode and encoding the page shows in, the page
/// on screen and the selection. The page is read at a byte position, and only the rows the window
/// shows are read, so a file of any size opens at once. A reply that no longer belongs to the
/// latest request is dropped; a closed document drops every reply. With several files, as from
/// marked files, Next file and Previous file show the others in the same window. A picture or a PDF
/// opens in Picture mode, whose decoding and zoom belong to the window.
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
    private readonly ViewedArchive? _archive;
    // Keeps the copy of an archive inside another while the Viewer reads from it.
    private readonly IDisposable? _keptArchive;
    // The copy of the archive's file that _file reads, and that file's index in _files.
    private (ViewCopy Copy, int Index)? _copy;
    private long? _unpacked;
    private readonly Func<string, Task<bool>> _putOnClipboard;
    private readonly Dictionary<ViewerEncoding, OperationCommand> _encodingCommands = [];
    private ViewerFile? _file;
    // The places in _files of the file that is open and of the file whose page shows. While the next file opens, the
    // page of the file before still shows, and _fileIndex already names the next one.
    private int _openIndex;
    private int _shownIndex;
    // The open or page read whose result shows next, and the Find or Copy that runs.
    private ReadCancellation? _read;
    private ReadCancellation? _task;
    private int _pendingRows;
    private bool _isScrolling;
    private bool _isClosed;
    private bool _isReading;
    private Activity? _activity;
    private Note? _notice;
    private ViewerNoticeKind _noticeKind;
    private Failure? _failure;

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

    // Shows instead of the page while not null. _mode and _encoding stay those that Text and Hex open in.
    private ViewerPicture? _picture;
    // The window's decodes and the PDF renders that read the file since its copy was written; the copy is removed
    // only after they end.
    private Task _pictureReads = Task.CompletedTask;
    private (uint Width, uint Height)? _pixels;
    private double? _zoom;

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

    internal ViewerDocument(string path, Func<string, Task<bool>> putOnClipboard) : this([path], 0, putOnClipboard)
    {
    }

    /// <param name="files">The files Next file and Previous file move through; <paramref name="index"/> is the one shown first.
    /// In <paramref name="archive"/>, each is its path below the archive file, such as C:\a.zip\docs\b.txt.</param>
    internal ViewerDocument(ImmutableArray<string> files, int index, Func<string, Task<bool>> putOnClipboard,
        ViewedArchive? archive = null)
    {
        _files = files;
        _fileIndex = Math.Clamp(index, 0, files.Length - 1);
        _path = files[_fileIndex];
        _archive = archive;
        _keptArchive = archive?.Archive.Keep();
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
        ShowText = new(() => ShowMode(ViewerMode.Text), IsOpen);
        ShowHex = new(() => ShowMode(ViewerMode.Hex), IsOpen);
        ShowPicture = new(() => _ = Work.ObserveAsync(OpenPictureAsync()), () => IsOpen() && _picture is null);
        ToggleWrap = new(SwitchWrap, () => IsShown() && _mode == ViewerMode.Text);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get; private set; }

    public string Title => _files.Length > 1
        ? Strings.Format("viewer", "title_of", Name, _fileIndex + 1, _files.Length)
        : Strings.Format("viewer", "title", Name);

    /// <summary>"Text", "Hex" or "Picture" while a page or a picture shows.</summary>
    public string ModeName => !IsPageShown ? string.Empty
        : _picture is not null ? Strings.Get("viewer", "picture")
        : _mode == ViewerMode.Hex ? Strings.Get("viewer", "hex") : Strings.Get("viewer", "text");

    public ViewerState State { get; private set; }

    public bool IsPageShown => State == ViewerState.Shown;

    public string EmptyTitle => State switch
    {
        ViewerState.Opening => _unpacked is { } bytes ? Strings.Format("viewer", "unpacking", ByteSize.Format(bytes))
            : _isReading ? Strings.Get("viewer", "reading") : string.Empty,
        ViewerState.Failed when _failure is { } failure => failure.Step switch
        {
            Step.Unpack => Strings.Format("viewer", "unpack_failed", failure.Name),
            Step.Read => Strings.Format("viewer", "read_failed", failure.Name),
            _ => Strings.Format("viewer", "open_failed", failure.Name)
        },
        _ => string.Empty
    };

    public string EmptyDetail => State != ViewerState.Failed || _failure is not { } failure ? string.Empty
        : failure.Reason switch
        {
            FailureReason.Damaged => Strings.Get("viewer", "damaged_in_archive"),
            FailureReason.NotWritten => Strings.Get("viewer", "not_written"),
            _ => failure.Detail
        };

    public bool CanRetry => State == ViewerState.Failed;

    public ViewerMode Mode => _mode;

    public bool IsText => ShowsPage && _mode == ViewerMode.Text;

    public bool IsHex => ShowsPage && _mode == ViewerMode.Hex;

    /// <summary>Picture mode shows: the picture, the PDF's page, or why neither shows.</summary>
    public bool IsPicture => IsPageShown && _picture is not null;

    /// <summary>The Text or Hex page shows.</summary>
    public bool ShowsPage => IsPageShown && _picture is null;

    /// <summary>Find works on a Text or Hex page. It opens while a file still opens, so the person can type ahead.</summary>
    public bool CanOpenFind => ShowsPage || State == ViewerState.Opening;

    /// <summary>A Text or Hex page and a picture have a zoom; a PDF's page always fits the window.</summary>
    public bool CanZoom => ShowsPage || ShowsImage;

    /// <summary>A picture or a PDF's page shows.</summary>
    public bool ShowsPicture => IsPageShown && _picture is ViewerPicture.Image or ViewerPicture.Pages;

    /// <summary>A picture shows, which the window can fit and zoom.</summary>
    public bool ShowsImage => IsPageShown && _picture is ViewerPicture.Image;

    /// <summary>The file did not show as a picture, so the reason shows, with Text and Hex in its place.</summary>
    public bool IsPictureFailed => IsPageShown && _picture is ViewerPicture.Failed;

    /// <summary>Why the file did not show as a picture, in Quick View's words. Its words for a protected PDF name an
    /// Open button, which the Viewer does not have.</summary>
    public string PictureFailure => _picture switch
    {
        ViewerPicture.Failed { Note: InspectorNote.PdfProtected } => Strings.Get("viewer", "pdf_protected"),
        ViewerPicture.Failed failed => failed.Note.Text,
        _ => string.Empty
    };

    /// <summary>What Picture mode shows, for the window to decode; null while it does not show.</summary>
    internal ViewerPicture? Picture => IsPageShown ? _picture : null;

    public bool Wrap => _wrap;

    public ViewerEncoding Encoding => _encoding;

    public string EncodingName => IsText ? NameOf(_encoding) : string.Empty;

    /// <summary>The file's length; a picture's size in pixels once the window has read it.</summary>
    public string SizeText => _file is not { } file || !IsPageShown ? string.Empty
        : _picture is ViewerPicture.Image && _pixels is { } pixels ? Strings.Format("viewer", "pixels", pixels.Width, pixels.Height)
        : Strings.Format("viewer", "size", file.Length);

    /// <summary>"Top", a percentage or "End" in Text; the first row's offset in Hex; the zoom of a picture; the page of
    /// a PDF.</summary>
    public string PositionText => _file is not { } file || !IsPageShown ? string.Empty
        : _picture is ViewerPicture.Image ? _zoom is { } zoom ? Strings.Format("viewer", "percent", zoom * 100) : string.Empty
        : _picture is ViewerPicture.Pages pages ? Strings.Format("viewer", "pdf_page", pages.Index + 1, pages.Document.Count)
        : _picture is not null ? string.Empty
        : _mode == ViewerMode.Hex ? _top.ToString(file.Length >= 1L << 32 ? "X16" : "X8")
        : IsAtStart ? Strings.Get("viewer", "top")
        : ShowsEnd ? Strings.Get("viewer", "end")
        : Strings.Format("viewer", "percent", VisibleStart * 100 / Math.Max(1, file.Length));

    /// <summary>The rows on screen, one per line of text.</summary>
    public string PageText { get; private set; } = string.Empty;

    /// <summary>The selected parts of <see cref="PageText"/>; changes with it.</summary>
    public IReadOnlyList<ViewerSpan> Highlights { get; private set; } = [];

    /// <summary>The scroll bar maps to the byte position, so a jump reaches any part of a file of any size.</summary>
    public double ScrollValue => _file is { Length: > 0 } file ? (double)VisibleStart / file.Length : 0;

    public double ScrollViewport => _file is { Length: > 0 } file ? (double)(VisibleEnd - VisibleStart) / file.Length : 1;

    /// <summary>False while the whole file shows, as Notepad's scroll bar is.</summary>
    public bool CanScroll => IsShown() && !(IsAtStart && ShowsEnd);

    public string Notice => _isReading && IsPageShown ? Strings.Get("viewer", "reading")
        : _activity is { } activity ? activity switch
        {
            Activity.GoingToLine => Strings.Get("viewer", "going_to_line"),
            Activity.Searching => Strings.Get("viewer", "searching"),
            _ => Strings.Get("viewer", "copying")
        }
        : _notice is { } notice ? Words(notice) : string.Empty;

    public ViewerNoticeKind NoticeKind => _isReading && IsPageShown || _activity is not null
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

    /// <summary>Shows the file as a picture, or a PDF's pages, as Total Commander's key 4.</summary>
    public OperationCommand ShowPicture { get; }

    public OperationCommand ToggleWrap { get; }

    internal bool HasFindQuery => _findText.Length > 0;

    /// <summary>Progress shows, so Escape stops that work instead of closing the window.</summary>
    internal bool IsBusy => _isReading && IsPageShown || _activity is not null;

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

    // Behind a picture the rows can still be those of the file before, so only the place itself counts.
    private long PlaceToShow => _picture is null ? VisibleStart : _top;

    internal OperationCommand ChooseEncoding(ViewerEncoding encoding)
    {
        if (!_encodingCommands.TryGetValue(encoding, out var command))
            _encodingCommands[encoding] = command = new(() => Choose(encoding), IsOpen);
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
        // Retry after a failure also opens at the place the page showed, or as the picture that showed.
        var hadShown = _hasPage;
        var asPicture = hadShown ? _picture is not null : Inspector.IsPicture(_path) || Inspector.IsPdf(_path);
        var showedEnd = hadShown && ShowsEnd;
        var at = Here;
        var (mode, encoding) = (_mode, _encoding);

        var previous = _read;
        await using var request = new ReadCancellation();
        _read = request;
        previous?.Cancel();
        _pendingRows = 0;
        _ = Work.ObserveAsync(ShowReadingAsync(request));
        var index = _fileIndex;
        ViewerFile? opened = null;
        // A copy written for this request; it replaces _copy only together with the file opened on it.
        ViewCopy? unpacked = null;
        var step = Step.Open;
        try
        {
            var path = _path;
            if (_archive is not null && _copy is { } current && current.Index == index)
                path = current.Copy.File!;
            else if (_archive is { } packed)
            {
                step = Step.Unpack;
                if (await UnpackAsync(packed, _path, request) is not { } copy)
                    return;
                if (copy.File is not { } copied)
                {
                    _ = Work.ObserveAsync(Task.Run(copy.Remove));
                    Fail(copy.Report.Items is [{ Outcome: ExtractOutcome.Damaged }]
                        ? new Failure(step, Name, FailureReason.Damaged)
                        : copy.Report.Failure?.Message is { } message ? new Failure(step, Name, FailureReason.Given, message)
                        : new Failure(step, Name, FailureReason.NotWritten));
                    return;
                }
                unpacked = copy;
                path = copied;
                step = Step.Open;
            }
            opened = await ViewerFile.OpenAsync(path, request.Token);
            if (_read != request)
                return;
            var old = _file;
            var file = _file = opened;
            _openIndex = index;
            opened = null;
            // The file before is closed first, because its copy cannot be removed while it is open. The PDF that
            // shows reads its own file, so it closes now; its page stays on screen until the new content replaces it.
            var oldCopy = unpacked is null ? null : _copy?.Copy;
            if (unpacked is not null)
                _copy = (unpacked, index);
            unpacked = null;
            (_picture as ViewerPicture.Pages)?.Document.Dispose();
            var oldReads = oldCopy is null ? Task.CompletedTask : TakePictureReadsAsync();
            if (old is not null || oldCopy is not null)
                _ = Work.ObserveAsync(CloseFileAsync(old, oldReads, oldCopy));

            step = Step.Read;
            if (!hadShown)
                (mode, encoding) = (file.Format.Mode, file.Format.Encoding);
            if (asPicture)
            {
                var top = hadShown ? Math.Min(at.Top, file.Length) : 0;
                await ReadPictureAsync(() => LoadPictureAsync(path, mode, encoding, top, request));
                return;
            }
            var rows = _rows;
            var page = !hadShown ? await ReadPageAsync(file, mode, encoding, new(StartOf(file, mode, encoding), 0), request.Token)
                : showedEnd ? await EndPageAsync(file, mode, encoding, request.Token)
                : await ReadPageAsync(file, mode, encoding, at with { Top = Math.Min(at.Top, file.Length) }, request.Token);
            if (_read != request)
                return;
            SetPicture(null);
            SetState(ViewerState.Shown);
            Apply(page);
            // The window grew during the read, so the page is too short for it.
            if (_rows > rows)
                ShowPage((shown, token) => ReadPageAsync(shown, page.Mode, page.Encoding, page.At, token));
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_read == request)
                Fail(step, error);
        }
        finally
        {
            if (opened is not null)
                await opened.DisposeAsync();
            if (unpacked is not null)
                _ = Work.ObserveAsync(Task.Run(unpacked.Remove));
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
                SetNotice(new Note.PastPercent(), ViewerNoticeKind.Warning);
                return true;
            case ViewerTarget.Percent percent:
                SetNotice(null, ViewerNoticeKind.None);
                ScrollTo(percent.Value / 100);
                return true;
            case ViewerTarget.Offset { Bytes: var bytes } when bytes >= file.Length:
                GoToEnd();
                SetNotice(new Note.PastOffset(file.Length, bytes), ViewerNoticeKind.Warning);
                return true;
            case ViewerTarget.Offset offset:
                SetNotice(null, ViewerNoticeKind.None);
                Jump((shown, token) => PageAtMatchAsync(shown, new ViewerMatch(offset.Bytes, offset.Bytes), token));
                return true;
            case ViewerTarget.Line line:
                _ = Work.ObserveAsync(GoToLineAsync(line.Number));
                return true;
            default:
                SetNotice(new Note.GoToHelp(_mode), ViewerNoticeKind.Warning);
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
        _ = Work.ObserveAsync(ShowTaskAsync(request, Activity.GoingToLine));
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
            SetNotice(new Note.PastLine(lines, number), ViewerNoticeKind.Warning);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_task == request)
                SetNotice(new Note.ReadFailed(Name, Describe(error)), ViewerNoticeKind.Error);
        }
        finally
        {
            if (_task == request)
            {
                _task = null;
                SetActivity(null);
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
            if (!_hasPage)
                ReturnToShownFile();
        }
        if (_task is { } task)
        {
            task.Cancel();
            _task = null;
            SetActivity(null);
        }
        return true;
    }

    /// <summary>Names the file whose page still shows again, after the open of the next file was stopped.</summary>
    private void ReturnToShownFile()
    {
        NameFile(_shownIndex);
        _hasPage = true;
        RefreshCommands();
        // The next file was open already and only its first page was missing, so the shown file has to open again.
        if (_openIndex != _shownIndex)
            _ = Work.ObserveAsync(OpenAsync());
    }

    private void NameFile(int index)
    {
        _fileIndex = index;
        _path = _files[index];
        Name = FileNameOf(_path);
        Raise(nameof(Name));
        Raise(nameof(Title));
        NextFile.Refresh();
        PreviousFile.Refresh();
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
        var copy = _copy?.Copy;
        _copy = null;
        _keptArchive?.Dispose();
        (_picture as ViewerPicture.Pages)?.Document.Dispose();
        _picture = null;
        return CloseFileAsync(file, TakePictureReadsAsync(), copy);
    }

    /// <summary>Shows the PDF page <paramref name="step"/> pages after the shown one, within the file.</summary>
    /// <returns>False when no PDF page shows.</returns>
    internal bool StepPage(int step)
    {
        if (Picture is not ViewerPicture.Pages pages)
            return false;
        // While the next file opens, the PDF before is closed and only its last page stays on screen.
        if (!_hasPage)
            return true;
        var index = (int)Math.Clamp((long)pages.Index + step, 0, Math.Max(0, pages.Document.Count - 1));
        if (index != pages.Index)
            SetPicture(pages with { Index = index });
        return true;
    }

    /// <summary>Runs work that reads the shown picture's file. A copy from an archive is removed only after the work ends.</summary>
    internal Task<T> ReadPictureAsync<T>(Func<Task<T>> read)
    {
        var work = read();
        var ended = work.ContinueWith(static _ => { }, TaskScheduler.Default);
        _pictureReads = _pictureReads.IsCompleted ? ended : Task.WhenAll(_pictureReads, ended);
        return work;
    }

    /// <summary>The window could not decode the picture that shows; <paramref name="reason"/> is Windows' message.</summary>
    /// <param name="decodeError">The decoder's error; null when the file could not be opened.</param>
    internal void ReportPictureFailure(ViewerPicture.Image image, string reason, int? decodeError)
    {
        if (ReferenceEquals(Picture, image))
            SetPicture(new ViewerPicture.Failed(Inspector.PictureNote(image.Path, reason, decodeError)));
    }

    /// <summary>The window could not render the PDF page that shows; <paramref name="reason"/> is Windows' message.</summary>
    internal void ReportPageFailure(ViewerPicture.Pages pages, string reason)
    {
        if (ReferenceEquals(Picture, pages))
            SetPicture(new ViewerPicture.Failed(new InspectorNote.PdfFailed(reason)));
    }

    /// <summary>The picture's own size in pixels, which the window reads when it decodes it.</summary>
    internal void ShowPixels(ViewerPicture.Image image, uint width, uint height)
    {
        if (!ReferenceEquals(Picture, image))
            return;
        _pixels = (width, height);
        Raise(nameof(SizeText));
    }

    /// <summary>The window's zoom of the picture; 1 shows each of its pixels as one pixel of the screen.</summary>
    internal void ShowZoom(double zoom)
    {
        _zoom = zoom;
        Raise(nameof(PositionText));
    }

    /// <summary>
    /// Shows another of the files from its start, in the mode and encoding its first bytes suggest, as a new Viewer
    /// would. The page of the file before stays until the other file has opened; Escape returns to it.
    /// </summary>
    private void ShowFile(int index)
    {
        if (_isClosed || index < 0 || index >= _files.Length || index == _fileIndex)
            return;
        _task?.Cancel();
        _task = null;
        SetActivity(null);
        SetNotice(null, ViewerNoticeKind.None);
        _hasPage = false;
        _selection = null;
        _anchor = null;
        _isAllSelected = false;
        if (IsShown())
            Render();
        else
            RefreshCommands();
        NameFile(index);
        _ = Work.ObserveAsync(OpenAsync());
    }

    private static string FileNameOf(string path) => System.IO.Path.GetFileName(path) is { Length: > 0 } name ? name : path;

    private static async Task CloseFileAsync(ViewerFile? file, Task pictureReads, ViewCopy? copy)
    {
        if (file is not null)
            await file.DisposeAsync();
        if (copy is null)
            return;
        await pictureReads;
        await Task.Run(copy.Remove);
    }

    private Task TakePictureReadsAsync()
    {
        var reads = _pictureReads;
        _pictureReads = Task.CompletedTask;
        return reads;
    }

    /// <summary>Shows the open file as a picture in place of its page; Text and Hex then return to the page's place.</summary>
    private async Task OpenPictureAsync()
    {
        if (!IsOpen() || _picture is not null)
            return;
        var path = _copy?.Copy.File ?? _path;
        var previous = _read;
        await using var request = new ReadCancellation();
        _read = request;
        previous?.Cancel();
        _pendingRows = 0;
        _ = Work.ObserveAsync(ShowReadingAsync(request));
        try
        {
            await ReadPictureAsync(() => LoadPictureAsync(path, _mode, _encoding, VisibleStart, request));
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

    /// <summary>Opens the file's picture and shows it, or closes it again when another request or Close came first.</summary>
    /// <param name="top">The place in the file that Text and Hex show after the picture.</param>
    /// <returns>True when it shows.</returns>
    private async Task<bool> LoadPictureAsync(string path, ViewerMode mode, ViewerEncoding encoding, long top,
        ReadCancellation request)
    {
        ViewerPicture picture;
        try
        {
            picture = Inspector.IsPdf(path)
                ? new ViewerPicture.Pages(await Task.Run(() => PdfPages.OpenAsync(path, request.Token), request.Token), Index: 0)
                : new ViewerPicture.Image(path);
        }
        catch (Exception) when (request.Token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception error) when (Inspector.PdfNote(error) is { } note)
        {
            picture = new ViewerPicture.Failed(note);
        }
        if (_read != request)
        {
            (picture as ViewerPicture.Pages)?.Document.Dispose();
            return false;
        }
        (_mode, _encoding, _top, _hasPage, _shownIndex) = (mode, encoding, top, true, _fileIndex);
        SetPicture(picture);
        SetState(ViewerState.Shown);
        return true;
    }

    /// <summary>Shows a picture in place of the page, or the page again for null.</summary>
    private void SetPicture(ViewerPicture? picture)
    {
        if (ReferenceEquals(picture, _picture))
            return;
        var shown = (_picture as ViewerPicture.Pages)?.Document;
        if (shown is null || (picture as ViewerPicture.Pages)?.Document != shown)
        {
            shown?.Dispose();
            _pixels = null;
            _zoom = null;
        }
        _picture = picture;
        if (picture is not null)
        {
            // Find, Copy and Go to read the page, which no longer shows.
            _task?.Cancel();
            _task = null;
            SetActivity(null);
            SetNotice(null, ViewerNoticeKind.None);
            _selection = null;
            _anchor = null;
            _isAllSelected = false;
        }
        RaiseContent();
        RefreshCommands();
    }

    // Picture comes first: the window then still knows whether the content that leaves has the keyboard focus.
    private void RaiseContent()
    {
        foreach (var name in new[]
                 {
                     nameof(Picture), nameof(ShowsPage), nameof(ShowsPicture), nameof(ShowsImage), nameof(IsPictureFailed),
                     nameof(PictureFailure), nameof(IsPicture), nameof(IsText), nameof(IsHex), nameof(ModeName),
                     nameof(EncodingName), nameof(SizeText), nameof(PositionText), nameof(CanScroll),
                     nameof(CanOpenFind), nameof(CanZoom),
                 })
            Raise(name);
    }

    /// <summary>Writes the archive's file at <paramref name="path"/> into a folder of its own, showing the bytes written
    /// while it works.</summary>
    /// <returns>Null when a newer request or Close replaced this one; the copy is then removed.</returns>
    private async Task<ViewCopy?> UnpackAsync(ViewedArchive packed, string path, ReadCancellation request)
    {
        SetUnpacked(0);
        try
        {
            var progress = new Progress<long>(bytes =>
            {
                if (_read == request)
                    SetUnpacked(bytes);
            });
            var entry = FolderRows.InnerPath(packed.Archive.Path, path) ?? string.Empty;
            var copy = await packed.Archive.ExtractForViewAsync(entry, packed.ViewFolder, progress, request.Token);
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

    /// <summary>A Text or Hex page shows.</summary>
    private bool IsShown() => !_isClosed && _file is not null && ShowsPage;

    /// <summary>The file that the title names shows, in any mode, so it can show in another.</summary>
    private bool IsOpen() => !_isClosed && _file is not null && IsPageShown && _hasPage;

    private bool CanFind() => IsShown() && _hasPage && _findText.Length > 0;

    private static long StartOf(ViewerFile file, ViewerMode mode, ViewerEncoding encoding) =>
        mode == ViewerMode.Text ? file.GetTextStart(encoding) : 0;

    private long MaxHexTop(ViewerFile file)
    {
        var rows = (file.Length + ViewerHexRow.Width - 1) / ViewerHexRow.Width;
        return Math.Max(0, rows - _rows) * ViewerHexRow.Width;
    }

    private void Jump(Func<ViewerFile, CancellationToken, Task<Page>> read)
    {
        if (IsShown())
            ShowPage(read);
    }

    private void ShowPage(Func<ViewerFile, CancellationToken, Task<Page>> read)
    {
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
        // While the next file opens, a move on the page of the file before must not stop that open.
        if (_isClosed || !IsPageShown || !_hasPage || _file is not { } file)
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
                Fail(Step.Read, error);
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
        SetPicture(null);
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
        _shownIndex = _fileIndex;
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
        if (!IsOpen() || mode == _mode && _picture is null)
            return;
        var at = PlaceToShow;
        var encoding = _encoding;
        ShowPage((file, token) => mode == ViewerMode.Hex
            ? ReadPageAsync(file, mode, encoding, new(Math.Min(at - at % ViewerHexRow.Width, MaxHexTop(file)), 0), token)
            : TextPageAtAsync(file, encoding, at, token));
    }

    /// <summary>Shows Text in another encoding, also from Hex, from the first line at or after the shown byte.</summary>
    private void Choose(ViewerEncoding encoding)
    {
        if (!IsOpen() || encoding == _encoding && _mode == ViewerMode.Text && _picture is null)
            return;
        var at = PlaceToShow;
        ShowPage((file, token) => TextPageAtAsync(file, encoding, at, token));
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
            SetNotice(new Note.HexPairs(), ViewerNoticeKind.Warning);
            return;
        }
        if (!_hexBytes && text.Length > ViewerFile.MaxFindTextLength)
        {
            SetNotice(new Note.FindLimit(), ViewerNoticeKind.Warning);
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
        _ = Work.ObserveAsync(ShowTaskAsync(request, Activity.Searching));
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
                SetNotice(new Note.NotFound(text), ViewerNoticeKind.Warning);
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
                SetNotice(new Note.ReadFailed(Name, Describe(error)), ViewerNoticeKind.Error);
        }
        finally
        {
            if (_task == request)
            {
                _task = null;
                SetActivity(null);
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
        _ = Work.ObserveAsync(ShowTaskAsync(request, Activity.Copying));
        try
        {
            var copy = all
                ? await file.ReadCopyAsync(mode, encoding, request.Token)
                : await file.ReadCopyAsync(mode, selection.Start, selection.End, encoding, request.Token);
            if (_task != request)
                return;
            switch (copy)
            {
                case ViewerCopy.Ready ready:
                    if (!await _putOnClipboard(ready.Text) && _task == request)
                        SetNotice(new Note.ClipboardBusy(), ViewerNoticeKind.Error);
                    break;
                case ViewerCopy.TooLarge when all:
                    SetNotice(new Note.FileTooLarge(Name), ViewerNoticeKind.Warning);
                    break;
                case ViewerCopy.TooLarge:
                    SetNotice(new Note.SelectionTooLarge(), ViewerNoticeKind.Warning);
                    break;
                case ViewerCopy.FileChanged:
                    SetNotice(new Note.FileChanged(Name), ViewerNoticeKind.Warning);
                    break;
            }
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_task == request)
                SetNotice(new Note.ReadFailed(Name, Describe(error)), ViewerNoticeKind.Error);
        }
        finally
        {
            if (_task == request)
            {
                _task = null;
                SetActivity(null);
            }
        }
    }

    private async Task ShowTaskAsync(ReadCancellation request, Activity activity)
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
            SetActivity(activity);
    }

    /// <summary>Raises the text properties again after a change of language. <see cref="NoticeKind"/> is raised too,
    /// because the window words it with a function that runs again only when it changes.</summary>
    internal void RefreshText()
    {
        foreach (var name in new[]
                 {
                     nameof(Title), nameof(ModeName), nameof(EmptyTitle), nameof(EmptyDetail), nameof(SizeText),
                     nameof(PositionText), nameof(PictureFailure), nameof(Notice), nameof(NoticeKind),
                 })
            Raise(name);
    }

    private static string Words(Note note) => note switch
    {
        Note.PastPercent => Strings.Get("viewer", "past_percent"),
        Note.PastOffset past => Strings.Format("viewer", "past_offset", past.Length, past.Offset),
        Note.PastLine past => Strings.Format("viewer", "past_line", past.Lines, past.Line),
        Note.GoToHelp { Mode: ViewerMode.Hex } => Strings.Get("viewer", "go_to_hex_help"),
        Note.GoToHelp => Strings.Get("viewer", "go_to_text_help"),
        Note.ReadFailed failed => Strings.Format("viewer", "read_error", failed.Name, failed.Detail),
        Note.HexPairs => Strings.Get("viewer", "hex_pairs"),
        Note.FindLimit => Strings.Format("viewer", "find_limit", ViewerFile.MaxFindTextLength),
        Note.NotFound missing => Strings.Format("viewer", "not_found", missing.Text),
        Note.ClipboardBusy => Strings.Get("viewer", "clipboard_busy"),
        Note.FileTooLarge large => Strings.Format("viewer", "file_too_large", large.Name, CopyLimitMegabytes),
        Note.SelectionTooLarge => Strings.Format("viewer", "selection_too_large", CopyLimitMegabytes),
        Note.FileChanged changed => Strings.Format("viewer", "file_changed", changed.Name),
        _ => string.Empty
    };

    private static double CopyLimitMegabytes => ViewerFile.MaxCopyCharacters / (1024.0 * 1024.0);

    // Windows' own words for the failure, such as "Access is denied.", when it is a Windows error.
    internal static string Describe(Exception error) =>
        ((uint)error.HResult & 0xFFFF0000u) == 0x80070000u
            ? new Win32Exception(error.HResult & 0xFFFF).Message
            : error.Message;

    private void Fail(Step step, Exception error) => Fail(new Failure(step, Name, FailureReason.Given, Describe(error)));

    private void Fail(Failure failure)
    {
        _failure = failure;
        _pendingRows = 0;
        SetState(ViewerState.Failed);
    }

    private void SetState(ViewerState state)
    {
        var changed = State != state;
        State = state;
        if (changed)
        {
            RaiseContent();
            Raise(nameof(State));
            Raise(nameof(IsPageShown));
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

    private void SetActivity(Activity? activity)
    {
        if (_activity == activity)
            return;
        _activity = activity;
        RaiseNotice();
    }

    private void SetNotice(Note? notice, ViewerNoticeKind kind)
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
        ShowPicture.Refresh();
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

    /// <summary>The step of opening a file that failed.</summary>
    private enum Step
    {
        Open,
        Unpack,
        Read
    }

    private enum FailureReason
    {
        /// <summary>Windows or the archive gave its own words, the failure's detail.</summary>
        Given,
        Damaged,
        /// <summary>The archive gave no reason why the file was not written.</summary>
        NotWritten
    }

    /// <param name="Name">The file's name when the step failed.</param>
    private sealed record Failure(Step Step, string Name, FailureReason Reason, string Detail = "");

    /// <summary>The work whose progress the status line shows.</summary>
    private enum Activity
    {
        GoingToLine,
        Searching,
        Copying
    }

    /// <summary>What the status line says, kept as facts; <see cref="Words"/> words it when it is read.</summary>
    private abstract record Note
    {
        private Note() { }

        internal sealed record PastPercent : Note;
        internal sealed record PastOffset(long Length, long Offset) : Note;
        internal sealed record PastLine(long Lines, long Line) : Note;
        internal sealed record GoToHelp(ViewerMode Mode) : Note;
        /// <param name="Detail">Windows' own words.</param>
        internal sealed record ReadFailed(string Name, string Detail) : Note;
        internal sealed record HexPairs : Note;
        internal sealed record FindLimit : Note;
        internal sealed record NotFound(string Text) : Note;
        internal sealed record ClipboardBusy : Note;
        internal sealed record FileTooLarge(string Name) : Note;
        internal sealed record SelectionTooLarge : Note;
        internal sealed record FileChanged(string Name) : Note;
    }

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
