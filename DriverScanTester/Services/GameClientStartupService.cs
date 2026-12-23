using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    /// <summary>Outcome of one automatic game-client startup attempt.</summary>
    internal enum GameClientStartupStatus
    {
        /// <summary>The client window was found and the login/character selection input
        /// sequence was dispatched. The game may still be loading the world.</summary>
        Started,

        /// <summary>The client could not be launched/detected, or the input sequence failed.</summary>
        Failed,

        /// <summary>An Ares client was already running; no duplicate instance was launched.</summary>
        AlreadyRunning,

        /// <summary>The launch sequence could not begin because preflight was unavailable.</summary>
        PreflightBlocked,

        /// <summary>The caller cancelled the startup (Stop All / recovery cancelled).</summary>
        Cancelled
    }

    internal sealed record GameClientStartupResult(
        GameClientStartupStatus Status,
        int GameProcessId,
        string Message,
        AresProcessIdentity? Client = null,
        AresLaunchRequest? LaunchRequest = null)
    {
        public bool Started => Status == GameClientStartupStatus.Started;
    }

    /// <summary>
    /// Owns the complete "launch the launcher, click PLAY, log in and select the character"
    /// automation. It is shared by the Bot Control Panel button and by the automatic
    /// crash recovery, so both paths execute exactly the same input sequence.
    ///
    /// One instance accepts one startup at a time. The caller supplies the cancellation
    /// token, and <see cref="RunningChanged"/> lets the UI refresh its command states while
    /// the sequence is running.
    /// </summary>
    internal sealed class GameClientStartupService
    {
        private const int LauncherDetectionTimeoutMs = 15_000;
        private const int LauncherInitializationDelayMs = 10_000;
        private const int GameStartupCheckIntervalMs = 500;
        private const int GameWindowStartupGraceMs = 30_000;
        private const int GameStartupWaitAfterClickMs = 20_000;
        private const int PlayClickRetryDelayMs = 2_000;
        private const int MaxPlayClickAttempts = 3;
        private const int OverallGameStartupTimeoutMs = 150_000;
        private const int GameLoginDelayMs = 15_000;
        private const int PhoenixSelectionDelayMs = 5_000;
        private const int CharacterSelectionDelayMs = 10_000;
        private const int StartupClickCount = 5;
        private const int StartupClickIntervalMs = 250;
        private const int CharacterEnterDelayMs = 500;
        private const int LoginReferenceClientWidth = 1024;
        private const int LoginReferenceClientHeight = 768;
        private const int PhoenixSelectionOffsetX = 509;
        private const int PhoenixSelectionOffsetY = 193;
        // Calibrated from the character-selection point in the 1024x768 game client.
        private const int CharacterSelectionOffsetX = 179;
        private const int CharacterSelectionOffsetY = 437;
        private const string EmpSpearLoginUsername = "pojebany";
        private const string KnightLoginUsername = "superknaj87";
        private const string ArcherLoginUsername = "superloa87";
        private const string MageLoginUsername = "supermage";
        private const string MageAlliLoginUsername = "supermage87";
        private const string GameLoginPassword = "Jankoza8712";

        private readonly Action<string> _log;
        private readonly AresLauncherWindowService _aresLauncherWindowService;
        private readonly Func<LoginCharacter, CancellationToken, Task<GameClientStartupResult>> _launchAndLoginAsync;

        private int _startupGuard;
        private AresProcessIdentity? _startedGameClient;
        private AresLaunchRequest? _launchRequest;
        private AresLauncherWindowInfo? _lastDetectedLauncherWindow;
        private bool _launcherFailureScreenshotAttempted;

        public GameClientStartupService(
            Action<string> log,
            AresProcessDetector? processDetector = null,
            Func<LoginCharacter, CancellationToken, Task<GameClientStartupResult>>? launchAndLoginAsync = null)
        {
            _log = log ?? throw new ArgumentNullException(nameof(log));
            _aresLauncherWindowService = new AresLauncherWindowService(processDetector);
            _launchAndLoginAsync = launchAndLoginAsync ?? LaunchAndLoginAsync;
        }

        /// <summary>Raised when a startup begins and after its cleanup finishes.</summary>
        public event Action<bool>? RunningChanged;

        /// <summary>True while an automatic startup/Ares login sequence is running.</summary>
        public bool IsRunning => Volatile.Read(ref _startupGuard) != 0;

        /// <summary>Process ID of the Ares client detected by the last successful startup
        /// (0 while no client was found).</summary>
        private int StartedGameProcessId => _startedGameClient?.Id ?? 0;

        /// <summary>
        /// Launches/reuses the launcher, clicks PLAY, waits for the client window, logs in,
        /// selects the realm and double-clicks the character. Returns a result instead of
        /// throwing for expected failures; cancellation is reported as
        /// <see cref="GameClientStartupStatus.Cancelled"/>.
        /// </summary>
        public async Task<GameClientStartupResult> StartAsync(
            LoginCharacter loginCharacter, CancellationToken token, Action? onStarting = null)
        {
            if (Interlocked.CompareExchange(ref _startupGuard, 1, 0) != 0)
            {
                return new GameClientStartupResult(
                    GameClientStartupStatus.PreflightBlocked,
                    0,
                    "Automatic game startup is already running.");
            }

            _startedGameClient = null;
            _launchRequest = null;
            _lastDetectedLauncherWindow = null;
            _launcherFailureScreenshotAttempted = false;

            try
            {
                RunningChanged?.Invoke(true);
                return await StartCoreAsync(loginCharacter, token, onStarting);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _log("[Launcher] Startup automation cancelled by Stop All.");
                return new GameClientStartupResult(GameClientStartupStatus.Cancelled, 0, "Startup automation cancelled.");
            }
            catch (TimeoutException ex)
            {
                return Fail(ex.Message);
            }
            catch (Exception ex)
            {
                return Fail($"Startup automation failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _startupGuard, 0);
                try { RunningChanged?.Invoke(false); } catch { }
            }
        }

        private Task<GameClientStartupResult> StartCoreAsync(
            LoginCharacter loginCharacter, CancellationToken token, Action? onStarting)
        {
            token.ThrowIfCancellationRequested();
            if (!_aresLauncherWindowService.ProcessDetector.TryCapture(
                    out var clients,
                    out string gameProcessError))
            {
                _log($"[Launcher] Ares process state is unknown. {gameProcessError}");
                return Task.FromResult(new GameClientStartupResult(
                    GameClientStartupStatus.PreflightBlocked, 0, gameProcessError));
            }
            if (clients.Count > 0)
            {
                _log(
                    $"[Launcher] Ares is already running (PID(s) {string.Join(", ", clients.Select(client => client.Id))}). " +
                    "No duplicate client launch or PLAY click was made.");
                AresProcessIdentity? client = AresProcessDetector.FindSingleLocalClient(clients);
                return Task.FromResult(new GameClientStartupResult(
                    GameClientStartupStatus.AlreadyRunning,
                    client?.Id ?? 0,
                    client == null
                        ? "Ares is running, but no single client in this Windows session could be selected."
                        : "An Ares client was already running.",
                    client));
            }

            token.ThrowIfCancellationRequested();
            onStarting?.Invoke();
            return _launchAndLoginAsync(loginCharacter, token);
        }

        private async Task<GameClientStartupResult> LaunchAndLoginAsync(LoginCharacter loginCharacter, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var overallTimer = Stopwatch.StartNew();
            HashSet<int> launcherProcessIdsBeforeLaunch = _aresLauncherWindowService.CaptureLauncherProcessIds();
            int shortcutProcessId = 0;
            string shortcutProcessName = "unknown";
            DateTime? shortcutProcessStartedAtUtc = null;
            if (launcherProcessIdsBeforeLaunch.Count > 0)
            {
                if (launcherProcessIdsBeforeLaunch.Count == 1)
                    shortcutProcessId = launcherProcessIdsBeforeLaunch.First();
                shortcutProcessName = "Launcher";
                _log(
                    $"[Startup] Reusing existing Launcher.exe process(es) (PID(s) {string.Join(", ", launcherProcessIdsBeforeLaunch)}); " +
                    "no second launcher was started.");
            }
            else
            {
                string? gameClientShortcutPath = GameClientShortcutResolver.Find();
                if (gameClientShortcutPath == null)
                    return Fail(GameClientShortcutResolver.GetNotFoundMessage());

                var launchInfo = new ProcessStartInfo
                {
                    FileName = gameClientShortcutPath,
                    UseShellExecute = true
                };
                if (string.Equals(Path.GetExtension(gameClientShortcutPath), ".exe", StringComparison.OrdinalIgnoreCase))
                    launchInfo.WorkingDirectory = Path.GetDirectoryName(gameClientShortcutPath) ?? string.Empty;

                token.ThrowIfCancellationRequested();
                if (!_aresLauncherWindowService.TryCaptureGameProcessIds(out var runningClients, out string processError))
                    return Fail("Ares process state became unknown before launching. " + processError);
                if (runningClients.Count != 0)
                    return Fail("An independent Ares client appeared before the launcher could be started.");

                token.ThrowIfCancellationRequested();
                DateTime launchRequestedAtUtc = DateTime.UtcNow;
                using (Process? shortcutProcess = Process.Start(launchInfo))
                {
                    if (shortcutProcess != null)
                    {
                        try
                        {
                            shortcutProcessId = shortcutProcess.Id;
                            shortcutProcessName = shortcutProcess.ProcessName;
                            shortcutProcessStartedAtUtc = shortcutProcess.StartTime.ToUniversalTime();
                        }
                        catch
                        {
                            // Shell execution may not expose the associated process.
                        }
                    }
                }
                if (string.Equals(shortcutProcessName, "Launcher", StringComparison.OrdinalIgnoreCase))
                    _launchRequest = new AresLaunchRequest(
                        shortcutProcessId, launchRequestedAtUtc, shortcutProcessStartedAtUtc);
                else if (shortcutProcessId > 0 &&
                         _aresLauncherWindowService.ProcessDetector.TryGetClient(shortcutProcessId, out var direct, out _) &&
                         direct != null && direct.StartedAtUtc >= launchRequestedAtUtc &&
                         direct.SessionId == AresProcessDetector.CurrentSessionId)
                    _startedGameClient = direct;

                _log(
                    $"[Startup] Launched the game launcher entry point '{gameClientShortcutPath}'" +
                    (shortcutProcessId > 0 ? $" (PID={shortcutProcessId}, process={shortcutProcessName})." : "."));
            }

            _log(
                $"[Launcher] Waiting {LauncherInitializationDelayMs / 1000} seconds after starting/reusing the launcher " +
                "before looking for its PLAY window; the update progress state is not exposed through a reliable signal.");
            await DelayWithinGameStartupAsync(LauncherInitializationDelayMs, overallTimer, token);

            _log(
                $"[Launcher] Checking for a visible Ares launcher window for up to {LauncherDetectionTimeoutMs / 1000} more seconds.");

            AresLauncherWindowInfo launcherWindow = default;
            int launcherProcessId = 0;
            string lastDetectionReason = "No Launcher.exe process was found.";
            var detectionTimer = Stopwatch.StartNew();
            long nextDetectionLogMs = 5_000;
            while (detectionTimer.ElapsedMilliseconds < LauncherDetectionTimeoutMs)
            {
                token.ThrowIfCancellationRequested();
                EnsureGameStartupHasTime(overallTimer);

                HashSet<int> currentLauncherProcessIds = _aresLauncherWindowService.CaptureLauncherProcessIds();
                int preferredProcessId = SelectLauncherProcessId(
                    launcherProcessIdsBeforeLaunch,
                    currentLauncherProcessIds,
                    shortcutProcessId,
                    allowSingleExistingProcess: true);
                if (_aresLauncherWindowService.TryFindLauncherWindow(
                        preferredProcessId,
                        out launcherWindow,
                        out lastDetectionReason))
                {
                    launcherProcessId = (int)launcherWindow.ProcessId;
                    break;
                }

                if (detectionTimer.ElapsedMilliseconds >= nextDetectionLogMs)
                {
                    _log($"[Launcher] Still waiting for a visible launcher window: {lastDetectionReason}");
                    nextDetectionLogMs += 5_000;
                }

                await DelayWithinGameStartupAsync(GameStartupCheckIntervalMs, overallTimer, token);
            }

            if (launcherWindow.Handle == nint.Zero)
            {
                return Fail(
                    $"No visible Ares launcher window appeared after the {LauncherInitializationDelayMs / 1000}-second initialization wait " +
                    $"and the additional {LauncherDetectionTimeoutMs / 1000}-second detection period. {lastDetectionReason}");
            }

            LogLauncherWindow(launcherWindow, launcherProcessId);

            GameStartupObservation startupObservation = await WaitForGameStartupAsync(
                initialWaitMs: 0,
                overallTimer,
                token);
            if (startupObservation == GameStartupObservation.WindowDetected)
                return await CompleteLoginResultAsync(loginCharacter, token);
            if (startupObservation == GameStartupObservation.ProcessStartedWithoutWindow)
            {
                return Fail("The Ares process started, but its visible game window did not appear within the startup grace period.");
            }

            for (int attempt = 1; attempt <= MaxPlayClickAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                EnsureGameStartupHasTime(overallTimer);

                HashSet<int> currentLauncherProcessIds = _aresLauncherWindowService.CaptureLauncherProcessIds();
                int preferredProcessId = currentLauncherProcessIds.Contains(launcherProcessId)
                    ? launcherProcessId
                    : 0;
                if (!_aresLauncherWindowService.TryFindLauncherWindow(
                        preferredProcessId,
                        out launcherWindow,
                        out string findReason))
                {
                    return Fail($"The launcher was no longer available before PLAY attempt {attempt}: {findReason}");
                }
                launcherProcessId = (int)launcherWindow.ProcessId;

                _log(
                    $"[Launcher] Attempt {attempt}/{MaxPlayClickAttempts}: detected HWND=0x{launcherWindow.Handle.ToInt64():X}, " +
                    $"PID={launcherWindow.ProcessId}, client origin=({launcherWindow.ClientScreenBounds.X},{launcherWindow.ClientScreenBounds.Y}), " +
                    $"size={launcherWindow.ClientScreenBounds.Width}x{launcherWindow.ClientScreenBounds.Height}.");

                bool playClicked = false;
                if (!_aresLauncherWindowService.TryFocusLauncherWindow(launcherWindow, out string focusReason))
                {
                    _log($"[Launcher] PLAY attempt {attempt} skipped because the launcher could not be activated: {focusReason}");
                }
                else if (!_aresLauncherWindowService.TryRefreshLauncherWindow(
                             launcherWindow,
                             out AresLauncherWindowInfo currentWindow,
                             out string refreshReason))
                {
                    _log($"[Launcher] PLAY attempt {attempt} skipped because the launcher changed before clicking: {refreshReason}");
                }
                else if (!AresLauncherWindowService.TryCalculatePlayButtonPosition(
                             currentWindow.ClientScreenBounds,
                             out System.Drawing.Point playPosition,
                             out string coordinateReason))
                {
                    return Fail($"Could not calculate a safe PLAY position: {coordinateReason}");
                }
                else
                {
                    _lastDetectedLauncherWindow = currentWindow;
                    GameStartupObservation beforeClickObservation = await WaitForGameStartupAsync(
                        initialWaitMs: 0,
                        overallTimer,
                        token);
                    if (beforeClickObservation == GameStartupObservation.WindowDetected)
                        return await CompleteLoginResultAsync(loginCharacter, token);
                    if (beforeClickObservation == GameStartupObservation.ProcessStartedWithoutWindow)
                    {
                        return Fail("The Ares process started before the next PLAY click, but its visible game window did not appear within the startup grace period. No duplicate click was made.");
                    }

                    int scaledRightOffset = currentWindow.ClientScreenBounds.Right - playPosition.X;
                    int scaledBottomOffset = currentWindow.ClientScreenBounds.Bottom - playPosition.Y;
                    _log(
                        $"[Launcher] PLAY click position=({playPosition.X},{playPosition.Y}), " +
                        $"client origin=({currentWindow.ClientScreenBounds.X},{currentWindow.ClientScreenBounds.Y}), " +
                        $"size={currentWindow.ClientScreenBounds.Width}x{currentWindow.ClientScreenBounds.Height}, " +
                        $"edge offsets right={scaledRightOffset}, bottom={scaledBottomOffset}, attempt={attempt}.");

                    token.ThrowIfCancellationRequested();
                    if (_launchRequest?.LauncherPid != launcherProcessId)
                        _launchRequest = new AresLaunchRequest(launcherProcessId, DateTime.UtcNow);
                    string? clickFailure = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (!_aresLauncherWindowService.TryFocusLauncherWindow(currentWindow, out string reason) ||
                            !_aresLauncherWindowService.TryRefreshLauncherWindow(currentWindow, out var focusedWindow, out reason) ||
                            !AresLauncherWindowService.TryCalculatePlayButtonPosition(
                                focusedWindow.ClientScreenBounds, out Point position, out reason))
                            return reason;

                        return _aresLauncherWindowService.TryLeftClick(focusedWindow, position, 100, token, out reason)
                            ? null : reason;
                    }, token);
                    playClicked = clickFailure == null;
                    if (playClicked)
                        _log("[Launcher] Left click executed.");
                    else
                        _log($"[Launcher] PLAY attempt {attempt} skipped or interrupted. {clickFailure}");
                }

                _log("[Launcher] Waiting for the actual Ares game process/window to appear.");
                startupObservation = await WaitForGameStartupAsync(
                    playClicked ? GameStartupWaitAfterClickMs : 0,
                    overallTimer,
                    token);
                if (startupObservation == GameStartupObservation.WindowDetected)
                    return await CompleteLoginResultAsync(loginCharacter, token);
                if (startupObservation == GameStartupObservation.ProcessStartedWithoutWindow)
                {
                    return Fail("The Ares process started, but its visible game window did not appear within the startup grace period. No duplicate PLAY click was made.");
                }

                HashSet<int> launcherProcessIdsAfterAttempt = _aresLauncherWindowService.CaptureLauncherProcessIds();
                int preferredAfterAttempt = launcherProcessIdsAfterAttempt.Contains(launcherProcessId)
                    ? launcherProcessId
                    : 0;
                if (!_aresLauncherWindowService.TryFindLauncherWindow(
                        preferredAfterAttempt,
                        out launcherWindow,
                        out string retryFindReason))
                {
                    return Fail($"The Ares launcher closed before a verified game window appeared: {retryFindReason}");
                }
                launcherProcessId = (int)launcherWindow.ProcessId;
                _lastDetectedLauncherWindow = launcherWindow;

                if (attempt < MaxPlayClickAttempts)
                {
                    _log(
                        $"[Launcher] No new Ares process/window appeared after attempt {attempt}; " +
                        $"launcher is still present, retrying in {PlayClickRetryDelayMs / 1000} seconds.");
                    await DelayWithinGameStartupAsync(PlayClickRetryDelayMs, overallTimer, token);
                }
            }

            return Fail($"Ares did not start after {MaxPlayClickAttempts} PLAY click attempts.");
        }

        private async Task<GameClientStartupResult> CompleteLoginResultAsync(
            LoginCharacter loginCharacter,
            CancellationToken token)
        {
            if (_startedGameClient is not { } client)
                return Fail("The Ares client could not be resolved before login.");

            bool completed = await CompleteGameStartupLoginAsync(client, loginCharacter, token);
            if (!completed)
            {
                return Fail("The automatic login/character selection sequence did not complete.");
            }

            return new GameClientStartupResult(
                GameClientStartupStatus.Started,
                StartedGameProcessId,
                "The game client was started and the login/character selection inputs were dispatched.",
                _startedGameClient,
                _launchRequest);
        }

        /// <summary>Account username for the selected login character (password is shared).</summary>
        internal static string ResolveLoginUsername(LoginCharacter loginCharacter) => loginCharacter switch
        {
            LoginCharacter.EmpSpear => EmpSpearLoginUsername,
            LoginCharacter.Mage => MageLoginUsername,
            LoginCharacter.MageAlli => MageAlliLoginUsername,
            LoginCharacter.Archer => ArcherLoginUsername,
            _ => KnightLoginUsername
        };

        private enum GameStartupObservation
        {
            NotStarted,
            ProcessStartedWithoutWindow,
            WindowDetected
        }

        private async Task<GameStartupObservation> WaitForGameStartupAsync(
            int initialWaitMs,
            Stopwatch overallTimer,
            CancellationToken token)
        {
            var phaseTimer = Stopwatch.StartNew();
            long? firstNewProcessAtMs = null;

            while (true)
            {
                token.ThrowIfCancellationRequested();
                EnsureGameStartupHasTime(overallTimer);

                if (!_aresLauncherWindowService.ProcessDetector.TryCapture(out var clients, out string processDetectionError))
                {
                    throw new InvalidOperationException($"Could not inspect Ares processes: {processDetectionError}");
                }

                if (_startedGameClient == null && clients.Count > 0)
                {
                    if (clients.Count != 1)
                        throw new InvalidOperationException("Multiple Ares clients were detected. No further PLAY click was made.");

                    if (_launchRequest == null)
                        throw new InvalidOperationException("An independent Ares client appeared before PLAY.");
                    if (!_aresLauncherWindowService.ProcessDetector.TryMatchLaunch(
                            clients[0], _launchRequest, out bool matches, out string matchError))
                        throw new InvalidOperationException(matchError);
                    if (!matches)
                        throw new InvalidOperationException("The detected Ares client could not be attributed to the launcher. No further PLAY click was made.");
                    _startedGameClient = clients[0];
                }

                if (_startedGameClient is { } client)
                {
                    if (!clients.Contains(client))
                        throw new InvalidOperationException($"The Ares client PID={client.Id} disappeared during startup.");
                    if (!AresLauncherWindowService.TryFindVisibleGameWindow(client, out bool found, out _, out string windowError))
                        throw new InvalidOperationException($"Could not inspect Ares windows: {windowError}");
                    if (found)
                        return GameStartupObservation.WindowDetected;

                    if (firstNewProcessAtMs == null)
                    {
                        firstNewProcessAtMs = phaseTimer.ElapsedMilliseconds;
                        _log("[Launcher] A new Ares game process appeared; suppressing further PLAY clicks while its window initializes.");
                    }
                }

                if (firstNewProcessAtMs.HasValue)
                {
                    if (phaseTimer.ElapsedMilliseconds - firstNewProcessAtMs.Value >= GameWindowStartupGraceMs)
                        return GameStartupObservation.ProcessStartedWithoutWindow;
                }
                else if (phaseTimer.ElapsedMilliseconds >= initialWaitMs)
                {
                    return GameStartupObservation.NotStarted;
                }

                await DelayWithinGameStartupAsync(GameStartupCheckIntervalMs, overallTimer, token);
            }
        }

        private static int SelectLauncherProcessId(
            HashSet<int> processIdsBeforeLaunch,
            HashSet<int> currentProcessIds,
            int preferredProcessId,
            bool allowSingleExistingProcess)
        {
            if (preferredProcessId > 0 && currentProcessIds.Contains(preferredProcessId))
                return preferredProcessId;

            int[] newProcessIds = currentProcessIds.Except(processIdsBeforeLaunch).ToArray();
            if (newProcessIds.Length == 1)
                return newProcessIds[0];
            if (allowSingleExistingProcess && newProcessIds.Length == 0 && currentProcessIds.Count == 1)
                return currentProcessIds.First();

            return 0;
        }

        private void LogLauncherWindow(AresLauncherWindowInfo window, int processId)
        {
            _lastDetectedLauncherWindow = window;
            _log(
                $"[Launcher] Ares launcher detected. Process=Launcher.exe PID={processId}, " +
                $"HWND=0x{window.Handle.ToInt64():X}, title='{window.Title}'.");
            _log(
                $"[Launcher] Client origin=({window.ClientScreenBounds.X},{window.ClientScreenBounds.Y}), " +
                $"size={window.ClientScreenBounds.Width}x{window.ClientScreenBounds.Height}, " +
                $"window bounds={window.WindowScreenBounds}.");
        }

        private bool TryFindGameWindow(
            AresProcessIdentity client, out bool found, out AresLauncherWindowInfo window, out string reason)
        {
            found = false;
            window = default;
            if (!_aresLauncherWindowService.ProcessDetector.TryGetClient(client.Id, out var current, out reason))
                return false;
            if (current != client)
            {
                reason = $"The Ares client PID={client.Id} disappeared during login.";
                return false;
            }

            return AresLauncherWindowService.TryFindVisibleGameWindow(client, out found, out window, out reason);
        }

        private async Task<bool> CompleteGameStartupLoginAsync(
            AresProcessIdentity client,
            LoginCharacter loginCharacter,
            CancellationToken token)
        {
            string characterName = loginCharacter.ToDisplayName();
            string username = ResolveLoginUsername(loginCharacter);
            _log($"[Login] Step 1/8: selected {characterName}; username configured (password will not be logged).");
            token.ThrowIfCancellationRequested();
            if (TryFindGameWindow(client, out bool appeared, out var initialWindow, out _) && appeared)
                _aresLauncherWindowService.TryFocusGameWindow(initialWindow, client, out _, out _);

            _log("[Login] Step 2/8: waiting 15 seconds for the login screen.");
            await Task.Delay(GameLoginDelayMs, token);
            _log("[Login] Step 2/8 complete.");

            _log("[Login] Step 3/8: locating the new Ares game window.");
            if (!TryFindGameWindow(
                    client,
                    out bool gameWindowFound,
                    out AresLauncherWindowInfo gameWindow,
                    out string findReason))
            {
                _log($"[Login] Could not inspect the Ares game window; automatic login skipped. {findReason}");
                return false;
            }

            if (!gameWindowFound)
            {
                _log("[Login] The Ares game window was no longer visible; automatic login skipped.");
                return false;
            }

            _log(
                $"[Login] Step 3/8 complete: HWND=0x{gameWindow.Handle.ToInt64():X}, PID={gameWindow.ProcessId}, " +
                $"title='{gameWindow.Title}', client origin=({gameWindow.ClientScreenBounds.X},{gameWindow.ClientScreenBounds.Y}), " +
                $"size={gameWindow.ClientScreenBounds.Width}x{gameWindow.ClientScreenBounds.Height}.");

            _log("[Login] Step 4/8: waiting 500 ms before starting keyboard input.");
            await Task.Delay(500, token);

            _log("[Login] Step 5/8: typing the selected username.");
            if (!await TrySendGameInputAsync(gameWindow, client, "username", window =>
                    TypeLoginText(window, client, username, token), token))
                return false;
            _log("[Login] Step 5/8 complete: username typed.");

            _log("[Login] Step 6/8: pressing Tab.");
            if (!await TrySendGameInputAsync(gameWindow, client, "Tab", window =>
                    PressStartupKey(window, client, GameInput.VK_TAB, GameInput.SCAN_TAB, token), token))
                return false;
            _log("[Login] Step 6/8 complete: Tab pressed.");

            _log("[Login] Step 7/8: typing the password (value hidden).");
            if (!await TrySendGameInputAsync(gameWindow, client, "password", window =>
                    TypeLoginText(window, client, GameLoginPassword, token), token))
                return false;
            _log("[Login] Step 7/8 complete: password typed.");

            _log("[Login] Step 8/8: pressing Enter.");
            if (!await TrySendGameInputAsync(gameWindow, client, "login Enter", window =>
                    PressStartupKey(window, client, GameInput.VK_ENTER, GameInput.SCAN_ENTER, token), token))
                return false;
            _log("[Login] Step 8/8 complete: Enter pressed.");

            return await ClickPhoenixSelectionAsync(client, loginCharacter, token);
        }

        private async Task<bool> ClickPhoenixSelectionAsync(
            AresProcessIdentity process,
            LoginCharacter loginCharacter,
            CancellationToken token)
        {
            _log("[Login][Phoenix] Waiting 5 seconds for the selection screen.");
            await Task.Delay(PhoenixSelectionDelayMs, token);

            if (!TryFindGameWindow(
                    process,
                    out bool gameWindowFound,
                    out AresLauncherWindowInfo gameWindow,
                    out string findReason))
            {
                _log($"[Login] Could not inspect the Ares window for Phoenix selection. {findReason}");
                return false;
            }

            if (!gameWindowFound)
            {
                _log("[Login] The Ares window was not visible for Phoenix selection; five-click sequence skipped.");
                return false;
            }

            _log(
                $"[Login][Phoenix] Window HWND=0x{gameWindow.Handle.ToInt64():X}, PID={gameWindow.ProcessId}, " +
                $"title='{gameWindow.Title}', client origin=({gameWindow.ClientScreenBounds.X},{gameWindow.ClientScreenBounds.Y}), " +
                $"size={gameWindow.ClientScreenBounds.Width}x{gameWindow.ClientScreenBounds.Height}.");

            if (!await TryStartupClickSequenceAsync(
                    gameWindow, process, PhoenixSelectionOffsetX, PhoenixSelectionOffsetY, "Phoenix", token))
                return false;

            _log($"[Login][Phoenix] All {StartupClickCount} clicks dispatched. Waiting for the character selection screen.");
            return await DoubleClickCharacterSelectionPointAsync(process, loginCharacter, token);
        }

        internal static (int X, int Y) CharacterSelectionPoint(LoginCharacter character) =>
            character == LoginCharacter.EmpSpear
                ? (603, 421)
                : (CharacterSelectionOffsetX, CharacterSelectionOffsetY);

        private async Task<bool> DoubleClickCharacterSelectionPointAsync(
            AresProcessIdentity process,
            LoginCharacter loginCharacter,
            CancellationToken token)
        {
            _log("[Login][Character] Waiting 10 seconds for the character selection screen.");
            await Task.Delay(CharacterSelectionDelayMs, token);

            if (!TryFindGameWindow(
                    process,
                    out bool gameWindowFound,
                    out AresLauncherWindowInfo gameWindow,
                    out string findReason))
            {
                _log($"[Login] Could not inspect the Ares window for character selection. {findReason}");
                return false;
            }

            if (!gameWindowFound)
            {
                _log("[Login] The Ares window was not visible for character selection; five-click sequence skipped.");
                return false;
            }

            _log(
                $"[Login][Character] Window HWND=0x{gameWindow.Handle.ToInt64():X}, PID={gameWindow.ProcessId}, " +
                $"client origin=({gameWindow.ClientScreenBounds.X},{gameWindow.ClientScreenBounds.Y}), " +
                $"size={gameWindow.ClientScreenBounds.Width}x{gameWindow.ClientScreenBounds.Height}.");

            token.ThrowIfCancellationRequested();
            if (_aresLauncherWindowService.TryFocusGameWindow(gameWindow, process, out _, out _))
                SaveLoginStageScreenshot(process, "Character selection screen");

            var point = CharacterSelectionPoint(loginCharacter);
            if (!await TryStartupClickSequenceAsync(
                    gameWindow, process, point.X, point.Y, "Character", token))
                return false;

            _log($"[Login][Character] All {StartupClickCount} clicks dispatched. Waiting {CharacterEnterDelayMs} ms before Enter.");
            await Task.Delay(CharacterEnterDelayMs, token);
            if (!await TrySendGameInputAsync(gameWindow, process, "character Enter", window =>
                    PressStartupKey(window, process, GameInput.VK_ENTER, GameInput.SCAN_ENTER, token), token))
                return false;

            _log("[Login][Character] Enter pressed. Waiting 1 second before saving a result screenshot.");
            await Task.Delay(1_000, token);
            SaveLoginStageScreenshot(process, "After character selection click");
            _log("[Login] Startup input sequence complete.");
            return true;
        }

        private void SaveLoginStageScreenshot(AresProcessIdentity client, string stage)
        {
            try
            {
                using Bitmap? frame = AresLauncherWindowService.CaptureForegroundGameWindow(client);
                if (frame == null)
                {
                    _log($"[Login] Could not capture the foreground game window for the {stage} screenshot.");
                    return;
                }

                ScreenshotService.SaveLoginDiagnosticScreenshot(frame, stage, _log);
            }
            catch (Exception ex)
            {
                _log($"[Login] {stage} screenshot failed: {ex.Message}");
            }
        }

        private async Task<bool> TryStartupClickSequenceAsync(
            AresLauncherWindowInfo gameWindow,
            AresProcessIdentity client,
            int referenceX,
            int referenceY,
            string stepName,
            CancellationToken token)
        {
            for (int clickNumber = 1; clickNumber <= StartupClickCount; clickNumber++)
            {
                if (clickNumber > 1)
                    await Task.Delay(StartupClickIntervalMs, token);

                string action = $"{stepName} click {clickNumber}/{StartupClickCount}";
                if (!await TrySendGameInputAsync(gameWindow, client, action, window =>
                {
                    Rectangle bounds = window.ClientScreenBounds;
                    var position = new Point(
                        bounds.Left + (int)Math.Round(referenceX * (double)bounds.Width / LoginReferenceClientWidth),
                        bounds.Top + (int)Math.Round(referenceY * (double)bounds.Height / LoginReferenceClientHeight));
                    _log($"[Login][{stepName}] Click target ({position.X},{position.Y}), client bounds {bounds}.");
                    return _aresLauncherWindowService.TryLeftClick(window, position, 0, token, out string reason)
                        ? null : reason;
                }, token))
                    return false;
            }

            return true;
        }

        private Task<bool> TrySendGameInputAsync(
            AresLauncherWindowInfo window,
            AresProcessIdentity client,
            string action,
            Func<AresLauncherWindowInfo, string?> sendInput,
            CancellationToken token)
            => Task.Run(async () =>
            {
                var (focused, reason) = await _aresLauncherWindowService.FocusGameWindowForInputAsync(window, client, token);
                if (focused is not { } target)
                {
                    _log($"[Login] Could not send {action}. {reason}");
                    return false;
                }

                string? inputFailure = sendInput(target);
                if (inputFailure == null)
                    return true;

                _log($"[Login] {action} interrupted. {inputFailure}");
                return false;
            }, token);

        private string? TypeLoginText(
            AresLauncherWindowInfo window, AresProcessIdentity client, string text, CancellationToken token)
            => GameInput.TryTypeText(text, () => CanSendLoginKey(window, client, token))
                ? null : "The game window lost focus while typing.";

        private string? PressStartupKey(
            AresLauncherWindowInfo window, AresProcessIdentity client,
            byte key, byte scan, CancellationToken token)
        {
            if (!CanSendLoginKey(window, client, token))
                return "The game window lost focus before the key press.";

            GameInput.PressKey(key, scan);
            return null;
        }

        private bool CanSendLoginKey(
            AresLauncherWindowInfo window, AresProcessIdentity client, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return AresLauncherWindowService.IsInputWindowForeground(window) ||
                   _aresLauncherWindowService.TryFocusGameWindow(window, client, out _, out _);
        }

        private GameClientStartupResult Fail(string reason)
        {
            _log($"[Launcher] Startup failed: {reason}");
            SaveLauncherFailureScreenshot(reason);
            return new GameClientStartupResult(
                GameClientStartupStatus.Failed, StartedGameProcessId, reason, _startedGameClient, _launchRequest);
        }

        private void SaveLauncherFailureScreenshot(string reason)
        {
            if (_launcherFailureScreenshotAttempted)
                return;

            _launcherFailureScreenshotAttempted = true;
            if (_lastDetectedLauncherWindow is AresLauncherWindowInfo launcherWindow)
            {
                try
                {
                    System.Drawing.Bitmap? frame = _aresLauncherWindowService.CaptureClientArea(
                        launcherWindow,
                        out _,
                        out string captureReason);
                    if (frame != null)
                    {
                        string? savedPath;
                        using (frame)
                            savedPath = ScreenshotService.SaveLauncherDiagnosticScreenshot(frame, reason, _log);
                        if (savedPath != null)
                            return;
                    }

                    _log($"[Launcher] Could not capture launcher client area: {captureReason}");
                }
                catch (Exception ex)
                {
                    _log($"[Launcher] Launcher client screenshot failed: {ex.Message}");
                }
            }

            ScreenshotService.CaptureFullScreen("Launcher", _log, "[Launcher]");
        }

        private static async Task DelayWithinGameStartupAsync(
            int delayMs,
            Stopwatch overallTimer,
            CancellationToken token)
        {
            int remainingMs = OverallGameStartupTimeoutMs - (int)overallTimer.ElapsedMilliseconds;
            if (remainingMs <= 0)
                throw new TimeoutException($"Ares startup exceeded the {OverallGameStartupTimeoutMs / 1000}-second timeout.");

            await Task.Delay(Math.Min(delayMs, remainingMs), token);
            EnsureGameStartupHasTime(overallTimer);
        }

        private static void EnsureGameStartupHasTime(Stopwatch overallTimer)
        {
            if (overallTimer.ElapsedMilliseconds >= OverallGameStartupTimeoutMs)
                throw new TimeoutException($"Ares startup exceeded the {OverallGameStartupTimeoutMs / 1000}-second timeout.");
        }
    }
}
