using System.Collections.Immutable;
using System.ComponentModel;
using static Syno.Files.EntryEdits;

namespace Syno.Files;

internal abstract record MirrorCleanupStep
{
    private MirrorCleanupStep() { }

    /// <param name="Outcomes">One for each entry that the step tried.</param>
    internal sealed record Entries(ImmutableArray<EntryEditOutcome> Outcomes) : MirrorCleanupStep;
    internal sealed record RootUnavailable(EntryEditOutcome Outcome) : MirrorCleanupStep;
    internal sealed record Complete : MirrorCleanupStep;
}

/// <summary>Consumes one approved review after the operation verifies its required output.</summary>
/// <remarks>An extra is deleted when it still has the kind, size and date of the review and the source has no entry of its
/// name. Its identity is not asked, because the comparison calls files the same by size and date too.</remarks>
/// <param name="progressed">Runs after each extra, also on several threads at once.</param>
internal sealed class MirrorCleanup(MirrorReviewOutcome.Available review, MirrorOutputs outputs,
    OperationRecovery.Lease? recovery = null, Action? progressed = null) : IDisposable
{
    private const int FileNotFound = 2;
    private const int MostAtOnce = 256;
    private readonly MirrorOutputCheck _check = new(review, outputs);
    private readonly IEnumerator<MirrorEntry> _candidates = review.ReadCandidates().GetEnumerator();
    private readonly List<MirrorEntry> _files = [];
    private readonly EntryDelete _delete = new();
    private bool _hasCandidate;
    private bool _ended;
    // The folder whose extras are being deleted, open on both sides.
    private string? _folder;
    private EntryHandle? _source;
    private EntryHandle? _destination;
    private EntryEditOutcome? _refusal;
    private bool _ignoreCase;
    private int _threads;

    internal bool VerifyNext(CancellationToken token) => _check.MoveNext(token);
    internal EntryEditOutcome? VerificationFailure => _check.Failure;

    /// <summary>Deletes the next extra files of one folder, or its next extra folder. When it is stopped, it gives the outcomes
    /// of the entries that it had tried.</summary>
    internal MirrorCleanupStep RemoveNext(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_check.Complete)
            throw new InvalidOperationException("Mirror cleanup requires a completed output check.");
        if (_ended || !_hasCandidate && !_candidates.MoveNext())
        {
            _ended = true;
            return new MirrorCleanupStep.Complete();
        }

        var folder = FolderOf(_candidates.Current);
        _files.Clear();
        do
        {
            _files.Add(_candidates.Current);
            _hasCandidate = _candidates.MoveNext();
        }
        // The review names what a folder holds before the folder.
        while (_hasCandidate && _files.Count < MostAtOnce && !_files[^1].Tag.IsDirectory && !_candidates.Current.Tag.IsDirectory &&
            FolderOf(_candidates.Current) == folder);

        if (folder != _folder && Enter(folder, token) is { } unavailable)
        {
            _ended = true;
            return new MirrorCleanupStep.RootUnavailable(unavailable);
        }
        if (_refusal is { } refusal)
            return new MirrorCleanupStep.Entries([.. _files.Select(_ => refusal)]);
        if (recovery?.BeforeChange(token) is { } recoveryFailure)
            return new MirrorCleanupStep.Entries([recoveryFailure]);

        var outcomes = new EntryEditOutcome?[_files.Count];
        if (outcomes.Length == 1 || _threads == 1)
        {
            for (var index = 0; index < outcomes.Length; index++)
                Try(index);
        }
        else
        {
            Parallel.For(0, outcomes.Length, new ParallelOptions { MaxDegreeOfParallelism = _threads }, Try);
        }
        return new MirrorCleanupStep.Entries([.. outcomes.OfType<EntryEditOutcome>()]);

        void Try(int index)
        {
            if (token.IsCancellationRequested)
                return;
            try
            {
                outcomes[index] = Remove(_files[index], token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            progressed?.Invoke();
        }
    }

    private static string FolderOf(MirrorEntry entry) => Path.GetDirectoryName(entry.RelativePath)!;

    /// <summary>Opens a folder of the review on both sides, from the roots, so a root that was replaced is noticed.</summary>
    /// <returns>Why a root is not there any more. A folder that cannot be entered refuses each extra in it.</returns>
    private EntryEditOutcome? Enter(string folder, CancellationToken token)
    {
        Leave();
        var source = review.Source.Reopen();
        if (source is EditParentOpen.Failed missingSource)
            return missingSource.Outcome;
        _source = ((EditParentOpen.Opened)source).Parent.Handle;
        var destination = review.Destination.Reopen();
        if (destination is EditParentOpen.Failed unavailable)
            return unavailable.Outcome;
        _destination = ((EditParentOpen.Opened)destination).Parent.Handle;
        if (_threads == 0)
            _threads = ThreadsFor(OperationVolume.Read(_destination)?.Storage ?? StorageClass.Unknown);
        _folder = folder;
        try
        {
            _ignoreCase = !_destination.IsCaseSensitiveDirectory();
            if (folder.Length == 0)
                return null;
            foreach (var name in folder.Split(Path.DirectorySeparatorChar))
            {
                token.ThrowIfCancellationRequested();
                _refusal = Descend(ref _source, name, _ignoreCase, isSource: true) ?? Descend(ref _destination, name, ignoreCase: false, isSource: false);
                if (_refusal is not null)
                    return null;
                _ignoreCase = !_destination!.IsCaseSensitiveDirectory();
            }
        }
        catch (Win32Exception error)
        {
            _refusal = new EntryEditOutcome.Refused(Path.Join(review.Destination.Path, folder), error.NativeErrorCode);
        }
        return null;

        EntryEditOutcome? Descend(ref EntryHandle? parent, string name, bool ignoreCase, bool isSource)
        {
            if (parent is null)
                return null;
            var path = Path.Join(isSource ? review.Source.Path : review.Destination.Path, folder);
            var opened = parent.OpenChild(name, EntryAccess.Traverse, new(Share: FileShare.ReadWrite, IgnoreCase: ignoreCase));
            parent.Dispose();
            parent = (opened as EntryOpen.Opened)?.Entry;
            if (opened is EntryOpen.Failed failure)
            {
                // The source does not have the folder, so it has nothing in it either.
                return isSource && failure.WindowsError == FileNotFound ? null
                    : isSource ? new EntryEditOutcome.Refused(path, failure.WindowsError) : DestinationFailure(path, failure.WindowsError);
            }
            var error = parent!.ReadTag(out var tag);
            if (error != 0)
                return new EntryEditOutcome.Refused(path, error);
            if (tag.IsDirectory && (tag.Attributes & FileAttributes.ReparsePoint) == 0)
                return null;
            return isSource ? new EntryEditOutcome.SourceChanged(path) : new EntryEditOutcome.DestinationChanged(path);
        }
    }

    // A drive that seeks deletes fastest one by one, and a share answers many requests at once.
    private static int ThreadsFor(StorageClass storage) => storage switch
    {
        StorageClass.Ssd => Environment.ProcessorCount,
        StorageClass.Usb => 2,
        StorageClass.Share => 16,
        _ => 1
    };

    // Runs on several threads.
    private EntryEditOutcome Remove(MirrorEntry candidate, CancellationToken token)
    {
        var path = Path.Join(review.Destination.Path, candidate.RelativePath);
        var name = Path.GetFileName(candidate.RelativePath);
        var target = _destination!.OpenChild(name, EntryAccess.Delete, new(Share: FileShare.Read));
        if (target is EntryOpen.Failed missing)
            return DestinationFailure(path, missing.WindowsError);
        using var entry = ((EntryOpen.Opened)target).Entry;
        var error = entry.ReadTag(out var tag);
        if (error != 0)
            return DestinationFailure(path, error);
        if (tag != candidate.Tag)
            return new EntryEditOutcome.DestinationChanged(path);
        if (!tag.IsDirectory)
        {
            error = entry.ReadVersion(out var version);
            if (error != 0)
                return DestinationFailure(path, error);
            if (version.Modified != candidate.Modified || !tag.IsNameSurrogate && version.Size != candidate.Size)
                return new EntryEditOutcome.DestinationChanged(path);
        }
        if (!tag.IsNameSurrogate && (tag.Attributes & FileAttributes.ReparsePoint) != 0)
            return new EntryEditOutcome.UnsupportedEntry(path);
        if (_source?.OpenChild(name, EntryAccess.Inspect, new(Share: FileShare.ReadWrite, IgnoreCase: _ignoreCase)) is { } again)
        {
            var source = Path.Join(review.Source.Path, candidate.RelativePath);
            if (again is EntryOpen.Opened existing)
            {
                existing.Entry.Dispose();
                return new EntryEditOutcome.SourceChanged(source);
            }
            if (((EntryOpen.Failed)again).WindowsError is var failure and not FileNotFound)
                return new EntryEditOutcome.Refused(source, failure);
        }
        return _delete.TryRemoveChecked(entry, token) switch
        {
            DeleteOutcome.Accepted => new EntryEditOutcome.Applied(path),
            DeleteOutcome.Failed failed => DestinationFailure(path, failed.WindowsError),
            _ => new EntryEditOutcome.DestinationChanged(path)
        };
    }

    private static EntryEditOutcome DestinationFailure(string path, int error) =>
        error == FileNotFound ? new EntryEditOutcome.DestinationChanged(path) : new EntryEditOutcome.Refused(path, error);

    private void Leave()
    {
        _source?.Dispose();
        _destination?.Dispose();
        (_folder, _source, _destination, _refusal) = (null, null, null, null);
    }

    public void Dispose()
    {
        Leave();
        _candidates.Dispose();
        _check.Dispose();
    }
}
