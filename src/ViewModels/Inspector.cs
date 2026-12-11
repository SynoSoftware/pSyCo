using System.Collections.Immutable;
using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;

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
    internal sealed record Page(string Text, string Description) : InspectorPreview;

    /// <summary>An image file. The view decodes it at the pane's size, so a large photo never holds its full pixels.</summary>
    internal sealed record Picture(string Path) : InspectorPreview;

    /// <summary>Words instead of content: a folder's size, the totals of the marks, or why there is no preview.</summary>
    /// <param name="CanOpen">The file's default app can show what the pane cannot.</param>
    internal sealed record Message(string Text, bool CanOpen) : InspectorPreview;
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
/// marks. It is a consumer under the rules of publication and activity: it follows a list only while its pane shows,
/// and when it follows a list again it reads that list's current state. A cursor that moves cancels the read of
/// the entry it left, and a read starts only when the cursor has rested, so holding a key reads nothing per row.
/// </summary>
/// <param name="offersPanelCommands">The host page offers the panel's F3 View and Calculate folder sizes, so the
/// inspector may name them.</param>
internal sealed class Inspector(bool offersPanelCommands = true) : INotifyPropertyChanged
{
    // The panel's own rest before a folder change is read: Tab.ChangeDelay.
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(150);
    private const int PageRows = 60;

    // The plan's PDF preview renders through Windows.Data.Pdf, whose use from a desktop app is not yet confirmed, so
    // Quick View shows a PDF's facts and its default app until a build confirms the call.
    private static readonly InspectorPreview.Message PdfNotShown = new(
        "The preview doesn’t show PDF pages yet: pSyCo hasn’t confirmed that Windows can render them for it. Open shows the file in its app.",
        CanOpen: true);

    // The formats whose Windows codec is a Microsoft Store extension, and its name there.
    private static readonly Dictionary<string, string> StoreCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        [".heic"] = "HEIF Image Extensions",
        [".heif"] = "HEIF Image Extensions",
    };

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
    private string? _openMessage;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The entry's name, or how many entries are marked; empty when there is nothing under the cursor.</summary>
    internal string Title { get; private set; } = string.Empty;

    internal ImmutableArray<InspectorFact> Facts { get; private set; } = [];

    /// <summary>Null until the inspector first follows a list.</summary>
    internal InspectorPreview? Preview { get; private set; }

    internal string Status => _openMessage ?? Preview switch
    {
        InspectorPreview.Reading => "Reading…",
        InspectorPreview.Page page => page.Description,
        InspectorPreview.Picture => "Shown at the pane's size.",
        _ => string.Empty
    };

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
            SetOpenMessage(ShellOpen.Describe(error, entry.Row.Name));
    }

    /// <summary>The view could not decode the picture that shows; <paramref name="reason"/> is Windows' message.</summary>
    internal void ReportPictureFailure(InspectorPreview.Picture picture, string reason)
    {
        if (!ReferenceEquals(Preview, picture))
            return;
        var text = StoreCodecs.TryGetValue(Path.GetExtension(picture.Path), out var codec)
            ? $"Windows has no codec for this image on this PC. The {codec} from the Microsoft Store add it."
            : $"Windows couldn’t show this image: {reason}";
        SetPreview(new InspectorPreview.Message(text, CanOpen: true));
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
        ObserveRow((subject as Subject.Entry)?.Row);
        SetOpenMessage(null);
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
        Subject.Nothing => new InspectorPreview.Message("No file or folder is under the cursor.", CanOpen: false),
        Subject.Entry { Row.Entry.IsDirectory: true } entry => FolderPreview(entry.Row),
        Subject.Entry { InArchive: true } =>
            new InspectorPreview.Message("This file is inside an archive. F3 unpacks a copy and views it.", CanOpen: false),
        _ => null
    };

    private async Task ReadAsync(Subject subject)
    {
        var previous = _read;
        await using var request = new ReadCancellation();
        _read = request;
        previous?.Cancel();
        try
        {
            await Task.Delay(SettleDelay, request.Token);
            var result = await Task.Run(() => ReadCoreAsync(subject, offersPanelCommands, request.Token), request.Token);
            if (_read != request)
                return;
            if (result.Created is { } created && _created != created)
            {
                _created = created;
                ShowFacts();
            }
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
    private static async Task<(InspectorPreview? Preview, DateTimeOffset? Created)> ReadCoreAsync(Subject subject,
        bool offersPanelCommands, CancellationToken token)
    {
        if (subject is Subject.Marked marked)
            return (new InspectorPreview.Message(marked.Source.DescribeMarks(marked.Marks), CanOpen: false), null);
        if (subject is not Subject.Entry entry)
            return (null, null);

        var row = entry.Row;
        var created = CreatedAt(entry.Path, row.Entry.IsDirectory);
        if (row.Entry.IsDirectory)
            return (null, created);
        try
        {
            var extension = Path.GetExtension(row.Name);
            if (ImageExtensions.Contains(extension))
                return (new InspectorPreview.Picture(entry.Path), created);
            if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                return (PdfNotShown, created);
            return (await ReadPageAsync(entry.Path, offersPanelCommands, token), created);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (new InspectorPreview.Message($"Windows couldn’t read {row.Name}: {ViewerDocument.Describe(error)}", CanOpen: false),
                created);
        }
    }

    private static DateTimeOffset? CreatedAt(string path, bool isDirectory)
    {
        FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
        // Exists reads the metadata once and is false for an entry Windows does not show, so no 1601 date appears.
        return info.Exists ? new DateTimeOffset(info.CreationTime) : null;
    }

    /// <summary>The first page as the Viewer shows it: text in the encoding the Viewer detects, or hex.</summary>
    private static async Task<InspectorPreview> ReadPageAsync(string path, bool offersView, CancellationToken token)
    {
        var file = await ViewerFile.OpenAsync(path, token);
        await using (file)
        {
            var viewHint = offersView ? " · F3 views the whole file" : string.Empty;
            if (file.Length == 0)
                return new InspectorPreview.Message("The file is empty.", CanOpen: false);
            if (file.Format.Mode == ViewerMode.Hex)
            {
                var rows = await file.ReadHexPageAsync(0, PageRows, token);
                var shown = rows.Sum(row => (long)row.ByteCount);
                return new InspectorPreview.Page(string.Join('\n', rows.Select(row => row.Text)), shown >= file.Length
                    ? $"Hex · {file.Length:N0} bytes"
                    : $"Hex · first {shown:N0} of {file.Length:N0} bytes{viewHint}");
            }

            var encoding = file.Format.Encoding;
            var lines = await ViewerDocument.ReadLinesAsync(file, encoding, file.GetTextStart(encoding), PageRows, token);
            var name = ViewerDocument.NameOf(encoding);
            var reachesEnd = lines.Count == 0 || lines[^1].End >= file.Length;
            return new InspectorPreview.Page(string.Join('\n', lines.Select(line => line.Text)), reachesEnd
                ? $"{name} text · {lines.Count:N0} lines"
                : $"{name} text · first {lines.Count:N0} lines{viewHint}");
        }
    }

    /// <summary>The size as the panel knows it now, from the index or a measurement; the pane never walks the folder.</summary>
    private InspectorPreview.Message FolderPreview(EntryRow row)
    {
        if (row.Totals is not { Bytes: not null } totals)
            return new(offersPanelCommands
                ? "The folder's size is not measured yet. Calculate folder sizes measures it."
                : "The index gives no size for this folder.", CanOpen: false);
        return new(ContentsOf(totals) is { } contents ? $"{SizeOf(totals)}, in {contents}." : $"{SizeOf(totals)}.", CanOpen: false);
    }

    private static string SizeOf(FolderTotals totals) => totals switch
    {
        { Bytes: ulong bytes, Source: FolderSizeSource.PartialDisk } => $"At least {ByteSize.Format(bytes)} (some folders couldn’t be read)",
        { Bytes: ulong bytes, Source: FolderSizeSource.Index } => $"{ByteSize.Format(bytes)} from the index",
        { Bytes: ulong bytes } => $"{ByteSize.Format(bytes)} measured on the disk",
        _ => "Not measured"
    };

    private static string? ContentsOf(FolderTotals totals) => (totals.Files, totals.Folders) switch
    {
        (ulong files, ulong folders) => $"{files:N0} files and {folders:N0} folders",
        (ulong files, null) => $"{files:N0} files",
        _ => null
    };

    private void ShowFacts()
    {
        var (title, facts) = _subject switch
        {
            Subject.Entry entry => (entry.Row.Name, FactsOf(entry, _created)),
            Subject.Marked marked => ($"{marked.Marks.Count:N0} selected", ImmutableArray<InspectorFact>.Empty),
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
        facts.Add(new("Name", row.Name));
        facts.Add(new("Path", entry.Path));
        facts.Add(new("Size", row.Entry.Size is long bytes ? $"{ByteSize.Format(bytes)} ({bytes:N0} bytes)"
            : row.Totals is { } totals ? SizeOf(totals) : "Not measured"));
        if (row.Modified is { } modified)
            facts.Add(new("Modified", modified.ToLocalTime().ToString("G")));
        if (created is { } at)
            facts.Add(new("Created", at.ToLocalTime().ToString("G")));
        facts.Add(new("Attributes", AttributeLetters.Of(row.Entry.Attributes) is { Length: > 0 } letters ? letters : "None"));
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
        Preview = preview;
        Raise(nameof(Preview));
        Raise(nameof(Status));
    }

    private void SetOpenMessage(string? message)
    {
        if (_openMessage == message)
            return;
        _openMessage = message;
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
