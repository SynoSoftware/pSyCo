using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Windows.System;

namespace Syno.SyCo.ViewModels;

/// <summary>One line of the inspector's facts. The view shows the value as text the person can select and copy.</summary>
public sealed record InspectorFact(string Label, string Value);

/// <summary>What the inspector shows above the facts of its entry.</summary>
internal abstract record InspectorPreview
{
    private InspectorPreview() { }

    /// <summary>The read waits for the cursor to settle, or runs.</summary>
    internal sealed record Reading : InspectorPreview;

    /// <summary>The first rows of a file, as the Viewer reads them: text in its encoding, or hex.</summary>
    /// <param name="Extent">How much of the file the rows show, which the status line words.</param>
    internal sealed record Page(string Text, PageExtent Extent) : InspectorPreview;

    /// <summary>An image file. The view decodes it at the pane's size, so a large photo never holds its full pixels.</summary>
    internal sealed record Picture(string Path) : InspectorPreview;

    /// <summary>A page of a PDF file, which the view renders at the pane's size; the inspector disposes the file when
    /// another preview replaces it.</summary>
    /// <param name="Index">The page shown, counted from 0.</param>
    internal sealed record Pages(PdfPages Document, int Index) : InspectorPreview;

    /// <summary>The names of the first marked entries, one per line in the list's order; a folder's ends in a backslash.</summary>
    /// <param name="More">The marked entries after the names shown.</param>
    internal sealed record Names(string List, int More) : InspectorPreview
    {
        /// <summary>The names, and after a long list how many more are marked, in the current language.</summary>
        internal string Text => More == 0 ? List : List + "\n" + Strings.FormatCount("inspector", "more_names", More);
    }

    /// <summary>Words instead of content: a folder's size, the totals of the marks, or why there is no preview.</summary>
    /// <param name="CanOpen">The file's default app can show what the pane cannot.</param>
    internal sealed record Message(InspectorNote Note, bool CanOpen) : InspectorPreview
    {
        /// <summary>The note in the current language.</summary>
        internal string Text => Note.Text;
    }
}

/// <summary>What the preview says instead of content, kept as facts; <see cref="Text"/> words them when read.</summary>
internal abstract record InspectorNote
{
    private InspectorNote() { }

    internal abstract string Text { get; }

    internal sealed record Nothing : InspectorNote
    {
        internal override string Text => Strings.Get("inspector", "nothing");
    }

    internal sealed record InArchive : InspectorNote
    {
        internal override string Text => Strings.Get("inspector", "in_archive");
    }

    /// <summary>A PDF that opens only with a password; the pane asks for none.</summary>
    internal sealed record PdfProtected : InspectorNote
    {
        internal override string Text => Strings.Get("inspector", "pdf_protected");
    }

    /// <param name="Reason">Windows' message.</param>
    internal sealed record PdfFailed(string Reason) : InspectorNote
    {
        internal override string Text => Strings.Format("inspector", "pdf_failed", Reason);
    }

    internal sealed record Empty : InspectorNote
    {
        internal override string Text => Strings.Get("inspector", "empty");
    }

    /// <param name="Detail">Windows' message.</param>
    internal sealed record Unreadable(string Name, string Detail) : InspectorNote
    {
        internal override string Text => Strings.Format("inspector", "unreadable", Name, Detail);
    }

    /// <param name="Codec">The Microsoft Store extension that decodes the format.</param>
    internal sealed record NoCodec(StoreCodec Codec) : InspectorNote
    {
        internal override string Text => Strings.Format("inspector", "no_codec", Codec.Name);
    }

    /// <param name="Reason">Windows' message.</param>
    internal sealed record PictureFailed(string Reason) : InspectorNote
    {
        internal override string Text => Strings.Format("inspector", "picture_failed", Reason);
    }

    /// <param name="Totals">The totals of the marks as the followed list's status line words them.</param>
    internal sealed record Marks(string Totals) : InspectorNote
    {
        internal override string Text => Totals;
    }

    /// <summary>What a folder holds as the panel knows it, else its size; the pane never walks the folder. The facts name
    /// the size beside it.</summary>
    /// <param name="OffersMeasure">The host page offers Calculate folder sizes, so the note may name it.</param>
    internal sealed record FolderContents(FolderTotals? Totals, bool OffersMeasure) : InspectorNote
    {
        internal override string Text => Totals is not { Bytes: not null } totals
            ? OffersMeasure ? Strings.Get("inspector", "folder_unmeasured") : Strings.Get("inspector", "folder_no_index_size")
            : Inspector.ContentsOf(totals) ?? Strings.Format("inspector", "folder_size", Inspector.SizeOf(totals));
    }
}

/// <summary>A Windows image codec that the Microsoft Store installs.</summary>
/// <param name="Page">The codec's page in the Microsoft Store app.</param>
internal sealed record StoreCodec(string Name, Uri Page);

/// <summary>How much of a file the preview's page shows.</summary>
internal abstract record PageExtent
{
    private PageExtent() { }

    /// <summary>Hex rows: <paramref name="Shown"/> of the file's <paramref name="Length"/> bytes.</summary>
    internal sealed record Bytes(long Shown, long Length) : PageExtent;

    /// <summary>Text lines in <paramref name="Encoding"/>; <paramref name="ReachesEnd"/> when they show the whole file.</summary>
    internal sealed record Lines(string Encoding, int Count, bool ReachesEnd) : PageExtent;
}

/// <summary>
/// A list the inspector can follow: a panel's tab, or the Search results, whose rows lie in many folders. The list
/// raises <see cref="INotifyPropertyChanged.PropertyChanged"/> with the name of <see cref="Current"/> or
/// <see cref="Marks"/> when the entry under the cursor or the marks change.
/// </summary>
internal interface IInspectorSource : INotifyPropertyChanged
{
    /// <summary>The entry under the cursor, with its own folder; null when there is none.</summary>
    EntryRow? Current { get; }

    /// <summary>The marked entries. A new list means new marks or new facts about them.</summary>
    IReadOnlyList<object> Marks { get; }

    /// <summary>The entries lie inside an archive, so the inspector reads none of their files.</summary>
    bool IsInArchive { get; }

    /// <summary>The totals of <paramref name="marks"/> as the list's own status line counts them. Runs off the window's thread.</summary>
    string DescribeMarks(IReadOnlyList<object> marks);
}

/// <summary>
/// The inspector: the facts and a preview of the entry under the cursor of the list it follows, or the totals of its
/// marks, with their names where the host asks for them. It is a consumer under the rules of publication and activity: it follows a list only while its pane shows,
/// and when it follows a list again it reads that list's current state. A cursor that moves cancels the read of
/// the entry it left, and a read starts only when the cursor has rested, so holding a key reads nothing per row.
/// </summary>
/// <param name="offersPanelCommands">The host page offers the panel's F3 View and Calculate folder sizes, so the
/// inspector may name them.</param>
/// <param name="listsMarkedNames">Several marked entries show their names, with their totals in the status line;
/// otherwise the preview shows only the totals.</param>
internal sealed class Inspector(bool offersPanelCommands = true, bool listsMarkedNames = false) : INotifyPropertyChanged
{
    // The panel's own rest before a folder change is read: Tab.ChangeDelay.
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(150);
    // The rows of a text page, and the most marked names the pane lists.
    internal const int PageRows = 60;

    // The product id is the one Microsoft's "HEIF extension codec" page links to.
    private static readonly StoreCodec Heif = new("HEIF Image Extensions", new("ms-windows-store://pdp/?ProductId=9PMMSR1CGPWG"));

    // The formats whose Windows codec is a Microsoft Store extension.
    private static readonly Dictionary<string, StoreCodec> StoreCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        [".heic"] = Heif,
        [".heif"] = Heif,
    };

    // The errors a WIC decoder gives about the file's own data, so a decoder for the format is installed.
    private static readonly HashSet<int> DamagedImageErrors =
    [
        unchecked((int)0x88982F61), // WINCODEC_ERR_BADHEADER
        unchecked((int)0x88982F62), // WINCODEC_ERR_FRAMEMISSING
        unchecked((int)0x88982F70), // WINCODEC_ERR_BADSTREAMDATA
    ];

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bmp", ".dib", ".gif", ".ico", ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".tif", ".tiff", ".jxr", ".wdp",
        ".webp", ".heic", ".heif", ".avif",
    };

    private IInspectorSource? _source;
    private Subject? _subject;
    private EntryRow? _observedRow;
    private ReadCancellation? _read;
    private DateTimeOffset? _created;
    // The Windows error of the last Open and the entry's name, while Windows refused it.
    private (int Error, string Name)? _openFailure;
    // The totals of the marks whose names show; null until the read after the marks changed has counted them.
    private string? _marksTotals;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The entry's name, or how many entries are marked; empty when there is nothing under the cursor.</summary>
    internal string Title { get; private set; } = string.Empty;

    internal ImmutableArray<InspectorFact> Facts { get; private set; } = [];

    /// <summary>Null until the inspector first follows a list.</summary>
    internal InspectorPreview? Preview { get; private set; }

    internal string Status => _openFailure is { } failure ? ShellOpen.Describe(failure.Error, failure.Name) ?? string.Empty : Preview switch
    {
        InspectorPreview.Reading => Strings.Get("inspector", "reading"),
        InspectorPreview.Page page => Describe(page.Extent),
        InspectorPreview.Picture => string.Empty,
        InspectorPreview.Names => _marksTotals ?? string.Empty,
        InspectorPreview.Pages { Document.Count: > 1 } pages => Strings.Format("inspector", "pdf_page", pages.Index + 1,
            pages.Document.Count, Strings.ShortcutText(VirtualKey.PageDown), Strings.ShortcutText(VirtualKey.PageUp)),
        InspectorPreview.Pages { Document.Count: 1 } => Strings.Get("inspector", "pdf_one_page"),
        _ => string.Empty
    };

    private string Describe(PageExtent extent) => extent switch
    {
        PageExtent.Bytes bytes when bytes.Shown >= bytes.Length => Strings.Format("inspector", "hex_whole", bytes.Length),
        PageExtent.Bytes bytes when offersPanelCommands =>
            Strings.Format("inspector", "hex_part_view", bytes.Shown, bytes.Length),
        PageExtent.Bytes bytes => Strings.Format("inspector", "hex_part", bytes.Shown, bytes.Length),
        PageExtent.Lines { ReachesEnd: true } lines => Strings.Format("inspector", "text_whole", lines.Encoding, lines.Count),
        PageExtent.Lines lines when offersPanelCommands =>
            Strings.Format("inspector", "text_part_view", lines.Encoding, lines.Count),
        PageExtent.Lines lines => Strings.Format("inspector", "text_part", lines.Encoding, lines.Count),
        _ => string.Empty
    };

    /// <summary>
    /// Words the title, the facts and the status again in the current language; nothing is read again. A message
    /// preview words itself when read, so the view reads <see cref="InspectorPreview.Message.Text"/> again.
    /// </summary>
    internal void RefreshText()
    {
        // An inspector that follows no list keeps what it showed last.
        if (_subject is null)
            return;
        ShowFacts();
        Raise(nameof(Status));
    }

    /// <summary>
    /// Follows the cursor and marks of <paramref name="source"/>; null while the pane does not show, which cancels the
    /// read once and leaves the inspector idle.
    /// </summary>
    internal void Follow(IInspectorSource? source)
    {
        if (ReferenceEquals(source, _source))
            return;
        if (_source is { } previous)
            previous.PropertyChanged -= OnSourceChanged;
        _source = source;
        if (source is null)
        {
            Stop();
            return;
        }
        source.PropertyChanged += OnSourceChanged;
        Inspect();
    }

    /// <summary>Opens the entry's file in its default app, which shows what the pane cannot.</summary>
    internal async Task OpenAsync()
    {
        if (_subject is not Subject.Entry { InArchive: false } entry)
            return;
        var error = await ShellOpen.OpenAsync(entry.Path, entry.Row.Folder);
        if (ReferenceEquals(_subject, entry))
            SetOpenFailure(ShellOpen.Describe(error, entry.Row.Name) is null ? null : (error, entry.Row.Name));
    }

    /// <summary>Opens the Microsoft Store page of the codec the shown image lacks.</summary>
    internal async Task OpenStoreAsync()
    {
        if (Preview is not InspectorPreview.Message { Note: InspectorNote.NoCodec { Codec: var codec } } shown)
            return;
        var error = await ShellOpen.OpenPageAsync(codec.Page);
        if (ReferenceEquals(Preview, shown))
            SetOpenFailure(ShellOpen.Describe(error, codec.Name) is null ? null : (error, codec.Name));
    }

    /// <summary>The view could not show the picture that shows; <paramref name="reason"/> is Windows' message.</summary>
    /// <param name="decodeError">The decoder's error; null when the file could not be opened.</param>
    internal void ReportPictureFailure(InspectorPreview.Picture picture, string reason, int? decodeError)
    {
        if (ReferenceEquals(Preview, picture))
            SetPreview(new InspectorPreview.Message(PictureNote(picture.Path, reason, decodeError), CanOpen: true));
    }

    /// <summary>Why a picture did not show: a missing Microsoft Store codec, or Windows' own <paramref name="reason"/>.
    /// Quick View and the Viewer word a failed picture with it.</summary>
    /// <param name="decodeError">The decoder's error; null when the file could not be opened.</param>
    internal static InspectorNote PictureNote(string path, string reason, int? decodeError) =>
        // Which error the decoder gives for a missing codec is not documented, so only an error about the file's
        // own data rules the codec out.
        decodeError is { } error && !DamagedImageErrors.Contains(error) &&
        StoreCodecs.TryGetValue(Path.GetExtension(path), out var codec)
            ? new InspectorNote.NoCodec(codec) : new InspectorNote.PictureFailed(reason);

    /// <summary>A file of a type the picture decoder reads, by its extension.</summary>
    internal static bool IsPicture(string path) => ImageExtensions.Contains(Path.GetExtension(path));

    internal static bool IsPdf(string path) => Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    /// <summary>Why Windows could not open a PDF; null for an error that is not about the file.</summary>
    internal static InspectorNote? PdfNote(Exception error) =>
        // StorageFile refuses some paths, such as very long ones, with an ArgumentException.
        error is COMException or ArgumentException or IOException or UnauthorizedAccessException
            ? error.HResult == PdfPages.WrongPassword
                ? new InspectorNote.PdfProtected() : new InspectorNote.PdfFailed(ViewerDocument.Describe(error))
            : null;

    /// <summary>Shows the PDF page <paramref name="step"/> pages after the shown one, within the file.</summary>
    /// <returns>False when no PDF page shows.</returns>
    internal bool StepPage(int step)
    {
        if (Preview is not InspectorPreview.Pages pages)
            return false;
        var index = (int)Math.Clamp((long)pages.Index + step, 0, Math.Max(0, pages.Document.Count - 1));
        SetPreview(pages with { Index = index });
        return true;
    }

    /// <summary>The view could not render the PDF page that shows; <paramref name="reason"/> is Windows' message.</summary>
    internal void ReportPageFailure(InspectorPreview.Pages pages, string reason)
    {
        if (ReferenceEquals(Preview, pages))
            SetPreview(new InspectorPreview.Message(new InspectorNote.PdfFailed(reason), CanOpen: true));
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(IInspectorSource.Current) or nameof(IInspectorSource.Marks))
            Inspect();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_subject is not Subject.Entry entry || !ReferenceEquals(sender, entry.Row))
            return;
        ShowFacts();
        if (entry.Row.Entry.IsDirectory)
            SetPreview(FolderPreview(entry.Row));
    }

    private void Inspect()
    {
        if (_source is not { } source)
            return;
        var subject = SubjectOf(source);
        if (subject == _subject)
            return;
        _subject = subject;
        _created = null;
        SetMarksTotals(null);
        ObserveRow((subject as Subject.Entry)?.Row);
        SetOpenFailure(null);
        ShowFacts();
        SetPreview(PreviewWithoutRead(subject) ?? new InspectorPreview.Reading());
        if (subject is Subject.Nothing or Subject.Entry { InArchive: true })
            CancelRead();
        else
            _ = Work.ObserveAsync(ReadAsync(subject));
    }

    private static Subject SubjectOf(IInspectorSource source)
    {
        // A count of the list, not of its rows, so a cursor move costs no pass over the marks.
        if (source.Marks.Count > 1)
            return new Subject.Marked(source.Marks, source);
        return source.Current is { } row ? new Subject.Entry(row, source.IsInArchive) : new Subject.Nothing();
    }

    private InspectorPreview? PreviewWithoutRead(Subject subject) => subject switch
    {
        Subject.Nothing => new InspectorPreview.Message(new InspectorNote.Nothing(), CanOpen: false),
        Subject.Entry { Row.Entry.IsDirectory: true } entry => FolderPreview(entry.Row),
        Subject.Entry { InArchive: true } => new InspectorPreview.Message(new InspectorNote.InArchive(), CanOpen: false),
        Subject.Marked marked when listsMarkedNames => NamesOf(marked.Marks),
        _ => null
    };

    /// <summary>The names of the first <see cref="PageRows"/> marks; no other mark is read.</summary>
    internal static InspectorPreview.Names NamesOf(IReadOnlyList<object> marks)
    {
        var list = new StringBuilder();
        var shown = 0;
        for (var index = 0; index < marks.Count && shown < PageRows; index++)
        {
            if (marks[index] is not EntryRow row)
                continue;
            if (shown++ != 0)
                list.Append('\n');
            list.Append(row.Name);
            if (row.Entry.IsDirectory)
                list.Append(Path.DirectorySeparatorChar);
        }
        return new(list.ToString(), marks.Count - shown);
    }

    private async Task ReadAsync(Subject subject)
    {
        var previous = _read;
        await using var request = new ReadCancellation();
        _read = request;
        previous?.Cancel();
        try
        {
            await Task.Delay(SettleDelay, request.Token);
            var result = await Task.Run(() => ReadCoreAsync(subject, listsMarkedNames, request.Token), request.Token);
            if (_read != request)
            {
                // A late PDF never shows, so its file closes here.
                (result.Preview as InspectorPreview.Pages)?.Document.Dispose();
                return;
            }
            if (result.Created is { } created && _created != created)
            {
                _created = created;
                ShowFacts();
            }
            if (result.MarksTotals is { } totals)
                SetMarksTotals(totals);
            if (result.Preview is { } preview)
                SetPreview(preview);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
        {
        }
        finally
        {
            if (_read == request)
                _read = null;
        }
    }

    /// <summary>Runs off the window's thread. A null preview keeps the one that shows, which needed no read.</summary>
    /// <param name="listsMarkedNames">The marks' names show already, so their totals go to the status line.</param>
    private static async Task<(InspectorPreview? Preview, DateTimeOffset? Created, string? MarksTotals)> ReadCoreAsync(
        Subject subject, bool listsMarkedNames, CancellationToken token)
    {
        if (subject is Subject.Marked marked)
        {
            var totals = marked.Source.DescribeMarks(marked.Marks);
            return listsMarkedNames
                ? (null, null, totals)
                : (new InspectorPreview.Message(new InspectorNote.Marks(totals), CanOpen: false), null, null);
        }
        if (subject is not Subject.Entry entry)
            return (null, null, null);

        var row = entry.Row;
        var created = CreatedAt(entry.Path, row.Entry.IsDirectory);
        if (row.Entry.IsDirectory)
            return (null, created, null);
        try
        {
            if (IsPicture(row.Name))
                return (new InspectorPreview.Picture(entry.Path), created, null);
            if (IsPdf(row.Name))
                return (await OpenPdfAsync(entry.Path, token), created, null);
            return (await ReadPageAsync(entry.Path, token), created, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (new InspectorPreview.Message(new InspectorNote.Unreadable(row.Name, ViewerDocument.Describe(error)), CanOpen: false),
                created, null);
        }
    }

    private static DateTimeOffset? CreatedAt(string path, bool isDirectory)
    {
        FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
        // Exists reads the metadata once and is false for an entry Windows does not show, so no 1601 date appears.
        return info.Exists ? new DateTimeOffset(info.CreationTime) : null;
    }

    /// <summary>The PDF's first page, or why Windows could not open the file, which its default app may still show.</summary>
    private static async Task<InspectorPreview> OpenPdfAsync(string path, CancellationToken token)
    {
        try
        {
            return new InspectorPreview.Pages(await PdfPages.OpenAsync(path, token), Index: 0);
        }
        catch (Exception error) when (!token.IsCancellationRequested && PdfNote(error) is { } note)
        {
            return new InspectorPreview.Message(note, CanOpen: true);
        }
    }

    /// <summary>The first page as the Viewer shows it: text in the encoding the Viewer detects, or hex.</summary>
    private static async Task<InspectorPreview> ReadPageAsync(string path, CancellationToken token)
    {
        var file = await ViewerFile.OpenAsync(path, token);
        await using (file)
        {
            if (file.Length == 0)
                return new InspectorPreview.Message(new InspectorNote.Empty(), CanOpen: false);
            if (file.Format.Mode == ViewerMode.Hex)
            {
                var rows = await file.ReadHexPageAsync(0, PageRows, token);
                var shown = rows.Sum(row => (long)row.ByteCount);
                return new InspectorPreview.Page(string.Join('\n', rows.Select(row => row.Text)),
                    new PageExtent.Bytes(shown, file.Length));
            }

            var encoding = file.Format.Encoding;
            var lines = await ViewerDocument.ReadLinesAsync(file, encoding, file.GetTextStart(encoding), PageRows, token);
            var reachesEnd = lines.Count == 0 || lines[^1].End >= file.Length;
            return new InspectorPreview.Page(string.Join('\n', lines.Select(line => line.Text)),
                new PageExtent.Lines(ViewerDocument.NameOf(encoding), lines.Count, reachesEnd));
        }
    }

    private InspectorPreview.Message FolderPreview(EntryRow row) =>
        new(new InspectorNote.FolderContents(row.Totals, offersPanelCommands), CanOpen: false);

    internal static string SizeOf(FolderTotals totals) => totals switch
    {
        { Bytes: ulong bytes, Source: FolderSizeSource.PartialDisk } => Strings.Format("inspector", "size_partial", ByteSize.Format(bytes)),
        { Bytes: ulong bytes, Source: FolderSizeSource.Index } => Strings.Format("inspector", "size_index", ByteSize.Format(bytes)),
        { Bytes: ulong bytes } => Strings.Format("inspector", "size_disk", ByteSize.Format(bytes)),
        _ => Strings.Get("inspector", "not_measured")
    };

    /// <summary>The counts in words; null when the panel knows none.</summary>
    internal static string? ContentsOf(FolderTotals totals) => totals switch
    {
        // A partial measurement can count nothing in a folder it could not read.
        { Files: 0, Folders: 0, Source: not FolderSizeSource.PartialDisk } => Strings.Get("inspector", "folder_empty"),
        { Files: ulong files, Folders: ulong folders } => Strings.Format("operations", "files_and_folders",
            Strings.FormatCount("operations", "files", (long)files), Strings.FormatCount("operations", "folders", (long)folders)),
        { Files: ulong files } => Strings.FormatCount("operations", "files", (long)files),
        _ => null
    };

    private void ShowFacts()
    {
        var (title, facts) = _subject switch
        {
            Subject.Entry entry => (entry.Row.Name, FactsOf(entry, _created)),
            Subject.Marked marked => (Strings.Format("inspector", "title_selected", marked.Marks.Count), ImmutableArray<InspectorFact>.Empty),
            _ => (string.Empty, ImmutableArray<InspectorFact>.Empty)
        };
        if (Title != title)
        {
            Title = title;
            Raise(nameof(Title));
        }
        if (!Facts.SequenceEqual(facts))
        {
            Facts = facts;
            Raise(nameof(Facts));
        }
    }

    private static ImmutableArray<InspectorFact> FactsOf(Subject.Entry entry, DateTimeOffset? created)
    {
        var row = entry.Row;
        var facts = ImmutableArray.CreateBuilder<InspectorFact>(6);
        facts.Add(new(Strings.Get("inspector", "name"), row.Name));
        facts.Add(new(Strings.Get("inspector", "path"), entry.Path));
        facts.Add(new(Strings.Get("inspector", "size"), row.Entry.Size is long bytes
            ? Strings.Format("inspector", "file_size", ByteSize.Format(bytes), bytes)
            : row.Totals is { } totals ? SizeOf(totals) : Strings.Get("inspector", "not_measured")));
        if (row.Modified is { } modified)
            facts.Add(new(Strings.Get("inspector", "modified"), modified.ToLocalTime().ToString("G")));
        if (created is { } at)
            facts.Add(new(Strings.Get("inspector", "created"), at.ToLocalTime().ToString("G")));
        facts.Add(new(Strings.Get("inspector", "attributes"),
            AttributeLetters.Of(row.Entry.Attributes) is { Length: > 0 } letters ? letters : Strings.Get("inspector", "no_attributes")));
        return facts.DrainToImmutable();
    }

    private void ObserveRow(EntryRow? row)
    {
        if (ReferenceEquals(row, _observedRow))
            return;
        if (_observedRow is { } previous)
            previous.PropertyChanged -= OnRowChanged;
        _observedRow = row;
        if (row is not null)
            row.PropertyChanged += OnRowChanged;
    }

    private void Stop()
    {
        CancelRead();
        ObserveRow(null);
        _subject = null;
        // A hidden pane holds no file open; the page it showed renders nothing more.
        (Preview as InspectorPreview.Pages)?.Document.Dispose();
    }

    private void CancelRead()
    {
        var previous = _read;
        _read = null;
        previous?.Cancel();
    }

    private void SetPreview(InspectorPreview preview)
    {
        if (Equals(Preview, preview))
            return;
        if (Preview is InspectorPreview.Pages shown && (preview as InspectorPreview.Pages)?.Document != shown.Document)
            shown.Document.Dispose();
        Preview = preview;
        Raise(nameof(Preview));
        Raise(nameof(Status));
    }

    private void SetOpenFailure((int Error, string Name)? failure)
    {
        if (_openFailure == failure)
            return;
        _openFailure = failure;
        Raise(nameof(Status));
    }

    private void SetMarksTotals(string? totals)
    {
        if (_marksTotals == totals)
            return;
        _marksTotals = totals;
        Raise(nameof(Status));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new(name));

    /// <summary>What the inspector describes: one entry, the marks, or nothing.</summary>
    private abstract record Subject
    {
        internal sealed record Entry(EntryRow Row, bool InArchive) : Subject
        {
            internal string Path => System.IO.Path.Join(Row.Folder, Row.Name);
        }

        internal sealed record Marked(IReadOnlyList<object> Marks, IInspectorSource Source) : Subject;

        internal sealed record Nothing : Subject;
    }
}
