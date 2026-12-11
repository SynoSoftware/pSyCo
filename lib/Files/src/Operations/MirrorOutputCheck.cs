using System.ComponentModel;
using System.Runtime.Versioning;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

[SupportedOSPlatform("windows")]
internal sealed class MirrorOutputCheck(MirrorReviewOutcome.Available review, MirrorOutputs outputs) : IDisposable
{
    private const int FileNotFound = 2;
    private IEnumerator<MirrorEntry>? _entries;
    private EntryHandle? _source;
    private EntryHandle? _destination;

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
                Failure = CheckBinding(review.Source) ?? CheckBinding(review.Destination);
                Complete = Failure is null;
                return false;
            }
            var entry = _entries.Current;
            Failure = Check(_source!, review.Source, entry, source: true, ignoresDate: false, token) ??
                Check(_destination!, review.Destination, entry, source: false, outputs.IgnoresDate, token);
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

    private static EntryEditOutcome? Check(EntryHandle root, TransferRoot binding, MirrorEntry expected, bool source,
        bool ignoresDate, CancellationToken token)
    {
        var remaining = expected.RelativePath.AsSpan();
        var current = root;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var separator = remaining.IndexOf(Path.DirectorySeparatorChar);
                var leaf = separator < 0;
                var name = leaf
                    ? (remaining.Length == expected.RelativePath.Length ? expected.RelativePath : remaining.ToString())
                    : remaining[..separator].ToString();
                var access = leaf ? EntryAccess.Inspect : EntryAccess.Traverse;
                var options = new EntryOpenOptions(Share: leaf && !expected.Tag.IsDirectory ? FileShare.Read : null);
                var opened = current.OpenChild(name, access, options);
                if (!source && opened is EntryOpen.Failed { WindowsError: FileNotFound } && !current.IsCaseSensitiveDirectory())
                    opened = current.OpenChild(name, access, options with { IgnoreCase = true });
                if (opened is EntryOpen.Failed unavailable)
                    return unavailable.WindowsError == FileNotFound ? Changed() : Refused(unavailable.WindowsError);
                if (current != root)
                    current.Dispose();
                current = ((EntryOpen.Opened)opened).Entry;
                if (leaf)
                {
                    var error = current.ReadTransferEntry(name, out var actual, out var tag);
                    if (error != 0)
                        return Refused(error);
                    if ((tag.Attributes & FileAttributes.ReparsePoint) != 0 || tag.IsDirectory != expected.Tag.IsDirectory ||
                        actual.Size != expected.Size || !ignoresDate && actual.Modified != expected.Modified)
                        return Changed();
                    if (!source)
                        return null;
                    error = current.ReadIdentity(out var identity);
                    if (error != 0)
                        return Refused(error);
                    return identity != expected.Identity || tag != expected.Tag ? Changed() : null;
                }
                var failure = current.ReadTag(out var directory);
                if (failure != 0)
                    return Refused(failure);
                if (!directory.IsDirectory || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    return Changed();
                remaining = remaining[(separator + 1)..];
            }
        }
        catch (Win32Exception error)
        {
            return Refused(error.NativeErrorCode);
        }
        finally
        {
            if (current != root)
                current.Dispose();
        }

        EntryEditOutcome Changed()
        {
            var path = Path.Join(binding.Path, expected.RelativePath);
            return source ? new EntryEditOutcome.SourceChanged(path) : new EntryEditOutcome.DestinationChanged(path);
        }

        EntryEditOutcome Refused(int error) => new EntryEditOutcome.Refused(Path.Join(binding.Path, expected.RelativePath), error);
    }

    public void Dispose()
    {
        _entries?.Dispose();
        _destination?.Dispose();
        _source?.Dispose();
    }
}
