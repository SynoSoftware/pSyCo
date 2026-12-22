using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Syno.Files;

[Flags]
internal enum ProcessRights : uint
{
    Terminate = 0x0001,
    ReadMemory = 0x0010,
    DuplicateHandle = 0x0040,
    Query = 0x0400,
    QueryLimited = 0x1000,
    Synchronize = 0x00100000
}

/// <summary>A process by its id and the NT path of its program, because Windows gives the id of a process that ended to a
/// new one.</summary>
public readonly record struct ProgramProcess(uint Id, string Image);

/// <summary>The running processes and the program each one runs.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class RunningProcess
{
    /// <summary>The process that Windows itself runs in.</summary>
    internal const uint WindowsId = 4;
    private const int AccessDenied = 5;
    private const int InvalidParameter = 87;
    // The longest NT path, in UTF-16 units, that a UNICODE_STRING can hold.
    private const int PathUnits = 32 * 1024 - 1;

    internal static uint[] ReadIds()
    {
        for (var room = 4096; ; room *= 2)
        {
            var ids = new uint[room];
            uint bytes;
            fixed (uint* buffer = ids)
            {
                if (K32EnumProcesses(buffer, (uint)(room * sizeof(uint)), &bytes) == 0)
                    throw new Win32Exception();
            }
            // A full buffer can mean that more did not fit.
            if (bytes / sizeof(uint) < room)
                return ids[..(int)(bytes / sizeof(uint))];
        }
    }

    /// <returns>The NT path of the program that the process runs, also of one that this process may not open; null for a
    /// process that ended and for one without a program, such as System.</returns>
    internal static string? ReadImage(uint id)
    {
        const int systemProcessIdInformation = 88;
        var path = new char[PathUnits];
        fixed (char* buffer = path)
        {
            var image = new SYSTEM_PROCESS_ID_INFORMATION
            {
                ProcessId = id,
                MaximumLength = PathUnits * sizeof(char),
                Buffer = buffer
            };
            var status = NtQuerySystemInformation(systemProcessIdInformation, &image, (uint)sizeof(SYSTEM_PROCESS_ID_INFORMATION), null);
            return status >= 0 && image.Length != 0 ? new string(path, 0, image.Length / sizeof(char)) : null;
        }
    }

    internal static SafeProcessHandle? Open(uint id, ProcessRights rights, out int error)
    {
        var handle = OpenProcess((uint)rights, 0, id);
        error = handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        if (error == 0)
            return handle;
        handle.Dispose();
        return null;
    }

    internal static bool IsRunning(ProgramProcess program) =>
        string.Equals(ReadImage(program.Id), program.Image, StringComparison.OrdinalIgnoreCase);

    /// <returns>Whether Windows stops when the process ends; null when Windows does not say.</returns>
    internal static bool? IsCritical(uint id)
    {
        using var process = Open(id, ProcessRights.QueryLimited, out _);
        int critical;
        return process is not null && IsProcessCritical(process, &critical) != 0 ? critical != 0 : null;
    }

    /// <summary>Whether this process may close the program's files and end it.</summary>
    internal static bool MayChange(uint id)
    {
        using var process = Open(id, ProcessRights.DuplicateHandle | ProcessRights.Terminate, out _);
        return process is not null;
    }

    /// <summary>Lets an administrator's process open the programs of Windows' own accounts too. Without administrator rights
    /// it changes nothing.</summary>
    internal static void EnableDebugPrivilege()
    {
        const uint adjustPrivileges = 0x20;
        const uint privilegeEnabled = 2;
        if (OpenProcessToken(GetCurrentProcess(), adjustPrivileges, out var token) == 0)
        {
            token.Dispose();
            return;
        }
        using (token)
        {
            var privileges = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Attributes = privilegeEnabled };
            if (LookupPrivilegeValueW(null, "SeDebugPrivilege", &privileges.Luid) != 0)
                _ = AdjustTokenPrivileges(token, 0, &privileges, 0, null, null);
        }
    }

    /// <summary>Ends the program at once and waits until it has. It gets no chance to save.</summary>
    /// <returns>0 when it has ended, also when it had before; otherwise the Windows error.</returns>
    internal static int End(ProgramProcess program, TimeSpan wait)
    {
        const int waitTimeout = 258;
        // The held handle keeps Windows from giving the id to another process after the check.
        using var process = Open(program.Id, ProcessRights.Terminate | ProcessRights.Synchronize, out var error);
        if (process is null)
            return error == InvalidParameter || !IsRunning(program) ? 0 : error;
        if (!IsRunning(program))
            return 0;
        // Windows itself would stop with a critical process, so one that Windows says nothing about is left alone too.
        if (IsCritical(program.Id) != false)
            return AccessDenied;
        // Windows starts its shell again only after an exit code that says it failed.
        if (TerminateProcess(process, uint.MaxValue) == 0)
            return IsRunning(program) ? Marshal.GetLastPInvokeError() : 0;
        return WaitForSingleObject(process, (uint)wait.TotalMilliseconds) == 0 ? 0 : waitTimeout;
    }

    /// <summary>What a person calls the program: the description it carries, or else its file name; and its path.</summary>
    internal static (string Name, string? Path) Describe(string image)
    {
        var name = Path.GetFileNameWithoutExtension(image);
        try
        {
            string? path;
            using (var file = EntryHandle.Adopt(File.OpenHandle(@"\\?\GLOBALROOT" + image, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete)))
                path = file.ReadFinalPath(VolumePath.Dos, normalized: true) is { } final ? WindowsPath.Shorten(final) : null;
            if (path is null)
                return (name, null);
            var description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
            return (string.IsNullOrEmpty(description) ? name : description, path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (name, null);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_PROCESS_ID_INFORMATION
    {
        internal nuint ProcessId;
        // UNICODE_STRING ImageName.
        internal ushort Length;
        internal ushort MaximumLength;
        internal char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TOKEN_PRIVILEGES
    {
        internal uint PrivilegeCount;
        internal long Luid;
        internal uint Attributes;
    }

    [LibraryImport("ntdll.dll")]
    internal static partial int NtQuerySystemInformation(int SystemInformationClass, void* SystemInformation,
        uint SystemInformationLength, uint* ReturnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int K32EnumProcesses(uint* lpidProcess, uint cb, uint* lpcbNeeded);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint dwDesiredAccess, int bInheritHandle, uint dwProcessId);

    [LibraryImport("kernel32.dll")]
    private static partial int IsProcessCritical(SafeProcessHandle hProcess, int* Critical);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int TerminateProcess(SafeProcessHandle hProcess, uint uExitCode);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("advapi32.dll")]
    private static partial int OpenProcessToken(nint ProcessHandle, uint DesiredAccess, out SafeAccessTokenHandle TokenHandle);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int LookupPrivilegeValueW(string? lpSystemName, string lpName, long* lpLuid);

    [LibraryImport("advapi32.dll")]
    private static partial int AdjustTokenPrivileges(SafeAccessTokenHandle TokenHandle, int DisableAllPrivileges,
        TOKEN_PRIVILEGES* NewState, uint BufferLength, TOKEN_PRIVILEGES* PreviousState, uint* ReturnLength);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);
}
