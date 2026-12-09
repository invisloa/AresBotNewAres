using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

namespace DriverScanTester.Services
{
    /// <summary>
    /// Minimal Service Control Manager wrapper for the installed SexyDriver kernel service.
    /// Attach starts (and, when necessary, restarts) the driver itself instead of telling
    /// the user to run "sc start SexyDriver" manually.
    /// </summary>
    internal static class SexyDriverServiceControl
    {
        internal const string ServiceName = "SexyDriver";

        internal enum DriverStopOutcome
        {
            Stopped,
            ServiceMissing,
            AccessDenied,
            StopTimedOut,
            Failed
        }

        private const uint SC_MANAGER_CONNECT = 0x0001;
        private const uint SERVICE_QUERY_STATUS = 0x0004;
        private const uint SERVICE_START = 0x0010;
        private const uint SERVICE_STOP = 0x0020;

        private const uint SERVICE_CONTROL_STOP = 0x00000001;

        private const uint SERVICE_STOPPED = 0x00000001;
        private const uint SERVICE_START_PENDING = 0x00000002;
        private const uint SERVICE_STOP_PENDING = 0x00000003;
        private const uint SERVICE_RUNNING = 0x00000004;

        private const int ERROR_ACCESS_DENIED = 5;
        private const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;
        private const int ERROR_SERVICE_NOT_ACTIVE = 1062;
        private const int ERROR_SERVICE_ALREADY_RUNNING = 1056;

        private const int PollIntervalMs = 100;

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
        }

        /// <summary>
        /// Starts the service and waits until it reports RUNNING. A service that is
        /// already running counts as success.
        /// </summary>
        internal static bool TryStart(TimeSpan timeout, out string? error)
        {
            error = null;
            if (!TryOpenService(SERVICE_START | SERVICE_QUERY_STATUS, out nint manager, out nint service, out _, out error))
                return false;

            try
            {
                if (!QueryServiceStatus(service, out SERVICE_STATUS status))
                {
                    error = FormatWin32Error("QueryServiceStatus", Marshal.GetLastWin32Error());
                    return false;
                }

                if (status.dwCurrentState == SERVICE_RUNNING)
                    return true;

                if (status.dwCurrentState == SERVICE_STOP_PENDING)
                {
                    if (!WaitForState(service, SERVICE_STOPPED, timeout, "stop", out error))
                        return false;
                    status.dwCurrentState = SERVICE_STOPPED;
                }

                if (status.dwCurrentState != SERVICE_START_PENDING &&
                    !StartService(service, 0, IntPtr.Zero))
                {
                    int startError = Marshal.GetLastWin32Error();
                    if (startError != ERROR_SERVICE_ALREADY_RUNNING)
                    {
                        error = FormatWin32Error("StartService", startError);
                        return false;
                    }
                }

                return WaitForState(service, SERVICE_RUNNING, timeout, "start", out error);
            }
            finally
            {
                CloseServiceHandle(service);
                CloseServiceHandle(manager);
            }
        }

        /// <summary>
        /// Stops the service and waits until it reports STOPPED. A service that is
        /// already stopped counts as success.
        /// </summary>
        internal static DriverStopOutcome TryStop(TimeSpan timeout, out string? error)
        {
            error = null;
            if (!TryOpenService(
                    SERVICE_STOP | SERVICE_QUERY_STATUS, out nint manager, out nint service, out int openError, out error))
            {
                if (openError == ERROR_SERVICE_DOES_NOT_EXIST)
                    return DriverStopOutcome.ServiceMissing;
                return openError == ERROR_ACCESS_DENIED
                    ? DriverStopOutcome.AccessDenied
                    : DriverStopOutcome.Failed;
            }

            try
            {
                if (!QueryServiceStatus(service, out SERVICE_STATUS status))
                {
                    error = FormatWin32Error("QueryServiceStatus", Marshal.GetLastWin32Error());
                    return DriverStopOutcome.Failed;
                }

                if (status.dwCurrentState == SERVICE_STOPPED)
                    return DriverStopOutcome.Stopped;

                if (status.dwCurrentState != SERVICE_STOP_PENDING &&
                    !ControlService(service, SERVICE_CONTROL_STOP, out _))
                {
                    int stopError = Marshal.GetLastWin32Error();
                    if (stopError != ERROR_SERVICE_NOT_ACTIVE)
                    {
                        error = FormatWin32Error("ControlService(STOP)", stopError);
                        return stopError == ERROR_ACCESS_DENIED
                            ? DriverStopOutcome.AccessDenied
                            : DriverStopOutcome.Failed;
                    }
                }

                return WaitForState(service, SERVICE_STOPPED, timeout, "stop", out error)
                    ? DriverStopOutcome.Stopped
                    : DriverStopOutcome.StopTimedOut;
            }
            finally
            {
                CloseServiceHandle(service);
                CloseServiceHandle(manager);
            }
        }

        private static bool TryOpenService(
            uint access, out nint manager, out nint service, out int openError, out string? error)
        {
            error = null;
            openError = 0;
            service = nint.Zero;
            manager = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (manager == nint.Zero)
            {
                openError = Marshal.GetLastWin32Error();
                error = FormatWin32Error("OpenSCManager", openError);
                return false;
            }

            service = OpenService(manager, ServiceName, access);
            if (service != nint.Zero)
                return true;

            openError = Marshal.GetLastWin32Error();
            error = openError == ERROR_SERVICE_DOES_NOT_EXIST
                ? $"The {ServiceName} driver service is not installed."
                : FormatWin32Error($"OpenService({ServiceName})", openError);
            CloseServiceHandle(manager);
            manager = nint.Zero;
            return false;
        }

        private static bool WaitForState(
            nint service, uint desiredState, TimeSpan timeout, string operation, out string? error)
        {
            error = null;
            int timeoutMs = Math.Max(0, (int)timeout.TotalMilliseconds);
            int waitedMs = 0;
            while (true)
            {
                if (!QueryServiceStatus(service, out SERVICE_STATUS status))
                {
                    error = FormatWin32Error("QueryServiceStatus", Marshal.GetLastWin32Error());
                    return false;
                }

                if (status.dwCurrentState == desiredState)
                    return true;

                if (waitedMs >= timeoutMs)
                {
                    error = $"SexyDriver did not {operation} within {timeoutMs / 1000.0:g} seconds " +
                            $"(state={DescribeState(status.dwCurrentState)}).";
                    return false;
                }

                Thread.Sleep(PollIntervalMs);
                waitedMs += PollIntervalMs;
            }
        }

        private static string DescribeState(uint state) => state switch
        {
            SERVICE_STOPPED => "STOPPED",
            SERVICE_START_PENDING => "START_PENDING",
            SERVICE_STOP_PENDING => "STOP_PENDING",
            SERVICE_RUNNING => "RUNNING",
            _ => $"0x{state:X}"
        };

        private static string FormatWin32Error(string operation, int error) =>
            $"{operation} failed ({error}): {new Win32Exception(error).Message}";

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern nint OpenSCManager(string? machineName, string? databaseName, uint access);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern nint OpenService(nint manager, string serviceName, uint access);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool StartService(nint service, uint argumentCount, IntPtr arguments);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ControlService(nint service, uint control, out SERVICE_STATUS status);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceStatus(nint service, out SERVICE_STATUS status);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseServiceHandle(nint handle);
    }
}
