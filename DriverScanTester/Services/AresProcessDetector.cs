using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    internal sealed record AresProcessIdentity(int Id, DateTime StartedAtUtc, int SessionId);
    internal sealed record AresLaunchRequest(
        int LauncherPid, DateTime RequestedAtUtc, DateTime? LauncherStartedAtUtc = null);

    internal sealed class AresProcessDetector
    {
        private const string ProcessName = "Ares";

        private readonly Func<int[]> _enumerate;
        private readonly Func<int, (bool HasExited, string Name, DateTime StartedAtUtc, int SessionId)> _read;
        private readonly Func<int, int> _readParentPid;

        internal static AresProcessDetector Instance { get; } = new(Enumerate, Read);
        internal static int CurrentSessionId { get; } = GetCurrentSessionId();

        internal AresProcessDetector(
            Func<int[]> enumerate,
            Func<int, (bool HasExited, string Name, DateTime StartedAtUtc, int SessionId)> read,
            Func<int, int>? readParentPid = null)
        {
            _enumerate = enumerate;
            _read = read;
            _readParentPid = readParentPid ?? ReadParentPid;
        }

        // A successful check with no identity confirms absence. A failed check is unknown.
        internal bool TryGetClient(int pid, out AresProcessIdentity? client, out string reason)
        {
            client = null;
            reason = string.Empty;
            try
            {
                var (exited, name, startedAtUtc, sessionId) = _read(pid);
                if (!exited && string.Equals(name, ProcessName, StringComparison.OrdinalIgnoreCase))
                    client = new AresProcessIdentity(pid, startedAtUtc, sessionId);
                return true;
            }
            catch (Exception ex)
            {
                reason = $"Could not verify Ares PID={pid}: {ex.Message}";
                return false;
            }
        }

        internal bool TryCapture(
            out List<AresProcessIdentity> clients, out string reason, Action<int>? onInactive = null)
        {
            clients = new List<AresProcessIdentity>();
            reason = string.Empty;
            int[] pids;
            try
            {
                pids = _enumerate();
            }
            catch (Exception ex)
            {
                reason = $"Could not enumerate Ares.exe processes: {ex.Message}";
                return false;
            }

            foreach (int pid in pids)
            {
                if (!TryGetClient(pid, out AresProcessIdentity? client, out string error))
                    reason = error;
                else if (client is { } running)
                    clients.Add(running);
                else
                    onInactive?.Invoke(pid);
            }

            return reason.Length == 0;
        }

        internal static AresProcessIdentity? FindSingleLocalClient(List<AresProcessIdentity> clients)
        {
            var localClients = clients.Where(client => client.SessionId == CurrentSessionId).Take(2).ToArray();
            return localClients.Length == 1 ? localClients[0] : null;
        }

        internal bool TryMatchLaunch(
            AresProcessIdentity client, AresLaunchRequest request, out bool matches, out string reason)
        {
            matches = false;
            reason = string.Empty;
            if (client.SessionId != CurrentSessionId || client.StartedAtUtc < request.RequestedAtUtc)
                return true;

            try
            {
                if (_readParentPid(client.Id) != request.LauncherPid)
                    return true;
                if (!TryGetClient(client.Id, out var current, out reason))
                    return false;
                matches = current == client;
                return true;
            }
            catch (Exception ex)
            {
                reason = $"Could not verify the launcher of Ares PID={client.Id}: {ex.Message}";
                return false;
            }
        }

        internal static bool TryTerminate(AresProcessIdentity client, out string reason)
        {
            reason = string.Empty;
            if (client.SessionId != CurrentSessionId)
            {
                reason = "The target belongs to a different Windows session.";
                return false;
            }

            try
            {
                using Process? process = Open(client.Id);
                if (process == null || process.HasExited)
                    return true;

                // Keep a handle to the verified process open across identity checks and Kill.
                // Windows cannot recycle its PID while this handle is held.
                _ = process.SafeHandle;
                var (exited, name, startedAtUtc, sessionId) = Read(process);
                if (exited || !string.Equals(name, ProcessName, StringComparison.OrdinalIgnoreCase) ||
                    startedAtUtc != client.StartedAtUtc || sessionId != client.SessionId)
                    return true;

                process.Kill(entireProcessTree: true);
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        internal static bool TryTerminateLauncher(AresLaunchRequest request, out string reason)
        {
            reason = string.Empty;
            if (request.LauncherStartedAtUtc is not DateTime startedAtUtc)
                return true;

            try
            {
                using Process? process = Open(request.LauncherPid);
                if (process == null || process.HasExited)
                    return true;

                _ = process.SafeHandle;
                var (exited, name, started, session) = Read(process, "Launcher");
                if (!exited && string.Equals(name, "Launcher", StringComparison.OrdinalIgnoreCase) &&
                    started == startedAtUtc && session == CurrentSessionId)
                    process.Kill(entireProcessTree: true);

                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        private static int[] Enumerate()
        {
            Process[] processes = Process.GetProcessesByName(ProcessName);
            try
            {
                return Array.ConvertAll(processes, process => process.Id);
            }
            finally
            {
                foreach (Process process in processes)
                    process.Dispose();
            }
        }

        private static Process? Open(int pid)
        {
            try
            {
                return Process.GetProcessById(pid);
            }
            catch (ArgumentException)
            {
                return null; // The enumerated process no longer exists.
            }
        }

        private static (bool HasExited, string Name, DateTime StartedAtUtc, int SessionId) Read(int pid)
        {
            using Process? process = Open(pid);
            return process == null ? (true, string.Empty, default, default) : Read(process);
        }

        private static (bool HasExited, string Name, DateTime StartedAtUtc, int SessionId) Read(
            Process process, string expectedName = ProcessName)
        {
            try
            {
                if (process.HasExited)
                    return (true, string.Empty, default, default);
                string name = process.ProcessName;
                if (!string.Equals(name, expectedName, StringComparison.OrdinalIgnoreCase))
                    return (false, name, default, default);
                DateTime startedAtUtc = process.StartTime.ToUniversalTime();
                int sessionId = process.SessionId;
                process.Refresh();
                return (process.HasExited, name, startedAtUtc, sessionId);
            }
            catch (InvalidOperationException)
            {
                process.Refresh();
                if (process.HasExited)
                    return (true, string.Empty, default, default);
                throw;
            }
        }

        private static int GetCurrentSessionId()
        {
            using Process process = Process.GetCurrentProcess();
            return process.SessionId;
        }

        private static int ReadParentPid(int pid)
        {
            nint handle = PsApi.OpenProcess(PsApi.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
            if (handle == nint.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            try
            {
                int status = NtQueryInformationProcess(handle, 0, out ProcessBasicInformation info,
                    Marshal.SizeOf<ProcessBasicInformation>(), out _);
                if (status != 0)
                    throw new InvalidOperationException($"NtQueryInformationProcess returned 0x{status:X8}.");
                return (int)info.ParentProcessId;
            }
            finally
            {
                PsApi.CloseHandle(handle);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessBasicInformation
        {
            public nint ExitStatus;
            public nint PebBaseAddress;
            public nint AffinityMask;
            public nint BasePriority;
            public nint ProcessId;
            public nint ParentProcessId;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(
            nint process, int informationClass, out ProcessBasicInformation information,
            int informationLength, out int returnLength);
    }
}
