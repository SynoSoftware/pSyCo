using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Syno.Files;

/// <summary>A handle that a process has to a file or folder, named by its NT path.</summary>
/// <param name="Value">The handle's value in that process.</param>
/// <param name="Access">The rights it was opened with, a Windows access mask.</param>
internal readonly record struct OpenFile(uint Process, ulong Value, uint Access, bool IsFolder, string Path);

/// <summary>A file that a process runs code from: its own program, or a library it loaded.</summary>
internal readonly record struct MappedFile(uint Process, bool IsProgram, string Path);

/// <summary>Finds the handles that running programs have to files, and closes one of them. Windows has no call that lists
/// the users of a folder's contents, so this reads the table of every handle.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class OpenFiles
{
    // The first size holds about 400,000 handles, the last about 6.7 million.
    private const uint FirstTable = 16 << 20;
    private const uint LastTable = 256 << 20;
    private const int MostModules = 16 * 1024;
    // A program can make its handles wait on purpose, and each thread left behind keeps memory and its copy of the handle.
    private const int MostStuck = 32;
    // Most names come at once, but a busy handle can wait for ever, and a server that is gone waits long.
    private static readonly TimeSpan NameWait = TimeSpan.FromMilliseconds(250);
    // The handles whose names did not come, with the thread that still waits for each. A later search leaves them out, so
    // repeated searches leave one thread behind for such a handle, not one each.
    private static readonly List<(HandleEntry Handle, Thread Reader)> Stuck = [];

    /// <summary>What a search found, and the processes that Windows did not let it look into.</summary>
    internal sealed class Found
    {
        internal List<OpenFile> Open { get; } = [];
        internal HashSet<uint> Refused { get; } = [];

        /// <summary>Whether a handle was left out because its name did not come in time.</summary>
        internal bool IsLate { get; set; }
    }

    /// <summary>Reads every handle to a file or folder whose NT path is wanted.</summary>
    /// <param name="shares">Also on network shares, whose names a server that is gone can keep waiting.</param>
    /// <param name="process">Reads this process alone.</param>
    /// <remarks>The names are read on a thread of their own. Windows offers no way to end a call that waits for a name, so
    /// after 250 ms that thread is left behind and a new one goes on after that handle.</remarks>
    internal static Found Find(Func<string, bool> wanted, bool shares, CancellationToken token, uint? process = null)
    {
        var handles = ReadFileHandles(process);
        var found = new Found();
        lock (Stuck)
        {
            Stuck.RemoveAll(static stuck => !stuck.Reader.IsAlive);
            if (Stuck.Count != 0)
                found.IsLate = handles.RemoveAll(static handle => Stuck.Exists(stuck => stuck.Handle.IsSameAs(handle))) != 0;
        }
        for (var first = 0; first < handles.Count;)
        {
            lock (Stuck)
            {
                if (Stuck.Count >= MostStuck)
                {
                    found.IsLate = true;
                    break;
                }
            }
            var reader = new Reader(handles, first, wanted, shares, found);
            if (reader.Run(token) is not { } waiting)
                break;
            lock (Stuck)
                Stuck.Add((handles[waiting], reader.Thread));
            found.IsLate = true;
            first = waiting + 1;
        }
        return found;
    }

    /// <summary>Whether the process still has this handle to this file; also true when Windows does not let us look.</summary>
    internal static bool IsStillOpen(uint process, HeldHandle handle, string path)
    {
        using var source = RunningProcess.Open(process, ProcessRights.DuplicateHandle, out var error);
        if (source is null)
            return error == AccessDenied;
        using var copy = Copy(source, handle.Value, SameAccess, out _);
        return copy is not null && Names(copy, handle, path) != false;
    }

    /// <summary>Closes a handle in the program that has it. The program keeps running and finds the handle closed when it
    /// next uses it.</summary>
    /// <returns>0 when the program has the handle no longer, also when it closed it itself; otherwise the Windows error. A
    /// handle that now names another file, or was opened with other rights, is left alone.</returns>
    internal static int Close(uint process, HeldHandle handle, string path)
    {
        using var source = RunningProcess.Open(process, ProcessRights.DuplicateHandle, out var error);
        if (source is null)
            return error == InvalidParameter ? 0 : error;
        using (var copy = Copy(source, handle.Value, SameAccess, out error))
        {
            if (copy is null)
                return error == InvalidHandle ? 0 : error;
            if (Names(copy, handle, path) is not { } same)
                return SharingViolation;
            if (!same)
                return 0;
        }
        using var closed = Copy(source, handle.Value, SameAccess | CloseSource, out error);
        return closed is null && error != InvalidHandle ? error : 0;
    }

    /// <returns>Whether the copied handle is still the one that was found; null when it is busy and cannot be asked.</returns>
    private static bool? Names(EntryHandle copy, HeldHandle handle, string path)
    {
        if (!copy.IsOnDisk(shares: true) || copy.ReadGrantedAccess() is { } access && access != handle.Access)
            return false;
        using var apart = Reopen(copy);
        if (apart is null && !copy.IsSignaled())
            return null;
        return string.Equals((apart ?? copy).ReadFinalPath(VolumePath.Nt, normalized: true), path, StringComparison.OrdinalIgnoreCase);
    }

    // Windows makes a question about a handle wait for the call that its program runs on it, which can take for ever, as
    // with a program that waits for a folder to change. A second open of the file has no such call.
    private static EntryHandle? Reopen(EntryHandle copy) => (copy.Reopen(EntryAccess.Inspect) as EntryOpen.Opened)?.Entry;

    /// <summary>The programs that run from a wanted file and the libraries loaded from one. A program shows for every
    /// process, a library only for those that this process may read.</summary>
    internal static List<MappedFile> FindMapped(Func<string, bool> wanted, CancellationToken token)
    {
        List<MappedFile> mapped = [];
        var text = new char[32 * 1024];
        foreach (var id in RunningProcess.ReadIds())
        {
            token.ThrowIfCancellationRequested();
            var image = RunningProcess.ReadImage(id);
            if (image is not null && wanted(image))
                mapped.Add(new(id, IsProgram: true, image));
            using var process = RunningProcess.Open(id, ProcessRights.Query | ProcessRights.ReadMemory, out _);
            if (process is null)
                continue;
            foreach (var module in ReadModules(process))
            {
                uint length;
                fixed (char* buffer = text)
                    length = K32GetMappedFileNameW(process, module, buffer, (uint)text.Length);
                if (length == 0 || length > text.Length)
                    continue;
                var path = new string(text, 0, (int)length);
                if (!string.Equals(path, image, StringComparison.OrdinalIgnoreCase) && wanted(path))
                    mapped.Add(new(id, IsProgram: false, path));
            }
        }
        return mapped;
    }

    private static nint[] ReadModules(SafeProcessHandle process)
    {
        const uint listModulesAll = 3;
        for (var room = 512; ; room = MostModules)
        {
            var modules = new nint[room];
            uint bytes;
            fixed (nint* buffer = modules)
            {
                if (K32EnumProcessModulesEx(process, buffer, (uint)(room * sizeof(nint)), &bytes, listModulesAll) == 0)
                    return [];
            }
            var count = (int)(bytes / (uint)sizeof(nint));
            if (count <= room || room == MostModules)
                return modules[..Math.Min(count, room)];
        }
    }

    /// <summary>The handles to files among all handles.</summary>
    private static List<HandleEntry> ReadFileHandles(uint? process)
    {
        const int systemExtendedHandleInformation = 64;
        const int infoLengthMismatch = unchecked((int)0xC0000004);
        // The number of the file object type differs between versions of Windows, so an open file of our own shows it.
        using var sample = File.OpenHandle(Environment.ProcessPath!, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        for (var bytes = FirstTable; ; bytes *= 2)
        {
            var buffer = (byte*)NativeMemory.Alloc(bytes);
            try
            {
                var status = RunningProcess.NtQuerySystemInformation(systemExtendedHandleInformation, buffer, bytes, null);
                if (status == infoLengthMismatch && bytes < LastTable)
                    continue;
                if (status < 0)
                    throw new Win32Exception((int)RtlNtStatusToDosError(status));
                // The count and a reserved value come before the entries.
                var header = 2 * (uint)sizeof(nuint);
                var count = Math.Min(*(nuint*)buffer, (bytes - header) / (uint)sizeof(HandleEntry));
                return Select(new ReadOnlySpan<HandleEntry>(buffer + header, (int)count), (nuint)sample.DangerousGetHandle(), process);
            }
            finally
            {
                NativeMemory.Free(buffer);
            }
        }
    }

    private static List<HandleEntry> Select(ReadOnlySpan<HandleEntry> table, nuint sample, uint? process)
    {
        var own = (nuint)Environment.ProcessId;
        List<HandleEntry> files = [];
        ushort? type = null;
        foreach (ref readonly var entry in table)
        {
            if (entry.Process == own && entry.Handle == sample)
                type = entry.ObjectType;
        }
        foreach (ref readonly var entry in table)
        {
            if (entry.ObjectType == type && (entry.Process != own || entry.Handle != sample) && (process is null || entry.Process == process))
                files.Add(entry);
        }
        return files;
    }

    private static EntryHandle? Copy(SafeProcessHandle process, ulong value, uint options, out int error)
    {
        nint copy;
        if (DuplicateHandle(process, (nint)value, GetCurrentProcess(), &copy, 0, 0, options) == 0)
        {
            error = Marshal.GetLastPInvokeError();
            return null;
        }
        error = 0;
        return EntryHandle.Adopt(new SafeFileHandle(copy, ownsHandle: true));
    }

    /// <summary>Reads the names of the handles from one place in the table on, until it is done or one does not come.</summary>
    private sealed class Reader
    {
        private readonly List<HandleEntry> _handles;
        private readonly Func<string, bool> _wanted;
        private readonly bool _shares;
        private readonly Found _found;
        private readonly Lock _gate = new();
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _next;
        private bool _leftBehind;

        internal Reader(List<HandleEntry> handles, int first, Func<string, bool> wanted, bool shares, Found found)
        {
            (_handles, _next, _wanted, _shares, _found) = (handles, first, wanted, shares, found);
            Thread = new Thread(Read) { IsBackground = true, Name = "File handles" };
        }

        internal Thread Thread { get; }

        /// <returns>The place of the handle whose name did not come in time; null when every name was read.</returns>
        internal int? Run(CancellationToken token)
        {
            Thread.Start();
            var seen = Volatile.Read(ref _next);
            try
            {
                while (!_ended.Task.Wait(NameWait, token))
                {
                    var current = Volatile.Read(ref _next);
                    if (current == seen && LeaveBehind(current))
                        return current;
                    seen = Volatile.Read(ref _next);
                }
                return null;
            }
            catch (OperationCanceledException)
            {
                LeaveBehind(null);
                throw;
            }
        }

        /// <param name="waiting">The handle whose name the thread must still wait for; null leaves the thread behind anywhere.</param>
        private bool LeaveBehind(int? waiting)
        {
            lock (_gate)
            {
                if (waiting is { } expected && (expected != _next || expected == _handles.Count))
                    return false;
                return _leftBehind = true;
            }
        }

        private void Read()
        {
            Dictionary<nuint, SafeProcessHandle?> processes = [];
            try
            {
                for (var index = _next; index < _handles.Count; index++)
                {
                    var entry = _handles[index];
                    if (!processes.TryGetValue(entry.Process, out var process))
                        processes.Add(entry.Process, process = RunningProcess.Open((uint)entry.Process, ProcessRights.DuplicateHandle, out _));
                    var file = process is null ? null : Read(process, entry);
                    lock (_gate)
                    {
                        if (_leftBehind)
                            return;
                        if (process is null)
                            _found.Refused.Add((uint)entry.Process);
                        else if (file is { } open)
                            _found.Open.Add(open);
                        Volatile.Write(ref _next, index + 1);
                    }
                }
                _ended.TrySetResult();
            }
            catch (Exception error)
            {
                _ended.TrySetException(error);
            }
            finally
            {
                foreach (var process in processes.Values)
                    process?.Dispose();
            }
        }

        private OpenFile? Read(SafeProcessHandle process, HandleEntry entry)
        {
            using var copy = Copy(process, entry.Handle, SameAccess, out _);
            if (copy is null || !copy.IsOnDisk(_shares))
                return null;
            // A second open costs more than the question, so only a busy handle gets one.
            using var apart = copy.IsSignaled() ? null : Reopen(copy);
            var file = apart ?? copy;
            return file.ReadFinalPath(VolumePath.Nt, normalized: true) is { } path && _wanted(path)
                ? new((uint)entry.Process, entry.Handle, entry.Access, file.IsFolder(), path) : null;
        }
    }

    private const uint CloseSource = 1;
    private const uint SameAccess = 2;
    private const int AccessDenied = 5;
    private const int InvalidHandle = 6;
    private const int SharingViolation = 32;
    private const int InvalidParameter = 87;

    /// <summary>SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX: one handle of one process.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct HandleEntry
    {
        internal nint Object;
        internal nuint Process;
        internal nuint Handle;
        internal uint Access;
        internal ushort CreatorBackTraceIndex;
        internal ushort ObjectType;
        internal uint Attributes;
        internal uint Reserved;

        internal readonly bool IsSameAs(HandleEntry other) => (Process, Handle) == (other.Process, other.Handle);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int DuplicateHandle(SafeProcessHandle hSourceProcessHandle, nint hSourceHandle, nint hTargetProcessHandle,
        nint* lpTargetHandle, uint dwDesiredAccess, int bInheritHandle, uint dwOptions);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    private static partial int K32EnumProcessModulesEx(SafeProcessHandle hProcess, nint* lphModule, uint cb, uint* lpcbNeeded,
        uint dwFilterFlag);

    [LibraryImport("kernel32.dll")]
    private static partial uint K32GetMappedFileNameW(SafeProcessHandle hProcess, nint lpv, char* lpFilename, uint nSize);

    [LibraryImport("ntdll.dll")]
    private static partial uint RtlNtStatusToDosError(int Status);
}
