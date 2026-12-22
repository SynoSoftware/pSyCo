using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Syno.Files;

/// <summary>A Windows service that runs, with the process it runs in. Several services can share one process.</summary>
internal readonly record struct RunningService(uint Process, string Name, string DisplayName, bool AcceptsStop);

/// <summary>The running Windows services, and stopping one.</summary>
[SupportedOSPlatform("windows")]
internal static partial class RunningServices
{
    private const uint StopRight = 0x20;
    private const uint QueryStatus = 0x4;
    private const uint Stopped = 1;
    private const int ServiceNotActive = 1062;
    private const int RequestTimeout = 1053;
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

    /// <returns>The services; none when Windows does not list them.</returns>
    internal static unsafe List<RunningService> Read()
    {
        const uint connect = 0x1;
        const uint enumerate = 0x4;
        const uint win32Services = 0x30;
        const uint active = 1;
        const uint acceptsStop = 1;
        const int moreData = 234;
        // The most that Windows takes in one call; a longer list comes in parts.
        const uint bytes = 256 * 1024;
        List<RunningService> services = [];
        using var manager = OpenSCManagerW(null, null, connect | enumerate);
        if (manager.IsInvalid)
            return services;
        var buffer = (ENUM_SERVICE_STATUS_PROCESSW*)NativeMemory.Alloc(bytes);
        try
        {
            uint needed, returned, resume = 0;
            bool more;
            do
            {
                var listed = EnumServicesStatusExW(manager, 0, win32Services, active, buffer, bytes, &needed, &returned, &resume, null) != 0;
                more = !listed && Marshal.GetLastPInvokeError() == moreData && returned != 0;
                if (!listed && !more)
                    break;
                foreach (ref readonly var service in new ReadOnlySpan<ENUM_SERVICE_STATUS_PROCESSW>(buffer, (int)returned))
                    services.Add(new(service.Status.dwProcessId, new string(service.lpServiceName), new string(service.lpDisplayName),
                        (service.Status.dwControlsAccepted & acceptsStop) != 0));
            } while (more);
            return services;
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    /// <summary>Whether this process may stop the service.</summary>
    internal static bool MayStop(string name)
    {
        using var service = Open(name, StopRight, out _);
        return service is not null;
    }

    /// <summary>Stops the service and waits until it has.</summary>
    /// <returns>0 when it has stopped, also when it had before; otherwise the Windows error.</returns>
    internal static async Task<int> StopAsync(string name, TimeSpan wait, CancellationToken token)
    {
        using var service = Open(name, StopRight | QueryStatus, out var error);
        if (service is null)
            return error;
        if (RequestStop(service) is var refused and not 0)
            return refused == ServiceNotActive ? 0 : refused;
        // Windows signals the end of a service only to a thread that waits in an alertable state, so this asks instead.
        for (var started = Environment.TickCount64; Environment.TickCount64 - started < wait.TotalMilliseconds;)
        {
            if (IsStopped(service))
                return 0;
            await Task.Delay(Poll, token).ConfigureAwait(false);
        }
        return RequestTimeout;
    }

    private static unsafe int RequestStop(ServiceHandle service)
    {
        const uint controlStop = 1;
        SERVICE_STATUS status;
        return ControlService(service, controlStop, &status) != 0 ? 0 : Marshal.GetLastPInvokeError();
    }

    private static unsafe bool IsStopped(ServiceHandle service)
    {
        SERVICE_STATUS status;
        return QueryServiceStatus(service, &status) != 0 && status.dwCurrentState == Stopped;
    }

    private static ServiceHandle? Open(string name, uint rights, out int error)
    {
        using var manager = OpenSCManagerW(null, null, 1);
        error = manager.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        if (error != 0)
            return null;
        var service = OpenServiceW(manager, name, rights);
        error = service.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        if (error == 0)
            return service;
        service.Dispose();
        return null;
    }

    private sealed partial class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle) != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        internal uint dwServiceType;
        internal uint dwCurrentState;
        internal uint dwControlsAccepted;
        internal uint dwWin32ExitCode;
        internal uint dwServiceSpecificExitCode;
        internal uint dwCheckPoint;
        internal uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        internal uint dwServiceType;
        internal uint dwCurrentState;
        internal uint dwControlsAccepted;
        internal uint dwWin32ExitCode;
        internal uint dwServiceSpecificExitCode;
        internal uint dwCheckPoint;
        internal uint dwWaitHint;
        internal uint dwProcessId;
        internal uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ENUM_SERVICE_STATUS_PROCESSW
    {
        internal char* lpServiceName;
        internal char* lpDisplayName;
        internal SERVICE_STATUS_PROCESS Status;
    }

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial ServiceHandle OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial ServiceHandle OpenServiceW(ServiceHandle hSCManager, string lpServiceName, uint dwDesiredAccess);

    [LibraryImport("advapi32.dll")]
    private static partial int CloseServiceHandle(nint hSCObject);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int EnumServicesStatusExW(ServiceHandle hSCManager, int InfoLevel, uint dwServiceType, uint dwServiceState,
        void* lpServices, uint cbBufSize, uint* pcbBytesNeeded, uint* lpServicesReturned, uint* lpResumeHandle, char* pszGroupName);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static unsafe partial int ControlService(ServiceHandle hService, uint dwControl, SERVICE_STATUS* lpServiceStatus);

    [LibraryImport("advapi32.dll")]
    private static unsafe partial int QueryServiceStatus(ServiceHandle hService, SERVICE_STATUS* lpServiceStatus);
}
