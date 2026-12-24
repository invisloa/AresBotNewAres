using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    internal enum GameCrashRecoveryOutcome
    {
        Completed,
        ConfigurationError,
        DriverUnavailable,
        ProfileStartupRejected,
        Cancelled,
        RetryLimitReached
    }

    internal enum GameAttachmentOutcome
    {
        Attached,
        RetryableFailure,
        DriverUnavailable
    }

    internal enum ProfileStartupOutcome
    {
        Started,
        RetryableFailure,
        Rejected
    }

    /// <summary>
    /// Ordered recovery after the game client crashes or loses its server connection:
    ///
    ///   1. Make sure the old Ares client process is gone (kill it when it is still alive).
    ///   2. Check the computer's internet connection; keep checking until it
    ///      is available (the game itself is already stopped at this point).
    ///   3. Launch the client and run the normal login → realm → character-selection
    ///      sequence through <see cref="GameClientStartupService"/>.
    ///   4. Wait five seconds after the character selection, attach to the new client
    ///      and wait until the world map/position are readable.
    ///   5. Press the profile's town-teleport key and wait for the town map to load.
    ///   6. Start the resolved recovery profile.
    ///
    /// All game/browser I/O is injected so the ordering and retry behaviour can be tested
    /// without a real game, without killing processes and without sleeping for minutes.
    /// </summary>
    internal sealed class GameCrashRecoveryService
    {
        private const int MaxStartupAttempts = 3;

        internal delegate bool TerminateClient(AresProcessIdentity client, out string reason);
        internal delegate bool TerminateLauncher(AresLaunchRequest request, out string reason);

        private readonly Action<string> _log;
        private readonly Func<string?> _getDriverOpenError;
        private readonly Func<CancellationToken, Task<bool>> _hasInternetConnectionAsync;
        private readonly Func<LoginCharacter, CancellationToken, Action?, Task<GameClientStartupResult>> _startGameClientAsync;
        private readonly Func<AresProcessIdentity, CancellationToken, Task<GameAttachmentOutcome>> _attachToGameAsync;
        private readonly Func<int, CancellationToken, Task<bool>> _waitForMapLoadedAsync;
        private readonly Func<BotProfile, CancellationToken, Task<bool>> _teleportToCityAsync;
        private readonly Func<BotProfile, CancellationToken, Task<ProfileStartupOutcome>> _startMainProfileAsync;
        private readonly Func<CancellationToken, Task<bool>> _releaseAttachmentAsync;
        private readonly AresProcessDetector _processes;
        private readonly TerminateClient _terminateClient;
        private readonly TerminateLauncher _terminateLauncher;

        public int InternetRetryDelayMs { get; set; } =
            BotConstants.Connection.RecoveryInternetRetryDelayMs;

        public int ProcessStopTimeoutMs { get; set; } =
            BotConstants.Connection.RecoveryProcessStopTimeoutMs;

        public int ProcessPollIntervalMs { get; set; } =
            BotConstants.Connection.RecoveryProcessPollIntervalMs;

        public int StartupRetryDelayMs { get; set; } =
            BotConstants.Connection.RecoveryStartupRetryDelayMs;

        public int AttachRetryDelayMs { get; set; } =
            BotConstants.Connection.StartupAttachRetryDelayMs;

        public int CycleRetryDelayMs { get; set; } =
            BotConstants.Connection.RecoveryCycleRetryDelayMs;

        public int PostCharacterSelectionDelayMs { get; set; } =
            BotConstants.Connection.RecoveryPostCharacterSelectionDelayMs;

        public int MapLoadTimeoutMs { get; set; } =
            BotConstants.Connection.RecoveryMapLoadTimeoutMs;

        public int PostTeleportMapLoadTimeoutMs { get; set; } =
            BotConstants.Connection.RecoveryPostTeleportMapLoadTimeoutMs;

        public GameCrashRecoveryService(
            Action<string> log,
            Func<string?> getDriverOpenError,
            Func<CancellationToken, Task<bool>> hasInternetConnectionAsync,
            Func<LoginCharacter, CancellationToken, Action?, Task<GameClientStartupResult>> startGameClientAsync,
            Func<AresProcessIdentity, CancellationToken, Task<GameAttachmentOutcome>> attachToGameAsync,
            Func<int, CancellationToken, Task<bool>> waitForMapLoadedAsync,
            Func<BotProfile, CancellationToken, Task<bool>> teleportToCityAsync,
            Func<BotProfile, CancellationToken, Task<ProfileStartupOutcome>> startMainProfileAsync,
            Func<CancellationToken, Task<bool>> releaseAttachmentAsync,
            AresProcessDetector? processes = null,
            TerminateClient? terminateClient = null,
            TerminateLauncher? terminateLauncher = null)
        {
            _log = log;
            _getDriverOpenError = getDriverOpenError;
            _hasInternetConnectionAsync = hasInternetConnectionAsync;
            _startGameClientAsync = startGameClientAsync;
            _attachToGameAsync = attachToGameAsync;
            _waitForMapLoadedAsync = waitForMapLoadedAsync;
            _teleportToCityAsync = teleportToCityAsync;
            _startMainProfileAsync = startMainProfileAsync;
            _releaseAttachmentAsync = releaseAttachmentAsync;
            _processes = processes ?? AresProcessDetector.Instance;
            _terminateClient = terminateClient ?? AresProcessDetector.TryTerminate;
            _terminateLauncher = terminateLauncher ?? AresProcessDetector.TryTerminateLauncher;
        }

        // Retain the previous identity for exit diagnostics and the launcher for cleanup.
        private sealed class RecoveryClient(uint pid, AresProcessIdentity? identity)
        {
            public uint Pid { get; private set; } = pid;
            public AresProcessIdentity? Identity { get; private set; } = identity;
            public AresLaunchRequest? LaunchRequest { get; private set; }
            public bool Started { get; private set; }

            public void SetFromStartup(GameClientStartupResult startup)
            {
                Pid = (uint)Math.Max(0, startup.GameProcessId);
                Identity = startup.Client;
                LaunchRequest = startup.LaunchRequest;
                Started = startup.Started;
            }

            public void SetExistingClient(AresProcessIdentity client)
            {
                Pid = (uint)client.Id;
                Identity = client;
                LaunchRequest = null;
                Started = false;
            }
        }

        private enum StartupAttemptOutcome { Completed, PreflightBlocked, NeedsRecovery, DriverUnavailable, ProfileStartupRejected }
        private enum ClientLaunchOutcome { Started, Failed, DriverUnavailable }

        public Task<GameCrashRecoveryOutcome> RecoverAsync(
            uint crashedGameProcessId,
            AresProcessIdentity? crashedClient,
            BotProfile? profile,
            LoginCharacter loginCharacter,
            CancellationToken token,
            GameRecoveryRetryPolicy? retryPolicy = null)
            => RunAsync(new RecoveryClient(crashedGameProcessId, crashedClient), profile, loginCharacter, false, token, retryPolicy);

        public Task<GameCrashRecoveryOutcome> StartAutomaticallyAsync(
            BotProfile? profile, LoginCharacter loginCharacter, CancellationToken token,
            Func<BotProfile?>? resolveProfile = null)
            => RunAsync(new RecoveryClient(0, null), profile, loginCharacter, true, token, resolveProfile: resolveProfile);

        private async Task<GameCrashRecoveryOutcome> RunAsync(
            RecoveryClient target, BotProfile? profile, LoginCharacter loginCharacter,
            bool tryInitialStartup, CancellationToken token, GameRecoveryRetryPolicy? retryPolicy = null,
            Func<BotProfile?>? resolveProfile = null)
        {
            if (profile == null && resolveProfile == null)
            {
                _log("[GameRecovery] Terminal configuration error. No profile is available after re-login.");
                return GameCrashRecoveryOutcome.ConfigurationError;
            }

            Func<BotProfile?> getProfile = resolveProfile ?? (() => profile);
            try
            {
                token.ThrowIfCancellationRequested();
                if (tryInitialStartup && !CheckDriverAvailable("[Startup]", token))
                    return GameCrashRecoveryOutcome.DriverUnavailable;

                var outcome = tryInitialStartup
                    ? await TryInitialStartupAsync(target, getProfile, loginCharacter, token)
                    : StartupAttemptOutcome.NeedsRecovery;
                if (outcome == StartupAttemptOutcome.PreflightBlocked)
                    await WaitForNextCycleAsync(token);

                for (int cycle = 1; outcome is StartupAttemptOutcome.PreflightBlocked or StartupAttemptOutcome.NeedsRecovery; cycle++)
                {
                    if (!CheckDriverAvailable("[GameRecovery]", token))
                    {
                        await ReleaseAttachmentAsync(token);
                        return GameCrashRecoveryOutcome.DriverUnavailable;
                    }
                    if (retryPolicy != null && !await retryPolicy.TryBeginAttemptAsync(_log, token))
                        return GameCrashRecoveryOutcome.RetryLimitReached;

                    _log($"[GameRecovery] Recovery cycle {cycle} started.");
                    if (outcome == StartupAttemptOutcome.PreflightBlocked)
                        outcome = await VerifyInitialPreflightAsync(target, getProfile, token);

                    if (outcome == StartupAttemptOutcome.NeedsRecovery)
                        outcome = await TryRecoveryCycleAsync(target, getProfile, loginCharacter, cycle, token);

                    if (retryPolicy == null &&
                        outcome is (StartupAttemptOutcome.PreflightBlocked or StartupAttemptOutcome.NeedsRecovery))
                        await WaitForNextCycleAsync(token);
                }

                return outcome switch
                {
                    StartupAttemptOutcome.Completed => GameCrashRecoveryOutcome.Completed,
                    StartupAttemptOutcome.DriverUnavailable => GameCrashRecoveryOutcome.DriverUnavailable,
                    _ => GameCrashRecoveryOutcome.ProfileStartupRejected
                };
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _log("[GameRecovery] Automatic operation cancelled.");
                try
                {
                    await ReleaseAttachmentAsync(token);
                }
                catch (OperationCanceledException) { }
                return GameCrashRecoveryOutcome.Cancelled;
            }
        }

        private bool CheckDriverAvailable(string prefix, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string? error = _getDriverOpenError();
            token.ThrowIfCancellationRequested();
            if (error == null)
                return true;

            _log($"{prefix} Automatic operation stopped before opening the launcher. {error}");
            return false;
        }

        private Task WaitForNextCycleAsync(CancellationToken token)
        {
            _log($"[GameRecovery] Recovery remains active. Retrying in {CycleRetryDelayMs / 1000.0:g} seconds.");
            return Task.Delay(CycleRetryDelayMs, token);
        }

        private async Task<StartupAttemptOutcome> TryInitialStartupAsync(
            RecoveryClient target, Func<BotProfile?> getProfile, LoginCharacter loginCharacter, CancellationToken token)
        {
            try
            {
                GameClientStartupResult startup = await _startGameClientAsync(loginCharacter, token, null);
                token.ThrowIfCancellationRequested();
                target.SetFromStartup(startup);
                if (startup.Status == GameClientStartupStatus.PreflightBlocked ||
                    (startup.Status == GameClientStartupStatus.AlreadyRunning && startup.Client == null))
                {
                    _log($"[Startup] Startup preflight blocked. {startup.Message}");
                    return StartupAttemptOutcome.PreflightBlocked;
                }

                if (startup.Status == GameClientStartupStatus.AlreadyRunning)
                {
                    _log($"[Startup] Existing Ares client detected. PID={target.Pid}. Attempting to attach.");
                }
                if (startup.Started || startup.Status == GameClientStartupStatus.AlreadyRunning)
                {
                    var result = await CompleteStartupAsync(target, getProfile, runRecoveryTeleport: false, token);
                    if (result != StartupAttemptOutcome.NeedsRecovery)
                        return result;
                }
                else
                {
                    _log($"[Startup] Client startup did not complete. {startup.Message}");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                _log($"[Startup] Automatic startup failed. {ex.Message}");
            }

            _log("[GameRecovery] Automatic startup could not make the client usable. Starting full recovery.");
            return StartupAttemptOutcome.NeedsRecovery;
        }

        private async Task<StartupAttemptOutcome> VerifyInitialPreflightAsync(
            RecoveryClient target, Func<BotProfile?> getProfile, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!_processes.TryCapture(out var clients, out string reason))
            {
                _log($"[Startup] Startup preflight remains blocked. {reason}");
                return StartupAttemptOutcome.PreflightBlocked;
            }
            if (clients.Count == 0)
                return StartupAttemptOutcome.NeedsRecovery;

            var existing = AresProcessDetector.FindSingleLocalClient(clients);
            if (existing == null)
            {
                if (clients.Any(client => client.SessionId == AresProcessDetector.CurrentSessionId))
                    return StartupAttemptOutcome.NeedsRecovery;

                _log("[Startup] Ares is running. Waiting for a single client in this Windows session.");
                return StartupAttemptOutcome.PreflightBlocked;
            }

            target.SetExistingClient(existing);
            _log($"[Startup] Existing Ares client detected. PID={existing.Id}. Attempting to attach.");
            return await CompleteStartupAsync(target, getProfile, runRecoveryTeleport: false, token);
        }

        private async Task<StartupAttemptOutcome> TryRecoveryCycleAsync(
            RecoveryClient target, Func<BotProfile?> getProfile, LoginCharacter loginCharacter, int cycle, CancellationToken token)
        {
            string stage = "release previous attachment";
            try
            {
                if (!await ReleaseAttachmentAsync(token))
                    return StartupAttemptOutcome.NeedsRecovery;

                stage = "stop old client";
                if (target.Pid != 0)
                    _log($"[GameRecovery] Checking previous client PID={target.Pid} before relaunch.");
                if (!await EnsureGameClientStoppedAsync(target, ProcessStopTimeoutMs, token))
                    return StartupAttemptOutcome.NeedsRecovery;

                stage = "check internet availability";
                await WaitForInternetAsync(token);

                stage = "launch and log in";
                var launch = await StartGameClientWithRetryAsync(target, loginCharacter, cycle, token);
                if (launch == ClientLaunchOutcome.DriverUnavailable)
                    return StartupAttemptOutcome.DriverUnavailable;
                if (launch == ClientLaunchOutcome.Failed)
                    return StartupAttemptOutcome.NeedsRecovery;

                var result = await CompleteStartupAsync(target, getProfile, runRecoveryTeleport: true, token);
                if (result != StartupAttemptOutcome.NeedsRecovery)
                    return result;

                stage = "clean up failed replacement client";
                if (await ReleaseAttachmentAsync(token))
                    await EnsureGameClientStoppedAsync(target, ProcessStopTimeoutMs, token);
                return StartupAttemptOutcome.NeedsRecovery;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                _log($"[GameRecovery] Recovery cycle {cycle} failed at stage '{stage}'. {ex.Message}");
                return StartupAttemptOutcome.NeedsRecovery;
            }
        }

        private async Task<StartupAttemptOutcome> CompleteStartupAsync(
            RecoveryClient target, Func<BotProfile?> getProfile, bool runRecoveryTeleport, CancellationToken token)
        {
            string prefix = runRecoveryTeleport ? "[GameRecovery]" : "[Startup]";
            string stage = "resolve the Ares client";

            StartupAttemptOutcome Fail(string reason)
            {
                _log($"{prefix} Could not {stage}. {reason}");
                return StartupAttemptOutcome.NeedsRecovery;
            }

            try
            {
                token.ThrowIfCancellationRequested();
                if (target.Identity is not { } client)
                    return Fail("The client identity is unavailable.");
                if (!_processes.TryGetClient(client.Id, out var current, out string reason))
                    return Fail(reason);
                if (current != client)
                    return Fail($"PID={client.Id} is no longer the same running Ares client.");

                if (target.Started)
                {
                    _log($"{prefix} Login and character selection completed. PID={client.Id}.");
                    await Task.Delay(PostCharacterSelectionDelayMs, token);
                }

                stage = "attach to the Ares client";
                token.ThrowIfCancellationRequested();
                _log($"{prefix} Attaching to Ares PID={client.Id}.");
                GameAttachmentOutcome attachment = await AttachWithRetryAsync(client, prefix, token);
                if (attachment == GameAttachmentOutcome.DriverUnavailable)
                {
                    _log($"{prefix} Could not open the driver device. Automatic operation stopped. Leaving Ares open (PID={client.Id}).");
                    return StartupAttemptOutcome.DriverUnavailable;
                }
                if (attachment != GameAttachmentOutcome.Attached)
                    return Fail($"Attachment attempts exhausted for PID={client.Id}.");
                _log($"{prefix} Attachment successful. PID={client.Id}.");

                stage = "read the game world";
                token.ThrowIfCancellationRequested();
                if (!await _waitForMapLoadedAsync(MapLoadTimeoutMs, token))
                    return Fail("The game world did not become readable.");

                stage = "resolve the startup profile";
                token.ThrowIfCancellationRequested();
                BotProfile? profile = getProfile();
                if (profile == null)
                {
                    _log($"{prefix} No usable startup profile. Leaving Ares open and attached.");
                    return StartupAttemptOutcome.ProfileStartupRejected;
                }

                if (runRecoveryTeleport)
                {
                    stage = "teleport to the city";
                    token.ThrowIfCancellationRequested();
                    if (!await _teleportToCityAsync(profile, token))
                        return Fail("The town teleport could not be verified. Restarting the client.");

                    stage = "read the game world after teleport";
                    token.ThrowIfCancellationRequested();
                    if (!await _waitForMapLoadedAsync(PostTeleportMapLoadTimeoutMs, token))
                        return Fail("The post-teleport readiness check timed out.");
                }

                stage = $"start profile '{profile.Name}'";
                token.ThrowIfCancellationRequested();
                var result = await _startMainProfileAsync(profile, token);
                token.ThrowIfCancellationRequested();
                if (result == ProfileStartupOutcome.Rejected)
                {
                    _log($"{prefix} Profile '{profile.Name}' declined startup. Leaving Ares open and attached.");
                    return StartupAttemptOutcome.ProfileStartupRejected;
                }
                if (result == ProfileStartupOutcome.RetryableFailure)
                    return Fail("The workflow did not start.");

                _log(runRecoveryTeleport
                    ? $"[GameRecovery] Recovery complete — {profile.Name} is running again."
                    : $"[Startup] Workflow started successfully with profile '{profile.Name}'.");
                return StartupAttemptOutcome.Completed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                return Fail(ex.Message);
            }
        }

        private async Task<GameAttachmentOutcome> AttachWithRetryAsync(
            AresProcessIdentity client, string prefix, CancellationToken token)
        {
            const int maxAttempts = BotConstants.Connection.StartupAttachAttempts;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (!_processes.TryGetClient(client.Id, out var current, out string reason))
                {
                    _log($"{prefix} {reason}");
                }
                else if (current != client)
                {
                    _log($"{prefix} Ares PID={client.Id} exited or changed identity before attach.");
                    return GameAttachmentOutcome.RetryableFailure;
                }
                else
                {
                    try
                    {
                        GameAttachmentOutcome outcome = await _attachToGameAsync(client, token);
                        token.ThrowIfCancellationRequested();
                        if (outcome != GameAttachmentOutcome.RetryableFailure)
                            return outcome;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                    {
                        _log($"{prefix} Attach to PID={client.Id} failed. {ex.Message}");
                    }
                }

                if (attempt < maxAttempts)
                {
                    _log($"{prefix} Attach attempt {attempt}/{maxAttempts} failed. Retrying in {AttachRetryDelayMs / 1000.0:g} seconds.");
                    await Task.Delay(AttachRetryDelayMs, token);
                }
            }

            return GameAttachmentOutcome.RetryableFailure;
        }

        private async Task<ClientLaunchOutcome> StartGameClientWithRetryAsync(
            RecoveryClient target, LoginCharacter loginCharacter, int cycle, CancellationToken token)
        {
            int attempt = 0;
            Stopwatch? preflightTimer = null;
            while (attempt < MaxStartupAttempts)
            {
                if (!CheckDriverAvailable("[GameRecovery]", token))
                    return ClientLaunchOutcome.DriverUnavailable;

                GameClientStartupResult startup = await _startGameClientAsync(loginCharacter, token, () =>
                {
                    attempt++;
                    _log($"[GameRecovery] Starting game client (attempt {attempt}/{MaxStartupAttempts}, cycle {cycle}).");
                });

                token.ThrowIfCancellationRequested();
                if (startup.Status is GameClientStartupStatus.AlreadyRunning or GameClientStartupStatus.PreflightBlocked)
                {
                    _log($"[GameRecovery] Startup preflight blocked. {startup.Message} Startup attempt not consumed.");
                    preflightTimer ??= Stopwatch.StartNew();
                    int remainingMs = ProcessStopTimeoutMs - (int)preflightTimer.ElapsedMilliseconds;
                    if (remainingMs <= 0)
                    {
                        _log("[GameRecovery] Startup preflight conflicts persisted through the process-stop window.");
                        return ClientLaunchOutcome.Failed;
                    }
                    if (!await EnsureGameClientStoppedAsync(target, remainingMs, token))
                        return ClientLaunchOutcome.Failed;
                }
                else
                {
                    preflightTimer = null;
                    target.SetFromStartup(startup);
                    if (startup.Started)
                        return ClientLaunchOutcome.Started;

                    _log($"[GameRecovery] Startup attempt {attempt}/{MaxStartupAttempts} failed. {startup.Message}");
                    bool stopped = await EnsureGameClientStoppedAsync(target, ProcessStopTimeoutMs, token);
                    if (attempt == MaxStartupAttempts)
                    {
                        _log($"[GameRecovery] All {MaxStartupAttempts} startup attempts failed in cycle {cycle}.");
                        return ClientLaunchOutcome.Failed;
                    }
                    if (!stopped)
                        return ClientLaunchOutcome.Failed;
                }

                _log($"[GameRecovery] Waiting {StartupRetryDelayMs / 1000.0:g} seconds before retrying startup.");
                await Task.Delay(StartupRetryDelayMs, token);
            }

            return ClientLaunchOutcome.Failed;
        }

        private async Task<bool> ReleaseAttachmentAsync(CancellationToken token)
        {
            try
            {
                if (await _releaseAttachmentAsync(token))
                    return true;

                _log("[GameRecovery] Could not release the previous attachment. Bot operations are still stopping.");
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                _log($"[GameRecovery] Could not release the previous attachment. {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Step 1: stop the tracked launcher and any Ares clients in the current Windows session,
        /// then confirm that startup can proceed without a second client.
        /// </summary>
        private async Task<bool> EnsureGameClientStoppedAsync(RecoveryClient target, int timeoutMs, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (target.LaunchRequest is { } launcher && !_terminateLauncher(launcher, out string launcherError))
                _log($"[GameRecovery] Termination request failed for launcher PID={launcher.LauncherPid}. {launcherError}");

            var timer = Stopwatch.StartNew();
            var reportedInactive = new HashSet<int>();
            var terminationRequested = new HashSet<AresProcessIdentity>();
            var terminationErrors = new Dictionary<AresProcessIdentity, string>();
            bool exitReported = false;
            int emptyChecks = 0;
            string lastState = "No successful process check.";
            string? lastReportedUnknown = null;

            while (timer.ElapsedMilliseconds < timeoutMs)
            {
                token.ThrowIfCancellationRequested();
                bool enumerated = _processes.TryCapture(out var clients, out string reason, pid =>
                {
                    if (reportedInactive.Add(pid))
                        _log($"[GameRecovery] Ignoring inactive Ares process entry. PID={pid}.");
                });
                if (!enumerated)
                {
                    lastState = $"Ares process state is unknown. {reason}";
                    if (lastReportedUnknown != lastState)
                        _log($"[GameRecovery] {lastState}");
                    lastReportedUnknown = lastState;
                    emptyChecks = 0;
                }
                else
                {
                    if (!exitReported && target.Identity is { } previous && !clients.Contains(previous))
                    {
                        _log($"[GameRecovery] Old client PID={previous.Id} has exited.");
                        exitReported = true;
                    }

                    if (clients.Count == 0)
                    {
                        if (++emptyChecks == 2)
                        {
                            _log("[GameRecovery] No active Ares client confirmed.");
                            return true;
                        }

                        lastState = "Waiting for a second successful check confirming no active client.";
                    }
                    else
                    {
                        emptyChecks = 0;
                        var localPids = new List<int>();
                        var otherPids = new List<int>();
                        foreach (var client in clients)
                        {
                            if (client.SessionId != AresProcessDetector.CurrentSessionId)
                            {
                                otherPids.Add(client.Id);
                                continue;
                            }

                            localPids.Add(client.Id);
                            if (terminationRequested.Contains(client))
                                continue;

                            token.ThrowIfCancellationRequested();
                            if (_terminateClient(client, out string killError))
                            {
                                terminationRequested.Add(client);
                                _log($"[GameRecovery] Termination requested for Ares client PID={client.Id}.");
                            }
                            else if (!terminationErrors.TryGetValue(client, out string? previousError) ||
                                     previousError != killError)
                            {
                                terminationErrors[client] = killError;
                                _log($"[GameRecovery] Termination request failed for PID={client.Id}. {killError}");
                            }
                        }

                        lastState = $"Remaining Ares PIDs in this session: [{string.Join(", ", localPids)}]. " +
                            $"Other Windows sessions: [{string.Join(", ", otherPids)}].";
                    }
                }

                int remainingMs = timeoutMs - (int)timer.ElapsedMilliseconds;
                if (remainingMs < ProcessPollIntervalMs)
                    break;
                await Task.Delay(ProcessPollIntervalMs, token);
            }

            _log($"[GameRecovery] Could not confirm the old client stopped within {timeoutMs / 1000.0:g} seconds. {lastState}");
            return false;
        }

        /// <summary>Step 2: wait until the computer has internet; retry forever (until cancelled).</summary>
        private async Task WaitForInternetAsync(CancellationToken token)
        {
            int attempt = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                attempt++;

                bool available = false;
                try
                {
                    available = await _hasInternetConnectionAsync(token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    _log($"[GameRecovery] Internet availability check {attempt} failed. {ex.Message}");
                }

                if (available)
                {
                    _log(attempt == 1
                        ? "[GameRecovery] Internet connection is available."
                        : $"[GameRecovery] Internet connection is available again (check {attempt}).");
                    return;
                }

                _log(
                    $"[GameRecovery] No internet connection (check {attempt}). " +
                    $"Checking again in {InternetRetryDelayMs / 1000.0:g} seconds.");
                await Task.Delay(InternetRetryDelayMs, token);
            }
        }
    }
}
