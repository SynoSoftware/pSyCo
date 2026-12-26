using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Syno.Files;

internal enum CopyMode
{
    Buffered,
    Unbuffered
}

internal abstract record FileCopyOutcome
{
    private FileCopyOutcome() { }

    internal sealed record Created : FileCopyOutcome;
    internal sealed record Interrupted(EntryIdentity Output) : FileCopyOutcome
    {
        /// <summary>Why the copy failed; null for a copy that was stopped.</summary>
        internal FileCopyOutcome? Failure { get; init; }
    }
    internal sealed record Verified : FileCopyOutcome, IDisposable
    {
        private readonly EntryHandle _capture;

        internal Verified(EntryIdentity identity, EntryHandle capture)
        {
            Identity = identity;
            _capture = capture;
        }

        internal EntryIdentity Identity { get; }

        internal bool IsDeleted() => _capture.IsDeleted();

        public void Dispose() => _capture.Dispose();
    }
    internal sealed record SourceChanged : FileCopyOutcome;
    internal sealed record Unverified : FileCopyOutcome;
    internal sealed record NameInUse : FileCopyOutcome;
    internal sealed record InvalidPath(string Path) : FileCopyOutcome;
    internal sealed record Failed(int HResult) : FileCopyOutcome;
}

internal readonly record struct CopyDestination(string Name, EntryHandle Parent);
internal readonly record struct CopyBytes(ulong Written, ulong Total, ulong Reused = 0);
/// <param name="Rest">Runs between two blocks of a file that is read or written here, and waits while the operation is
/// paused.</param>
/// <param name="Verified">Receives the bytes of the file read back and compared so far, from 0 when the read-back starts.</param>
internal readonly record struct CopyActivity(CancellationToken Token, Action<CopyBytes>? Transferred = null, Action? Progressed = null,
    CancellationToken Closing = default, Action<ulong>? Verified = null, Action? Rest = null);
internal readonly record struct CopyPlan(CopyMode Mode, bool FlushWrites = false)
{
    /// <summary>The bytes that Windows reads and writes at once; 0 leaves it to Windows.</summary>
    internal uint Piece { get; init; }

    /// <summary>Runs the flush of <see cref="FlushWrites"/> when it is this file's turn; null runs it at once.</summary>
    internal Func<Func<int>, int>? Flush { get; init; }
}

internal static partial class FileCopy
{
    private const uint FailIfExists = 0x00000001;
    private const uint CopyDirectory = 0x00000080;
    private const uint OpenAndCopyReparsePoint = 0x00200000;
    private const uint CopySymlink = 0x00000800;
    private const uint NoBuffering = 0x00001000;
    private const int FileExists = unchecked((int)0x80070050);
    private const int AlreadyExists = unchecked((int)0x800700B7);
    /// <summary>ERROR_FILE_TOO_LARGE.</summary>
    internal const int FileTooLarge = unchecked((int)0x800700DF);
    private const int RequestAborted = unchecked((int)0x800704D3);
    // Windows 11 22H2, the first with COPYFILE2_EXTENDED_PARAMETERS_V2.
    private const int TakesPieceFrom = 22621;
    private static readonly bool TakesPiece = OperatingSystem.IsWindowsVersionAtLeast(10, 0, TakesPieceFrom);
    private const int ContinueCopy = 0;
    private const int CancelCopy = 1;
    // COPYFILE2_PROGRESS_PAUSE. COPYFILE2_PROGRESS_STOP deletes the partial output of a copy that is not restartable.
    private const int KeepPartialCopy = 3;
    private static readonly FileCopyOutcome Created = new FileCopyOutcome.Created();
    private static readonly FileCopyOutcome NameInUse = new FileCopyOutcome.NameInUse();

    /// <remarks>Runs on the calling worker. The caller supplies normalized paths and holds the
    /// source and the destination parent stable. Windows claims the destination leaf exclusively.</remarks>
    internal static FileCopyOutcome Create(
        string source, string destination, CopyMode mode, CancellationToken cancellationToken = default) =>
        Create(source, destination, new CopyPlan(mode), new Progress(new CopyActivity(cancellationToken)));

    /// <remarks>The parent and captured source must remain open until the call returns.
    /// Dispose a verified result when the caller no longer needs its pinned destination identity.</remarks>
    internal static FileCopyOutcome CreateVerified(CapturedCopy source, CopyDestination destination,
        CopyPlan plan, CopyActivity activity = default)
    {
        activity.Token.ThrowIfCancellationRequested();
        if (!WindowsPath.IsLeaf(destination.Name))
            return new FileCopyOutcome.InvalidPath(destination.Name);
        if (destination.Parent.ReadResolvedPath() is not { } parent)
            return new FileCopyOutcome.Unverified();
        using var verification = new Verification(source.Identity, destination, plan);
        return Create(source.Path, Path.Join(parent, destination.Name), plan, new Progress(activity, verification));
    }

    /// <summary>Copies a link itself. A symbolic link needs its own flag: with the flag of the other links and without
    /// the right to make symbolic links, Windows reports success and copies what the link leads to.</summary>
    internal static unsafe FileCopyOutcome CreateLink(string source, string destination, bool isSymbolicLink, bool isFolder)
    {
        if (WindowsPath.Extend(source) is not { } from)
            return new FileCopyOutcome.InvalidPath(source);
        if (WindowsPath.Extend(destination) is not { } to)
            return new FileCopyOutcome.InvalidPath(destination);
        var parameters = new COPYFILE2_EXTENDED_PARAMETERS
        {
            dwSize = COPYFILE2_EXTENDED_PARAMETERS.FirstVersionSize,
            dwCopyFlags = FailIfExists | (isSymbolicLink ? CopySymlink : OpenAndCopyReparsePoint) | (isFolder ? CopyDirectory : 0)
        };
        return LinkResult(CopyFile2(from, to, &parameters));
    }

    internal static FileCopyOutcome LinkResult(int hresult) => hresult switch
    {
        >= 0 => Created,
        FileExists or AlreadyExists => NameInUse,
        _ => new FileCopyOutcome.Failed(hresult)
    };

    internal readonly record struct CapturedCopy(string Path, EntryIdentity Identity);

    private static unsafe FileCopyOutcome Create(string source, string destination, CopyPlan plan, Progress progress)
    {
        var cancellationToken = progress.Activity.Token;
        cancellationToken.ThrowIfCancellationRequested();
        var from = WindowsPath.Extend(source);
        if (from is null)
            return new FileCopyOutcome.InvalidPath(source);
        var to = WindowsPath.Extend(destination);
        if (to is null)
            return new FileCopyOutcome.InvalidPath(destination);

        var flags = plan.Mode switch
        {
            CopyMode.Buffered => FailIfExists | CopySymlink,
            CopyMode.Unbuffered => FailIfExists | CopySymlink | NoBuffering,
            _ => throw new ArgumentOutOfRangeException(nameof(plan))
        };
        var piece = TakesPiece ? plan.Piece : 0;
        var parameters = new COPYFILE2_EXTENDED_PARAMETERS
        {
            dwSize = (uint)(piece == 0 ? COPYFILE2_EXTENDED_PARAMETERS.FirstVersionSize : sizeof(COPYFILE2_EXTENDED_PARAMETERS)),
            dwCopyFlags = flags,
            pfCancel = null,
            ioDesiredSize = piece
        };

        GCHandle context = default;
        int result;
        try
        {
            if (cancellationToken.CanBeCanceled || progress.Verification is not null || progress.Activity.Transferred is not null)
            {
                context = GCHandle.Alloc(progress);
                parameters.pProgressRoutine = &OnProgress;
                parameters.pvCallbackContext = GCHandle.ToIntPtr(context);
            }
            cancellationToken.ThrowIfCancellationRequested();
            result = CopyFile2(from, to, &parameters);
        }
        finally
        {
            if (context.IsAllocated)
                context.Free();
        }

        if (progress.Verification is { Interrupted: { } partial })
            return new FileCopyOutcome.Interrupted(partial);
        var failure = progress.Verification?.Failure;
        if (failure is null && result >= 0)
            return progress.Verification?.TakeOutcome() ?? Created;
        if (failure is null && result is FileExists or AlreadyExists)
            return NameInUse;
        if (failure is null && !(result == RequestAborted && cancellationToken.IsCancellationRequested))
            failure = new FileCopyOutcome.Failed(result);
        // Windows deletes the output of a copy that does not finish, but another program's handle can keep it at its
        // full size, so a stopped or failed copy names what is left.
        if (progress.Verification?.ReadLeftOutput() is { } left)
            return new FileCopyOutcome.Interrupted(left) { Failure = failure };
        return failure ?? throw new OperationCanceledException(cancellationToken);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int OnProgress(CopyMessage* message, nint context)
    {
        // Windows can keep a verified fragment on Exit for the next session's Continue.
        var progress = (Progress)GCHandle.FromIntPtr(context).Target!;
        if (progress.Activity.Transferred is { } transferred)
        {
            if (message->Type == CopyMessageType.ChunkFinished)
                transferred(new(message->Bytes.ChunkWritten, message->Bytes.ChunkFileSize));
            else if (message->Type == CopyMessageType.StreamFinished)
                transferred(new(message->Bytes.StreamWritten, message->Bytes.StreamFileSize));
            else if (message->Type == CopyMessageType.StreamStarted && message->StreamNumber == 1)
                transferred(new(0, message->Bytes.InitialFileSize));
        }
        if (progress.Activity.Token.IsCancellationRequested)
            return progress.Activity.Closing.IsCancellationRequested && progress.Verification?.KeepOnExit(message) == true
                ? KeepPartialCopy : CancelCopy;
        return progress.Verification?.Check(message) ?? ContinueCopy;
    }

    /// <summary>For the checks: runs with the output's name after each chunk of a verified copy and gives the HRESULT that
    /// fails the copy, or 0 to let it go on.</summary>
    internal static Func<string, int>? ChunkFinished { private get; set; }

    private readonly record struct Progress(CopyActivity Activity, Verification? Verification = null);

    private sealed class Verification(EntryIdentity source, CopyDestination destination, CopyPlan plan) : IDisposable
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private FileCopyOutcome.Verified? _output;
        private int _openStreams;
        private bool _triedMark;
        // The date that the output gets back, once it has the mark.
        private DateTimeOffset? _sourceDate;

        internal FileCopyOutcome? Failure { get; private set; }
        internal EntryIdentity? Interrupted { get; private set; }

        internal unsafe bool KeepOnExit(CopyMessage* message)
        {
            if (_output is null || Failure is not null)
                return false;

            Mark(message);
            Interrupted = _output.Identity;
            return true;
        }

        /// <summary>The output that a stopped or failed copy left behind; null when Windows deleted it.</summary>
        internal EntryIdentity? ReadLeftOutput() => _output is { } output && !output.IsDeleted() ? output.Identity : null;

        internal FileCopyOutcome TakeOutcome()
        {
            if (_output is not { } output || _openStreams != 0)
                return new FileCopyOutcome.Unverified();
            _output = null;
            return output;
        }

        public void Dispose() => _output?.Dispose();

        internal unsafe int Check(CopyMessage* message)
        {
            if (Failure is not null)
                return CancelCopy;
            if (message->Type == CopyMessageType.ChunkFinished && ChunkFinished?.Invoke(destination.Name) is { } hresult and not 0)
                Failure = new FileCopyOutcome.Failed(hresult);
            if (Stopwatch.GetElapsedTime(_started) >= UnfinishedFile.MarkAfter)
                Mark(message);
            Failure ??= message->Type switch
            {
                CopyMessageType.StreamStarted => Start(message->Source, message->Destination, message->Bytes.InitialStreamSize),
                CopyMessageType.StreamFinished => Finish(message->Destination),
                _ => null
            };
            return Failure is null ? ContinueCopy : CancelCopy;
        }

        /// <summary>Gives the output the date of an unfinished file. Windows keeps a date that is set through the handle
        /// it writes with, and CopyFile2 sets the source's date when the data is whole. So only the main stream, which is
        /// the first, gives the mark. A source without a date gives none back, so its copy gets no mark. A drive that refuses
        /// the date only leaves an interrupted copy harder to know.</summary>
        private unsafe void Mark(CopyMessage* message)
        {
            if (_triedMark || message->Type != CopyMessageType.ChunkFinished || message->StreamNumber != 1)
                return;
            _triedMark = true;
            if (EntryHandle.ReadBorrowedLastWriteTime(message->Source) is { } date &&
                EntryHandle.WriteBorrowedLastWriteTime(message->Destination, UnfinishedFile.Mark) == 0)
                _sourceDate = date;
        }

        private FileCopyOutcome? Start(nint from, nint to, ulong size)
        {
            // Without this, a copy writes 4 GB to a FAT32 drive before it fails.
            if (_output is null && !destination.Parent.CanHoldFile(size))
                return new FileCopyOutcome.Failed(FileTooLarge);
            var error = EntryHandle.ReadBorrowedIdentity(from, out var actualSource);
            if (error != 0)
                return WindowsFailure(error);
            if (source != actualSource)
                return new FileCopyOutcome.SourceChanged();

            error = EntryHandle.ReadBorrowedIdentity(to, out var actualOutput);
            if (error != 0)
                return WindowsFailure(error);
            if (_output is null)
            {
                var opened = destination.Parent.OpenChild(destination.Name, EntryAccess.Inspect);
                if (opened is EntryOpen.Failed unavailable)
                    return WindowsFailure(unavailable.WindowsError);
                var entry = ((EntryOpen.Opened)opened).Entry;
                error = entry.ReadIdentity(out var expectedOutput);
                if (error != 0 || expectedOutput != actualOutput)
                {
                    entry.Dispose();
                    return error != 0 ? WindowsFailure(error) : new FileCopyOutcome.Unverified();
                }
                _output = new FileCopyOutcome.Verified(expectedOutput, entry);
            }
            else if (_output.Identity != actualOutput)
                return new FileCopyOutcome.Unverified();

            _openStreams++;
            return null;
        }

        private FileCopyOutcome? Finish(nint destinationHandle)
        {
            if (_openStreams == 0)
                return new FileCopyOutcome.Unverified();
            if (plan.FlushWrites)
            {
                // A Move deletes the source next, so the disk must not hold the only copy under the date of an unfinished one.
                if (_sourceDate is { } date)
                    EntryHandle.WriteBorrowedLastWriteTime(destinationHandle, date);
                var error = plan.Flush is { } flush ? flush(() => EntryHandle.FlushBorrowed(destinationHandle))
                    : EntryHandle.FlushBorrowed(destinationHandle);
                if (error != 0)
                    return WindowsFailure(error);
            }
            _openStreams--;
            return null;
        }

        private static FileCopyOutcome.Failed WindowsFailure(int error) =>
            new(unchecked((int)(0x80070000u | ((uint)error & 0xffff))));
    }

    private enum CopyMessageType : uint { ChunkFinished = 2, StreamStarted = 3, StreamFinished = 4 }

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyMessage
    {
        internal CopyMessageType Type;
        internal uint Padding;
        internal uint StreamNumber;
        internal uint Reserved;
        internal nint Source;
        internal nint Destination;
        internal CopyMessageBytes Bytes;
    }

    // COPYFILE2_MESSAGE variants share the handle prefix but place the whole-file counters at different offsets.
    [StructLayout(LayoutKind.Explicit)]
    private struct CopyMessageBytes
    {
        [FieldOffset(0)] internal ulong InitialStreamSize;
        [FieldOffset(8)] internal ulong InitialFileSize;
        [FieldOffset(16)] internal ulong StreamFileSize;
        [FieldOffset(24)] internal ulong StreamWritten;
        [FieldOffset(32)] internal ulong ChunkFileSize;
        [FieldOffset(40)] internal ulong ChunkWritten;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct COPYFILE2_EXTENDED_PARAMETERS
    {
        internal uint dwSize;
        internal uint dwCopyFlags;
        internal int* pfCancel;
        internal delegate* unmanaged[Stdcall]<CopyMessage*, nint, int> pProgressRoutine;
        internal nint pvCallbackContext;
        // From here on COPYFILE2_EXTENDED_PARAMETERS_V2, which dwSize tells.
        internal uint dwCopyFlagsV2;
        internal uint ioDesiredSize;
        internal uint ioDesiredRate;
        private fixed ulong reserved[8];

        /// <summary>The size without the fields of the second version, on a 64-bit Windows.</summary>
        internal const uint FirstVersionSize = 32;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int CopyFile2(
        string pwszExistingFileName, string pwszNewFileName, COPYFILE2_EXTENDED_PARAMETERS* pExtendedParameters);
}
