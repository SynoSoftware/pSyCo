using static Syno.Files.EntryEdits;

namespace Syno.Files;

/// <summary>The source and destination folders of a synchronization comparison, held open and checked as a pair.</summary>
internal sealed class SynchronizationRoots : IDisposable
{
    private const EntryAccess DirectoryAccess = EntryAccess.List | EntryAccess.Traverse;

    private SynchronizationRoots(EditParent source, EntryIdentity sourceId, EditParent destination, EntryIdentity destinationId,
        IEnumerable<DeviceId> devices)
    {
        Source = source;
        SourceId = sourceId;
        Destination = destination;
        DestinationId = destinationId;
        Devices = devices;
    }

    internal EditParent Source { get; }
    internal EntryIdentity SourceId { get; }
    internal EditParent Destination { get; }
    internal EntryIdentity DestinationId { get; }

    /// <summary>The devices that a comparison of the roots holds in the transfer lane.</summary>
    internal IEnumerable<DeviceId> Devices { get; }

    /// <summary>What a comparison of the roots reads.</summary>
    internal UsedFiles Files
    {
        get
        {
            var files = new UsedFiles();
            foreach (var root in new[] { Source, Destination })
                files.Read(UsedFiles.PathOf(root.Handle, root.Path));
            return files;
        }
    }

    /// <summary>One root keeps local time and the other does not.</summary>
    internal bool AreHourApart { get; private init; }

    /// <summary>Both roots are on one disk that seeks, so two listings at once would only move its head.</summary>
    internal bool ShareSeekingDisk { get; private init; }

    /// <summary>Opens both roots, refusing the same folder, a folder inside the other, and a root whose volume is unknown.</summary>
    /// <returns>Null when <paramref name="roots"/> holds both roots.</returns>
    internal static EntryEditOutcome? Open(string source, string destination, out SynchronizationRoots? roots)
    {
        roots = null;
        var left = OpenParent(source, DirectoryAccess);
        if (left is EditParentOpen.Failed missingSource)
            return missingSource.Outcome;
        var from = ((EditParentOpen.Opened)left).Parent;
        var right = OpenParent(destination, DirectoryAccess);
        if (right is EditParentOpen.Failed missingDestination)
        {
            from.Handle.Dispose();
            return missingDestination.Outcome;
        }
        var to = ((EditParentOpen.Opened)right).Parent;

        var refusal = Check(from, to, out var fromId, out var toId, out var volumes);
        if (refusal is not null)
        {
            from.Handle.Dispose();
            to.Handle.Dispose();
            return refusal;
        }
        var (fromVolume, toVolume) = (volumes.From!, volumes.To!);
        roots = new SynchronizationRoots(from, fromId, to, toId, OperationVolume.HeldBy([fromVolume], toVolume))
        {
            AreHourApart = fromVolume.KeepsLocalTime != toVolume.KeepsLocalTime,
            ShareSeekingDisk = fromVolume.Storage is StorageClass.HardDisk or StorageClass.Unknown &&
                fromVolume.Devices.Intersect(toVolume.Devices).Any()
        };
        return null;
    }

    private static EntryEditOutcome? Check(EditParent from, EditParent to, out EntryIdentity fromId, out EntryIdentity toId,
        out (OperationVolume? From, OperationVolume? To) volumes)
    {
        volumes = default;
        toId = default;
        var error = from.Handle.ReadIdentity(out fromId);
        if (error != 0)
            return new EntryEditOutcome.Refused(from.Path, error);
        error = to.Handle.ReadIdentity(out toId);
        if (error != 0)
            return new EntryEditOutcome.Refused(to.Path, error);
        if (fromId == toId)
            return new EntryEditOutcome.DestinationInsideSource(to.Path);
        if ((CheckFolderDestination(from, to) ?? CheckFolderDestination(to, from)) is { } overlap)
            return overlap;

        var fromVolume = OperationVolume.Read(from.Handle);
        if (fromVolume is null)
            return new EntryEditOutcome.UnresolvedPath(from.Path);
        var toVolume = fromId.Volume == toId.Volume ? fromVolume : OperationVolume.Read(to.Handle);
        if (toVolume is null)
            return new EntryEditOutcome.UnresolvedPath(to.Path);
        volumes = (fromVolume, toVolume);
        return null;
    }

    public void Dispose()
    {
        Source.Handle.Dispose();
        Destination.Handle.Dispose();
    }
}
