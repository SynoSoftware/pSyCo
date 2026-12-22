using System.ComponentModel;
using System.Runtime.Versioning;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

internal abstract record MirrorCleanupStep
{
    private MirrorCleanupStep() { }

    internal sealed record Entry(EntryEditOutcome Outcome) : MirrorCleanupStep;
    internal sealed record RootUnavailable(EntryEditOutcome Outcome) : MirrorCleanupStep;
    internal sealed record Complete : MirrorCleanupStep;
}

/// <summary>Consumes one approved review after the operation verifies its required output.</summary>
[SupportedOSPlatform("windows")]
internal sealed class MirrorCleanup(MirrorReviewOutcome.Available review, MirrorOutputs outputs,
    OperationRecovery.Lease? recovery = null) : IDisposable
{
    private const int FileNotFound = 2;
    private readonly MirrorOutputCheck _check = new(review, outputs);
    private readonly IEnumerator<MirrorEntry> _candidates = review.ReadCandidates().GetEnumerator();
    private readonly List<EntryHandle> _opened = new();
    private readonly List<(EntryHandle Parent, string Name)> _path = new();
    private readonly EntryDelete _delete = new();
    private bool _ended;

    internal bool VerifyNext(CancellationToken token) => _check.MoveNext(token);
    internal EntryEditOutcome? VerificationFailure => _check.Failure;

    internal MirrorCleanupStep RemoveNext(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_check.Complete)
            throw new InvalidOperationException("Mirror cleanup requires a completed output check.");
        if (_ended || !_candidates.MoveNext())
        {
            _ended = true;
            return new MirrorCleanupStep.Complete();
        }

        var source = review.Source.Reopen();
        if (source is EditParentOpen.Failed missingSource)
            return End(missingSource.Outcome);
        using var from = ((EditParentOpen.Opened)source).Parent.Handle;
        token.ThrowIfCancellationRequested();
        var destination = review.Destination.Reopen();
        if (destination is EditParentOpen.Failed unavailable)
            return End(unavailable.Outcome);
        using var to = ((EditParentOpen.Opened)destination).Parent.Handle;

        try
        {
            return new MirrorCleanupStep.Entry(Remove(from, to, _candidates.Current, token));
        }
        finally
        {
            for (var index = _opened.Count - 1; index >= 0; index--)
                _opened[index].Dispose();
            _opened.Clear();
            _path.Clear();
        }
    }

    private MirrorCleanupStep.RootUnavailable End(EntryEditOutcome outcome)
    {
        _ended = true;
        return new MirrorCleanupStep.RootUnavailable(outcome);
    }

    private EntryEditOutcome Remove(EntryHandle source, EntryHandle destination, MirrorEntry candidate,
        CancellationToken token)
    {
        var path = Path.Join(review.Destination.Path, candidate.RelativePath);
        var remaining = candidate.RelativePath.AsSpan();
        var separator = remaining.IndexOf(Path.DirectorySeparatorChar);
        while (separator >= 0)
        {
            token.ThrowIfCancellationRequested();
            var component = remaining[..separator].ToString();
            _path.Add((destination, component));
            var opened = destination.OpenChild(component, EntryAccess.Traverse, new(Share: FileShare.ReadWrite));
            if (opened is EntryOpen.Failed unavailable)
                return DestinationFailure(path, unavailable.WindowsError);
            destination = Hold(((EntryOpen.Opened)opened).Entry);
            var error = destination.ReadTag(out var tag);
            if (error != 0)
                return DestinationFailure(path, error);
            if (!CanTraverse(tag))
                return new EntryEditOutcome.DestinationChanged(path);
            remaining = remaining[(separator + 1)..];
            separator = remaining.IndexOf(Path.DirectorySeparatorChar);
        }

        token.ThrowIfCancellationRequested();
        var name = _path.Count == 0 ? candidate.RelativePath : remaining.ToString();
        _path.Add((destination, name));
        var target = destination.OpenChild(name, EntryAccess.Delete, new(Share: FileShare.Read));
        if (target is EntryOpen.Failed missing)
            return DestinationFailure(path, missing.WindowsError);
        using var entry = ((EntryOpen.Opened)target).Entry;
        var result = entry.ReadIdentity(out var identity);
        if (result != 0)
            return DestinationFailure(path, result);
        if (identity != candidate.Identity)
            return new EntryEditOutcome.DestinationChanged(path);
        result = entry.ReadTransferEntry(name, out var metadata, out var attributes);
        if (result != 0)
            return DestinationFailure(path, result);
        if (attributes != candidate.Tag || metadata.Size != candidate.Size || metadata.Modified != candidate.Modified)
            return new EntryEditOutcome.DestinationChanged(path);
        if (!attributes.IsNameSurrogate && (attributes.Attributes & FileAttributes.ReparsePoint) != 0)
            return new EntryEditOutcome.UnsupportedEntry(path);
        if (CheckSource(source, candidate.RelativePath, token) is { } refusal)
            return refusal;

        if (recovery?.BeforeChange(token) is { } recoveryFailure)
            return recoveryFailure;
        return _delete.TryRemoveChecked(entry, token) switch
        {
            DeleteOutcome.Accepted => new EntryEditOutcome.Applied(path),
            DeleteOutcome.Failed failure => DestinationFailure(path, failure.WindowsError),
            _ => new EntryEditOutcome.DestinationChanged(path)
        };
    }

    private EntryEditOutcome? CheckSource(EntryHandle source, string relativePath, CancellationToken token)
    {
        var path = Path.Join(review.Source.Path, relativePath);
        for (var index = 0; index < _path.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var (parent, name) = _path[index];
            bool ignoreCase;
            try
            {
                ignoreCase = !parent.IsCaseSensitiveDirectory();
            }
            catch (Win32Exception error)
            {
                return new EntryEditOutcome.Refused(Path.Join(review.Destination.Path, relativePath), error.NativeErrorCode);
            }
            var leaf = index == _path.Count - 1;
            var opened = source.OpenChild(name, leaf ? EntryAccess.Inspect : EntryAccess.Traverse,
                new(Share: FileShare.ReadWrite, IgnoreCase: ignoreCase));
            if (opened is EntryOpen.Failed unavailable)
                return unavailable.WindowsError == FileNotFound ? null : new EntryEditOutcome.Refused(path, unavailable.WindowsError);
            var existing = ((EntryOpen.Opened)opened).Entry;
            if (leaf)
            {
                existing.Dispose();
                return new EntryEditOutcome.SourceChanged(path);
            }
            source = Hold(existing);
            var errorCode = source.ReadTag(out var tag);
            if (errorCode != 0)
                return new EntryEditOutcome.Refused(path, errorCode);
            if (!CanTraverse(tag))
                return new EntryEditOutcome.SourceChanged(path);
        }
        return new EntryEditOutcome.SourceChanged(path);
    }

    private EntryHandle Hold(EntryHandle entry)
    {
        _opened.Add(entry);
        return entry;
    }

    private static bool CanTraverse(EntryTag tag) => tag.IsDirectory && (tag.Attributes & FileAttributes.ReparsePoint) == 0;

    private static EntryEditOutcome DestinationFailure(string path, int error) =>
        error == FileNotFound ? new EntryEditOutcome.DestinationChanged(path) : new EntryEditOutcome.Refused(path, error);

    public void Dispose()
    {
        _candidates.Dispose();
        _check.Dispose();
    }
}
