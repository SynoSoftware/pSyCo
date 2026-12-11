using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Syno.Index;

/// <summary>What the Service Control Manager says about the gozler service, as gozler tells the states apart for its fixes.</summary>
public enum IndexServiceState
{
    NotInstalled,
    Stopped,
    Disabled,

    /// <summary>Starting, stopping or paused, so its pipe may open soon.</summary>
    Changing,
    Running
}

/// <summary>The installed gozler service, which serves the index pipe.</summary>
public static class IndexService
{
    public const string Name = "gozler";

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryConfig = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorInsufficientBuffer = 122;
    private const uint ServiceStopped = 1;
    private const uint ServiceRunning = 4;
    private const uint ServiceDisabled = 4;

    /// <summary>Asks the Service Control Manager, which needs no elevation. Call it off the UI thread.</summary>
    /// <exception cref="Win32Exception">Windows could not say, such as when access is denied.</exception>
    [SupportedOSPlatform("windows")]
    public static IndexServiceState ReadState()
    {
        var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager == 0)
            throw new Win32Exception();
        try
        {
            var service = OpenServiceW(manager, Name, ServiceQueryStatus | ServiceQueryConfig);
            if (service == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                return error == ErrorServiceDoesNotExist ? IndexServiceState.NotInstalled : throw new Win32Exception(error);
            }
            try
            {
                if (!QueryServiceStatus(service, out var status))
                    throw new Win32Exception();
                return status.CurrentState switch
                {
                    ServiceRunning => IndexServiceState.Running,
                    ServiceStopped => ReadStartType(service) == ServiceDisabled ? IndexServiceState.Disabled : IndexServiceState.Stopped,
                    _ => IndexServiceState.Changing
                };
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    [SupportedOSPlatform("windows")]
    private static uint ReadStartType(nint service)
    {
        if (QueryServiceConfigW(service, 0, 0, out var needed) || Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
            throw new Win32Exception();
        var buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!QueryServiceConfigW(service, buffer, needed, out _))
                throw new Win32Exception();
            // QUERY_SERVICE_CONFIGW starts with dwServiceType, then dwStartType.
            return (uint)Marshal.ReadInt32(buffer, sizeof(uint));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint OpenServiceW(nint scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(nint service, out ServiceStatus serviceStatus);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfigW(nint service, nint serviceConfig, uint bufferSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(nint handle);
}
