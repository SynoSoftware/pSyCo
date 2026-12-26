using System.Diagnostics;

namespace Syno.Files;

public abstract record DeleteOutcome
{
    private DeleteOutcome() { }

    internal sealed record Accepted : DeleteOutcome;
    public sealed record Changed : DeleteOutcome;
    public sealed record KeptForTransfer : DeleteOutcome;
    public sealed record VolumeUnavailable : DeleteOutcome;
    public sealed record Failed(int WindowsError) : DeleteOutcome;
}

/// <summary>Deletes one child at a time and remembers the disposition supported by one volume for the operation.</summary>
internal sealed class EntryDelete
{
    private const int InvalidFunction = 1;
    private const int SharingViolation = 32;
    private const int LockViolation = 33;
    private const int NotSupported = 50;
    private const int InvalidParameter = 87;
    private const int DirectoryNotEmpty = 145;
    private static readonly DeleteOutcome Accepted = new DeleteOutcome.Accepted();
    private static readonly DeleteOutcome Changed = new DeleteOutcome.Changed();
    private volatile bool _useClassic;

    /// <summary>Deletes a child. A child that another program holds is not waited for.</summary>
    /// <param name="busy">The child that another program holds, for <see cref="TryRemoveOpened"/>; otherwise null. The caller
    /// closes it. While it is open, a later occupant of the name stays untouched.</param>
    internal DeleteOutcome Remove(EntryHandle parent, FolderEntry child, out EntryHandle? busy,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        busy = null;
        var access = Access(child.Attributes);
        var opened = parent.OpenChild(child.Name, access);
        if (opened is EntryOpen.Failed failure && IsBusy(failure.WindowsError) &&
            parent.OpenChild(child.Name, EntryAccess.Inspect) is EntryOpen.Opened captured)
            busy = captured.Entry;

        var retry = new Retry(cancellationToken);
        return Apply(opened, new Removal(access), ref retry);
    }

    /// <summary>Deletes an opened entry. An entry that another program holds is not waited for.</summary>
    internal DeleteOutcome TryRemoveOpened(EntryHandle entry, FileAttributes attributes, out bool isBusy,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var access = Access(attributes);
        var opened = entry.Reopen(access);
        isBusy = opened is EntryOpen.Failed failure && IsBusy(failure.WindowsError);
        var retry = new Retry(cancellationToken);
        return Apply(opened, new Removal(access), ref retry);
    }

    /// <summary>Whether another program holds the entry in a way that refuses this use of it.</summary>
    internal static bool IsBusy(int windowsError) => windowsError is SharingViolation or LockViolation;

    internal enum OpenedRemoval { Ordinary, PreserveAttributes, EmptyAncestor }

    internal DeleteOutcome RemoveOpened(EntryHandle entry, FileAttributes attributes, CancellationToken cancellationToken,
        OpenedRemoval removal = OpenedRemoval.Ordinary)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var retry = new Retry(cancellationToken, retryNotEmpty: removal != OpenedRemoval.EmptyAncestor);
        var access = Access(attributes);
        var opened = Reopen(entry, access, entry.Reopen(access), ref retry);
        var outcome = Apply(opened, new Removal(access, PreserveAttributes: removal != OpenedRemoval.Ordinary), ref retry);
        return removal == OpenedRemoval.EmptyAncestor && outcome is DeleteOutcome.Failed { WindowsError: DirectoryNotEmpty }
            ? Changed : outcome;
    }

    private static EntryAccess Access(FileAttributes attributes) =>
        (attributes & FileAttributes.ReadOnly) != 0 ? EntryAccess.DeleteWithAttributes : EntryAccess.Delete;

    private static EntryOpen Reopen(EntryHandle entry, EntryAccess access, EntryOpen opened, ref Retry retry)
    {
        while (opened is EntryOpen.Failed failure && retry.Wait(failure.WindowsError))
            opened = entry.Reopen(access);
        return opened;
    }

    private DeleteOutcome Apply(EntryOpen opened, Removal removal, ref Retry retry)
    {
        if (opened is EntryOpen.Failed failure)
            return new DeleteOutcome.Failed(failure.WindowsError);

        using var entry = ((EntryOpen.Opened)opened).Entry;
        return ApplyDisposition(entry, removal, ref retry);
    }

    internal DeleteOutcome RemoveCheckedFile(EntryHandle entry, CancellationToken cancellationToken = default)
    {
        var retry = new Retry(cancellationToken);
        return ApplyDisposition(entry, new Removal(EntryAccess.Delete, PreserveAttributes: true), ref retry);
    }

    internal DeleteOutcome TryRemoveChecked(EntryHandle entry, CancellationToken token) =>
        DispositionOutcome(Disposition(entry, new Removal(EntryAccess.Delete, PreserveAttributes: true), token));

    private DeleteOutcome ApplyDisposition(EntryHandle entry, Removal removal, ref Retry retry)
    {
        var result = Disposition(entry, removal, retry.Token);
        while (result != 0 && retry.Wait(result))
            result = Disposition(entry, removal, retry.Token);
        return DispositionOutcome(result);
    }

    private static DeleteOutcome DispositionOutcome(int error) => error == 0 ? Accepted : new DeleteOutcome.Failed(error);

    private int Disposition(EntryHandle entry, Removal removal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_useClassic)
        {
            var error = entry.SetPosixDisposition();
            if (error is not (InvalidFunction or NotSupported or InvalidParameter))
                return error;

            _useClassic = true;
        }

        return removal.PreserveAttributes ? entry.SetClassicDisposition()
            : RemoveClassic(entry, removal.Access, cancellationToken);
    }

    private static int RemoveClassic(EntryHandle entry, EntryAccess access, CancellationToken cancellationToken)
    {
        var error = entry.ReadAttributes(out var attributes);
        if (error != 0)
            return error;

        cancellationToken.ThrowIfCancellationRequested();
        if ((attributes & FileAttributes.ReadOnly) == 0)
            return entry.SetClassicDisposition();
        if (access == EntryAccess.DeleteWithAttributes)
            return ClearReadOnlyAndRemove(entry, attributes);

        var reopened = entry.Reopen(EntryAccess.DeleteWithAttributes);
        if (reopened is EntryOpen.Failed failure)
            return failure.WindowsError;
        using var writable = ((EntryOpen.Opened)reopened).Entry;
        cancellationToken.ThrowIfCancellationRequested();
        return ClearReadOnlyAndRemove(writable, attributes);
    }

    private static int ClearReadOnlyAndRemove(EntryHandle entry, FileAttributes attributes)
    {
        var cleared = attributes & ~FileAttributes.ReadOnly;
        var error = entry.WriteAttributes(cleared == 0 ? FileAttributes.Normal : cleared);
        return error == 0 ? entry.SetClassicDisposition() : error;
    }

    private readonly record struct Removal(EntryAccess Access, bool PreserveAttributes = false);

    /// <summary>Waits a moment for a program that holds an entry, such as a scanner.</summary>
    internal struct Retry(CancellationToken token, bool retryNotEmpty = true)
    {
        private const int LimitMilliseconds = 200;
        private long? _started;
        private double _delay = 1;

        internal CancellationToken Token { get; } = token;

        internal bool Wait(int error)
        {
            if (!IsBusy(error) && (!retryNotEmpty || error != DirectoryNotEmpty))
                return false;

            Token.ThrowIfCancellationRequested();
            _started ??= Stopwatch.GetTimestamp();
            var started = _started.Value;
            var remaining = LimitMilliseconds - Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (remaining < 1)
                return false;

            var milliseconds = (int)Math.Min(Math.Ceiling(_delay), remaining);
            _delay *= 1.2;
            if (Token.CanBeCanceled)
                Token.WaitHandle.WaitOne(milliseconds);
            else
                Thread.Sleep(milliseconds);

            Token.ThrowIfCancellationRequested();
            return Stopwatch.GetElapsedTime(started).TotalMilliseconds < LimitMilliseconds;
        }
    }
}
