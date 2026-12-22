using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.Versioning;
using Syno.Index;

namespace Syno.Files;

/// <summary>Finds the programs that keep files and folders in use.</summary>
[SupportedOSPlatform("windows")]
internal sealed class HolderSearch(IndexClient? index = null)
{
    private const string NetworkShares = @"\Device\Mup\";
    // FILE_WRITE_DATA and FILE_APPEND_DATA.
    private const uint Writes = 0x6;
    // The rights that Windows opens a program's current folder with, and nothing else does.
    private const uint CurrentFolder = 0x00100020;
    // Each question takes about 40 ms.
    private const int MostAsked = 32;
    private static readonly TimeSpan ServiceWait = TimeSpan.FromSeconds(8);

    /// <summary>Finds the programs that use the items or what lies below them, in one search for all of them.</summary>
    internal Task<HolderReport> FindAsync(IReadOnlyList<string> items, CancellationToken cancellationToken = default) =>
        Task.Run(() => SearchAsync(items, cancellationToken), cancellationToken);

    private async Task<HolderReport> SearchAsync(IReadOnlyList<string> items, CancellationToken token)
    {
        using var asked = AskedItems.Open(items, token);
        if (asked.IsEmpty)
            return new([], 0, asked.HasUnread, null);

        var uses = new Dictionary<uint, Dictionary<string, Hold>>();
        var onShare = asked.DevicePaths.Any(static path => path.StartsWith(NetworkShares, StringComparison.OrdinalIgnoreCase));
        IndexFailureKind? failure = null;
        int unseen;
        bool late;
        // The service sees every program and one search costs enough, so this process looks itself only when the service
        // cannot answer. The service leaves network shares out.
        var answer = index is null || onShare ? null
            : await index.ReadHoldersAsync(asked.Shorten(IndexClient.HolderPathLimit), ServiceWait, token).ConfigureAwait(false);
        if (answer is IndexOutcome<IndexedHolders>.Available { Value: var found })
        {
            foreach (var use in found.Uses)
                Add(use);
            (unseen, late) = ((int)found.Protected, found.IsLate);
        }
        else
        {
            failure = answer is IndexOutcome<IndexedHolders>.Failed { Failure: var refused } ? refused.Kind
                : onShare ? null : IndexFailureKind.Unavailable;
            (unseen, late) = SearchHere(asked, onShare, Add, token);
        }
        if ((unseen != 0 || late) && AskEach(asked, uses, token))
            (unseen, late) = (0, false);
        return new(Describe(uses), unseen, late || asked.HasUnread, failure);

        void Add(IndexedUse use)
        {
            foreach (var open in use.Open)
                AddHold(uses, asked, open.Process, use.Path, use.IsFolder, UseOf(use.IsFolder, open.Access),
                    !use.IsFolder && (open.Access & Writes) != 0, new HeldHandle(open.Handle, open.Access));
            foreach (var process in use.Running)
                AddHold(uses, asked, process, use.Path, use.IsFolder, HoldUse.Runs, mayWrite: false);
            foreach (var process in use.Loaded)
                AddHold(uses, asked, process, use.Path, use.IsFolder, HoldUse.Loaded, mayWrite: false);
        }
    }

    private static HoldUse UseOf(bool isFolder, uint access) =>
        isFolder && access == CurrentFolder ? HoldUse.CurrentFolder : HoldUse.Open;

    private static (int Unseen, bool IsLate) SearchHere(AskedItems asked, bool shares, Action<IndexedUse> add, CancellationToken token)
    {
        bool Wanted(string path) => asked.Above(path) is not null;
        var (unseen, late) = (0, false);
        try
        {
            var found = OpenFiles.Find(Wanted, shares, token);
            foreach (var open in found.Open)
                add(new(open.Path, open.IsFolder, [new(open.Process, open.Value, open.Access)], [], []));
            (unseen, late) = (found.Refused.Count, found.IsLate);
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            // What the other question finds is still worth showing.
            late = true;
        }
        try
        {
            foreach (var mapped in OpenFiles.FindMapped(Wanted, token))
                add(new(mapped.Path, false, [], mapped.IsProgram ? [mapped.Process] : [], mapped.IsProgram ? [] : [mapped.Process]));
        }
        catch (Win32Exception)
        {
            late = true;
        }
        return (unseen, late);
    }

    /// <summary>Asks Windows about each item itself, which covers every program but nothing that a folder holds.</summary>
    /// <returns>Whether that answered for everything that was asked.</returns>
    private static bool AskEach(AskedItems asked, Dictionary<uint, Dictionary<string, Hold>> uses, CancellationToken token)
    {
        var answered = asked.DevicePaths.Count <= MostAsked;
        foreach (var path in asked.DevicePaths.Take(MostAsked))
        {
            token.ThrowIfCancellationRequested();
            using var entry = asked.OpenItem(path);
            if (entry?.ReadUsers() is not { } users)
            {
                answered = false;
                continue;
            }
            var isFolder = entry.IsFolder();
            answered &= !isFolder;
            foreach (var process in users)
            {
                // The question itself has the item open in this process.
                if (process == Environment.ProcessId || uses.GetValueOrDefault(process)?.ContainsKey(path) == true)
                    continue;
                AddHold(uses, asked, process, path, isFolder,
                    process == RunningProcess.WindowsId && IsDiskImage(path) ? HoldUse.Mounted : HoldUse.Open, mayWrite: true);
            }
        }
        return answered;
    }

    private static bool IsDiskImage(string path) =>
        Path.GetExtension(path).ToUpperInvariant() is ".VHDX" or ".VHD" or ".ISO";

    private static void AddHold(Dictionary<uint, Dictionary<string, Hold>> uses, AskedItems asked, uint process, string devicePath,
        bool isFolder, HoldUse use, bool mayWrite, HeldHandle? handle = null)
    {
        // The panels watch the folders they show, and that keeps no folder in place.
        if (isFolder && process == Environment.ProcessId || asked.Above(devicePath) is not { } above)
            return;
        if (process == RunningProcess.WindowsId && IsDiskImage(devicePath))
            use = HoldUse.Mounted;
        if (!uses.TryGetValue(process, out var holds))
            uses.Add(process, holds = new(StringComparer.OrdinalIgnoreCase));
        ImmutableArray<HeldHandle> handles = handle is { } value ? [value] : [];
        holds[devicePath] = holds.TryGetValue(devicePath, out var known)
            ? known with
            {
                Use = known.Use > use ? known.Use : use,
                MayWrite = known.MayWrite || mayWrite,
                File = known.File with { Handles = known.File.Handles.AddRange(handles) }
            }
            : new(above.Item, above.Path, isFolder, use, mayWrite, new(devicePath, handles));
    }

    private static ImmutableArray<Holder> Describe(Dictionary<uint, Dictionary<string, Hold>> uses)
    {
        if (uses.Count == 0)
            return [];
        var services = RunningServices.Read().ToLookup(static service => service.Process);
        var windows = ProgramWindows.ReadPrograms();
        var shell = ProgramWindows.ReadShell();
        return
        [
            .. uses.Select(use => DescribeProgram(use.Key, [.. use.Value.Values.OrderBy(static hold => hold.Path, StringComparer.CurrentCultureIgnoreCase)],
                    [.. services[use.Key]]))
                .OfType<Holder>().OrderBy(static holder => holder.Name, StringComparer.CurrentCultureIgnoreCase)
        ];

        // A program that has ended since has no image, and holds nothing any more.
        Holder? DescribeProgram(uint id, ImmutableArray<Hold> holds, RunningService[] running)
        {
            if (id == RunningProcess.WindowsId)
                return new(new(id, string.Empty), "Windows", null, HolderKind.Windows, holds);
            if (RunningProcess.ReadImage(id) is not { } image)
                return null;
            var (name, path) = RunningProcess.Describe(image);
            if (running.Length != 0)
                name = string.Join(", ", running.Select(static service => service.DisplayName));
            var kind = id == Environment.ProcessId ? HolderKind.Own
                : RunningProcess.IsCritical(id) == true || running.Any(static service => !service.AcceptsStop) ? HolderKind.Windows
                : running.Length != 0 ? HolderKind.Service
                : id == shell ? HolderKind.Shell : HolderKind.App;
            return new(new(id, image), name, path, kind, holds)
            {
                HasWindow = windows.Contains(id),
                Services = [.. running.Select(static service => service.Name)],
                NeedsAdministrator = kind switch
                {
                    HolderKind.Service => !running.All(static service => RunningServices.MayStop(service.Name)),
                    HolderKind.App or HolderKind.Shell => !RunningProcess.MayChange(id),
                    _ => false
                }
            };
        }
    }

    /// <summary>The items by their NT paths, which is how Windows names what programs have open.</summary>
    private sealed class AskedItems : IDisposable
    {
        private readonly record struct Asked(int Item, string Path, EntryHandle Parent);

        private readonly Dictionary<string, Asked> _byDevicePath = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (EntryHandle Entry, string DevicePath)?> _parents = new(StringComparer.OrdinalIgnoreCase);

        internal IReadOnlyCollection<string> DevicePaths => _byDevicePath.Keys;
        internal bool IsEmpty => _byDevicePath.Count == 0;

        /// <summary>Whether a folder that holds items could not be opened, so nothing is known about them.</summary>
        internal bool HasUnread { get; private set; }

        /// <summary>Opens each folder that holds items once, and no item.</summary>
        internal static AskedItems Open(IReadOnlyList<string> items, CancellationToken token)
        {
            var asked = new AskedItems();
            try
            {
                for (var item = 0; item < items.Count; item++)
                {
                    token.ThrowIfCancellationRequested();
                    var path = Path.TrimEndingDirectorySeparator(items[item]);
                    if (Path.GetDirectoryName(path) is { } folder && asked.OpenParent(folder) is { } parent)
                        asked._byDevicePath.TryAdd($@"{parent.DevicePath}\{Path.GetFileName(path)}", new(item, path, parent.Entry));
                }
                return asked;
            }
            catch
            {
                asked.Dispose();
                throw;
            }
        }

        private (EntryHandle Entry, string DevicePath)? OpenParent(string folder)
        {
            const int fileNotFound = 2;
            const int pathNotFound = 3;
            if (_parents.TryGetValue(folder, out var known))
                return known;
            (EntryHandle, string)? parent = null;
            switch (EntryHandle.OpenParent(folder))
            {
                case EntryOpen.Opened { Entry: var entry } when entry.ReadFinalPath(VolumePath.Nt, normalized: true) is { } device:
                    parent = (entry, device.TrimEnd('\\'));
                    break;
                case EntryOpen.Opened { Entry: var entry }:
                    entry.Dispose();
                    HasUnread = true;
                    break;
                case EntryOpen.Failed { WindowsError: not (fileNotFound or pathNotFound) }:
                    HasUnread = true;
                    break;
            }
            _parents.Add(folder, parent);
            return parent;
        }

        internal EntryHandle? OpenItem(string devicePath) => _byDevicePath.TryGetValue(devicePath, out var asked) &&
            asked.Parent.OpenChild(Path.GetFileName(asked.Path), EntryAccess.Inspect) is EntryOpen.Opened opened ? opened.Entry : null;

        /// <returns>The closest item at or above the NT path, and the path as a person writes it; null when there is none.</returns>
        internal (int Item, string Path)? Above(string devicePath)
        {
            var items = _byDevicePath.GetAlternateLookup<ReadOnlySpan<char>>();
            for (var length = devicePath.Length; length > 0; length = devicePath.LastIndexOf('\\', length - 1))
            {
                if (items.TryGetValue(devicePath.AsSpan(0, length), out var asked))
                    return (asked.Item, asked.Path + devicePath[length..]);
            }
            return null;
        }

        /// <summary>The items' NT paths, or the folders above them when they are longer than <paramref name="limit"/>
        /// together. The service then also names other files, which <see cref="Above"/> leaves out.</summary>
        internal IReadOnlyList<string> Shorten(int limit)
        {
            IReadOnlyCollection<string> paths = _byDevicePath.Keys;
            while (paths.Sum(static path => path.Length) > limit)
                paths = paths.Select(static path => IsVolume(path) ? path : path[..path.LastIndexOf('\\')])
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return [.. paths];

            // \Device\HarddiskVolume3 has two backslashes.
            static bool IsVolume(string path) => path.AsSpan().Count('\\') <= 2;
        }

        public void Dispose()
        {
            foreach (var parent in _parents.Values)
                parent?.Entry.Dispose();
        }
    }
}
