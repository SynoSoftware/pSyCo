using System.Runtime.Versioning;

namespace Syno.Files;

/// <summary>A single change to a direct child of a specified parent.</summary>
public abstract record EntryEdit
{
    private EntryEdit() { }

    public sealed record Rename(string Parent, string Name, string NewName, FileIdentity? Identity = null) : EntryEdit;

    /// <summary>Moves one entry to a free name in an existing folder on the same volume.</summary>
    public sealed record Move(string Parent, string Name, string Destination, string NewName) : EntryEdit;

    public sealed record CreateFolder(string Parent, string Name) : EntryEdit;

    /// <summary>Creates an empty file. A file that already has the name is kept as it is and reported as
    /// <see cref="EntryEditOutcome.Unchanged"/>; a folder with the name is <see cref="EntryEditOutcome.NameInUse"/>.</summary>
    public sealed record CreateFile(string Parent, string Name) : EntryEdit;
}

public abstract record EntryEditOutcome
{
    private EntryEditOutcome() { }

    public sealed record Applied(string Path) : EntryEditOutcome;
    public sealed record Unchanged(string Path) : EntryEditOutcome;
    public sealed record InvalidName(string Name) : EntryEditOutcome;
    public sealed record InvalidParent(string Parent) : EntryEditOutcome;
    public sealed record NameInUse(string Path) : EntryEditOutcome;
    public sealed record SourceChanged(string Path) : EntryEditOutcome;
    public sealed record DestinationChanged(string Path) : EntryEditOutcome;
    public sealed record DifferentVolume(string Path) : EntryEditOutcome;
    public sealed record UnsupportedEntry(string Path) : EntryEditOutcome;
    public sealed record DestinationInsideSource(string Path) : EntryEditOutcome;
    public sealed record UnresolvedPath(string Path) : EntryEditOutcome;
    public sealed record CopyFailed(string Path, int HResult) : EntryEditOutcome;
    public sealed record Interrupted(string Path) : EntryEditOutcome;
    public sealed record RecoveryFailed(string Path, int HResult) : EntryEditOutcome;
    public sealed record RecoveryStorageOverlap(string Path) : EntryEditOutcome;
    public sealed record ReplacementIncomplete(string Path, EntryEditOutcome Failure) : EntryEditOutcome;
    public sealed record Refused(string Path, int WindowsError) : EntryEditOutcome;
    /// <summary>A Copy or Move that keeps folder paths left the entry where it is: its folder is not below the base folder.</summary>
    /// <param name="Path">The entry's folder.</param>
    public sealed record OutsideBase(string Path) : EntryEditOutcome;
    /// <summary>The copy, read back from the disk, differs from the source. The copy stays for the person to check.</summary>
    /// <param name="Path">The copy.</param>
    public sealed record CopyDiffers(string Path) : EntryEditOutcome;
    /// <summary>The destination's volume has no room for the rest, so the transfer ended early.</summary>
    /// <param name="Path">The destination folder.</param>
    /// <param name="Needed">The transfer's total bytes when they alone showed that it cannot fit; null when the volume
    /// became full during the transfer.</param>
    /// <param name="Free">The bytes that were free when the transfer started; null as <paramref name="Needed"/> is.</param>
    public sealed record DestinationFull(string Path, ulong? Needed = null, ulong? Free = null) : EntryEditOutcome;
}

public abstract record RenamePreparation
{
    private RenamePreparation() { }

    public sealed record Ready(EntryEdits.PreparedRename Rename) : RenamePreparation;
    public sealed record Failed(EntryEditOutcome Outcome) : RenamePreparation;
}

[SupportedOSPlatform("windows")]
public static class EntryEdits
{
    private const int FileNotFound = 2;
    private const int NotSameDevice = 17;
    private const int FileExists = 80;
    private const int AlreadyExists = 183;
    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³"
    };

    /// <summary>Applies one edit off the caller's thread and refuses to replace an existing entry.</summary>
    /// <remarks>Cancellation is observed before calling Windows. Once the call starts, its outcome is returned.</remarks>
    public static Task<EntryEditOutcome> ApplyAsync(EntryEdit edit, CancellationToken cancellationToken = default) =>
        Task.Run(() => Apply(edit, cancellationToken), cancellationToken);

    public static bool IsValidName(string typed) => NormalizeName(typed) is not null;

    public static Task<RenamePreparation> PrepareRenameAsync(string parent, string source,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => PrepareRename(parent, source, cancellationToken), cancellationToken);

    private static EntryEditOutcome Apply(EntryEdit edit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (edit is EntryEdit.CreateFolder create)
            return Create(create.Parent, create.Name, folder: true, token);
        if (edit is EntryEdit.CreateFile file)
            return Create(file.Parent, file.Name, folder: false, token);
        var (parent, source, typed) = edit switch
        {
            EntryEdit.Rename rename => (rename.Parent, rename.Name, rename.NewName),
            EntryEdit.Move requested => (requested.Parent, requested.Name, requested.NewName),
            _ => throw new ArgumentOutOfRangeException(nameof(edit))
        };
        if (NormalizeName(typed) is not { } name)
            return new EntryEditOutcome.InvalidName(typed);

        var prepared = PrepareRename(parent, source, token);
        if (prepared is RenamePreparation.Failed failed)
            return failed.Outcome;
        var capture = ((RenamePreparation.Ready)prepared).Rename;
        try
        {
            if (edit is EntryEdit.Rename { Identity: { } expected } && capture.CheckIdentity(expected) is { } mismatch)
                return mismatch;

            if (edit is not EntryEdit.Move move)
                return capture.Apply(name, token);

            token.ThrowIfCancellationRequested();
            var opened = OpenParent(move.Destination);
            if (opened is EditParentOpen.Failed unavailable)
                return unavailable.Outcome;
            var destination = ((EditParentOpen.Opened)opened).Parent;
            using var target = destination.Handle;
            var error = capture.ReadParentIdentity(out var sourceId);
            if (error != 0)
                return new EntryEditOutcome.Refused(parent, error);
            error = target.ReadIdentity(out var destinationId);
            return error == 0 ? capture.Apply(name, token, new MoveTarget(destination, destinationId, sourceId))
                : new EntryEditOutcome.Refused(destination.Path, error);
        }
        finally
        {
            capture.Close();
        }
    }

    private static EntryEditOutcome Create(string parent, string typed, bool folder, CancellationToken token)
    {
        if (NormalizeName(typed) is not { } name)
            return new EntryEditOutcome.InvalidName(typed);
        token.ThrowIfCancellationRequested();
        var opened = OpenParent(parent, EntryAccess.Traverse);
        if (opened is EditParentOpen.Failed unavailable)
            return unavailable.Outcome;
        var directory = ((EditParentOpen.Opened)opened).Parent;
        using var handle = directory.Handle;
        token.ThrowIfCancellationRequested();
        var path = Path.Join(directory.Path, name);
        var created = folder ? handle.CreateChildDirectory(name, ignoreCase: true, writeThrough: false)
            : handle.CreateChildFile(name, ignoreCase: true);
        if (created is EntryOpen.Opened entry)
        {
            entry.Entry.Dispose();
            return new EntryEditOutcome.Applied(path);
        }
        var error = ((EntryOpen.Failed)created).WindowsError;
        // Windows refuses a file over a folder as access denied, not as a name in use.
        return folder ? Outcome(path, error) : ReadExisting(handle, name) switch
        {
            { IsDirectory: true } => new EntryEditOutcome.NameInUse(path),
            { IsDirectory: false } => new EntryEditOutcome.Unchanged(path),
            null => Outcome(path, error)
        };
    }

    private static EntryTag? ReadExisting(EntryHandle parent, string name)
    {
        if (parent.OpenChild(name, EntryAccess.Inspect, new(IgnoreCase: true)) is not EntryOpen.Opened opened)
            return null;
        using var entry = opened.Entry;
        return entry.ReadTag(out var tag) == 0 ? tag : null;
    }

    private static RenamePreparation PrepareRename(string requested, string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!WindowsPath.IsLeaf(name))
            return new RenamePreparation.Failed(new EntryEditOutcome.InvalidName(name));
        var opened = OpenParent(requested);
        if (opened is EditParentOpen.Failed unavailable)
            return new RenamePreparation.Failed(unavailable.Outcome);
        var parent = ((EditParentOpen.Opened)opened).Parent;
        var retained = false;
        try
        {
            var result = CaptureRename(parent, name, token, ownsParent: true);
            retained = result is RenamePreparation.Ready;
            return result;
        }
        finally
        {
            if (!retained)
                parent.Handle.Dispose();
        }
    }

    internal static RenamePreparation CaptureRename(EditParent parent, string name, CancellationToken token,
        bool ownsParent = false)
    {
        EntryHandle? selected = null;
        var retained = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!WindowsPath.IsLeaf(name))
                return new RenamePreparation.Failed(new EntryEditOutcome.InvalidName(name));
            var child = parent.Handle.OpenChild(name, EntryAccess.Inspect);
            var sourcePath = Path.Join(parent.Path, name);
            if (child is EntryOpen.Failed failure)
                return new RenamePreparation.Failed(SourceFailure(sourcePath, failure.WindowsError));

            selected = ((EntryOpen.Opened)child).Entry;
            var error = selected.ReadIdentity(out var identity);
            if (error != 0)
                return new RenamePreparation.Failed(SourceFailure(sourcePath, error));

            var capture = new PreparedRename(new RenameSource(parent.Path, name, identity), parent.Handle, selected,
                ownsParent);
            retained = true;
            return new RenamePreparation.Ready(capture);
        }
        finally
        {
            if (!retained)
                selected?.Dispose();
        }
    }

    internal static EditParentOpen OpenParent(string requested, EntryAccess access = EntryAccess.Traverse)
    {
        if (NormalizeParent(requested) is not { } path)
            return new EditParentOpen.Failed(new EntryEditOutcome.InvalidParent(requested));
        var opened = EntryHandle.OpenParent(path, access);
        return opened is EntryOpen.Opened ready ? new EditParentOpen.Opened(new EditParent(path, ready.Entry))
            : new EditParentOpen.Failed(new EntryEditOutcome.Refused(path, ((EntryOpen.Failed)opened).WindowsError));
    }

    internal static EntryEditOutcome? CheckFolderDestination(EditParent source, EditParent destination)
    {
        if (source.Handle.ReadResolvedPath() is not { } from)
            return new EntryEditOutcome.UnresolvedPath(source.Path);
        if (destination.Handle.ReadResolvedPath() is not { } to)
            return new EntryEditOutcome.UnresolvedPath(destination.Path);

        return IsAtOrBelow(from.AsSpan().TrimEnd('\\'), to.AsSpan())
            ? new EntryEditOutcome.DestinationInsideSource(destination.Path) : null;
    }

    /// <param name="resolvedDestination">The destination's path from <see cref="EntryHandle.ReadResolvedPath"/>,
    /// read once for several checks.</param>
    internal static EntryEditOutcome? CheckFolderDestination(EditParent source, string destination, string resolvedDestination)
    {
        if (source.Handle.ReadResolvedPath() is not { } from)
            return new EntryEditOutcome.UnresolvedPath(source.Path);

        return IsAtOrBelow(from.AsSpan().TrimEnd('\\'), resolvedDestination.AsSpan())
            ? new EntryEditOutcome.DestinationInsideSource(destination) : null;
    }

    internal static bool IsAtOrBelow(ReadOnlySpan<char> folder, ReadOnlySpan<char> path) =>
        path.StartsWith(folder, StringComparison.Ordinal) && (path.Length == folder.Length || path[folder.Length] == '\\');

    internal static bool IsNameInUse(int error) => error is FileExists or AlreadyExists;

    private static EntryEditOutcome Outcome(string path, int error) => error switch
    {
        0 => new EntryEditOutcome.Applied(path),
        NotSameDevice => new EntryEditOutcome.DifferentVolume(path),
        _ when IsNameInUse(error) => new EntryEditOutcome.NameInUse(path),
        _ => new EntryEditOutcome.Refused(path, error),
    };

    private static EntryEditOutcome SourceFailure(string path, int error) => error == FileNotFound
        ? new EntryEditOutcome.SourceChanged(path) : new EntryEditOutcome.Refused(path, error);

    internal static string? NormalizeParent(string path)
    {
        try
        {
            return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static string? NormalizeName(string typed)
    {
        var name = typed.TrimEnd('.', ' ');
        return WindowsPath.IsLeaf(name) && !IsDeviceName(name) ? name : null;
    }

    private static bool IsDeviceName(string name)
    {
        var dot = name.IndexOf('.');
        var stem = dot < 0 ? name : name[..dot].TrimEnd(' ');
        return DeviceNames.Contains(stem);
    }

    internal readonly record struct RenameSource(string Directory, string Name, EntryIdentity Identity);
    internal readonly record struct EditParent(string Path, EntryHandle Handle);
    internal readonly record struct MoveTarget(EditParent Parent, EntryIdentity Identity, EntryIdentity SourceParent)
    {
        internal Func<EntryHandle, EntryEditOutcome?>? RemoveExisting { get; init; }
        /// <summary>The source folder's date for a destination folder that the transfer created; null for a folder that
        /// existed, which keeps its own date.</summary>
        internal DateTimeOffset? SourceModified { get; init; }
    }

    internal abstract record EditParentOpen
    {
        internal sealed record Opened(EditParent Parent) : EditParentOpen;
        internal sealed record Failed(EntryEditOutcome Outcome) : EditParentOpen;
    }

    /// <summary>Holds the selected entry and its parent across the name prompt.</summary>
    public sealed class PreparedRename : IAsyncDisposable
    {
        private readonly RenameSource _original;
        private readonly EntryHandle _parent;
        private readonly bool _ownsParent;
        private EntryHandle? _source;

        internal PreparedRename(RenameSource original, EntryHandle parent, EntryHandle source, bool ownsParent)
        {
            _original = original;
            _parent = parent;
            _source = source;
            _ownsParent = ownsParent;
        }

        /// <remarks>Keep the capture alive until this call completes. A successful rename consumes it.</remarks>
        public Task<EntryEditOutcome> ApplyAsync(string typed, CancellationToken cancellationToken = default) =>
            Task.Run(() => NormalizeName(typed) is { } name ? Apply(name, cancellationToken)
                : new EntryEditOutcome.InvalidName(typed), cancellationToken);

        internal EntryEditOutcome Apply(string name, CancellationToken token, MoveTarget? target = null)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_source is null, this);
            var sourcePath = Path.Join(_original.Directory, _original.Name);
            var opened = _parent.OpenChild(_original.Name, EntryAccess.Delete,
                new(Share: target?.RemoveExisting is null ? null : FileShare.Read));
            if (opened is EntryOpen.Failed failure)
                return SourceFailure(sourcePath, failure.WindowsError);

            using var entry = ((EntryOpen.Opened)opened).Entry;
            var error = entry.ReadIdentity(out var identity);
            if (error != 0)
                return SourceFailure(sourcePath, error);
            if (identity != _original.Identity)
                return new EntryEditOutcome.SourceChanged(sourcePath);

            if (target is { } destination)
                return Move(entry, destination, name, token);

            var path = Path.Join(_original.Directory, name);
            if (name != _original.Name)
                return Outcome(path, Commit(entry, _parent, name, token));

            Consume(token);
            return new EntryEditOutcome.Applied(path);
        }

        internal int ReadTransferEntry(out TransferEntry entry, out EntryTag tag)
        {
            return Captured.ReadTransferEntry(_original.Name, out entry, out tag);
        }

        internal EntryHandle Captured => _source ?? throw new ObjectDisposedException(nameof(PreparedRename));
        internal EntryIdentity Identity => _original.Identity;
        internal string Name => _original.Name;

        internal int ReadParentIdentity(out EntryIdentity identity) => _parent.ReadIdentity(out identity);

        internal EntryEditOutcome? CheckIdentity(FileIdentity expected)
        {
            var path = Path.Join(_original.Directory, _original.Name);
            if (Identity.FileId != expected.FileId)
                return new EntryEditOutcome.SourceChanged(path);
            if (_parent.ReadVolumeGuid() is not { } volume)
                return new EntryEditOutcome.UnresolvedPath(path);
            return volume != expected.Volume ? new EntryEditOutcome.SourceChanged(path) : null;
        }

        private EntryEditOutcome Move(EntryHandle entry, MoveTarget destination, string name, CancellationToken token)
        {
            var (directory, parent) = destination.Parent;
            var identity = destination.Identity;
            var path = Path.Join(directory, name);
            if (identity.Volume != _original.Identity.Volume)
                return new EntryEditOutcome.DifferentVolume(path);

            if (name == _original.Name && identity == destination.SourceParent)
            {
                Consume(token);
                return new EntryEditOutcome.Unchanged(path);
            }

            var failure = entry.ReadTag(out var tag);
            if (failure != 0)
                return SourceFailure(Path.Join(_original.Directory, _original.Name), failure);
            if (tag.IsDirectory && !tag.IsNameSurrogate)
            {
                if (identity == _original.Identity)
                    return new EntryEditOutcome.DestinationInsideSource(directory);
                var source = new EditParent(Path.Join(_original.Directory, _original.Name), entry);
                if (CheckFolderDestination(source, destination.Parent) is { } refused)
                    return refused;
            }

            if (destination.RemoveExisting is { } remove)
            {
                if (!FileTransfer.IsFileOrLink(tag))
                    return new EntryEditOutcome.SourceChanged(Path.Join(_original.Directory, _original.Name));
                token.ThrowIfCancellationRequested();
                if (remove(entry) is { } refused)
                    return refused;
                var error = Commit(entry, parent, name, CancellationToken.None);
                return error == 0 ? new EntryEditOutcome.Applied(path)
                    : new EntryEditOutcome.ReplacementIncomplete(path, Outcome(path, error));
            }
            return Outcome(path, Commit(entry, parent, name, token));
        }

        private int Commit(EntryHandle entry, EntryHandle parent, string name, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var error = entry.Rename(parent, name);
            if (error == 0)
                Consume(CancellationToken.None);
            return error;
        }

        private void Consume(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var source = Interlocked.Exchange(ref _source, null);
            ObjectDisposedException.ThrowIf(source is null, this);
            source.Dispose();
        }

        private void ReleaseSource() => Interlocked.Exchange(ref _source, null)?.Dispose();

        internal void Close()
        {
            ReleaseSource();
            if (_ownsParent)
                _parent.Dispose();
        }

        public ValueTask DisposeAsync() => new(Task.Run(Close));
    }
}
