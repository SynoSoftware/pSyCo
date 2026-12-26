using System.ComponentModel;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

internal sealed class MirrorOutputCheck(MirrorReviewOutcome.Available review, MirrorOutputs outputs) : IDisposable
{
    private const int FileNotFound = 2;
    private IEnumerator<MirrorEntry>? _entries;
    private EntryHandle? _source;
    private EntryHandle? _destination;
    // The folder of the output that was checked last, because the next one is mostly in it too.
    private string? _folder;
    private EntryHandle? _sourceFolder;
    private EntryHandle? _destinationFolder;

    internal bool Complete { get; private set; }
    internal EntryEditOutcome? Failure { get; private set; }

    internal bool MoveNext(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Complete || Failure is not null)
            return false;
        try
        {
            if (_entries is null && !Start())
                return false;
            if (!_entries!.MoveNext())
            {
                Leave();
                Failure = CheckBinding(review.Source) ?? CheckBinding(review.Destination);
                Complete = Failure is null;
                return false;
            }
            var entry = _entries.Current;
            LinkTarget? link = null;
            Failure = Enter(entry, token) ??
                Check(_sourceFolder ?? _source!, review.Source, entry, source: true, ignoresDate: false, ref link) ??
                Check(_destinationFolder ?? _destination!, review.Destination, entry, source: false, outputs.IgnoresDate, ref link);
            return Failure is null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            Failure = new EntryEditOutcome.UnresolvedPath(review.Source.Path);
            return false;
        }
    }

    private bool Start()
    {
        if (!outputs.Complete)
        {
            Failure = outputs.Failure ?? new EntryEditOutcome.UnresolvedPath(review.Destination.Path);
            return false;
        }
        if (outputs.Source != review.Source)
        {
            Failure = new EntryEditOutcome.SourceChanged(review.Source.Path);
            return false;
        }
        if (outputs.Destination != review.Destination)
        {
            Failure = new EntryEditOutcome.DestinationChanged(review.Destination.Path);
            return false;
        }
        if (Open(review.Source, out _source) is { } sourceFailure)
        {
            Failure = sourceFailure;
            return false;
        }
        if (Open(review.Destination, out _destination) is { } destinationFailure)
        {
            Failure = destinationFailure;
            return false;
        }
        _entries = outputs.Read().GetEnumerator();
        return true;
    }

    private static EntryEditOutcome? CheckBinding(TransferRoot root)
    {
        var failure = Open(root, out var handle);
        handle?.Dispose();
        return failure;
    }

    private static EntryEditOutcome? Open(TransferRoot root, out EntryHandle? handle)
    {
        var opened = root.Reopen();
        handle = (opened as EditParentOpen.Opened)?.Parent.Handle;
        return (opened as EditParentOpen.Failed)?.Outcome;
    }

    // The run made or accepted each output by its own rule, so an hour apart needs no look at the volumes here.
    private static readonly FileMatch Match = new() { AllowsHourApart = true };

    private EntryEditOutcome? Enter(MirrorEntry entry, CancellationToken token)
    {
        var folder = Path.GetDirectoryName(entry.RelativePath)!;
        if (folder == _folder)
            return null;
        Leave();
        if (folder.Length != 0 && (OpenFolder(_source!, review.Source, folder, source: true, out _sourceFolder, token) ??
            OpenFolder(_destination!, review.Destination, folder, source: false, out _destinationFolder, token)) is { } failure)
            return failure;
        _folder = folder;
        return null;
    }

    private void Leave()
    {
        _sourceFolder?.Dispose();
        _destinationFolder?.Dispose();
        (_folder, _sourceFolder, _destinationFolder) = (null, null, null);
    }

    private static EntryEditOutcome? OpenFolder(EntryHandle root, TransferRoot binding, string folder, bool source, out EntryHandle? opened,
        CancellationToken token)
    {
        opened = null;
        var current = root;
        try
        {
            foreach (var name in folder.Split(Path.DirectorySeparatorChar))
            {
                token.ThrowIfCancellationRequested();
                var next = OpenChild(current, name, source, EntryAccess.Traverse, new());
                if (next is EntryOpen.Failed unavailable)
                    return Failed(binding, folder, source, unavailable.WindowsError);
                if (current != root)
                    current.Dispose();
                current = ((EntryOpen.Opened)next).Entry;
                var error = current.ReadTag(out var tag);
                if (error != 0)
                    return Failed(binding, folder, source, error);
                if (!tag.IsDirectory || (tag.Attributes & FileAttributes.ReparsePoint) != 0)
                    return Changed(binding, folder, source);
            }
            opened = current;
            return null;
        }
        catch (Win32Exception error)
        {
            return Failed(binding, folder, source, error.NativeErrorCode);
        }
        finally
        {
            if (opened is null && current != root)
                current.Dispose();
        }
    }

    // The destination can have the name in another case.
    private static EntryOpen OpenChild(EntryHandle folder, string name, bool source, EntryAccess access, EntryOpenOptions options)
    {
        var opened = folder.OpenChild(name, access, options);
        return !source && opened is EntryOpen.Failed { WindowsError: FileNotFound } && !folder.IsCaseSensitiveDirectory()
            ? folder.OpenChild(name, access, options with { IgnoreCase = true }) : opened;
    }

    /// <param name="link">Where a link leads: read from the source, and required of the destination.</param>
    private static EntryEditOutcome? Check(EntryHandle folder, TransferRoot binding, MirrorEntry expected, bool source,
        bool ignoresDate, ref LinkTarget? link)
    {
        // A link can have another date than its source: Sync keeps one that already leads to the same place.
        ignoresDate |= !source && expected.Tag.IsNameSurrogate;
        var path = expected.RelativePath;
        var name = Path.GetFileName(path);
        try
        {
            var opened = OpenChild(folder, name, source, EntryAccess.Inspect, new(Share: expected.Tag.IsDirectory ? null : FileShare.Read));
            if (opened is EntryOpen.Failed unavailable)
                return Failed(binding, path, source, unavailable.WindowsError);
            using var entry = ((EntryOpen.Opened)opened).Entry;
            var error = entry.ReadTransferEntry(name, out var actual, out var tag);
            if (error != 0)
                return Failed(binding, path, source, error);
            if (source)
                link = actual.Link;
            if (!tag.IsNameSurrogate && (tag.Attributes & FileAttributes.ReparsePoint) != 0 ||
                actual.Link != link || tag.IsDirectory != expected.Tag.IsDirectory ||
                actual.Size != expected.Size || !ignoresDate && actual.Modified != expected.Modified &&
                (source || !Match.IsSameTime(expected.Modified, actual.Modified)))
                return Changed(binding, path, source);
            if (!source)
                return null;
            error = entry.ReadIdentity(out var identity);
            if (error != 0)
                return Failed(binding, path, source, error);
            return identity != expected.Identity || tag != expected.Tag ? Changed(binding, path, source) : null;
        }
        catch (Win32Exception error)
        {
            return Failed(binding, path, source, error.NativeErrorCode);
        }
    }

    private static EntryEditOutcome Changed(TransferRoot binding, string relativePath, bool source)
    {
        var path = Path.Join(binding.Path, relativePath);
        return source ? new EntryEditOutcome.SourceChanged(path) : new EntryEditOutcome.DestinationChanged(path);
    }

    private static EntryEditOutcome Failed(TransferRoot binding, string relativePath, bool source, int error) =>
        error == FileNotFound ? Changed(binding, relativePath, source)
            : new EntryEditOutcome.Refused(Path.Join(binding.Path, relativePath), error);

    public void Dispose()
    {
        _entries?.Dispose();
        Leave();
        _destination?.Dispose();
        _source?.Dispose();
    }
}
