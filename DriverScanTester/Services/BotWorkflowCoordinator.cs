using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Utils;

namespace DriverScanTester.Services
{
    /// <summary>
    /// Central coordinator of the bot workflow. The workflow is a linear FLOW of mixed
    /// steps defined by the profile (BotProfile.FlowSteps):
    ///   • Path      — walk a saved segment once (final waypoint or expected map)
    ///   • Repot     — teleport to city if needed, walk to the repot point (cycling the
    ///                 step's repot path pool), then sell items and buy potions
    ///   • Operation — run a named custom operation (see BotOperations)
    ///   • ExpLoop   — loop the hunting path until the repot conditions are met
    ///
    /// Steps are executed top to bottom and wrap around at the end, so the flow cycles
    /// indefinitely. When the ExpLoop step ends (repot conditions met or the player is in
    /// the city) the flow simply continues to the next step; the Repot step is what
    /// returns the bot to the city and refills. Any mix of steps can be arranged freely,
    /// e.g.:
    ///   Repot → Operation (talk to NPC) → Path (go to exp) → Operation → ExpLoop
    ///
    /// MovementSystem is used ONLY for movement. All flow decisions are made here.
    /// </summary>
    public class BotWorkflowCoordinator
    {
        #region Keyboard DLL

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, int dwExtraInfo);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern nint FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetClientRect(nint hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ClientToScreen(nint hWnd, ref POINT lpPoint);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        private const int KEYEVENTF_KEYUP = BotConstants.Keyboard.KeyEventKeyUp;

        #endregion

        private readonly GameMemoryService _memoryService;
        private readonly Func<short>? _getAttachedHpThreshold;
        private readonly RepotSystem _repotSystem;
        private readonly RepotDetectorService _repotDetector;
        private readonly SavedPathLoader _pathLoader;
        private readonly PathRunnerService _pathRunner;
        private readonly OperationRunnerService _operationRunner;
        private readonly PositionSyncService _positionSync;
        private readonly Action<string> _log;
        private readonly Action _focusGameWindow;

        private readonly BotProfile _profile;
        private AutoBuffController? _autoBuffController;

        /// <summary>
        /// LOOT PRIORITY weight relief: drinks surplus potions (white/red buffs → mana →
        /// HP) when the bag hits the weight limit, so the weight repot (town teleport) is
        /// only used once the potion stacks are at their keep values.
        /// </summary>
        private LootPriorityWeightDumpService? _weightDumpService;

        private CancellationTokenSource? _cts;
        private bool _isRunning;
        private volatile bool _stopRequested;
        private BotPhase _currentPhase = BotPhase.Idle;

        /// <summary>Index of the flow step currently being executed.</summary>
        private int _flowIndex;

        /// <summary>
        /// Index of the next repot path in the Repot step's RepotPaths pool.
        /// Each repot trip walks to the repot using the next path in the list and then
        /// advances (wrapping around), so different repot routes are used over time.
        /// </summary>
        private int _repotPathIndex;

        // Keep rotation history for each position-based repot step across visits to different starts.
        private readonly Dictionary<(BotFlowStep Step, int RouteIndex), long> _repotRouteLastUsed = new();
        private long _repotRouteUseCount;
        private (BotFlowStep Step, int RouteIndex)? _repotRouteRetry;

        /// <summary>
        /// Rotation index per flow step for its route group (<see cref="BotFlowStep.Routes"/>).
        /// Each time a step with a route group completes, its index advances (wrapping
        /// around), so a group like exp1 → exp2 → exp3 rotates one route per flow cycle.
        /// Steps with the same group size (e.g. a Repot step with repot1/2/3 and an
        /// ExpLoop step with exp1/2/3) stay in lockstep: cycle 1 uses repot1 + exp1,
        /// cycle 2 uses repot2 + exp2, etc.
        /// </summary>
        private readonly Dictionary<BotFlowStep, int> _stepRouteIndex = new();

        /// <summary>
        /// One-shot startup-entry context produced by the map-based startup detection in
        /// <see cref="StartAsync"/>. It is keyed to the ONE flow step + route selected for
        /// the initial resume, and is consumed by the first execution of exactly that route
        /// (where the route's entrance-coordinate start protection is replaced by a
        /// map-aware validated-position check). It never survives into retries, later route
        /// executions, repots or workflow cycles: an unrelated step execution discards it.
        /// Only Path / ExpLoop steps use it — the Repot step has its own in-city validation.
        /// </summary>
        private StartupRouteEntry? _startupRouteEntry;

        /// <summary>
        /// Human-readable description of the map-based startup selection applied by the
        /// current run. Empty when the detection did not select an action.
        /// </summary>
        public string StartupSelectionText { get; private set; } = "";

        internal StartupEntryOutcome? StartupEntryFailure { get; private set; }
        internal bool RepotStartUnconfirmed { get; private set; }

        /// <summary>
        /// The one flow step / route selected by the map-based startup detection.
        /// </summary>
        private sealed record StartupRouteEntry(BotFlowStep Step, int RouteIndex, int StartMapNumber);

        /// <summary>Consecutive repot-path failures. After 3 the workflow fails
        /// visibly instead of retrying forever (e.g. the player cannot move in the city).</summary>
        private int _moveToRepotRetryCount;

        /// <summary>Consecutive Path-step failures. After 3 the workflow fails visibly.</summary>
        private int _pathStepRetryCount;

        /// <summary>
        /// How long the workflow stops after the in-city unstuck limit (2 attempts) before it
        /// resets the failure bookkeeping and restarts from the Repot step. Default 10 min;
        /// tests override it to keep the regression suite fast.
        /// </summary>
        public int InCityStuckResetDelayMs { get; set; } = BotConstants.Repot.InCityStuckResetDelayMs;

        /// <summary>
        /// How long the workflow waits after the shop window closed in the middle of the
        /// repot (sell/buy) sequence before it restarts the whole profile cycle from the
        /// Repot step (exactly like an exp-triggered repot: teleport to city → repot point →
        /// open shop → sell → buy → back to the route).
        /// Default 1 minute; tests override it to keep the regression suite fast.
        /// </summary>
        public int ShopClosedRestartDelayMs { get; set; } = BotConstants.Repot.ShopClosedRestartDelayMs;

        /// <summary>
        /// Consecutive restarts caused by the shop window closing mid-repot. After the
        /// max the workflow fails visibly instead of restarting forever (e.g. the seller
        /// NPC scan keeps opening the wrong window).
        /// </summary>
        private int _shopClosedRepotRestartCount;

        /// <summary>
        /// Map + position where the last completed walk to the repot point left the
        /// character. The repot point is where the shop is, so a repot that has to be
        /// repeated while the character still stands there (shop window closed mid
        /// sequence, failed buy verification, ...) skips the repot-route walk instead of
        /// walking the route again from its first waypoint (i.e. all the way back across
        /// the town and then to the shop once more).
        /// </summary>
        private bool _hasRepotPoint;
        private BotFlowStep? _repotStepWithStorageVisit;
        private int _repotPointMap;
        private float _repotPointX;
        private float _repotPointY;

        private int _teleportRetryCount;
        private bool _repotRequiresTeleport;
        private readonly HashSet<int> _stepsAwaitingSuccessfulRetry = new();
        private const int MaxOperationRepotRestarts = 2;
        private readonly Dictionary<int, int> _operationRestarts = new();
        internal bool OperationRestartLimitReached { get; private set; }
        private bool _waitInTownBeforeRepot;

        /// <summary>
        /// Consecutive post-repot verification failures (potion counts below the
        /// profile buy targets after the shop buy). After the max the workflow
        /// fails visibly instead of retrying forever.
        /// </summary>
        private int _postRepotVerifyRetryCount;
        internal int PotionRetryDelayMs { get; set; } = BotConstants.Repot.PostRepotVerifyRetryDelayMs;
        internal int? PotionRecoveryStep { get; set; }
        internal bool PotionRecoveryExhausted { get; private set; }

        private (string Reason, DestinationValidationContext Destination, PositionSyncResult Position)? _routeStartFailure;

        internal int StartProtectionRecoveryRetryDelayMs { get; set; } =
            BotConstants.Delays.StartProtectionRecoveryRetryDelayMs;

        /// <summary>
        /// PositionSync result of the LAST town teleport performed by
        /// <see cref="TeleportToCity"/>. The in-city recovery uses its destination status
        /// to distinguish a verified town destination (which can legitimately be near the
        /// stuck location on the same map) from an unverified W response at the stuck spot.
        /// </summary>
        private PositionSyncResult? _lastTownTeleportSync;

        /// <summary>
        /// Player-marker detections since the last complete EXP loop. First incident gets
        /// the shorter cooldown; repeated incidents before natural repot get 30 minutes.
        /// </summary>
        private int _playerMarkerInterruptionsSinceFullExpCycle;

        private readonly SemaphoreSlim _potionInput = new(1, 1);

        /// <summary>Current phase of the bot workflow.</summary>
        public BotPhase CurrentPhase
        {
            get => _currentPhase;
            private set
            {
                if (_currentPhase == value) return;
                _currentPhase = value;
                _log($"[Coordinator] Phase changed to: {value}");
                OnPhaseChanged?.Invoke(value.ToString());
            }
        }

        private string _currentStepText = "";
        /// <summary>Human-readable description of the flow step currently being executed.</summary>
        public string CurrentStepText
        {
            get => _currentStepText;
            private set
            {
                if (_currentStepText == value) return;
                _currentStepText = value;
                OnCurrentStepChanged?.Invoke(value);
            }
        }

        /// <summary>Fires whenever CurrentPhase changes.</summary>
        public Action<string>? OnPhaseChanged { get; set; }

        /// <summary>Fires whenever the current flow step description changes.</summary>
        public Action<string>? OnCurrentStepChanged { get; set; }

        /// <summary>Fires whenever a full repot-&gt;exp cycle completes (with the new total).</summary>
        public Action<int>? OnCycleCompleted { get; set; }

        /// <summary>
        /// How many full repot-&gt;exp cycles the bot has completed in this run.
        /// Incremented each time an ExpLoop step finishes its hunting session and the
        /// flow advances (i.e. repot happened earlier in the flow, exp is now done).
        /// Resets on every workflow start (new coordinator instance per run).
        /// </summary>
        public int CompletedCycles { get; private set; }

        /// <summary>Fires when the workflow stops.</summary>
        public Action? OnStopped { get; set; }

        internal bool RecoverRuntimeFailures { get; init; }
        internal bool RefreshPositionAfterLogin { get; init; }

        /// <summary>Called when the heal monitor confirms that the player has died.</summary>
        public Action? OnPlayerDeathDetected { get; set; }

        // ── Death recovery ──
        // A confirmed character death is a RECOVERABLE workflow event: the coordinator releases
        // inputs, keeps itself alive, waits five minutes, teleports to town and restarts the whole
        // profile. It is never routed into the global shutdown path.
        private readonly object _deathGate = new();
        private CancellationTokenSource? _deathCts;
        private bool _deathRecoveryRequested;
        private DateTime _deathDetectedAtUtc = DateTime.MinValue;
        private DateTime _deathRecoveryDueUtc = DateTime.MinValue;

        /// <summary>
        /// Death recovery wait (ms). Production uses the five-minute
        /// <see cref="BotConstants.DeathRecovery.WaitMs"/>; tests set a short value so the
        /// real workflow can be exercised without waiting.
        /// </summary>
        public int DeathRecoveryWaitMs { get; set; } = BotConstants.DeathRecovery.WaitMs;

        /// <summary>Additional revival recheck wait (ms) used while HP still reads zero.</summary>
        public int DeathRecoveryRevivalRecheckWaitMs { get; set; } = BotConstants.DeathRecovery.RevivalRecheckWaitMs;

        /// <summary>Poll interval (ms) between two zero-HP checks while waiting for revival.</summary>
        public int DeathRecoveryRevivalPollMs { get; set; } = BotConstants.DeathRecovery.RevivalPollMs;

        /// <summary>Number of town-teleport attempts performed by the death recovery.</summary>
        public int DeathRecoveryTownTeleportAttempts { get; set; } = BotConstants.DeathRecovery.TownTeleportAttempts;

        /// <summary>Delay (ms) between two town-teleport attempts performed by the death recovery.</summary>
        public int DeathRecoveryTownTeleportRetryDelayMs { get; set; } = BotConstants.DeathRecovery.TownTeleportRetryDelayMs;

        /// <summary>True once a confirmed death requested recovery (until the recovery completes).</summary>
        public bool IsDeathRecoveryRequested
        {
            get { lock (_deathGate) return _deathRecoveryRequested; }
        }

        /// <summary>
        /// True while the death recovery owns the workflow (requested or executing). Used by the
        /// host to suppress movement-derived "unresponsive game" shutdowns during the wait.
        /// </summary>
        public bool IsDeathRecoveryActive =>
            IsDeathRecoveryRequested || CurrentPhase == BotPhase.DeathRecovery;

        /// <summary>Reads the live UI setting for stopping on a confirmed other-player marker.</summary>
        public Func<bool>? ShouldStopOnOtherPlayerDetected { get; set; }

        /// <summary>Whether the coordinator is running.</summary>
        public bool IsRunning => _isRunning;

        public string MobGroupingStatus => _pathRunner.CurrentMovement?.MobGroupingStatus ?? "Idle";

        /// <summary>The active profile.</summary>
        public BotProfile ActiveProfile => _profile;

        /// <summary>
        /// Shared pause switch (set by MainViewModel). While paused the workflow holds
        /// its position: flow index, route rotation and retry counters are kept, so
        /// resume continues with the same step. Null = never paused.
        /// </summary>
        public BotPauseController? PauseController { get; set; }

        /// <summary>
        /// Test/extensibility seam for the town teleport. Production leaves this null and
        /// the real key injection + arrival wait runs. When set, it replaces ONLY the
        /// input/arrival phase of <see cref="TeleportToCity"/>; the post-teleport
        /// position synchronization still runs through
        /// <see cref="PositionSyncService"/>. Returns true when the town was reached.
        /// </summary>
        public Func<CancellationToken, Task<bool>>? TownTeleportOverride { get; set; }

        /// <summary>Deposits the items below the first inventory row and reports whether the deposit completed.</summary>
        public Func<CancellationToken, Task<bool>>? DropItemsToStorageHouseAsync { get; set; }

        internal BotOperations.OperationDelegate? OperationOverride { get; set; }

        internal Func<CancellationToken, Task<bool>>? ExpPathOverride { get; set; }
        internal Func<CancellationToken, Task>? ExpPollDelayOverride { get; set; }
        internal Func<DateTime> ExpRepotUtcNow { get; set; } = () => DateTime.UtcNow;

        private bool _pauseLogged;

        /// <summary>
        /// Releases held movement/combat inputs immediately (called on Pause so the
        /// character halts instead of running while the loops suspend).
        /// </summary>
        public void RequestPauseInputRelease()
        {
            try { _pathRunner.CurrentMovement?.CancelMobGrouping("workflow paused"); } catch { }
            try { _pathRunner.CurrentMovement?.StopMoving(); } catch { }
            try { _pathRunner.CurrentMovement?.ReleaseCombatKeys(); } catch { }
        }

        /// <summary>
        /// Entry point for a confirmed character death (invoked by the workflow's own heal
        /// monitor; also callable by hosts). It only MARKS the death and stops the current child
        /// work — it never stops the coordinator. The workflow loop performs the recovery
        /// (wait → town teleport → restart the whole profile).
        ///
        /// Repeated observations of the same death are ignored so the countdown starts exactly
        /// once and no duplicate recovery task is created.
        /// </summary>
        public void NotifyPlayerDeathDetected()
        {
            if (!_isRunning)
            {
                _log("[DeathRecovery] Death reported while the workflow is not running — no recovery started.");
                return;
            }

            lock (_deathGate)
            {
                if (_deathRecoveryRequested)
                    return;

                _deathRecoveryRequested = true;
                _deathDetectedAtUtc = DateTime.UtcNow;
                _deathRecoveryDueUtc = _deathDetectedAtUtc.AddMilliseconds(Math.Max(0, DeathRecoveryWaitMs));

                // Cancel ONLY the current child work (movement/loot/exp route). The workflow
                // token is untouched, so the coordinator and the active profile survive.
                try { _deathCts?.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            _log("[DeathRecovery] Death confirmed.");

            // Release every bot input (3 / W / A / D) and stop the current child work. Each
            // step is independent so one failing cleanup can never keep a key held or prevent
            // the death recovery from taking over.
            try { _pathRunner.CurrentMovement?.CancelMobGrouping("death recovery"); }
            catch (Exception ex) { _log($"[DeathRecovery] Grouping release failed: {ex.Message}"); }
            try { _pathRunner.CurrentMovement?.StopMoving(); }
            catch (Exception ex) { _log($"[DeathRecovery] Movement key release failed: {ex.Message}"); }
            try { _pathRunner.CurrentMovement?.ReleaseCombatKeys(); }
            catch (Exception ex) { _log($"[DeathRecovery] Combat key release failed: {ex.Message}"); }
            try { _pathRunner.Stop(); }
            catch (Exception ex) { _log($"[DeathRecovery] Child work cancellation failed: {ex.Message}"); }
            _log("[DeathRecovery] Active actions released.");

            try
            {
                OnPlayerDeathDetected?.Invoke();
            }
            catch (Exception ex)
            {
                _log($"[DeathRecovery] External death handler failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Pause checkpoint: suspends the workflow in place until resumed. Flow state
        /// (step index, route rotation, retry counters) is preserved.
        /// </summary>
        private async Task WaitIfPausedAsync(CancellationToken token)
        {
            if (PauseController == null || !PauseController.IsPaused) return;
            if (!_pauseLogged)
            {
                _log("[Coordinator] Paused — holding workflow position.");
                _pauseLogged = true;
            }
            RequestPauseInputRelease();
            await PauseController.WaitIfPausedAsync(token);
            if (!token.IsCancellationRequested)
            {
                _log("[Coordinator] Resumed — continuing workflow.");
                _focusGameWindow();
            }
            _pauseLogged = false;
        }

        /// <summary>Delay whose countdown freezes while paused (see BotPauseController).</summary>
        private Task PausableDelayAsync(int millisecondsDelay, CancellationToken token)
            => PauseController != null
                ? PauseController.PausableDelayAsync(millisecondsDelay, token)
                : Task.Delay(millisecondsDelay, token);

        // ======================== Constructor ========================

        /// <summary>
        /// Profile-based constructor. The profile carries the whole flow (FlowSteps)
        /// plus the repot thresholds and potion buy targets.
        /// </summary>
        public BotWorkflowCoordinator(
            GameMemoryService memoryService,
            RepotSystem repotSystem,
            RepotDetectorService repotDetector,
            SavedPathLoader pathLoader,
            PathRunnerService pathRunner,
            OperationRunnerService operationRunner,
            BotProfile profile,
            Action<string> log,
            Action focusGameWindow,
            PositionSyncService? positionSync = null,
            Func<short>? getAttachedHpThreshold = null)
        {
            _memoryService = memoryService;
            _getAttachedHpThreshold = getAttachedHpThreshold;
            _repotSystem = repotSystem;
            _repotDetector = repotDetector;
            _pathLoader = pathLoader;
            _pathRunner = pathRunner;
            _operationRunner = operationRunner;
            _profile = profile;
            _log = log;
            _focusGameWindow = focusGameWindow;
            _positionSync = positionSync ?? new PositionSyncService(
                memoryService, log, focusGameWindow,
                wKeyCameraController: pathRunner.WCameraController);

            ApplyClassRepotSettings();

            // Weight-based repot only applies with loot priority selected in the profile:
            // loot fills the bag up to the weight limit, so reaching it means it is time
            // to repot. Without loot priority the bot just exp's as the profile states
            // and weight never forces a repot.
            _repotDetector.WeightRepotEnabled = profile.LootPriority;

        }

        /// <summary>Refresh settings from the live player class before repot checks and purchases.</summary>
        internal void ApplyClassRepotSettings()
        {
            var settings = _profile.GetRepotSettings(_memoryService.GetPlayerClass());
            _repotDetector.MinHpPotions = settings.MinHpPotions;
            _repotDetector.MinManaPotions = settings.MinManaPotions;
            _repotDetector.MaxWeightRatio = settings.MaxWeightRatio;
            _repotDetector.MaxWeightValue = settings.MaxWeightValue;
            _repotDetector.MinMana = settings.MinMana;
            _repotSystem.HpBuyTarget = settings.HpBuyTarget;
            _repotSystem.ManaBuyTarget = settings.ManaBuyTarget;
            _repotSystem.RedBuyTarget = settings.RedBuyTarget;
            _repotSystem.WhiteBuyTarget = settings.WhiteBuyTarget;
        }

        // ======================== Lifecycle ========================

        /// <summary>
        /// Logs the class detected in memory once per workflow start. The value is read from
        /// <see cref="BotConstants.MemoryOffsets.CurrentClassPlayer"/> and is informational
        /// only — no behaviour branches on it yet.
        /// </summary>
        private void LogPlayingClass()
        {
            PlayerClass playerClass = _memoryService.GetPlayerClass();
            if (playerClass == PlayerClass.Unknown)
            {
                if (_memoryService.TryGetPlayerClass(out int rawValue))
                    _log($"[Class] Playing class could not be recognized (raw value {rawValue}).");
                else
                    _log("[Class] Playing class could not be read (player pointer or class value unavailable).");
                return;
            }

            _log($"[Class] Playing class detected: {playerClass} (raw value {(int)playerClass}).");
        }

        /// <summary>
        /// Starts the workflow loop.
        /// </summary>
        public async Task StartAsync(CancellationToken startupToken = default, Action? onStarted = null)
        {
            startupToken.ThrowIfCancellationRequested();
            if (_isRunning)
            {
                _log("[Coordinator] Already running.");
                return;
            }

            _isRunning = true;
            _stopRequested = false;
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(startupToken);
            _cts = runCts;
            var token = runCts.Token;
            Task? healTask = null;
            try
            {
                token.ThrowIfCancellationRequested();
                ResetWorkflowExecution();
                _operationRestarts.Clear();
                OperationRestartLimitReached = false;
                PotionRecoveryExhausted = false;
                StartupSelectionText = "";
                StartupEntryFailure = null;
                RepotStartUnconfirmed = false;
                _positionSync.Reset();
                ResetDeathRecoveryState(createNewCancellationSource: true);

                if (_profile.StorageHouseEnabled && !_profile.DryRunRepot && DropItemsToStorageHouseAsync == null)
                {
                    _log("[Storage House] The profile enables Storage House, but the deposit procedure is not configured.");
                    StartupEntryFailure = StartupEntryOutcome.Failed;
                    CurrentPhase = BotPhase.Failed;
                    return;
                }

                _focusGameWindow();
                _log("[Coordinator] Workflow started.");
                _log($"[Coordinator] Profile: {_profile.Name}");
                LogPlayingClass();
                LogFlowPlan();

                // ── Auto potion drinking ──
                var healSystem = new HealManaSystem(_memoryService, _log, _getAttachedHpThreshold)
                {
                    // A confirmed death is handed to the coordinator's death recovery, never to a
                    // global shutdown. The heal monitor latches one notification per death episode.
                    Profile = _profile,
                    PlayerDeathDetected = NotifyPlayerDeathDetected
                };
                var (hpThreshold, manaThreshold) = healSystem.GetPotionThresholds();
                _log($"[HealMana] Auto-drink enabled: HP < {hpThreshold} → key 1, Mana < {manaThreshold} → key 2.");

                _autoBuffController = AutoBuffController.Create(_profile, _log);
                // ── Map-based startup action detection (exactly once per explicit start) ──
                // Only this StartAsync path runs the detection: normal loop iterations,
                // repot, recovery, pause/resume and flow wrapping never do.
                StartupEntryOutcome startupEntry;
                if (PotionRecoveryStep is int repotIndex)
                {
                    if (repotIndex < 0 || repotIndex >= _profile.FlowSteps.Count ||
                        _profile.FlowSteps[repotIndex].Type != BotFlowStepType.Repot)
                    {
                        _log("[Repot] The recovery Repot step is missing from the profile.");
                        StartupEntryFailure = StartupEntryOutcome.Failed;
                        CurrentPhase = BotPhase.Failed;
                        return;
                    }
                    _flowIndex = repotIndex;
                    StartupSelectionText = $"Repot after game restart at step {repotIndex + 1}";
                    _log($"[Repot] {StartupSelectionText}. Starting a fresh purchase cycle.");
                    startupEntry = StartupEntryOutcome.Selected;
                }
                else
                    startupEntry = await ApplyStartupSelectionAsync(token);
                if (startupEntry != StartupEntryOutcome.Selected)
                {
                    if (!token.IsCancellationRequested && !_stopRequested)
                    {
                        StartupEntryFailure = startupEntry;
                        _log("[Startup] The bot will not start: the startup action selection did not resolve a safe entry.");
                        CurrentPhase = BotPhase.Failed;
                    }
                    return;
                }

                if (!_repotRequiresTeleport && !PotionRecoveryStep.HasValue)
                    _log("[StartProtection] Map-based startup entry in effect — the selected action's map and position were validated. Normal route protection stays active.");

                healTask = Task.Run(async () =>
                {
                    try
                    {
                        while (!token.IsCancellationRequested && healSystem != null)
                        {
                            if (PauseController?.IsPaused == true)
                            {
                                await PauseController.WaitIfPausedAsync(token);
                                if (token.IsCancellationRequested) break;
                                continue;
                            }
                            bool allowPotionInput = _potionInput.Wait(0);
                            try
                            {
                                await healSystem.Update(token, allowPotionInput);
                            }
                            finally
                            {
                                if (allowPotionInput)
                                    _potionInput.Release();
                            }
                            await PausableDelayAsync(100, token); // Update rate for heal/mana
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        _log($"[HealMana] Error: {ex.Message}");
                    }
                }, token);

                token.ThrowIfCancellationRequested();
                onStarted?.Invoke();
                await RunWorkflowLoop(token);
            }
            catch (BotStopRequestedException ex)
            {
                // An input safety check stopped the workflow, for example when an NPC
                // scan lost the game window. Automatic runs hand this to crash recovery.
                _log($"[Coordinator] Bot stop requested: {ex.Message}");
                CurrentPhase = RecoverRuntimeFailures ? BotPhase.Failed : BotPhase.Stopping;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _log("[Coordinator] Workflow cancelled.");
            }
            catch (Exception ex)
            {
                _log($"[Coordinator] Unhandled error: {ex.Message}");
                CurrentPhase = BotPhase.Failed;
            }
            finally
            {
                try
                {
                    try
                    {
                        runCts.Cancel();
                        _pathRunner.Stop();
                    }
                    finally
                    {
                        _autoBuffController = null;
                        if (healTask != null)
                        {
                            try { await healTask; }
                            catch (OperationCanceledException) { }
                        }
                        _pathRunner.WCameraController?.EndSession();
                    }
                }
                finally
                {
                    _isRunning = false;
                    if (IsDeathRecoveryRequested)
                    {
                        // Clear the death recovery latch so the next run starts fresh.
                        ResetDeathRecoveryState(createNewCancellationSource: false);
                        if (!_stopRequested)
                            _log("[DeathRecovery] Death recovery cancelled by the workflow stop.");
                    }
                    if (_stopRequested)
                        CurrentPhase = BotPhase.Stopping;
                    else if (CurrentPhase is not (BotPhase.Failed or BotPhase.Stopping or BotPhase.RestartingForRepot))
                        CurrentPhase = BotPhase.Idle;
                    _log("[Coordinator] Workflow stopped.");
                    OnStopped?.Invoke();
                }
            }
        }

        /// <summary>
        /// Stops the workflow gracefully.
        /// </summary>
        public void Stop()
        {
            // Latch the workflow stop before cancelling; the runner's finally must not
            // race the phase back to Idle while movement/input cleanup is underway.
            _stopRequested = true;
            // Cancel and latch movement before logging/phase notifications can hand
            // control to another callback. Recovery input is unable to start after this point.
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            _pathRunner.Stop();
            CurrentPhase = BotPhase.Stopping;
            _log("[Coordinator] Stopping...");
            _pathRunner.WCameraController?.EndSession();
        }

        private void LogFlowPlan()
        {
            var steps = _profile.FlowSteps;
            if (steps == null || steps.Count == 0)
            {
                _log("[Coordinator]   Flow: no steps configured!");
                return;
            }
            _log($"[Coordinator]   Flow ({steps.Count} steps):");
            for (int i = 0; i < steps.Count; i++)
            {
                _log($"[Coordinator]     {i + 1}. {DescribeStep(steps[i])}");
            }
        }

        // ======================== Main Loop ========================

        /// <summary>
        /// Drives the linear flow: executes the current step; on success advances to the
        /// next step (wrapping around at the end). Steps that return false handled the
        /// flow position themselves (e.g. a failed Path step restarted the flow).
        /// </summary>
        /// <summary>
        /// Resets the death-recovery latch and, when requested, creates a FRESH death-cancellation
        /// source for the next episode. The workflow token is never reused after it was cancelled
        /// for a death, and a cancelled death token is never reused for the subsequent workflow.
        /// </summary>
        private void ResetDeathRecoveryState(bool createNewCancellationSource)
        {
            lock (_deathGate)
            {
                _deathRecoveryRequested = false;
                _deathDetectedAtUtc = DateTime.MinValue;
                _deathRecoveryDueUtc = DateTime.MinValue;

                CancellationTokenSource? previous = _deathCts;
                _deathCts = createNewCancellationSource ? new CancellationTokenSource() : null;
                try { previous?.Dispose(); }
                catch (ObjectDisposedException) { }
            }
        }

        /// <summary>Token cancelled when a confirmed death must abort the current child work.</summary>
        private CancellationToken DeathRecoveryCancellationToken
        {
            get { lock (_deathGate) return _deathCts?.Token ?? CancellationToken.None; }
        }

        /// <summary>
        /// Reads the verified death/revival state: returns true when a trustworthy answer exists
        /// and reports whether the character is alive. A zero HP read with an unreadable max HP
        /// is NOT treated as a confirmed death.
        /// </summary>
        private bool TryReadPlayerVitals(out bool alive, out string detail)
        {
            alive = false;
            var heal = _memoryService.GetHealManaValues();
            MaxHpManaReadResult maxStats = _memoryService.GetMaxHpMana();

            if (!heal.value1.HasValue)
            {
                detail = "current HP read failed";
                return false;
            }

            if (!maxStats.MaxHpReadSucceeded || maxStats.MaxHp <= 0)
            {
                detail = $"current HP={heal.value1.Value} but max HP is unreadable";
                return false;
            }

            alive = heal.value1.Value > 0;
            detail = $"HP={heal.value1.Value}/{maxStats.MaxHp}";
            return true;
        }

        /// <summary>
        /// Recoverable death workflow (the single authoritative owner of death recovery):
        ///   wait → verify revival/session → town teleport via the existing mechanism → verify
        ///   town arrival → reset the ACTIVE profile to its first action → continue the normal
        ///   flow (Repot → paths → ExpLoop).
        /// It never resumes the pre-death combat/waypoint queue and it never invokes the global
        /// stop. While the character still reads dead, no teleport and no profile restart is
        /// reported as successful (bounded, explicitly logged waits only).
        /// </summary>
        private async Task RunDeathRecoveryAsync(CancellationToken token)
        {
            DateTime detectedAt;
            DateTime dueAt;
            lock (_deathGate)
            {
                detectedAt = _deathDetectedAtUtc;
                dueAt = _deathRecoveryDueUtc;
            }
            if (detectedAt == DateTime.MinValue)
                detectedAt = DateTime.UtcNow;
            if (dueAt == DateTime.MinValue)
                dueAt = detectedAt.AddMilliseconds(Math.Max(0, DeathRecoveryWaitMs));

            CurrentPhase = BotPhase.DeathRecovery;
            CurrentStepText = "Death recovery · waiting for revival, then town teleport and profile restart";

            _log($"[DeathRecovery] Waiting {Math.Max(0, DeathRecoveryWaitMs) / 1000.0:F0} seconds before restart " +
                 $"(detected {detectedAt:HH:mm:ss}, recovery due {dueAt:HH:mm:ss}).");

            try
            {
                await PausableDelayAsync(Math.Max(0, DeathRecoveryWaitMs), token);
                _log("[DeathRecovery] Wait completed.");

                // 1. Verify the game/session is accessible and the character is actually revived
                //    before any game input is issued. Still-dead/unreadable states are handled
                //    explicitly with bounded waits — never with combat and never with a teleport.
                int rechecks = 0;
                int extraWaits = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();

                    bool readable = TryReadPlayerVitals(out bool alive, out string vitals);
                    if (readable && alive)
                    {
                        _log($"[DeathRecovery] Player revived ({vitals}) — proceeding with the recovery sequence.");
                        break;
                    }

                    string state = readable ? vitals : $"unreadable: {vitals}";

                    int waitMs;
                    if (rechecks < BotConstants.DeathRecovery.MaxRevivalRecheckRounds)
                    {
                        waitMs = rechecks == 0
                            ? Math.Max(0, DeathRecoveryRevivalPollMs)
                            : Math.Max(0, DeathRecoveryRevivalRecheckWaitMs);
                        rechecks++;
                        _log($"[DeathRecovery] Player is still dead after the wait ({state}) — waiting " +
                             $"{waitMs / 1000.0:F0}s for revival (recheck {rechecks}/{BotConstants.DeathRecovery.MaxRevivalRecheckRounds}).");
                    }
                    else
                    {
                        extraWaits++;
                        if (extraWaits > BotConstants.DeathRecovery.MaxAdditionalDeathWaits)
                        {
                            _log("[DeathRecovery] Revival was not observed after every bounded wait.");
                            ResetDeathRecoveryState(createNewCancellationSource: true);
                            CurrentPhase = BotPhase.Failed;
                            return;
                        }

                        waitMs = Math.Max(0, DeathRecoveryWaitMs);
                        _log($"[DeathRecovery] Player is still dead ({state}) — staying in death recovery; " +
                             $"waiting another {waitMs / 1000.0:F0}s (extra wait {extraWaits}/{BotConstants.DeathRecovery.MaxAdditionalDeathWaits}).");
                    }

                    await PausableDelayAsync(waitMs, token);
                }

                // 2. Town teleport through the existing mechanism (profile teleport key = 8).
                bool arrivedInCity;
                if (_memoryService.GetIsInCity())
                {
                    _log("[DeathRecovery] Player is already in the city — skipping the town teleport.");
                    arrivedInCity = true;
                }
                else
                {
                    arrivedInCity = false;
                    for (int attempt = 1; attempt <= DeathRecoveryTownTeleportAttempts; attempt++)
                    {
                        token.ThrowIfCancellationRequested();
                        _log($"[DeathRecovery] Town teleport attempt {attempt}/{DeathRecoveryTownTeleportAttempts} " +
                             $"using teleport key {_profile.TeleportKey}.");

                        bool positionValidated = await TeleportToCity(token);
                        if (token.IsCancellationRequested)
                            return;

                        bool inCity = _memoryService.GetIsInCity();
                        if (positionValidated && inCity)
                        {
                            arrivedInCity = true;
                            _log("[DeathRecovery] Town arrival verified.");
                            break;
                        }

                        _log($"[DeathRecovery] Town arrival NOT verified (PositionValidated={positionValidated}, InCity={inCity}) " +
                             $"— attempt {attempt}/{DeathRecoveryTownTeleportAttempts} failed.");
                        if (attempt < DeathRecoveryTownTeleportAttempts)
                        {
                            await PausableDelayAsync(DeathRecoveryTownTeleportRetryDelayMs, token);
                        }
                    }
                }

                if (!arrivedInCity)
                {
                    _log("[DeathRecovery] Town teleport could not be verified, so the profile is NOT restarted on this client.");
                    ResetDeathRecoveryState(createNewCancellationSource: true);
                    CurrentPhase = BotPhase.Failed;
                    return;
                }

                // 3. Restart the COMPLETE active profile from its first action. The pre-death
                //    combat context and waypoint queue are discarded (PathRunner already stopped
                //    the MovementSystem; the next step creates a fresh one from its route file).
                //    The user-start map detection is deliberately NOT used here.
                ResetWorkflowExecution();

                int stepCount = _profile.FlowSteps?.Count ?? 0;
                string firstStep = stepCount > 0 ? DescribeStep(_profile.FlowSteps[0]) : "(no flow steps)";
                _log($"[DeathRecovery] Profile '{_profile.Name}' reset to its first action (1/{stepCount}: {firstStep}). " +
                     "The normal repot/path/exp flow runs again; the pre-death waypoint queue is not resumed.");

                // Fresh death-cancellation source for the next episode; the workflow token itself
                // was never cancelled, so the coordinator stays alive.
                ResetDeathRecoveryState(createNewCancellationSource: true);
                CurrentPhase = BotPhase.Idle;
                _log("[DeathRecovery] Recovery complete — restarting the workflow.");
            }
            catch (OperationCanceledException)
            {
                // Manual stop (or a global stop) during the countdown: no automatic restart.
                _log("[DeathRecovery] Recovery interrupted by stop/cancellation — no automatic restart.");
            }
        }

        // Keep the validated position and the workflow cancellation token across
        // recovery. The next action starts in the same coordinator loop.
        private void ResetWorkflowExecution()
        {
            _repotPathIndex = 0;
            _repotRouteLastUsed.Clear();
            _repotRouteUseCount = 0;
            _stepRouteIndex.Clear();
            _stepsAwaitingSuccessfulRetry.Clear();
            ResetStepExecution();
            _flowIndex = 0;
        }

        private void ResetStepExecution()
        {
            _repotStepWithStorageVisit = null;
            _repotRouteRetry = null;
            _routeStartFailure = null;
            _startupRouteEntry = null;
            _moveToRepotRetryCount = 0;
            _pathStepRetryCount = 0;
            _teleportRetryCount = 0;
            _repotRequiresTeleport = false;
            _waitInTownBeforeRepot = false;
            _postRepotVerifyRetryCount = 0;
            _playerMarkerInterruptionsSinceFullExpCycle = 0;
        }

        private bool RestartFromRepot(string reason, bool duringStartup = false, bool skipRepeatCooldown = false)
        {
            if (_stopRequested || IsDeathRecoveryRequested)
                return false;

            var steps = _profile.FlowSteps;
            int repotIndex = steps?.FindIndex(step => step?.Type == BotFlowStepType.Repot &&
                step.RepotPaths?.Any(route => !string.IsNullOrWhiteSpace(route?.PathFile)) == true) ?? -1;
            if (repotIndex < 0)
            {
                _log($"[Recovery] {reason}. The profile has no configured Repot route.");
                CurrentPhase = BotPhase.Failed;
                return false;
            }

            ResetStepExecution();
            bool repeatedFailure = !duringStartup && !_stepsAwaitingSuccessfulRetry.Add(_flowIndex);
            _waitInTownBeforeRepot = repeatedFailure && !skipRepeatCooldown;
            if (_waitInTownBeforeRepot)
                _log($"[Recovery] Step {_flowIndex + 1} failed again before completing. A cooldown will start after town arrival.");
            _hasRepotPoint = false;
            _shopClosedRepotRestartCount = 0;
            RepotStartUnconfirmed = false;
            _flowIndex = repotIndex;
            _repotRequiresTeleport = true;
            CurrentPhase = BotPhase.Repot;
            _log($"[Recovery] {reason}. Restarting from Repot step {repotIndex + 1} with a town teleport.");
            return true;
        }

        private async Task RunWorkflowLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                await WaitIfPausedAsync(token);
                if (token.IsCancellationRequested) break;

                if (CurrentPhase == BotPhase.Stopping || _stopRequested)
                    break;

                // ── Recoverable death recovery (highest priority) ──
                // The current child work was already cancelled by NotifyPlayerDeathDetected.
                // The coordinator stays alive: wait, verify revival, teleport to town and restart
                // the whole active profile from its first action.
                if (IsDeathRecoveryRequested)
                {
                    await RunDeathRecoveryAsync(token);
                    if (token.IsCancellationRequested) break;
                    continue;
                }

                if (CurrentPhase is BotPhase.Failed or BotPhase.RestartingForRepot)
                    return;

                var steps = _profile.FlowSteps;
                if (steps == null || steps.Count == 0)
                {
                    _log("[Coordinator] No flow steps configured. Failing.");
                    CurrentPhase = BotPhase.Failed;
                    continue;
                }

                if (_flowIndex < 0 || _flowIndex >= steps.Count)
                    _flowIndex = 0;

                var step = steps[_flowIndex];
                CurrentStepText = $"Step {_flowIndex + 1}/{steps.Count} · {DescribeStep(step)}";
                CurrentPhase = PhaseForStep(step);

                _log($"[Coordinator] Executing flow step {_flowIndex + 1}/{steps.Count}: {DescribeStep(step)}");

                bool advance = await ExecuteFlowStepAsync(step, token);
                if (token.IsCancellationRequested)
                    break;

                // A death during the step makes its result meaningless: never advance the flow
                // or count a failure — the loop top performs the death recovery instead.
                if (IsDeathRecoveryRequested)
                {
                    _routeStartFailure = null;
                    continue;
                }

                if (_routeStartFailure is { } failure)
                {
                    _routeStartFailure = null;
                    await RecoverRouteStartAsync(failure.Reason, failure.Destination, failure.Position, token);
                    continue;
                }

                if (advance)
                {
                    _repotStepWithStorageVisit = null;
                    _stepsAwaitingSuccessfulRetry.Remove(_flowIndex);
                    _flowIndex++;
                }
                // When !advance the step already moved _flowIndex itself (e.g. a failed
                // Path step restarted the flow from the beginning, or the step failed).

                await PausableDelayAsync(BotConstants.Delays.WorkflowMainLoopMs, token);
            }
        }

        // ======================== Flow Step Execution ========================

        /// <summary>
        /// Executes one flow step. Returns true when the flow should advance to the next
        /// step; false when the step handled the flow position itself (restart/failure).
        /// </summary>
        private async Task<bool> ExecuteFlowStepAsync(BotFlowStep step, CancellationToken token)
        {
            await WaitIfPausedAsync(token);
            if (token.IsCancellationRequested) return false;

            // The startup entry exception belongs to exactly one route execution. If the flow
            // position points somewhere else, drop it instead of carrying it forward.
            DropForeignStartupRouteEntry(step);

            switch (step.Type)
            {
                case BotFlowStepType.Path:
                    return await ExecutePathStepAsync(step, token);
                case BotFlowStepType.Repot:
                    return await ExecuteRepotStepAsync(step, token);
                case BotFlowStepType.Operation:
                    return await ExecuteOperationStepAsync(step, token);
                case BotFlowStepType.ExpLoop:
                    return await ExecuteExpLoopStepAsync(step, token);
                default:
                    _log($"[Coordinator] Unknown flow step type '{step.Type}'. Failing.");
                    CurrentPhase = BotPhase.Failed;
                    return false;
            }
        }

        /// <summary>
        /// Path step: runs one saved segment once (final waypoint or expected map).
        /// When the step has a route group (<see cref="BotFlowStep.Routes"/>), the next
        /// route of the group is used on every execution (rotating per flow cycle).
        /// </summary>
        private async Task<bool> ExecutePathStepAsync(BotFlowStep step, CancellationToken token)
        {
            var pool = GetRoutePool(step);
            if (pool == null)
            {
                _log("[Path] Path step has no route configured. Failing.");
                CurrentPhase = BotPhase.Failed;
                return false;
            }

            var (route, routeIndex) = GetCurrentRoute(step, pool);
            _log($"[Path] Using route {routeIndex + 1}/{pool.Count} — '{route.PathFile}'.");

            if (IsStartupRouteEntry(step, routeIndex))
            {
                // Initial resume of the map the user started the bot on: map + validated
                // position only, the configured entrance coordinates are not required.
                var startupEntry = _startupRouteEntry!;
                if (!await EnsureStartupRouteEntryValidatedAsync(route, startupEntry.StartMapNumber, "Path", token))
                {
                    if (!token.IsCancellationRequested)
                        RestartFromRepot("The starting location for the travel route could not be validated", skipRepeatCooldown: true);
                    return false;
                }
                ConsumeStartupRouteEntry(step, routeIndex);
            }
            else if (!await RunRouteStartProtectionAsync(route, "Path step", token))
                return false;

            var result = await RunTravelRouteAsync(step, route, _flowIndex + 1, _profile.FlowSteps.Count, token);
            if (token.IsCancellationRequested) return false;

            // A confirmed death during the route must not be recorded as a path failure: the
            // workflow loop performs the death recovery from the pre-death profile position.
            if (IsDeathRecoveryRequested) return false;

            switch (result)
            {
                case TravelRouteRunResult.Completed:
                    _pathStepRetryCount = 0;
                    AdvanceRoute(step, pool);
                    _log("[Path] Step completed.");
                    return true;

                case TravelRouteRunResult.Cancelled:
                    return false;

                case TravelRouteRunResult.WaypointRepotRequested:
                    if (!RedirectToRepotStep("waypoint requested Repot"))
                        return false;
                    return false;

                case TravelRouteRunResult.NavigationFailure:
                    // In the city the unstuck limit is only 2 attempts: do not redirect into
                    // back-to-back repot retries — stop, wait 10 min, reset and start again.
                    if (_memoryService.GetIsInCity())
                    {
                        await WaitOutInCityStuckAndResetAsync("Path step", token);
                        return false;
                    }
                    _log("[NavigationFailure] Route stopped after repeated failure to reach its waypoint; routing through the existing Repot step.");
                    RedirectToRepotStep("navigation failure escalation");
                    return false;

                case TravelRouteRunResult.Incomplete:
                    _pathStepRetryCount++;
                    if (_pathStepRetryCount >= BotConstants.Repot.MaxMoveToRepotRetries)
                    {
                        _log($"[Path] Path did not complete {_pathStepRetryCount} times in a row. Giving up.");
                        _pathStepRetryCount = 0;
                        CurrentPhase = BotPhase.Failed;
                        return false;
                    }
                    _log($"[Path] Path did not complete (attempt {_pathStepRetryCount}/{BotConstants.Repot.MaxMoveToRepotRetries}). Restarting the flow.");
                    _flowIndex = 0;
                    return false;

                case TravelRouteRunResult.ExpectedMapNotReached:
                case TravelRouteRunResult.UnexpectedMapReached:
                case TravelRouteRunResult.InvalidMapState:
                    RestartFromRepot($"Travel ended without a usable destination ({result})", skipRepeatCooldown: true);
                    return false;

                default:
                    _log($"[Path] Path step failed ({result}).");
                    // If the player ended up in the city (e.g. teleported mid-route), do
                    // not fail the whole workflow — restart from the beginning of the flow.
                    if (_memoryService.GetIsInCity())
                    {
                        _log("[Path] Player is in the city — restarting the flow from the start.");
                        _flowIndex = 0;
                        return false;
                    }

                    CurrentPhase = BotPhase.Failed;
                    return false;
            }
        }

        /// <summary>
        /// Repot step: ensures the player is in the city (teleports if needed), walks to
        /// the repot point using the next path from the step's repot-path pool (cycling),
        /// then sells items and buys potions.
        /// </summary>
        private async Task<bool> ExecuteRepotStepAsync(BotFlowStep step, CancellationToken token)
        {
            // A pending transition means a previous teleport/portal changed the map but
            // its coordinates were not validated yet. Never walk to the repot point with
            // data whose freshness is unproven.
            // A failed town-teleport attempt deliberately leaves PositionSync pending.
            // On the bounded retry, do not spend the attempt validating the old pending
            // transition before issuing the next teleport; TeleportToCity marks a fresh
            // transition and validates that attempt before any repot-path movement.
            if (!_repotRequiresTeleport && _teleportRetryCount == 0 &&
                !await EnsurePendingTransitionResolvedAsync("Repot step", token))
                return false;

            // 1. Ensure in city and that the prior town transition, if any, was
            // position-validated. An InCity flag alone cannot release a pending sync.
            bool retryingUnvalidatedTownArrival =
                _teleportRetryCount > 0 && _positionSync.HasPendingTransition;
            if (_repotRequiresTeleport || !_memoryService.GetIsInCity() || retryingUnvalidatedTownArrival)
            {
                if (_repotRequiresTeleport)
                    _log("[Repot] Returning to town to start the full Repot step.");
                else
                    _log(retryingUnvalidatedTownArrival
                        ? "[Repot] Town flag was seen but PositionSync is still pending; retrying town teleport/validation before any movement."
                        : "[Repot] Not in city. Teleporting before repot.");
                CaptureLowHpPotionsScreenshotIfNeeded();
                bool teleportPositionReady = await TeleportToCity(token);
                if (token.IsCancellationRequested)
                    return false;

                bool arrivedInCity = teleportPositionReady && _memoryService.GetIsInCity();
                _log($"[Teleport] Navigation recovery arrival result: PositionSyncReady={teleportPositionReady} InCity={_memoryService.GetIsInCity()}.");
                if (!arrivedInCity)
                {
                    _teleportRetryCount++;
                    if (_teleportRetryCount >= _profile.MaxTeleportRetries)
                    {
                        _log($"[Repot] Town teleport/arrival validation failed after {_teleportRetryCount}/{_profile.MaxTeleportRetries} attempts. Giving up and stopping the workflow.");
                        _teleportRetryCount = 0;
                        CurrentPhase = BotPhase.Failed;
                        return false;
                    }
                    _log($"[Repot] Town teleport not validated (PositionSyncReady={teleportPositionReady}, InCity={_memoryService.GetIsInCity()}); bounded retry {_teleportRetryCount}/{_profile.MaxTeleportRetries}.");
                    return false; // stay on this step and retry
                }

                _log("[NavigationFailure] Town arrival validated; continuing the existing Repot workflow.");
                _repotRequiresTeleport = false;
                _teleportRetryCount = 0;
                if (_waitInTownBeforeRepot)
                {
                    _waitInTownBeforeRepot = false;
                    CurrentStepText = $"Repot recovery: waiting {TimeSpan.FromMilliseconds(InCityStuckResetDelayMs).TotalMinutes:g} min in town";
                    _log($"[Recovery] Repeated step failure. {CurrentStepText} before retrying.");
                    using var cooldown = CancellationTokenSource.CreateLinkedTokenSource(token, DeathRecoveryCancellationToken);
                    try
                    {
                        await PausableDelayAsync(InCityStuckResetDelayMs, cooldown.Token);
                    }
                    catch (OperationCanceledException) when (IsDeathRecoveryRequested && !token.IsCancellationRequested)
                    {
                        return false;
                    }
                    return false; // Recheck the live town position on the next Repot iteration.
                }
            }

            // 2. Walk to the repot point using the selected route.
            var repotPaths = step.RepotPaths ?? new List<BotRouteStep>();
            if (repotPaths.Count == 0)
            {
                _log("[Repot] Repot step has no repot paths. Failing.");
                CurrentPhase = BotPhase.Failed;
                return false;
            }

            if (!step.SelectRepotRouteByStartPosition && (_repotPathIndex < 0 || _repotPathIndex >= repotPaths.Count))
                _repotPathIndex = 0;

            if (IsStandingAtRecordedRepotPoint())
            {
                // The character already stands at the repot point (right next to the shop),
                // so the walk is done. Walk the repot route anyway and it would take the
                // character back to the route's first waypoint — the recorded town start —
                // and only then return to the shop, wasting a whole trip after e.g. the
                // shop window was closed mid sequence. Skip the walk, keep the retry budget
                // clean and continue with the normal sell + buy sequence, exactly like a
                // fresh repot whose walk just finished here.
                _log($"[Repot] Character is still at the repot point (map {_repotPointMap}, {_repotPointX:F0},{_repotPointY:F0}) — the walk to the shop is already done; skipping repot path and starting the sell/buy sequence again.");
                _moveToRepotRetryCount = 0;
                _repotRouteRetry = null;
            }
            else
            {
                int routeIndex = _repotPathIndex;
                bool retryingSelectedRoute = false;
                if (step.SelectRepotRouteByStartPosition)
                {
                    // A route retry can resume from partway to the shop. New trips must
                    // confirm one of the configured starts before walking.
                    var destination = _repotRouteRetry?.Step == step ? null : CreateRepotStartDestination(step);
                    PositionSyncResult position = await _positionSync.EnsurePositionReadyAsync(
                        "repot route selection", expectedMap: 0, destination, token);
                    if (token.IsCancellationRequested || IsDeathRecoveryRequested)
                        return false;

                    if (!position.IsReady)
                    {
                        _log($"[Repot] No route start matches the current position. {position.State.Describe()}. Position validation: {position.Kind} ({position.Message}).");
                        RestartFromRepot("Repot route selection could not validate the current location", skipRepeatCooldown: true);
                        return false;
                    }

                    routeIndex = FindRepotRouteAtPosition(step, position.State);

                    // A retry can begin partway down the route. A different configured
                    // start, if reached since the failure, takes precedence.
                    if (routeIndex < 0 && _repotRouteRetry is { } retry && retry.Step == step &&
                        BotStartupActionSelector.ResolveStartMap(repotPaths[retry.RouteIndex].StartMapNumber, step.StartMapNumber) == position.State.Map)
                    {
                        routeIndex = retry.RouteIndex;
                        retryingSelectedRoute = true;
                    }
                    if (routeIndex < 0)
                    {
                        _log($"[Repot] No route start matches the current position. {position.State.Describe()}. Check Start map, Start X, Start Y and Tolerance.");
                        RestartFromRepot("No Repot route starts at this location", skipRepeatCooldown: true);
                        return false;
                    }
                }

                var repotPath = repotPaths[routeIndex];
                _log($"[Repot] Walking to repot point using repot path {routeIndex + 1}/{repotPaths.Count} — '{repotPath.PathFile}'.");

                if (!retryingSelectedRoute && !await RunRouteStartProtectionAsync(repotPath, "Repot path", token))
                    return false;

                var result = await RunRouteOnceAsync(repotPath, "Repot path", token);
                if (token.IsCancellationRequested) return false;
                if (IsDeathRecoveryRequested) return false;

                if (result is RouteRunResult.PositionUnavailable or RouteRunResult.RecoveryFailed)
                {
                    RestartFromRepot($"Repot path could not continue ({result})", skipRepeatCooldown: true);
                    return false;
                }

                if (result == RouteRunResult.WaypointRepotRequested)
                {
                    _log("[WaypointRecovery] Repot was requested inside the Repot step path; treating it as a failed repot-path attempt.");
                }

                if (result != RouteRunResult.Completed)
                {
                    // In-city stuck escalation (or any route aborted by the in-city unstuck limit):
                    // never burn more back-to-back repot retries. Stop, wait 10 min, reset, repot again.
                    if ((result == RouteRunResult.CityStuck || result == RouteRunResult.NavigationFailure) &&
                        _memoryService.GetIsInCity())
                    {
                        await WaitOutInCityStuckAndResetAsync("Repot path", token);
                        return false;
                    }

                    _moveToRepotRetryCount++;
                    if (_moveToRepotRetryCount >= BotConstants.Repot.MaxMoveToRepotRetries)
                    {
                        _log($"[Repot] Could not reach the repot point after {_moveToRepotRetryCount} tries (player likely stuck in the city). Giving up.");
                        _moveToRepotRetryCount = 0;
                        _repotRouteRetry = null;
                        CurrentPhase = BotPhase.Failed;
                        return false;
                    }
                    if (step.SelectRepotRouteByStartPosition)
                        _repotRouteRetry = (step, routeIndex);
                    _log($"[Repot] Could not reach the repot point (attempt {_moveToRepotRetryCount}/{BotConstants.Repot.MaxMoveToRepotRetries}). Retrying.");
                    return false; // stay on this step and retry
                }
                _moveToRepotRetryCount = 0;
                _repotRouteRetry = null;

                // The next repot trip will use the next path in the pool.
                if (step.SelectRepotRouteByStartPosition)
                    _repotRouteLastUsed[(step, routeIndex)] = ++_repotRouteUseCount;
                else
                    _repotPathIndex = (routeIndex + 1) % repotPaths.Count;

                // Remember where the walk ended: the shop is right here, so a repot that has
                // to be repeated (e.g. the shop window closed mid sequence) continues with the
                // sell/buy sequence instead of walking this route from its first waypoint again.
                RecordRepotPoint();
            }

            // 3. Perform the repot sequence.
            if (_profile.DryRunRepot)
            {
                _log("[Repot] DryRunRepot=true — skipping actual repot. Moving to the next flow step.");
                return true;
            }

            _log("[Repot] Performing repot sequence (sell + buy)...");
            try
            {
                ApplyClassRepotSettings();
                using var repotCts = CancellationTokenSource.CreateLinkedTokenSource(
                    token, DeathRecoveryCancellationToken);
                var inventoryAfterRepot = await RunShopRepotAsync(repotCts.Token);
                _log("[Repot] Repot completed.");
                if (_profile.StorageHouseEnabled)
                    _log($"[Repot] Inventory after repot: {inventoryAfterRepot}.");
                else
                    _log("[Repot] Storage House is disabled for this profile.");

                if (_profile.StorageHouseEnabled && _repotStepWithStorageVisit != step &&
                    inventoryAfterRepot == RepotInventoryResult.ItemsOutsideFirstRowFound && !IsDeathRecoveryRequested)
                {
                    using var storageCts = CancellationTokenSource.CreateLinkedTokenSource(
                        token, DeathRecoveryCancellationToken);
                    var storageToken = storageCts.Token;
                    if (!await VisitStorageHouseAsync(step, storageToken))
                        return false;

                    _repotStepWithStorageVisit = step;
                    await WaitIfPausedAsync(storageToken);
                    storageToken.ThrowIfCancellationRequested();
                    if (!IsStandingAtRecordedRepotPoint())
                        return RestartAfterStorageFailure("The character moved away from the repot point before the second repot.", storageToken);

                    _log("[Storage House] Back at the repot point. Running a full repot.");
                    await RunShopRepotAsync(storageToken);
                    _log("[Repot] Repot completed after Storage House.");
                }
                _shopClosedRepotRestartCount = 0;
            }
            catch (BotStopRequestedException)
            {
                // The game window lost focus during the seller scan — the whole bot
                // must stop cleanly. Rethrow so StartAsync handles it as a stop.
                throw;
            }
            catch (ShopCloseTimeoutException ex)
            {
                _log($"[Repot] {ex.Message} Stopping workflow without restarting the game.");
                Stop();
                return false;
            }
            catch (ShopWindowClosedException ex)
            {
                // The shop window vanished in the middle of the sell/buy sequence (a
                // missed click closed it). Continuing would keep clicking predefined
                // shop positions on the game world and walk the character away — the
                // sequence already aborted before the next click. Wait ~1 min, then
                // restart the full repot step from the top: teleport to city (no-op
                // when already there) → walk to the repot point → open shop → buy.
                _shopClosedRepotRestartCount++;
                _log($"[Repot] Shop window closed mid-repot: {ex.Message}");

                if (_shopClosedRepotRestartCount > BotConstants.Repot.MaxShopClosedRestarts)
                {
                    _log($"[Repot] Shop window closed mid-repot {_shopClosedRepotRestartCount} times in a row " +
                         $"(max {BotConstants.Repot.MaxShopClosedRestarts}). Giving up instead of restarting again.");
                    _shopClosedRepotRestartCount = 0;
                    CurrentPhase = BotPhase.Failed;
                    return false;
                }

                _log($"[Repot] Waiting {ShopClosedRestartDelayMs / 60000} min, then restarting the whole profile cycle from the Repot step " +
                     $"(teleport to city → repot point → open shop → sell → buy → back to the route), exactly like an exp-triggered repot " +
                     $"[restart {_shopClosedRepotRestartCount}/{BotConstants.Repot.MaxShopClosedRestarts}].");

                // The coordinate readback may still show the shop open (or a leftover
                // dialog). Close it with Escape only — never with a click, which could
                // move the character.
                try
                {
                    _repotSystem.CloseShopWindowIfOpen();
                }
                catch (Exception closeEx)
                {
                    _log($"[Repot] Could not close the leftover shop window: {closeEx.Message}");
                }

                // The repot attempt itself was fine — only the shop UI went away. Give
                // the restart a clean retry budget.
                _moveToRepotRetryCount = 0;
                _teleportRetryCount = 0;
                _postRepotVerifyRetryCount = 0;

                try
                {
                    await PausableDelayAsync(ShopClosedRestartDelayMs, token);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                if (token.IsCancellationRequested)
                    return false;

                _log("[Repot] Shop-closed restart delay over — restarting the profile cycle from the Repot step.");

                // Full profile-cycle restart, exactly like an exp-triggered repot (low potions /
                // full inventory): the flow goes back to the Repot step and redoes the complete
                // sequence, instead of merely repeating this step with the repot route that was
                // already walked. The character still stands at the repot point, so the step
                // skips its walk and re-opens the shop right away.
                if (_repotStepWithStorageVisit != step)
                    RedirectToRepotStep("shop window closed mid-repot");
                return false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (IsDeathRecoveryRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                _log($"[Repot] Repot failed: {ex.Message}");
                CurrentPhase = BotPhase.Failed;
                return false;
            }

            if (IsDeathRecoveryRequested)
                return false;

            var snapshot = _memoryService.GetSnapshot();
            _log($"[Repot] Post-repot: HP Pots: {snapshot.HpPotions}, Mana Pots: {snapshot.ManaPotions}");

            int redPots = _memoryService.GetRedPotionCount();
            int whitePots = _memoryService.GetWhitePotionCount();
            // Auto-healing remains active during repot. Accept a single consumed HP/MP
            // potion when stock is still above the configured repot minimum.
            bool hpMissing = RepotSystem.IsPotionTargetMissing(snapshot.HpPotions, _repotSystem.HpBuyTarget);
            bool manaMissing = RepotSystem.IsPotionTargetMissing(snapshot.ManaPotions, _repotSystem.ManaBuyTarget);
            if (hpMissing && snapshot.HpPotions == _repotSystem.HpBuyTarget - 1 &&
                snapshot.HpPotions > _repotDetector.MinHpPotions)
            {
                hpMissing = false;
                _log("[Repot] HP stock is one below target; accepting normal potion consumption.");
            }
            if (manaMissing && snapshot.ManaPotions == _repotSystem.ManaBuyTarget - 1 &&
                snapshot.ManaPotions > _repotDetector.MinManaPotions)
            {
                manaMissing = false;
                _log("[Repot] Mana stock is one below target; accepting normal potion consumption.");
            }
            if (hpMissing || manaMissing ||
                RepotSystem.IsPotionTargetMissing(redPots, _repotSystem.RedBuyTarget) ||
                RepotSystem.IsPotionTargetMissing(whitePots, _repotSystem.WhiteBuyTarget))
            {
                _postRepotVerifyRetryCount++;
                if (_postRepotVerifyRetryCount >= BotConstants.Repot.MaxPostRepotVerifyRetries)
                {
                    _log($"[Repot] Potion targets still not met after {_postRepotVerifyRetryCount} tries " +
                         $"(HP {snapshot.HpPotions}/{_repotSystem.HpBuyTarget}, Mana {snapshot.ManaPotions}/{_repotSystem.ManaBuyTarget}, " +
                         $"Red {redPots}/{_repotSystem.RedBuyTarget}, White {whitePots}/{_repotSystem.WhiteBuyTarget}).");
                    _postRepotVerifyRetryCount = 0;
                    if (PotionRecoveryStep.HasValue || !RecoverRuntimeFailures)
                    {
                        PotionRecoveryExhausted = true;
                        _log(PotionRecoveryStep.HasValue
                            ? "[Repot] Potion stock still insufficient after game restart. Stopping the profile."
                            : "[Repot] No game client available for automatic restart.");
                        CurrentPhase = BotPhase.Failed;
                    }
                    else
                    {
                        PotionRecoveryStep = _flowIndex;
                        _log("[Repot] Requesting a full game restart and one fresh Repot cycle.");
                        CurrentPhase = BotPhase.RestartingForRepot;
                    }
                    return false;
                }
                _log($"[Repot] Potion targets not met " +
                     $"(HP {snapshot.HpPotions}/{_repotSystem.HpBuyTarget}, Mana {snapshot.ManaPotions}/{_repotSystem.ManaBuyTarget}, " +
                     $"Red {redPots}/{_repotSystem.RedBuyTarget}, White {whitePots}/{_repotSystem.WhiteBuyTarget}) — " +
                     $"waiting {PotionRetryDelayMs / 60000} min before redoing the full repot " +
                     $"(attempt {_postRepotVerifyRetryCount}/{BotConstants.Repot.MaxPostRepotVerifyRetries}).");
                try
                {
                    await PausableDelayAsync(PotionRetryDelayMs, token);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                if (token.IsCancellationRequested)
                    return false;
                return false; // stay on this step: next run starts from the top (teleport check + walk + shop + buy)
            }
            _postRepotVerifyRetryCount = 0;
            PotionRecoveryStep = null;
            await CheckWhitePotionAfterRepotAsync(token);
            _autoBuffController?.OnRepotCompleted();

            return true;
        }

        private async Task<RepotInventoryResult> RunShopRepotAsync(CancellationToken token)
        {
            await _potionInput.WaitAsync(token);
            try
            {
                return await _repotSystem.RepotAsync(token, PausableDelayAsync);
            }
            finally
            {
                _potionInput.Release();
            }
        }

        private async Task<bool> VisitStorageHouseAsync(BotFlowStep step, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var deposit = DropItemsToStorageHouseAsync;
            if (deposit == null || step.GoToStorageHouse is not { } outbound ||
                step.GoOutFromStorageHouse is not { } inbound)
            {
                return FailStorageVisit("Configure the deposit procedure and both Storage House routes.", token);
            }

            if (!IsStandingAtRecordedRepotPoint())
                return RestartAfterStorageFailure("The departure position at the repot point could not be confirmed.", token);

            if (_repotSystem.IsShopOpen() || _repotSystem.IsSellConfirmWindowOpen())
                return RestartAfterStorageFailure("The shop or sale confirmation is still open after repot.", token);

            string outboundStage = $"Go to storage house ('{outbound.PathFile}')";
            string inboundStage = $"Go out from storage house ('{inbound.PathFile}')";
            string stage = outboundStage;
            try
            {
                var outboundWaypoints = LoadStorageRoute(outbound);
                if (outboundWaypoints == null)
                    return FailStorageVisit($"{outboundStage}: the route must have a positional endpoint.", token);

                stage = inboundStage;
                var inboundWaypoints = LoadStorageRoute(inbound);
                if (inboundWaypoints == null)
                    return FailStorageVisit($"{inboundStage}: the route must have a positional endpoint.", token);

                var returnEndpoint = inboundWaypoints[^1];
                if (GeometryUtils.Distance(returnEndpoint.X, returnEndpoint.Y, _repotPointX, _repotPointY) >
                    BotConstants.Movement.RouteResyncNearWaypointDistance)
                {
                    return FailStorageVisit($"{inboundStage}: the endpoint is outside the recorded repot point.", token);
                }

                stage = outboundStage;
                int storageMap = inbound.StartMapNumber > 0 ? inbound.StartMapNumber : _repotPointMap;
                if (!await RunStorageRouteAsync(outbound, outboundWaypoints, stage, storageMap, token))
                    return false;

                stage = $"Deposit after '{outbound.PathFile}'";
                await WaitIfPausedAsync(token);
                token.ThrowIfCancellationRequested();
                _log($"[Storage House] {stage}.");
                if (!await deposit(token))
                {
                    return RestartAfterStorageFailure($"{stage}: the deposit did not complete.", token);
                }

                stage = inboundStage;
                if (!await RunStorageRouteAsync(inbound, inboundWaypoints, stage, _repotPointMap, token))
                    return false;

                return IsStandingAtRecordedRepotPoint() ||
                    RestartAfterStorageFailure($"{stage}: the character is outside the recorded repot point.", token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not BotStopRequestedException)
            {
                return RestartAfterStorageFailure($"{stage}: {ex.Message}", token);
            }
        }

        private List<Waypoint>? LoadStorageRoute(BotRouteStep route)
        {
            if (string.IsNullOrWhiteSpace(route.PathFile))
                return null;

            var waypoints = _pathLoader.LoadSegment(route.PathFile);
            return waypoints is { Count: > 0 } && !waypoints[^1].IsOperationStep ? waypoints : null;
        }

        private async Task<bool> RunStorageRouteAsync(
            BotRouteStep route, List<Waypoint> waypoints, string stage, int arrivalMap, CancellationToken token)
        {
            await WaitIfPausedAsync(token);
            token.ThrowIfCancellationRequested();
            if (route.StartMapNumber > 0 && _memoryService.GetCurrentMap() != route.StartMapNumber)
                return RestartAfterStorageFailure($"{stage}: the configured starting map was not reached.", token);

            if (!await RunRouteStartProtectionAsync(route, stage, token))
            {
                // A failed storage leg must not invoke the regular route-start recovery.
                _routeStartFailure = null;
                return RestartAfterStorageFailure($"{stage}: the route start could not be confirmed.", token);
            }

            await WaitBeforeStepAsync(route.PathFile, route.StartDelayMs, stage, token);
            token.ThrowIfCancellationRequested();
            var endpoint = waypoints[^1];
            var arrival = DestinationValidationContext.ForPosition(
                arrivalMap, (int)Math.Round(endpoint.X), (int)Math.Round(endpoint.Y),
                (int)BotConstants.Movement.RouteResyncNearWaypointDistance, stage);
            _log($"[Storage House] {stage}: starting route.");
            var result = await RunLoadedRouteOnceAsync(waypoints, stage, token, arrival);
            if (result is RouteRunResult.PositionUnavailable or RouteRunResult.ArrivalUnconfirmed or RouteRunResult.RecoveryFailed)
            {
                token.ThrowIfCancellationRequested();
                RestartFromRepot($"{stage}: position unconfirmed ({result})", skipRepeatCooldown: true);
                return false;
            }
            return result == RouteRunResult.Completed || RestartAfterStorageFailure($"{stage}: {result}.", token);
        }

        private bool RestartAfterStorageFailure(string reason, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            RestartFromRepot($"[Storage House] {reason}", skipRepeatCooldown: true);
            return false;
        }

        private bool FailStorageVisit(string reason, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!IsDeathRecoveryRequested)
            {
                _log($"[Storage House] {reason}");
                CurrentPhase = BotPhase.Failed;
            }
            return false;
        }

        private async Task CheckWhitePotionAfterRepotAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!_memoryService.TryReserveSpeedPotionRebuff())
            {
                _log("[Repot] White potion check deferred: buff input is busy.");
                return;
            }

            try
            {
                int speed = _memoryService.GetRunSpeed();
                if (!_memoryService.ShouldUseWhitePotion(speed))
                {
                    _log(speed > 0
                        ? $"[Repot] White potion skipped: run speed {speed} matches the target."
                        : "[Repot] White potion skipped: run speed unreadable.");
                    return;
                }

                const byte key = GameInput.WhitePotionKey;
                if (_memoryService.ReadSpeedPotionCounts() is not { } before ||
                    !_memoryService.CanUseSpeedPotion(key, before.Red, before.White))
                {
                    _log("[Repot] White potion skipped: stock or key binding check failed.");
                    return;
                }

                token.ThrowIfCancellationRequested();
                if (!_memoryService.TryExecuteSpeedPotionInput(
                    () => GameInput.PressKey(key, GameInput.WhitePotionScan), () => DateTime.UtcNow, speed))
                {
                    _log("[Repot] White potion input deferred.");
                    return;
                }

                _log($"[Repot] [Key] 7 (white potion, run speed={speed}, white={before.White}).");
                await Task.Delay(BotConstants.SpeedPotion.WhitePotionDelayMs, token);
                int speedAfter = _memoryService.GetRunSpeed();
                if (_memoryService.ReadSpeedPotionCounts() is { } after &&
                    !_memoryService.ObserveSpeedPotionConsumption(key, after.Red < before.Red, after.White < before.White))
                    return;

                _memoryService.RecordWhitePotionSpeed(speed, speedAfter);
            }
            finally
            {
                _memoryService.ReleaseSpeedPotionRebuff();
            }
        }

        /// <summary>
        /// Remembers where the finished walk to the repot point left the character. The shop
        /// is right there, so a repot that has to be repeated immediately (shop window closed
        /// mid sequence, failed buy verification, ...) continues with the sell/buy sequence
        /// instead of walking the repot route from its recorded first waypoint again.
        /// </summary>
        private void RecordRepotPoint()
        {
            var (x, y, success) = _memoryService.GetPlayerPosition();
            int map = _memoryService.GetCurrentMap();
            if (!success || map <= 0)
            {
                _hasRepotPoint = false;
                return;
            }

            _hasRepotPoint = true;
            _repotPointMap = map;
            _repotPointX = x;
            _repotPointY = y;
        }

        /// <summary>
        /// True when the character still stands at the repot point recorded by the last
        /// completed repot walk (same map, within the route resync's near-waypoint distance),
        /// i.e. the shop is in reach and only the sell/buy sequence is left to do.
        /// </summary>
        private bool IsStandingAtRecordedRepotPoint()
        {
            if (!_hasRepotPoint)
                return false;

            var state = _memoryService.GetPlayerStateSnapshot();
            if (!state.HasCoherentState || state.Map != _repotPointMap)
                return false;

            return GeometryUtils.Distance(state.X, state.Y, _repotPointX, _repotPointY) <=
                   BotConstants.Movement.RouteResyncNearWaypointDistance;
        }

        /// <summary>
        /// Each operation step keeps its restart budget across Repot and recovery.
        /// Only a fully validated success or a new workflow clears that budget.
        /// </summary>
        private void HandleOperationFailure(string reason, CancellationToken token)
        {
            if (token.IsCancellationRequested || _stopRequested || IsDeathRecoveryRequested)
                return;

            int stepIndex = _flowIndex;
            int restarts = _operationRestarts.GetValueOrDefault(stepIndex);
            if (restarts >= MaxOperationRepotRestarts)
            {
                OperationRestartLimitReached = true;
                _log($"[Operation] Step {stepIndex + 1}: {reason}. Repot restart limit reached ({restarts}/{MaxOperationRepotRestarts}). Stopping the profile.");
                CurrentPhase = BotPhase.Failed;
                return;
            }

            if (RestartFromRepot($"Step {stepIndex + 1}: {reason}. Operation restart {restarts + 1}/{MaxOperationRepotRestarts}", skipRepeatCooldown: true))
                _operationRestarts[stepIndex] = restarts + 1;
        }

        private async Task<bool> ExecuteOperationStepAsync(BotFlowStep step, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(step.OperationName))
            {
                _log("[Operation] Operation step has no operation name. Failing.");
                CurrentPhase = BotPhase.Failed;
                return false;
            }

            PlayerStateSnapshot beforeOperation = _positionSync.CaptureCurrentState();
            long transitionBeforeOperation = _positionSync.TransitionId;

            if (!await RunOperationWithRetryAsync(step.OperationName, token))
            {
                // A confirmed death owns the workflow decision; never treat the stopped
                // operation as a flow failure or restart the flow while the player is dead.
                if (IsDeathRecoveryRequested)
                    return false;

                // An operation may have marked an impending transition and then failed
                // without the map actually changing (e.g. the portal click was ignored).
                // Do not leave that stale marker blocking the next start check.
                PlayerStateSnapshot afterFailure = _positionSync.CaptureCurrentState();
                if (_positionSync.HasPendingTransition &&
                    beforeOperation.HasCoherentState &&
                    afterFailure.HasCoherentState &&
                    beforeOperation.Map == afterFailure.Map)
                {
                    _positionSync.CancelPendingTransition(
                        $"Operation '{step.OperationName}' failed without a map change");
                }

                HandleOperationFailure($"Operation '{step.OperationName}' failed after retries", token);
                return false;
            }

            PlayerStateSnapshot afterOperation = _positionSync.CaptureCurrentState();

            bool operationChangedMap =
                beforeOperation.HasCoherentState &&
                afterOperation.HasCoherentState &&
                beforeOperation.Map != afterOperation.Map;

            bool transitionWasMarked = _positionSync.HasPendingTransition;
            if (operationChangedMap || transitionWasMarked)
            {
                if (operationChangedMap && !transitionWasMarked &&
                    !_positionSync.HasValidatedTransitionSince(transitionBeforeOperation, afterOperation.Map))
                {
                    _positionSync.BeginTransition(
                        $"Operation '{step.OperationName}' map change",
                        beforeOperation);
                }

                // The operation completed, but its completion means only "map changed".
                // Coordinates are validated before the next workflow step may depend on
                // them; an unconfirmed position blocks the flow instead of teleporting.
                // When the destination map was not observed yet (the map read can lag the
                // operation), do not demand a specific map — wait for any stable map and
                // require fresh coordinates.
                int expectedMap = operationChangedMap && afterOperation.HasCoherentState
                    ? afterOperation.Map
                    : 0;
                PositionSyncResult sync = await _positionSync.SynchronizeAsync(expectedMap, token);
                if (token.IsCancellationRequested)
                    return false;

                if (!sync.IsReady)
                {
                    string observedMap = sync.State.MapReadSucceeded ? sync.State.Map.ToString() : "unreadable";
                    HandleOperationFailure($"Operation '{step.OperationName}' ended at an unconfirmed location ({sync.Kind}, map {observedMap})", token);
                    return false;
                }

                _log($"[PositionSync] Operation '{step.OperationName}' position ready: {sync.State.Describe()}.");
            }
            else if (transitionWasMarked)
            {
                _positionSync.CancelPendingTransition(
                    $"Operation '{step.OperationName}' completed without a map change");
            }

            if (token.IsCancellationRequested || IsDeathRecoveryRequested)
                return false;
            _operationRestarts.Remove(_flowIndex);
            return true;
        }

        /// <summary>
        /// ExpLoop step: runs the looping hunting path (with loot collection) until the
        /// repot conditions are met or the player is detected in the city. Afterwards the
        /// bot returns to the city (if needed) and the flow restarts from the first step.
        /// When the step has a route group (<see cref="BotFlowStep.Routes"/>), the next
        /// route of the group is hunted on every flow cycle (rotating per cycle).
        /// </summary>
        private async Task<bool> ExecuteExpLoopStepAsync(BotFlowStep step, CancellationToken token)
        {
            var pool = GetRoutePool(step);
            if (pool == null)
            {
                _log("[ExpLoop] ExpLoop step has no route configured. Failing.");
                CurrentPhase = BotPhase.Failed;
                return false;
            }

            var (route, routeIndex) = GetCurrentRoute(step, pool);
            _log($"[ExpLoop] Using route {routeIndex + 1}/{pool.Count} — '{route.PathFile}'.");

            if (IsStartupRouteEntry(step, routeIndex))
            {
                // Initial resume of the map the user started the bot on (e.g. the middle of
                // the COT hunting route): map + validated position only. The configured
                // entrance coordinates are NOT demanded and no town teleport may be triggered.
                var startupEntry = _startupRouteEntry!;
                if (!await EnsureStartupRouteEntryValidatedAsync(route, startupEntry.StartMapNumber, "ExpLoop", token))
                {
                    if (!token.IsCancellationRequested)
                        RestartFromRepot("The starting location for the EXP route could not be validated", skipRepeatCooldown: true);
                    return false;
                }
                ConsumeStartupRouteEntry(step, routeIndex);
            }
            else
            {
                if (!await RunRouteStartProtectionAsync(route, "ExpLoop", token))
                    return false;

                // Destination gate: the EXP path runner (including its initial RouteResync)
                // must not initialize until the post-transition position was validated for
                // this route's destination. A failed gate stops the step safely instead of
                // selecting waypoints from coordinates that may belong to the previous map.
                if (!await EnsureRouteEntryValidatedAsync(route, "ExpLoop", token))
                {
                    if (!route.StartCheckEnabled && !token.IsCancellationRequested)
                        RestartFromRepot("The EXP route entry could not be validated", skipRepeatCooldown: true);
                    return false;
                }
            }

            // Wait once before starting the looping route (not on every cycle).
            await WaitBeforeStepAsync(route.PathFile, route.StartDelayMs, "Exp Loop", token);
            if (token.IsCancellationRequested) return false;

            _log($"[ExpLoop] Loading hunting path '{route.PathFile}'...");
            var waypoints = _pathLoader.LoadSegment(route.PathFile);
            if (waypoints == null)
            {
                _log($"[ExpLoop] Missing required segment '{route.PathFile}'. Cannot proceed.");
                CurrentPhase = BotPhase.Failed;
                return false;
            }

            // The EXP route is cancelled by the workflow token OR by a confirmed death. The
            // death token is cancelled only by NotifyPlayerDeathDetected, so the coordinator
            // token stays alive and the profile can be recovered.
            using var expCts = CancellationTokenSource.CreateLinkedTokenSource(token, DeathRecoveryCancellationToken);
            var expToken = expCts.Token;
            if (ExpPathOverride == null && !await WaitForPreciseRouteEntryAsync(waypoints, route.PathFile, token))
            {
                RestartFromRepot("EXP route could not establish the player position", skipRepeatCooldown: true);
                return false;
            }

            int otherPlayerMarkerDetected = 0;

            var pathTask = ExpPathOverride?.Invoke(expToken) ?? _pathRunner.RunPathAsync(
                waypoints,
                loop: true,
                token: expToken,
                expectedMap: route.ProtectionMapNumber,
                routeLabel: route.PathFile,
                disableAllLoot: _profile.DisableAllLoot,
                ignoreAlliancePlayers: _profile.IgnoreAlliancePlayers,
                ignoreEmpirePlayers: _profile.IgnoreEmpirePlayers,
                enableManaRegen: _profile.EnableManaRegen,
                // EXP-loop context and the profile switch are both required for
                // mana regen (key 6). Travel, repot, city and recovery
                // routes never pass it, regardless of their loop flag.
                expHuntLoop: true,
                dotOpeningByClass: _profile.DotOpeningByClass,
                autoBuffController: _autoBuffController,
                lootPriority: _profile.LootPriority,
                shouldStopOnOtherPlayerMarker: () => ShouldStopOnOtherPlayerDetected?.Invoke() ?? true,
                otherPlayerMarkerDetected: () =>
                {
                    if (_pathRunner.CurrentMovement?.IsOtherPlayerDetectionEnabled == false)
                    {
                        _log("[PlayerPixels] Delayed other-player result ignored for the OnlyMove waypoint.");
                        return;
                    }

                    if (Interlocked.Exchange(ref otherPlayerMarkerDetected, 1) == 0)
                    {
                        _log("[ExpLoop] Other player pixels detected. Interrupting EXP and returning to the city.");
                        expCts.Cancel();
                    }
                });

            bool repotNeeded = false;
            bool cityDetected = false;
            bool waypointRepotRequested = false;
            bool reportAndGoBackDetected = false;
            bool navigationFailureDetected = false;
            bool mapTransitionDetected = false;
            int inCityConsecutiveReads = 0;
            DateTime lastRepotCheckAt = DateTime.MinValue;
            try
            {
                // Fast poll (500ms) for teleport / path-abort / city so a ReportAndGoBack
                // teleport kills the stale Exp route immediately instead of running the old
                // unstuck in town for seconds. The expensive repot-condition check stays
                // throttled to ExpLoopRepotCheckIntervalMs.
                while (!expToken.IsCancellationRequested)
                {
                    await WaitIfPausedAsync(token);
                    if (token.IsCancellationRequested || expToken.IsCancellationRequested) break;

                    if (CheckExpPathTeleportAbort(pathTask, out bool isWaypointRepot))
                    {
                        if (isWaypointRepot)
                        {
                            waypointRepotRequested = true;
                            _log("[WaypointRecovery] ExpLoop path completed for a waypoint Repot request.");
                        }
                        else if (_pathRunner.CurrentMovement?.IsNavigationFailureEscalationRequested == true ||
                                 _pathRunner.LastStopReason == PathRunStopReason.NavigationFailure)
                        {
                            navigationFailureDetected = true;
                            _log("[NavigationFailure] ExpLoop route aborted for a blocked waypoint — stopping loot and routing to the existing Repot workflow.");
                        }
                        else
                        {
                            reportAndGoBackDetected = true;
                            _log("[ExpLoop] ReportAndGoBack teleport detected — stopping exp loop, going to Repot from scratch.");
                        }
                        expCts.Cancel();
                        break;
                    }

                    // A confirmed unexpected map change terminates the obsolete path task.
                    // Detect it immediately so the old route can never keep polling and so
                    // loot work is cancelled before the post-transition recovery decision.
                    if (CheckExpPathMapTransition(pathTask))
                    {
                        mapTransitionDetected = true;
                        _log("[ExpLoop] Confirmed unexpected map change — terminating the obsolete EXP route.");
                        expCts.Cancel();
                        break;
                    }

                    if (pathTask.IsCompleted)
                        break;

                    await (ExpPollDelayOverride?.Invoke(expToken) ?? PausableDelayAsync(500, expToken));

                    if (CheckExpPathTeleportAbort(pathTask, out bool isWaypointRepotAfter))
                    {
                        if (isWaypointRepotAfter)
                        {
                            waypointRepotRequested = true;
                            _log("[WaypointRecovery] ExpLoop path completed for a waypoint Repot request.");
                        }
                        else if (_pathRunner.CurrentMovement?.IsNavigationFailureEscalationRequested == true ||
                                 _pathRunner.LastStopReason == PathRunStopReason.NavigationFailure)
                        {
                            navigationFailureDetected = true;
                            _log("[NavigationFailure] ExpLoop route aborted for a blocked waypoint — stopping loot and routing to the existing Repot workflow.");
                        }
                        else
                        {
                            reportAndGoBackDetected = true;
                            _log("[ExpLoop] ReportAndGoBack teleport detected — stopping exp loop, going to Repot from scratch.");
                        }
                        expCts.Cancel();
                        break;
                    }

                    if (CheckExpPathMapTransition(pathTask))
                    {
                        mapTransitionDetected = true;
                        _log("[ExpLoop] Confirmed unexpected map change — terminating the obsolete EXP route.");
                        expCts.Cancel();
                        break;
                    }

                    if (pathTask.IsCompleted)
                        break;

                    var snapshot = _memoryService.GetSnapshot();

                    // Unexpected city teleport (manual teleport, death, portal, ...) while
                    // hunting: the player is in the city, so the bot must stop hunting and
                    // go repot instead of fighting inside the city forever.
                    if (snapshot.IsInCity)
                    {
                        inCityConsecutiveReads++;
                        if (inCityConsecutiveReads >= BotConstants.Delays.InCityDetectionStableReads)
                        {
                            _log("[ExpLoop] Player detected in city — stopping exp loop.");
                            cityDetected = true;
                            expCts.Cancel();
                            break;
                        }
                    }
                    else
                    {
                        inCityConsecutiveReads = 0;
                    }

                    if (_pathRunner.CurrentMovement?.IsMovementDesyncReturnActive == true)
                        continue;

                    DateTime repotCheckTime = ExpRepotUtcNow();
                    if ((repotCheckTime - lastRepotCheckAt).TotalMilliseconds < BotConstants.Delays.ExpLoopRepotCheckIntervalMs)
                        continue;
                    lastRepotCheckAt = repotCheckTime;

                    ApplyClassRepotSettings();
                    RepotReason? repotReason = await CheckWaypointRepotAsync(snapshot, WaypointCollectsLoot, expToken);
                    if (repotReason == null)
                    {
                        lastRepotCheckAt = ExpRepotUtcNow();
                        continue;
                    }

                    if (repotReason != RepotReason.None &&
                        _pathRunner.CurrentMovement?.IsMovementDesyncReturnActive != true)
                    {
                        _log("[ExpLoop] Repot condition detected. Stopping exp loop.");
                        if (_repotDetector.IsLowHpPotions(snapshot))
                            CaptureLowHpPotionsScreenshot(snapshot);
                        repotNeeded = true;
                        expCts.Cancel();
                        break;
                    }
                }

                bool WaypointCollectsLoot() => ExpPathOverride == null
                    ? _pathRunner.CurrentMovement is { } movement &&
                        ChecksWaypointWeight(movement.CurrentMode, movement.IsAutomaticLootDisabled)
                    : ChecksWaypointWeight(waypoints[0].Mode, _profile.DisableAllLoot || waypoints[0].DisableAllLoot);
            }
            catch (OperationCanceledException) when (expToken.IsCancellationRequested) { }
            finally
            {
                // PathRunner joins movement and loot before the workflow changes phase
                // or recovery releases the client attachment.
                try
                {
                    expCts.Cancel();
                    await pathTask;
                }
                catch (OperationCanceledException) when (expToken.IsCancellationRequested) { }
                finally
                {
                    _pathRunner.CurrentMovement?.ReleaseCombatKeys();
                    _pathRunner.Stop();
                    _log("[ExpLoop] Exp hunting loop ended.");
                }
            }

            if (token.IsCancellationRequested)
                return false;

            // A confirmed death owns the next workflow decision: never interpret the cancelled
            // EXP route as a repot/teleport/navigation failure and never resume the queue.
            if (IsDeathRecoveryRequested)
            {
                _log("[ExpLoop] Confirmed death — EXP work stopped; the workflow performs death recovery.");
                return false;
            }

            if (_pathRunner.LastStopReason is PathRunStopReason.PositionUnavailable or PathRunStopReason.RouteRecoveryFailed)
            {
                RestartFromRepot($"EXP route could not continue ({_pathRunner.LastStopReason})", skipRepeatCooldown: true);
                return false;
            }

            // ── Confirmed unexpected map transition ──
            // The obsolete route is already dead. The position is synchronized through
            // the existing PositionSync lifecycle before ANY new position-dependent
            // action. An unresolved position restarts Repot with a town teleport.
            if (mapTransitionDetected ||
                _pathRunner.LastStopReason == PathRunStopReason.MapTransition ||
                _pathRunner.CurrentMovement?.IsMapRouteInvalidated == true ||
                _pathRunner.CurrentMovement?.IsMapTransitionPending == true)
            {
                AdvanceRoute(step, pool);
                if (!await SynchronizeAfterExpMapTransitionAsync(route, token))
                    return false;

                bool arrivedInCity = _memoryService.GetIsInCity();
                _log(arrivedInCity
                    ? "[ExpLoop] Workflow decision: confirmed city arrival — routing to the Repot step."
                    : "[ExpLoop] Workflow decision: confirmed unexpected non-city map — routing to the Repot step for validated recovery.");
                RedirectToRepotStep(arrivedInCity
                    ? "ExpLoop map transition to city"
                    : "ExpLoop map transition to another map");
                return false;
            }

            if (Volatile.Read(ref otherPlayerMarkerDetected) != 0)
            {
                CurrentPhase = BotPhase.NeedRepot;
                _playerMarkerInterruptionsSinceFullExpCycle++;
                int cooldownMs = _playerMarkerInterruptionsSinceFullExpCycle == 1
                    ? BotConstants.Delays.OtherPlayerInitialCooldownMs
                    : BotConstants.Delays.OtherPlayerRepeatCooldownMs;

                _log("[PlayerPixels] EXP interrupted because another player marker was detected. Teleporting to city.");
                await TeleportToCity(token);
                if (token.IsCancellationRequested)
                    return false;

                if (_memoryService.GetIsInCity())
                {
                    _log($"[PlayerPixels] Waiting {cooldownMs / 60000} minutes in the city before restarting the profile cycle.");
                    try
                    {
                        await PausableDelayAsync(cooldownMs, token);
                    }
                    catch (OperationCanceledException)
                    {
                        return false;
                    }
                    if (token.IsCancellationRequested)
                        return false;
                }
                else
                {
                    _log("[PlayerPixels] City arrival was not confirmed; skipping the cooldown and handing recovery to the Repot step.");
                }

                AdvanceRoute(step, pool);
                RedirectToRepotStep("other player marker detected during EXP");
                return false;
            }

            if (waypointRepotRequested ||
                _pathRunner.LastStopReason == PathRunStopReason.WaypointRepotRequested)
            {
                AdvanceRoute(step, pool);
                RedirectToRepotStep("ExpLoop waypoint Repot request");
                return false;
            }

            if (navigationFailureDetected ||
                _pathRunner.LastStopReason is PathRunStopReason.NavigationFailure or PathRunStopReason.CityStuck)
            {
                AdvanceRoute(step, pool);

                // Escalation inside the city means the in-city unstuck limit (2) is spent:
                // stop, wait 10 min, reset and start again from the Repot step.
                if (_memoryService.GetIsInCity())
                {
                    await WaitOutInCityStuckAndResetAsync("ExpLoop", token);
                    return false;
                }

                _log("[NavigationFailure] Workflow decision: routing from the failed waypoint to Repot; the Repot step will perform and validate the existing town teleport if needed.");
                RedirectToRepotStep("navigation failure escalation");
                return false;
            }

            // Teleport during Exp (ReportAndGoBack stuck-escalation or any city teleport):
            // the old Exp queue is dead. Never advance to the next flow step (e.g. an
            // Operation) — jump straight to Repot so it starts from its first command.
            if (reportAndGoBackDetected ||
                _pathRunner.LastStopReason == PathRunStopReason.ReportAndGoBack ||
                cityDetected ||
                (_pathRunner.LastStopReason == PathRunStopReason.ZoneBlocked && _memoryService.GetIsInCity()))
            {
                AdvanceRoute(step, pool);
                RedirectToRepotStep(reportAndGoBackDetected ||
                    _pathRunner.LastStopReason == PathRunStopReason.ReportAndGoBack
                    ? "ExpLoop ReportAndGoBack teleport"
                    : "ExpLoop city teleport");
                return false;
            }

            if (!repotNeeded)
            {
                RestartFromRepot($"Hunting ended unexpectedly (path: {_pathRunner.LastStopReason})");
                return false;
            }

            // The flow simply advances to the next step (and wraps around at the end).
            // The Repot step is responsible for returning to the city and refilling, so a
            // flow like Repot → ... → ExpLoop → Operation (after hunt) → Repot works:
            // after hunting, any following steps run, and the cycle returns to Repot.
            AdvanceRoute(step, pool);
            _playerMarkerInterruptionsSinceFullExpCycle = 0;
            CompletedCycles++;
            _log($"[ExpLoop] Full repot->exp cycle #{CompletedCycles} completed. Advancing to the next flow step.");
            OnCycleCompleted?.Invoke(CompletedCycles);
            return true;
        }

        // ======================== Helpers ========================

        /// <summary>
        /// Movement gate used by steps that can run before any start-position
        /// protection: if a transition is still pending, synchronize it (bounded) before
        /// allowing movement. A failed synchronization sets the Failed phase so the step
        /// cannot be retried in a loop with unvalidated coordinates.
        /// </summary>
        private async Task<bool> EnsurePendingTransitionResolvedAsync(string stepDescription, CancellationToken token)
        {
            if (!_positionSync.HasPendingTransition)
                return true;

            _log($"[PositionSync] Pending transition before {stepDescription} — waiting for position synchronization...");
            PositionSyncResult sync = await _positionSync.SynchronizeAsync(expectedMap: 0, token);
            if (token.IsCancellationRequested)
                return false;

            if (!sync.IsReady)
            {
                _log($"[PositionSync] {stepDescription} blocked: position not ready ({sync.Kind}: {sync.Message}; {sync.State.Describe()}).");
                RestartFromRepot($"{stepDescription} has an unresolved position transition", skipRepeatCooldown: true);
                return false;
            }

            _log($"[PositionSync] {stepDescription} position ready: {sync.State.Describe()}.");
            return true;
        }

        /// <summary>
        /// Fast teleport-abort check for the ExpLoop monitor. Returns true when the Exp
        /// path is dead because of a teleport/repot escalation and the loop must stop
        /// immediately (old route discarded, coordinator goes straight to Repot).
        /// </summary>
        /// <param name="pathTask">The running PathRunner task.</param>
        /// <param name="isWaypointRepot">True = waypoint Repot request, false = ReportAndGoBack teleport.</param>
        private bool CheckExpPathTeleportAbort(System.Threading.Tasks.Task pathTask, out bool isWaypointRepot)
        {
            isWaypointRepot = false;
            // Escalation is signalled by MovementSystem immediately and observed before
            // waiting for PathRunner to unwind. A manual cancellation never sets this flag.
            if (_pathRunner.CurrentMovement?.IsNavigationFailureEscalationRequested == true)
                return true;
            if (_pathRunner.CurrentMovement?.IsReportAndGoBackRequested == true)
                return true;
            if (pathTask == null || !pathTask.IsCompleted)
                return false;
            if (_pathRunner.LastStopReason == PathRunStopReason.WaypointRepotRequested)
            {
                isWaypointRepot = true;
                return true;
            }
            if (_pathRunner.LastStopReason == PathRunStopReason.ReportAndGoBack ||
                _pathRunner.LastStopReason == PathRunStopReason.NavigationFailure)
                return true;
            return false;
        }

        /// <summary>
        /// True when the Exp path task terminated because a confirmed unexpected map
        /// change invalidated the route's map invariant. Also catches the case where
        /// the MovementSystem already marked the route invalid but the path task has not
        /// yet unwound, so the coordinator never keeps polling forever after the path
        /// task has finished.
        /// </summary>
        private bool CheckExpPathMapTransition(System.Threading.Tasks.Task pathTask)
        {
            if (_pathRunner.CurrentMovement?.IsMapRouteInvalidated == true)
                return true;
            if (pathTask == null || !pathTask.IsCompleted)
                return false;
            return _pathRunner.LastStopReason == PathRunStopReason.MapTransition;
        }

        /// <summary>
        /// Records and resolves the post-transition position through the existing
        /// <see cref="PositionSyncService"/> lifecycle. The last coherent snapshot from
        /// the original map is preserved when available; a failed synchronization blocks
        /// all movement and teleport decisions and surfaces the actual failure reason.
        /// </summary>
        private async Task<bool> SynchronizeAfterExpMapTransitionAsync(
            BotRouteStep route,
            CancellationToken token)
        {
            PlayerStateSnapshot? source = _pathRunner.CurrentMovement?.LastCoherentSnapshotBeforeMapChange;
            if (!_positionSync.HasPendingTransition)
            {
                _positionSync.BeginTransition(
                    $"ExpLoop unexpected map change (route '{route.PathFile}', expected map {route.ProtectionMapNumber})",
                    source);
            }

            PositionSyncResult sync = await _positionSync.SynchronizeAsync(expectedMap: 0, token);
            _log($"[PositionSync] ExpLoop transition outcome={sync.Kind} TransitionId={sync.TransitionId} {sync.State.Describe()}.");

            if (token.IsCancellationRequested)
                return false;

            if (!sync.IsReady)
            {
                RestartFromRepot($"Post-transition EXP position is unresolved ({sync.Kind}: {sync.Message})", skipRepeatCooldown: true);
                return false;
            }

            _log($"[ExpLoop] Post-transition position ready (TransitionId={sync.TransitionId}, map={sync.State.Map}, position=({sync.State.X},{sync.State.Y})).");
            return true;
        }

        /// <summary>
        /// In-city stuck reset. The MovementSystem stops a city route after
        /// STUCK_MAX_ATTEMPTS_IN_CITY (2) unstuck attempts instead of hammering the same spot.
        /// The workflow therefore stops, teleports BACK TO TOWN through the existing town
        /// teleport workflow (profile teleport key + validated arrival), and only after that
        /// waits <see cref="InCityStuckResetDelayMs"/> (10 min) before clearing the failure
        /// bookkeeping and restarting from the Repot step. The cooldown is never spent at the
        /// location where the player got stuck.
        /// </summary>
        /// <returns>True when the caller must yield the current step (reset performed,
        /// cancelled, or terminal recovery failure after the town teleport was not verified).</returns>
        private async Task<bool> WaitOutInCityStuckAndResetAsync(string stage, CancellationToken token)
        {
            _log($"[Unstuck] {stage}: in-city unstuck limit reached — stopping the bot, teleporting to town, then waiting {InCityStuckResetDelayMs / 60000} min before resetting and starting again from the Repot step.");

            // The diagnostic stuck screenshot is captured by MovementSystem before it raises
            // the fatal escalation (Screenshots/Stuck). Preserve that existing capture here
            // and take no new one: the recovery must not change the stuck-location evidence.
            _log("[Recovery] Stuck screenshot: existing diagnostic capture (Screenshots/Stuck) preserved before the route abort.");

            // The route is already dead (PathRunner released W/A/D and combat keys).
            // Stop again so an in-flight run can never survive the pause, and release any
            // movement/steering/camera/attack input still owned by the aborted route.
            _log("[Recovery] Stopping current path and releasing movement/attack inputs.");
            _pathRunner.Stop();
            if (token.IsCancellationRequested)
                return true;

            // Teleport FIRST: the cooldown must only ever run in town. The existing
            // TeleportToCity workflow presses the profile's town teleport key (key 8),
            // waits for the town UI and validates the destination through PositionSync
            // (mandatory post-teleport W refresh). A teleport without that validation is
            // never treated as success.
            bool inTown;
            try
            {
                inTown = await TeleportToTownForCityStuckRecoveryAsync(token);
            }
            catch (OperationCanceledException)
            {
                _log("[Recovery] City-stuck recovery cancelled before the cooldown started.");
                return true;
            }

            if (token.IsCancellationRequested)
                return true;

            if (!inTown)
            {
                // Never spend the 10 minutes at the stuck location and never pretend the
                // player reached town. The teleport input was already retried within the
                // profile's existing MaxTeleportRetries budget; fail visibly instead.
                _log("[Recovery] Terminal recovery failure: the player could not be verified in town. " +
                     $"NOT starting the {InCityStuckResetDelayMs / 60000}-minute cooldown at the stuck location.");
                CurrentPhase = BotPhase.Failed;
                return true;
            }

            _log("[Recovery] Player safely returned to town.");
            _log($"[Recovery] Starting {InCityStuckResetDelayMs / 60000}-minute cooldown in town.");

            // The existing 10-minute wait starts only now — after the verified town arrival.
            try
            {
                await PausableDelayAsync(InCityStuckResetDelayMs, token);
            }
            catch (OperationCanceledException)
            {
                _log("[Recovery] City-stuck cooldown cancelled.");
                return true;
            }

            if (token.IsCancellationRequested)
                return true;

            _log("[Recovery] Cooldown completed.");

            // Reset the failure bookkeeping so the restart gets a clean budget.
            _moveToRepotRetryCount = 0;
            _pathStepRetryCount = 0;
            _teleportRetryCount = 0;
            _postRepotVerifyRetryCount = 0;
            _log("[Recovery] Resetting profile execution.");
            _log("[Unstuck] Wait over — failure counters reset. Going to the Repot step and starting again.");

            bool redirected = RedirectToRepotStep($"{stage}: in-city stuck reset");
            if (!redirected)
                return true;

            _log("[Recovery] Restarting profile from Repot step.");
            _log("[Unstuck] In-city stuck reset complete — repot first, then the flow starts again.");
            return true;
        }

        /// <summary>
        /// Runs the existing <see cref="TeleportToCity"/> workflow for the in-city stuck
        /// recovery and verifies the result BEFORE any cooldown may start. The attempt
        /// budget reuses the profile's existing <see cref="BotProfile.MaxTeleportRetries"/>;
        /// there is no new retry mechanism.
        ///
        /// Success requires all three of:
        ///   1. <see cref="TeleportToCity"/> validated the post-teleport position
        ///      (PositionSync + mandatory W refresh),
        ///   2. the in-city flag is set,
        ///   3. the validated position is outside the stuck location's neighbourhood (or
        ///      the map changed), so a plain W refresh at the stuck spot can never be
        ///      mistaken for a town arrival.
        /// </summary>
        private async Task<bool> TeleportToTownForCityStuckRecoveryAsync(CancellationToken token)
        {
            int maxAttempts = Math.Max(1, _profile.MaxTeleportRetries);
            PlayerStateSnapshot stuckState = _positionSync.CaptureCurrentState();
            _log($"[Recovery] Captured stuck position: {stuckState.Describe()}.");

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();

                string keyText = _profile.TeleportKey is >= 0x30 and <= 0x39
                    ? ((char)_profile.TeleportKey).ToString()
                    : $"0x{_profile.TeleportKey:X2}";
                _log($"[Recovery] Executing Scroll to Town (key {keyText}, vk={_profile.TeleportKey}) — attempt {attempt}/{maxAttempts}.");

                bool positionReady = await TeleportToCity(token);
                if (token.IsCancellationRequested)
                    return false;

                bool inCity = _memoryService.GetIsInCity();
                PositionSyncResult? townSync = _lastTownTeleportSync;
                PlayerStateSnapshot? destination = _positionSync.LastValidatedState;
                bool destinationMatched =
                    townSync?.DestinationStatus == DestinationValidationStatus.MatchedDestination;
                string transitionFailure = DescribeTownTransitionFailure(stuckState, destination, destinationMatched);

                if (positionReady && inCity && transitionFailure.Length == 0)
                {
                    _log($"[Recovery] Teleport verification: SUCCESS — {destination?.Describe() ?? "PositionSync ready"} InCity={inCity} DestinationMatched={destinationMatched}.");
                    return true;
                }

                string reason = !positionReady
                    ? "PositionSync did not validate the post-teleport position"
                    : !inCity
                        ? "the in-city flag is not set"
                        : transitionFailure;
                _log($"[Recovery] Teleport verification: FAILED — {reason} (PositionSyncReady={positionReady}, InCity={inCity}, DestinationMatched={destinationMatched}, Attempt={attempt}/{maxAttempts}).");

                if (attempt < maxAttempts)
                    _log($"[Recovery] Scroll to Town retry {attempt + 1}/{maxAttempts}.");
            }

            _log($"[Recovery] Scroll to Town failed after {maxAttempts}/{maxAttempts} attempts — the player is not verified in town.");
            return false;
        }

        /// <summary>
        /// Empty when the validated post-teleport position proves a real town transition,
        /// otherwise the human-readable failure reason.
        ///
        /// A position that matches the destination expectation supplied to PositionSync is
        /// a SUCCESS even when it is near the stuck location: a town teleport can stay on
        /// the same map and return the player to the same spawn, and W can be blocked
        /// there. The proximity check is only the fallback for teleports without a known
        /// destination, where a one-tile W response at the stuck spot must not be mistaken
        /// for a town arrival. A non-coherent stuck snapshot cannot be compared, so the
        /// existing PositionSync result decides in that case.
        /// </summary>
        private static string DescribeTownTransitionFailure(
            PlayerStateSnapshot stuckState,
            PlayerStateSnapshot? destination,
            bool destinationMatched)
        {
            if (destinationMatched)
                return "";

            if (!stuckState.HasCoherentState)
                return "";

            if (!destination.HasValue || !destination.Value.HasCoherentState)
                return "no coherent validated town position was published";

            PlayerStateSnapshot town = destination.Value;
            if (town.Map != stuckState.Map)
                return "";

            int radius = BotConstants.Delays.PositionSyncStaleSourceRadiusTiles;
            int deltaX = Math.Abs((int)town.X - stuckState.X);
            int deltaY = Math.Abs((int)town.Y - stuckState.Y);
            return deltaX <= radius && deltaY <= radius
                ? $"the validated position ({town.X},{town.Y}) is still inside the stuck location neighbourhood"
                : "";
        }

        private bool RedirectToRepotStep(string reason)
        {
            var steps = _profile.FlowSteps;
            if (steps == null || steps.Count == 0)
            {
                _log($"[WaypointRecovery] Cannot redirect to Repot ({reason}): profile has no flow steps.");
                CurrentPhase = BotPhase.Failed;
                return false;
            }

            for (int offset = 1; offset <= steps.Count; offset++)
            {
                int candidate = (_flowIndex + offset) % steps.Count;
                if (steps[candidate]?.Type != BotFlowStepType.Repot)
                    continue;

                _flowIndex = candidate;
                _log($"[WaypointRecovery] Redirecting workflow to Repot step {candidate + 1}/{steps.Count}: {reason}.");
                return true;
            }

            _log($"[WaypointRecovery] Configuration error: no Repot step exists; cannot redirect ({reason}).");
            CurrentPhase = BotPhase.Failed;
            return false;
        }

        private enum RouteRunResult
        {
            Completed,
            MissingSegment,
            WaypointRepotRequested,
            NavigationFailure,
            CityStuck,
            ArrivalUnconfirmed,
            PositionUnavailable,
            RecoveryFailed,
            Incomplete
        }

        private enum TravelRouteRunResult
        {
            Completed,
            MissingSegment,
            WaypointRepotRequested,
            NavigationFailure,
            Incomplete,
            ExpectedMapNotReached,
            UnexpectedMapReached,
            InvalidMapState,
            Cancelled
        }

        /// <summary>Maps a flow step type to the phase shown in the UI.</summary>
        private static BotPhase PhaseForStep(BotFlowStep step)
        {
            switch (step.Type)
            {
                case BotFlowStepType.Path: return BotPhase.PathStep;
                case BotFlowStepType.Repot: return BotPhase.Repot;
                case BotFlowStepType.Operation: return BotPhase.OperationStep;
                case BotFlowStepType.ExpLoop: return BotPhase.ExpLoop;
                default: return BotPhase.Failed;
            }
        }

        /// <summary>Human-readable description of a flow step, used in logs and the UI.</summary>
        private static string DescribeStep(BotFlowStep step)
        {
            switch (step.Type)
            {
                case BotFlowStepType.Path:
                    string mode = step.CompletionMode == TravelRouteCompletionMode.ExpectedMapReached
                        ? $"until map {step.ExpectedDestinationMapNumber}"
                        : "until last waypoint";
                    if (step.Routes != null && step.Routes.Count > 0)
                        return $"Path group ({step.Routes.Count} routes, {mode})";
                    return $"Path '{step.PathFile}' ({mode})";
                case BotFlowStepType.Repot:
                    return $"Repot ({step.RepotPaths?.Count ?? 0} repot paths)";
                case BotFlowStepType.Operation:
                    return $"Operation '{step.OperationName}'";
                case BotFlowStepType.ExpLoop:
                    if (step.Routes != null && step.Routes.Count > 0)
                        return $"ExpLoop group ({step.Routes.Count} routes)";
                    return $"ExpLoop '{step.PathFile}'";
                default:
                    return step.Type.ToString();
            }
        }

        /// <summary>
        /// Returns the route pool of a Path/ExpLoop step: the step's route group
        /// (<see cref="BotFlowStep.Routes"/>) when configured, otherwise the single route
        /// derived from <see cref="BotFlowStep.PathFile"/> / <see cref="BotFlowStep.StartDelayMs"/>.
        /// Returns null when no route is configured at all.
        /// </summary>
        private static List<BotRouteStep>? GetRoutePool(BotFlowStep step)
            => BotStartupActionSelector.GetRoutePool(step);

        /// <summary>
        /// Picks the next route of a step's route group without advancing the rotation.
        /// Returns the route and its zero-based index for logging.
        /// </summary>
        private (BotRouteStep Route, int Index) GetCurrentRoute(BotFlowStep step, List<BotRouteStep> pool)
        {
            int index = _stepRouteIndex.TryGetValue(step, out int i) ? i : 0;
            if (index < 0 || index >= pool.Count)
                index = 0;
            return (pool[index], index);
        }

        /// <summary>
        /// Advances the rotation of a step's route group so the NEXT execution of the
        /// step uses the following route (wrapping around at the end).
        /// </summary>
        private void AdvanceRoute(BotFlowStep step, List<BotRouteStep> pool)
        {
            int index = _stepRouteIndex.TryGetValue(step, out int i) ? i : 0;
            _stepRouteIndex[step] = (index + 1) % pool.Count;
        }

        /// <summary>
        /// Waits the configured startup delay of a step, if any.
        /// Zero (or an invalid negative) delay returns immediately.
        /// </summary>
        private async Task WaitBeforeStepAsync(string pathFile, int startDelayMs, string stepName, CancellationToken token)
        {
            if (startDelayMs <= 0) return;

            _log($"[Coordinator] {stepName}: waiting {startDelayMs} ms before start...");
            await PausableDelayAsync(startDelayMs, token);
        }

        /// <summary>
        /// Runs a named custom operation with the runner's retry policy.
        /// Returns true when the operation ultimately succeeded.
        /// </summary>
        private Task<bool> RunOperationWithRetryAsync(string operationName, CancellationToken token)
            => _operationRunner.RunWithRetryAsync(operationName, token, OperationOverride);

        /// <summary>
        /// Runs one non-loop BotRouteStep (e.g. one repot path): waits the configured
        /// startup delay, loads the segment via SavedPathLoader and runs it once.
        /// </summary>
        private async Task<RouteRunResult> RunRouteOnceAsync(
            BotRouteStep step, string stageName, CancellationToken token)
        {
            if (step == null || string.IsNullOrWhiteSpace(step.PathFile))
            {
                _log($"[Coordinator] {stageName}: no path configured. Cannot proceed.");
                return RouteRunResult.MissingSegment;
            }

            await WaitBeforeStepAsync(step.PathFile, step.StartDelayMs, stageName, token);
            if (token.IsCancellationRequested) return RouteRunResult.Incomplete;

            _log($"[Coordinator] {stageName} — loading path '{step.PathFile}'...");
            var waypoints = _pathLoader.LoadSegment(step.PathFile);
            if (waypoints == null)
            {
                _log($"[Coordinator] {stageName}: Missing required segment '{step.PathFile}'. Cannot proceed.");
                return RouteRunResult.MissingSegment;
            }

            return await RunLoadedRouteOnceAsync(waypoints, stageName, token);
        }

        private async Task<RouteRunResult> RunLoadedRouteOnceAsync(
            List<Waypoint> waypoints, string stageName, CancellationToken token,
            DestinationValidationContext? arrival = null)
        {
            if (!await WaitForPreciseRouteEntryAsync(waypoints, stageName, token))
                return RouteRunResult.PositionUnavailable;

            bool completed = await _pathRunner.RunPathAsync(
                waypoints, loop: false, token,
                disableAllLoot: _profile.DisableAllLoot,
                ignoreAlliancePlayers: _profile.IgnoreAlliancePlayers,
                ignoreEmpirePlayers: _profile.IgnoreEmpirePlayers,
                lootPriority: _profile.LootPriority);
            if (completed && arrival != null)
            {
                var position = await _positionSync.EnsurePositionReadyAsync(stageName, arrival.ExpectedMap, arrival, token);
                if (!position.IsReady || !arrival.Matches(position.State))
                {
                    _log($"[Coordinator] {stageName}: endpoint unconfirmed ({position.Kind}: {position.Message}; {position.State.Describe()}).");
                    return RouteRunResult.ArrivalUnconfirmed;
                }
            }
            if (completed)
                _log($"[Coordinator] {stageName}: path completed.");
            else
                _log($"[Coordinator] {stageName}: path did not complete.");

            if (!completed && _pathRunner.LastStopReason == PathRunStopReason.WaypointRepotRequested)
                return RouteRunResult.WaypointRepotRequested;
            if (!completed && _pathRunner.LastStopReason == PathRunStopReason.NavigationFailure)
                return RouteRunResult.NavigationFailure;
            if (!completed && _pathRunner.LastStopReason == PathRunStopReason.CityStuck)
                return RouteRunResult.CityStuck;
            if (!completed && _pathRunner.LastStopReason == PathRunStopReason.PositionUnavailable)
                return RouteRunResult.PositionUnavailable;
            if (!completed && _pathRunner.LastStopReason == PathRunStopReason.RouteRecoveryFailed)
                return RouteRunResult.RecoveryFailed;

            return completed ? RouteRunResult.Completed : RouteRunResult.Incomplete;
        }

        internal static bool ChecksWaypointWeight(BotMode mode, bool lootDisabled)
            => mode == BotMode.MoveAndAttackAndLoot && !lootDisabled;

        internal async Task<bool> MonitorWaypointWeightAsync(MovementSystem movement, CancellationToken token)
        {
            bool WaypointCollectsLoot() => ChecksWaypointWeight(movement.CurrentMode, movement.IsAutomaticLootDisabled);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (WaypointCollectsLoot())
                {
                    ApplyClassRepotSettings();
                    GameSnapshot snapshot = _memoryService.GetSnapshot();
                    if (!snapshot.IsInCity &&
                        _repotDetector.IsWeightLimitReached(snapshot.CurrentWeight, snapshot.MaxWeight, checkWeight: true))
                    {
                        RepotReason? reason = await CheckWaypointRepotAsync(snapshot, WaypointCollectsLoot, token);
                        if (reason is not null and not RepotReason.None && WaypointCollectsLoot())
                            return true;
                    }
                }

                await PausableDelayAsync(BotConstants.Delays.ExpLoopRepotCheckIntervalMs, token);
            }
        }

        // Shared by active collecting waypoints in Path and ExpLoop. A null result
        // keeps the route active while automatic buff input owns the potion keys.
        private async Task<RepotReason?> CheckWaypointRepotAsync(
            GameSnapshot snapshot, Func<bool> waypointCollectsLoot, CancellationToken token)
        {
            RepotReason reason = _repotDetector.Diagnose(snapshot, checkWeight: waypointCollectsLoot());
            if (reason != RepotReason.Weight)
                return reason;

            if (!LootPriorityWeightDumpService.IsDumpUseful(_repotDetector.MinHpPotions, _repotDetector.MinManaPotions))
            {
                _log("[WeightDump] Profile potion minimum is at or above the dump reserve. Proceeding with Repot.");
                return reason;
            }

            _weightDumpService ??= new LootPriorityWeightDumpService(_memoryService, _log, () =>
            {
                var (weight, capacity) = _memoryService.GetWeight();
                return _repotDetector.IsWeightLimitReached(weight, capacity, checkWeight: true) ? weight : 0;
            }, PausableDelayAsync);
            bool mageSkillUsesKeySix = _profile.EnableManaRegen ||
                _autoBuffController?.HasEnabledKey(PlayerClass.Mage, GameInput.RedPotionKey) == true;
            bool reserveKeySix = mageSkillUsesKeySix &&
                _memoryService.GetPlayerClass() is PlayerClass.Mage or PlayerClass.Unknown;
            // Looting starts the dump. A waypoint transition during it must not discard the remaining surplus.
            WeightDumpResult result = await _weightDumpService.TryDumpSurplusAsync(token, reserveKeySix);
            token.ThrowIfCancellationRequested();
            if (result == WeightDumpResult.Deferred || !waypointCollectsLoot())
                return null;
            if (result != WeightDumpResult.Consumed)
            {
                var currentReason = _repotDetector.Diagnose(_memoryService.GetSnapshot(), checkWeight: true);
                return currentReason == RepotReason.None ? null : currentReason;
            }

            // Potion consumption and the carried-weight update can arrive separately.
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(BotConstants.Delays.WeightReliefTimeoutMs);
            var (currentWeight, maxWeight) = _memoryService.GetWeight();
            while (_repotDetector.IsWeightLimitReached(currentWeight, maxWeight, checkWeight: true) &&
                waypointCollectsLoot() &&
                DateTime.UtcNow < deadline)
            {
                await PausableDelayAsync(BotConstants.Delays.WeightReliefPollMs, token);
                (currentWeight, maxWeight) = _memoryService.GetWeight();
            }

            if (!waypointCollectsLoot())
                return null;

            snapshot = _memoryService.GetSnapshot();
            if (!_repotDetector.IsWeightLimitReached(snapshot.CurrentWeight, snapshot.MaxWeight, checkWeight: true))
            {
                _log($"[WeightDump] Weight limit relieved by drinking surplus potions ({snapshot.CurrentWeight}/{snapshot.MaxWeight}). Continuing route.");
                return null;
            }

            _log($"[WeightDump] Weight still at the limit ({snapshot.CurrentWeight}/{snapshot.MaxWeight}). Proceeding with Repot.");
            return _repotDetector.Diagnose(snapshot, checkWeight: true);
        }

        private async Task<TravelRouteRunResult> RunTravelRouteAsync(
            BotFlowStep step,
            BotRouteStep route,
            int stepIndex,
            int stepCount,
            CancellationToken token)
        {
            try
            {
                return await RunTravelRouteCoreAsync(step, route, stepIndex, stepCount, token);
            }
            catch (OperationCanceledException)
            {
                return TravelRouteRunResult.Cancelled;
            }
        }

        private async Task<TravelRouteRunResult> RunTravelRouteCoreAsync(
            BotFlowStep step,
            BotRouteStep route,
            int stepIndex,
            int stepCount,
            CancellationToken token)
        {
            if (step == null || route == null || string.IsNullOrWhiteSpace(route.PathFile))
            {
                _log($"[Path] Step {stepIndex}/{stepCount}: no path configured. Cannot proceed.");
                return TravelRouteRunResult.MissingSegment;
            }

            // Startup delay (cancellable).
            if (route.StartDelayMs > 0)
            {
                _log($"[Path] Step {stepIndex}/{stepCount}: waiting {route.StartDelayMs} ms before start...");
                await PausableDelayAsync(route.StartDelayMs, token);
            }

            _log($"[Path] Step {stepIndex}/{stepCount}:");
            _log($"  Path='{route.PathFile}'");
            _log($"  Completion={step.CompletionMode}");
            if (step.CompletionMode == TravelRouteCompletionMode.ExpectedMapReached)
                _log($"  DestinationMap={step.ExpectedDestinationMapNumber}");

            var waypoints = _pathLoader.LoadSegment(route.PathFile);
            if (waypoints == null)
            {
                _log($"[Path] Step {stepIndex}/{stepCount}: Missing required segment '{route.PathFile}'. Cannot proceed.");
                return TravelRouteRunResult.MissingSegment;
            }

            if (step.CompletionMode != TravelRouteCompletionMode.ExpectedMapReached)
            {
                if (!await WaitForPreciseRouteEntryAsync(waypoints, route.PathFile, token))
                    return TravelRouteRunResult.InvalidMapState;

                // FinalWaypoint: normal non-loop execution.
                bool completed = await _pathRunner.RunPathAsync(
                    waypoints, loop: false, token,
                    disableAllLoot: _profile.DisableAllLoot,
                    ignoreAlliancePlayers: _profile.IgnoreAlliancePlayers,
                    ignoreEmpirePlayers: _profile.IgnoreEmpirePlayers,
                    dotOpeningByClass: _profile.DotOpeningByClass,
                    autoBuffController: _autoBuffController,
                    lootPriority: _profile.LootPriority,
                    monitorWaypointWeight: MonitorWaypointWeightAsync);
                if (token.IsCancellationRequested) return TravelRouteRunResult.Cancelled;

                if (completed)
                    _log($"[Path] Step {stepIndex}/{stepCount}: path completed (final waypoint).");
                else
                    _log($"[Path] Step {stepIndex}/{stepCount}: path did not complete.");

                if (!completed && _pathRunner.LastStopReason == PathRunStopReason.WaypointRepotRequested)
                    return TravelRouteRunResult.WaypointRepotRequested;
                if (!completed && _pathRunner.LastStopReason == PathRunStopReason.NavigationFailure)
                    return TravelRouteRunResult.NavigationFailure;
                if (!completed && _pathRunner.LastStopReason is PathRunStopReason.PositionUnavailable or PathRunStopReason.RouteRecoveryFailed)
                    return TravelRouteRunResult.InvalidMapState;

                return completed ? TravelRouteRunResult.Completed : TravelRouteRunResult.Incomplete;
            }

            // ExpectedMapReached: portal-aware execution.
            return await RunMapTransitionRouteAsync(step, stepIndex, stepCount, waypoints, token);
        }

        private async Task<bool> WaitForPreciseRouteEntryAsync(
            List<Waypoint> waypoints, string routeLabel, CancellationToken token)
        {
            if (!waypoints.Any(waypoint => waypoint.UsesPrecisePosition))
                return true;

            PlayerStateSnapshot state = _memoryService.GetPlayerStateSnapshot();
            int map = state.Map;
            int remainingMs = BotConstants.Delays.PreciseRoutePositionTimeoutMs;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (_memoryService.ReadPrecisePlayerPosition(state, map).HasValue)
                    return true;

                if (remainingMs <= 0 || (state.MapReadSucceeded && state.Map > 0 && state.Map != map))
                    break;

                int delayMs = Math.Min(remainingMs, BotConstants.Delays.MapTransitionPollMs);
                await PausableDelayAsync(delayMs, token);
                remainingMs -= delayMs;
                state = _memoryService.GetPlayerStateSnapshot();
                if (map == 0 && state.MapReadSucceeded)
                    map = state.Map;
            }

            _log($"[Path] Route '{routeLabel}' cannot start: Precise X/Y unavailable on map {map}. Last read: {state.Describe()}.");
            return false;
        }

        /// <summary>
        /// Executes one portal route: runs the path while polling the map number, stops
        /// movement as soon as the expected destination map is confirmed, and settles the
        /// map/player-position reads before the next step starts.
        /// </summary>
        private async Task<TravelRouteRunResult> RunMapTransitionRouteAsync(
            BotFlowStep step,
            int stepIndex,
            int stepCount,
            List<Waypoint> waypoints,
            CancellationToken token)
        {
            int expectedMap = step.ExpectedDestinationMapNumber;

            // Wait for a valid nonzero source map before starting.
            int sourceMap = await WaitForValidMapAsync(BotConstants.Delays.ValidMapReadTimeoutMs, token);
            if (sourceMap == 0)
            {
                _log($"[Path] Step {stepIndex}/{stepCount}: no valid source map read within {BotConstants.Delays.ValidMapReadTimeoutMs} ms. Failing.");
                return TravelRouteRunResult.InvalidMapState;
            }

            _log($"[Path] Step {stepIndex}/{stepCount}: source map {sourceMap}.");

            // Already on the destination map: do not start its path, but still require
            // the destination map and player position to settle before the next step starts.
            if (sourceMap == expectedMap)
            {
                _log(
                    $"[Path] Step {stepIndex}/{stepCount}: " +
                    $"already on destination map {expectedMap}. Verifying settlement.");

                return await WaitForMapSettlementAsync(
                    expectedMap,
                    stepIndex,
                    stepCount,
                    token);
            }

            if (!await WaitForPreciseRouteEntryAsync(waypoints, $"step {stepIndex}/{stepCount}", token))
                return TravelRouteRunResult.InvalidMapState;

            using var routeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var routeToken = routeCts.Token;

            // Last coherent snapshot observed on the source map. It is the freshness
            // baseline for the destination position; it is refreshed while walking so
            // it reflects the player's position just before the portal is crossed.
            PlayerStateSnapshot? lastSourceState = _positionSync.CaptureCurrentState();

            var pathTask = _pathRunner.RunPathAsync(
                waypoints, loop: false, routeToken,
                disableAllLoot: _profile.DisableAllLoot,
                ignoreAlliancePlayers: _profile.IgnoreAlliancePlayers,
                ignoreEmpirePlayers: _profile.IgnoreEmpirePlayers,
                dotOpeningByClass: _profile.DotOpeningByClass,
                autoBuffController: _autoBuffController,
                lootPriority: _profile.LootPriority,
                monitorWaypointWeight: MonitorWaypointWeightAsync);

            int consecutiveDestReads = 0;
            bool destinationConfirmed = false;

            try
            {
                while (!routeToken.IsCancellationRequested && !destinationConfirmed)
                {
                    if (pathTask.IsCompleted)
                        break; // path finished before the map changed — handled by the grace period below

                    await PausableDelayAsync(BotConstants.Delays.MapTransitionPollMs, routeToken);

                    // A waypoint operation may still be verifying movement on the new map.
                    // Let it release its W input and finish before cancelling the route.
                    if (_memoryService.IsPortalTraversalActive)
                    {
                        consecutiveDestReads = 0;
                        continue;
                    }

                    PlayerStateSnapshot state = _memoryService.GetPlayerStateSnapshot();
                    int map = state.Map;
                    if (!state.MapReadSucceeded || map == 0)
                        continue; // ignore unreadable map reads

                    if (map == sourceMap)
                        lastSourceState = state;

                    if (map == expectedMap)
                    {
                        consecutiveDestReads++;
                        if (consecutiveDestReads >= BotConstants.Delays.MapTransitionStableReadCount)
                        {
                            _log($"[Path] Step {stepIndex}/{stepCount}: destination map {expectedMap} confirmed. Stopping movement.");
                            destinationConfirmed = true;
                        }
                    }
                    else if (map != sourceMap)
                    {
                        _log($"[Path] Step {stepIndex}/{stepCount}: unexpected map {map} (expected {expectedMap}). Stopping route.");
                        return TravelRouteRunResult.UnexpectedMapReached;
                    }
                    else
                    {
                        consecutiveDestReads = 0;
                    }
                }
            }
            finally
            {
                if (!pathTask.IsCompleted)
                    routeCts.Cancel();
                try { await pathTask; }
                catch (OperationCanceledException) when (routeToken.IsCancellationRequested) { }
            }

            if (token.IsCancellationRequested)
                return TravelRouteRunResult.Cancelled;

            if (destinationConfirmed)
                return await WaitForMapSettlementAsync(expectedMap, stepIndex, stepCount, token,
                    lastSourceState);

            if (_pathRunner.LastStopReason is PathRunStopReason.PositionUnavailable or PathRunStopReason.RouteRecoveryFailed)
                return TravelRouteRunResult.InvalidMapState;

            // The path finished before the expected destination map was confirmed:
            // give the portal a bounded grace period to activate.
            if (_pathRunner.LastStopReason == PathRunStopReason.WaypointRepotRequested)
            {
                _log("[WaypointRecovery] Portal route stopped for a waypoint Repot request; skipping portal grace period.");
                _pathRunner.Stop();
                return TravelRouteRunResult.WaypointRepotRequested;
            }
            if (_pathRunner.LastStopReason == PathRunStopReason.NavigationFailure)
            {
                _log("[NavigationFailure] Portal route stopped by navigation escalation; skipping portal grace period and routing to town.");
                _pathRunner.Stop();
                return TravelRouteRunResult.NavigationFailure;
            }

            _log($"[Path] Step {stepIndex}/{stepCount}: path finished before destination map confirmed. Waiting grace period for portal transition...");
            _pathRunner.Stop();

            var graceDeadline = DateTime.UtcNow.AddMilliseconds(BotConstants.Delays.MapTransitionGraceAfterPathMs);
            int graceConsecutiveReads = 0;
            PlayerStateSnapshot? graceSourceState = lastSourceState;
            while (DateTime.UtcNow < graceDeadline)
            {
                await PausableDelayAsync(BotConstants.Delays.MapTransitionPollMs, token);
                if (token.IsCancellationRequested)
                    return TravelRouteRunResult.Cancelled;

                PlayerStateSnapshot state = _memoryService.GetPlayerStateSnapshot();
                int map = state.Map;
                if (!state.MapReadSucceeded || map == 0)
                    continue;

                if (map == sourceMap)
                    graceSourceState = state;

                if (map == expectedMap)
                {
                    graceConsecutiveReads++;
                    if (graceConsecutiveReads >= BotConstants.Delays.MapTransitionStableReadCount)
                    {
                        _log($"[Path] Step {stepIndex}/{stepCount}: destination map {expectedMap} confirmed during grace period.");
                        return await WaitForMapSettlementAsync(expectedMap, stepIndex, stepCount, token,
                            graceSourceState);
                    }
                }
                else if (map != sourceMap)
                {
                    _log($"[Path] Step {stepIndex}/{stepCount}: unexpected map {map} during grace period (expected {expectedMap}).");
                    return TravelRouteRunResult.UnexpectedMapReached;
                }
                else
                {
                    graceConsecutiveReads = 0;
                }
            }

            _log($"[Path] Step {stepIndex}/{stepCount}: still on source map {sourceMap} after grace period. Expected map {expectedMap} not reached.");
            return TravelRouteRunResult.ExpectedMapNotReached;
        }

        /// <summary>
        /// Polls until a valid nonzero map number can be read or the timeout elapses.
        /// Returns 0 on timeout. GameMemoryService.GetMapNumber() returns 0 when the
        /// pointer chain cannot be read, so zero reads are ignored.
        /// </summary>
        private async Task<int> WaitForValidMapAsync(int timeoutMs, CancellationToken token)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                await PausableDelayAsync(BotConstants.Delays.MapTransitionPollMs, token);

                int map = _memoryService.GetMapNumber();
                if (map != 0)
                    return map;
            }

            return 0;
        }

        /// <summary>
        /// Waits until the destination map and the player position read are both stable
        /// (two consecutive coherent polls), then validates that the coordinates belong
        /// to the destination rather than to the pre-transition location. The next step
        /// never initializes while the player pointer, map or coordinates are temporarily
        /// unavailable during loading.
        /// </summary>
        private async Task<TravelRouteRunResult> WaitForMapSettlementAsync(
            int expectedMap,
            int stepIndex,
            int stepCount,
            CancellationToken token,
            PlayerStateSnapshot? transitionSource = null)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(BotConstants.Delays.MapTransitionSettleTimeoutMs);
            int stableReads = 0;

            while (DateTime.UtcNow < deadline)
            {
                await PausableDelayAsync(BotConstants.Delays.MapTransitionPollMs, token);
                if (token.IsCancellationRequested)
                    return TravelRouteRunResult.Cancelled;

                PlayerStateSnapshot state = _memoryService.GetPlayerStateSnapshot();

                if (state.HasCoherentState && state.Map == expectedMap)
                {
                    stableReads++;
                    if (stableReads >= BotConstants.Delays.MapTransitionStableReadCount)
                    {
                        if (transitionSource.HasValue)
                        {
                            _positionSync.BeginTransition(
                                $"Path step {stepIndex}/{stepCount} destination map {expectedMap}",
                                transitionSource,
                                requireWRefresh: true);

                            PositionSyncResult sync = await _positionSync.SynchronizeAsync(expectedMap, token);
                            if (token.IsCancellationRequested)
                                return TravelRouteRunResult.Cancelled;

                            if (!sync.IsReady)
                            {
                                _log($"[Path] Step {stepIndex}/{stepCount}: destination map {expectedMap} was reached, but position synchronization did not complete ({sync.Kind}: {sync.Message}).");
                                return TravelRouteRunResult.InvalidMapState;
                            }

                            _log($"[Path] Step {stepIndex}/{stepCount}: destination map {expectedMap} position ready — {sync.State.Describe()}.");
                            return TravelRouteRunResult.Completed;
                        }

                        _log($"[Path] Step {stepIndex}/{stepCount}: destination map {expectedMap} settled (map and player position stable).");
                        return TravelRouteRunResult.Completed;
                    }
                }
                else
                {
                    stableReads = 0;
                }
            }

            _log($"[Path] Step {stepIndex}/{stepCount}: destination map {expectedMap} did not settle within {BotConstants.Delays.MapTransitionSettleTimeoutMs} ms.");
            return TravelRouteRunResult.InvalidMapState;
        }

        private async Task RecoverRouteStartAsync(
            string reason,
            DestinationValidationContext destination,
            PositionSyncResult initialPosition,
            CancellationToken workflowToken)
        {
            if (workflowToken.IsCancellationRequested || IsDeathRecoveryRequested)
                return;

            using var recoveryCts = CancellationTokenSource.CreateLinkedTokenSource(
                workflowToken, DeathRecoveryCancellationToken);
            var token = recoveryCts.Token;
            _log($"[StartProtection] Automatic recovery requested: {reason}.");
            _pathRunner.Stop();
            if (token.IsCancellationRequested)
                return;

            CurrentPhase = BotPhase.StartProtectionRecovery;
            CurrentStepText = "Start protection: recovering position and returning to town";

            bool townAttempted = false;
            var townDestination = CreateTownDestinationValidationContext();
            try
            {
                for (int attempt = 1; ; attempt++)
                {
                    if (attempt > 1)
                    {
                        if (RecoverRuntimeFailures && attempt > BotConstants.Delays.StartProtectionRecoveryMaxAttempts)
                        {
                            _log($"[StartProtection] Recovery exhausted {attempt - 1} attempts. Restarting the client.");
                            CurrentPhase = BotPhase.Failed;
                            return;
                        }

                        await WaitBeforeStartProtectionRecoveryRetryAsync(token);
                    }

                    await WaitIfPausedAsync(token);
                    token.ThrowIfCancellationRequested();
                    _log($"[StartProtection] Starting recovery attempt {attempt}.");

                    if (_pathRunner.WCameraController?.TryReleaseUnresolvedW() == false)
                    {
                        _log("[StartProtection] Recovery blocked by an unresolved W release.");
                        continue;
                    }

                    bool checkingTownArrival = townAttempted && _memoryService.GetIsInCity();
                    PositionSyncResult position = initialPosition;
                    if (attempt > 1 || !position.IsValidated)
                    {
                        // Keep the start destination and the pre-transition reference for
                        // freshness checks, but allow proof of a live position on any map.
                        // Once a town teleport was sent its own pending transition takes over.
                        var recoveryDestination = townAttempted
                            ? (checkingTownArrival ? townDestination : null)
                            : destination;
                        position = await _positionSync.EnsurePositionReadyAsync(
                            "StartProtection recovery", expectedMap: 0, recoveryDestination, token);
                    }

                    token.ThrowIfCancellationRequested();
                    _log($"[StartProtection] Position recovery result: {position.Kind} ({position.Message}; {position.State.Describe()}).");

                    bool arrived = checkingTownArrival && position.IsReady && _memoryService.GetIsInCity();
                    if (!arrived && position.IsValidated)
                    {
                        // If the city flag appeared during synchronization, verify the
                        // arrival against the town context on the next attempt.
                        if (!townAttempted || !_memoryService.GetIsInCity())
                        {
                            townAttempted = true;
                            arrived = await TeleportToCity(token) && _memoryService.GetIsInCity();
                        }
                    }
                    else if (!position.IsValidated)
                    {
                        _log("[StartProtection] Town teleport BLOCKED: position validity not established.");
                    }

                    token.ThrowIfCancellationRequested();
                    if (townAttempted)
                        _log($"[StartProtection] Town return result: {(arrived ? "validated" : "unconfirmed")}.");

                    if (arrived)
                    {
                        ResetWorkflowExecution();
                        _hasRepotPoint = false;
                        _shopClosedRepotRestartCount = 0;
                        _lastTownTeleportSync = null;
                        _log($"[StartProtection] Workflow '{_profile.Name}' reset to its first step.");
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (!workflowToken.IsCancellationRequested && IsDeathRecoveryRequested)
            {
                // The coordinator loop handles death before dispatching another step.
            }
        }

        private Task WaitBeforeStartProtectionRecoveryRetryAsync(CancellationToken token)
        {
            _log($"[StartProtection] Retrying recovery in {StartProtectionRecoveryRetryDelayMs} ms.");
            return PausableDelayAsync(StartProtectionRecoveryRetryDelayMs, token);
        }

        /// <summary>
        /// Movement gate for a route that is about to start its path (the EXP path runner
        /// and its initial RouteResync in particular). The route is only allowed to start
        /// when the current position is validated for the route's destination context:
        /// its start position when the start check is enabled, otherwise its map
        /// invariant. A pending/unconfirmed transition keeps navigation stopped.
        /// </summary>
        private async Task<bool> EnsureRouteEntryValidatedAsync(
            BotRouteStep route,
            string stageName,
            CancellationToken token)
        {
            if (route == null)
                return false;

            // The route's own start camera must cover the bounded W refresh that route
            // entry validation may send, not just the first W of the path leg.
            ApplyRouteStartCameraBeforeWRefresh(route, $"{stageName} route entry");

            int expectedMap = route.ProtectionMapNumber;

            DestinationValidationContext? destination = route.StartCheckEnabled
                ? DestinationValidationContext.ForStartPosition(
                    expectedMap,
                    route.StartPositionX,
                    route.StartPositionY,
                    $"{stageName} route '{route.PathFile}' start")
                : expectedMap > 0
                    ? DestinationValidationContext.ForMap(expectedMap, $"{stageName} route '{route.PathFile}' map")
                    : null;

            PositionSyncResult sync = await _positionSync.EnsurePositionReadyAsync(
                $"{stageName} route entry '{route.PathFile}'",
                expectedMap,
                destination,
                token);

            if (token.IsCancellationRequested)
                return false;

            if (sync.Kind == PositionSyncResultKind.Ready)
            {
                _log($"[{stageName}] Route entry position validated for '{route.PathFile}': {sync.State.Describe()} DestinationStatus={sync.DestinationStatus}.");
                return true;
            }

            _log($"[{stageName}] Route entry position NOT validated ({sync.Kind}: {sync.Message}; DestinationStatus={sync.DestinationStatus}) — the path runner and initial RouteResync stay blocked so no waypoint is selected from unvalidated coordinates.");
            if (route.StartCheckEnabled && destination != null)
                _routeStartFailure = ($"{stageName} route '{route.PathFile}' entry: {sync.Kind}: {sync.Message}", destination, sync);

            return false;
        }

        // ======================== Map-based startup entry ========================

        /// <summary>Outcome of the one-time map-based startup detection.</summary>
        internal enum StartupEntryOutcome
        {
            /// <summary>A matching action was selected; the flow starts on it.</summary>
            Selected,

            /// <summary>The client's current location could not be validated.</summary>
            LocationUnconfirmed,

            /// <summary>No safe action could be determined; the workflow must not start.</summary>
            Failed
        }

        /// <summary>
        /// Runs the map-based startup detection ONCE for an explicit user-initiated workflow
        /// start and initializes the flow position from it:
        ///   1. Resolve a trustworthy player map/position (coherent reads, stable map,
        ///      post-transition freshness).
        ///   2. Select the FIRST flow action (and the FIRST route inside it) whose starting
        ///      map matches the observed map — see <see cref="BotStartupActionSelector"/>.
        ///   3. Initialize <see cref="_flowIndex"/> plus <see cref="_repotPathIndex"/> or
        ///      <see cref="_stepRouteIndex"/> for the selected action.
        ///
        /// It is called from <see cref="StartAsync"/> only. Routes that were skipped are NOT
        /// marked as completed; after the selected action finishes the normal workflow
        /// progression (and route rotation) continues exactly as before.
        /// </summary>
        private async Task<StartupEntryOutcome> ApplyStartupSelectionAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            var steps = _profile.FlowSteps;
            if (steps == null || steps.Count == 0)
            {
                _log("[Startup] The profile has no flow steps — the workflow will not start.");
                return StartupEntryOutcome.Failed;
            }

            StartupEntryOutcome SelectRepotRecovery(string reason, StartupEntryOutcome failure)
            {
                if (!RestartFromRepot(reason, duringStartup: true))
                    return failure;

                StartupSelectionText = $"Repot recovery at flow step {_flowIndex + 1}";
                return StartupEntryOutcome.Selected;
            }

            if (!BotStartupActionSelector.HasConfiguredStartupMaps(_profile))
            {
                return SelectRepotRecovery("No flow step or route declares a starting map", StartupEntryOutcome.Failed);
            }

            _log("[Startup] Map-based startup detection running — resolving the player's current map and position...");
            PlayerStateSnapshot? location = await ResolveStartupLocationAsync(token);
            if (token.IsCancellationRequested || _stopRequested)
                return StartupEntryOutcome.Failed;

            if (location is not { HasCoherentState: true } observed)
            {
                return SelectRepotRecovery("The current location did not resolve a startup action", StartupEntryOutcome.LocationUnconfirmed);
            }

            BotStartupSelection selection = BotStartupActionSelector.Select(_profile, observed.Map);
            switch (selection.Status)
            {
                case BotStartupSelectionStatus.NoStartupMapConfigured:
                    _log($"[Startup] Startup aborted: {selection.Reason} Configure the starting map of the actions that may be started.");
                    return StartupEntryOutcome.Failed;

                case BotStartupSelectionStatus.NoMatchingAction:
                    return SelectRepotRecovery($"Observed map {observed.Map} at ({observed.X},{observed.Y}) does not match a starting action",
                        StartupEntryOutcome.Failed);

                case BotStartupSelectionStatus.InvalidInput:
                    _log($"[Startup] Startup aborted: {selection.Reason}");
                    return StartupEntryOutcome.Failed;
            }

            var step = selection.Step;
            if (step == null)
            {
                _log("[Startup] Startup aborted: the selector returned no step.");
                return StartupEntryOutcome.Failed;
            }

            _flowIndex = selection.FlowIndex;
            int startupRouteIndex = ResolveStartupRouteIndex(selection, observed);

            if (step.Type == BotFlowStepType.Repot && !step.SelectRepotRouteByStartPosition)
            {
                // Alternative repot routes: start with the first matching repot route and let
                // the existing _repotPathIndex advancement rotate from there.
                _repotPathIndex = Math.Max(0, selection.RouteIndex);
            }
            else if (selection.RouteIndex >= 0 && step.Type is BotFlowStepType.Path or BotFlowStepType.ExpLoop)
            {
                // Route group: start with the first matching route; AdvanceRoute() keeps the
                // existing rotation behavior after this execution.
                _stepRouteIndex[step] = selection.RouteIndex;
            }

            if (step.Type is BotFlowStepType.Path or BotFlowStepType.ExpLoop)
            {
                _startupRouteEntry = new StartupRouteEntry(step, Math.Max(0, selection.RouteIndex), selection.StartMapNumber);
            }

            StartupSelectionText = $"flow step {selection.FlowIndex + 1}/{steps.Count}" +
                                    (startupRouteIndex >= 0 ? $", route {startupRouteIndex + 1}" : "") +
                                    $", start map {selection.StartMapNumber}";

            _log($"[Startup] Selected {StartupSelectionText}: {DescribeStep(step)}.");
            _log(SelectsRepotRouteByPosition(step)
                ? "[Startup] The map matched a Repot step. Repot will select the route from the current position."
                : $"[Startup] Reason: {selection.Reason}");
            _log($"[Startup] Player location: map {observed.Map}, position ({observed.X},{observed.Y}). Earlier flow steps are not executed on this start, and skipped routes are not marked as completed.");

            return StartupEntryOutcome.Selected;
        }

        /// <summary>
        /// Resolves the player's current map/position for the startup detection and proves it
        /// trustworthy before a single waypoint may be selected from it:
        ///
        ///   1. Coherent snapshot gate — the player pointer, the map read, a nonzero map and
        ///      the X/Y read must all succeed (<see cref="GameMemoryService.GetPlayerStateSnapshot"/>;
        ///      one pointer read for map + position, never a pair of independent reads).
        ///   2. Stable map confirmation — the same map must be observed for
        ///      <see cref="BotConstants.Delays.MapTransitionStableReadCount"/> consecutive reads
        ///      inside the existing map-settlement window.
        ///   3. Post-transition freshness — handled through the existing
        ///      <see cref="PositionSyncService"/> lifecycle. A pending transition is resolved,
        ///      and when the profile declares a baseline map/location the player is NOT standing
        ///      on, the location is treated as a post-transition one: its coordinates must be
        ///      proven live (bounded mini-W refresh through PositionSync), so the confirmed COT
        ///      failure — map 36 exposed while X/Y still belong to Etana — can never select a
        ///      waypoint from stale data.
        ///
        /// Returns the validated snapshot, or null so the caller can select Repot recovery.
        /// </summary>
        private async Task<PlayerStateSnapshot?> ResolveStartupLocationAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            // ── 1. Coherent snapshot gate ──
            var coherentDeadline = DateTime.UtcNow.AddMilliseconds(BotConstants.Delays.ValidMapReadTimeoutMs);
            PlayerStateSnapshot snapshot = default;
            bool coherent = false;

            while (DateTime.UtcNow < coherentDeadline)
            {
                token.ThrowIfCancellationRequested();
                snapshot = _memoryService.GetPlayerStateSnapshot();
                if (IsStartupLocationReadCoherent(snapshot))
                {
                    coherent = true;
                    break;
                }

                await PausableDelayAsync(BotConstants.Delays.MapTransitionPollMs, token);
            }

            if (!coherent)
            {
                _log($"[Startup] Player location is not readable ({DescribeStartupLocationFailure(snapshot)}) within {BotConstants.Delays.ValidMapReadTimeoutMs} ms.");
                return null;
            }

            // ── 2. Stable map confirmation (existing synchronization configuration) ──
            int stableMap = snapshot.Map;
            int stableReads = 1;
            var settleDeadline = DateTime.UtcNow.AddMilliseconds(BotConstants.Delays.MapTransitionSettleTimeoutMs);

            while (stableReads < BotConstants.Delays.MapTransitionStableReadCount &&
                   DateTime.UtcNow < settleDeadline)
            {
                await PausableDelayAsync(BotConstants.Delays.MapTransitionPollMs, token);
                token.ThrowIfCancellationRequested();

                PlayerStateSnapshot next = _memoryService.GetPlayerStateSnapshot();
                if (!IsStartupLocationReadCoherent(next))
                {
                    _log($"[Startup] Ignoring an incoherent location read while confirming the map ({DescribeStartupLocationFailure(next)}).");
                    stableReads = 0;
                    continue;
                }

                if (next.Map != stableMap)
                {
                    _log($"[Startup] Map changed during confirmation ({stableMap} -> {next.Map}); restarting map stability confirmation.");
                    stableMap = next.Map;
                    stableReads = 1;
                    snapshot = next;
                    continue;
                }

                stableReads++;
                snapshot = next;
            }

            if (stableReads < BotConstants.Delays.MapTransitionStableReadCount)
            {
                _log($"[Startup] Map did not stabilize within {BotConstants.Delays.MapTransitionSettleTimeoutMs} ms.");
                return null;
            }

            _log($"[Startup] Location confirmed: map {snapshot.Map}, position ({snapshot.X},{snapshot.Y}) (map read {stableReads}x stable).");

            // Apply the candidate's camera for the refresh only. Navigation still waits
            // for the validated snapshot and a fresh repot position check.
            BotStartupSelection selection = BotStartupActionSelector.Select(_profile, snapshot.Map);
            int routeIndex = ResolveStartupRouteIndex(selection, snapshot);
            ApplyStartupRouteStartCameraBeforeWRefresh(selection.Step, routeIndex);

            // ── 3. Post-transition freshness through the existing PositionSync lifecycle ──
            PositionSyncResult sync;
            DestinationValidationContext? shopDestination = null;

            bool repotByPosition = SelectsRepotRouteByPosition(selection.Step);
            if (RefreshPositionAfterLogin)
                _positionSync.BeginTransition($"login world entry on map {snapshot.Map}", snapshot, requireWRefresh: true);

            if (repotByPosition)
            {
                var shopDestinations = GetRepotShopDestinations(selection.Step!, snapshot.Map).ToArray();
                var startupDestination = DestinationValidationContext.ForAnyOf(
                    [CreateRepotStartDestination(selection.Step!), .. shopDestinations],
                    "configured repot starts or shop endpoints");
                sync = await _positionSync.EnsurePositionReadyAsync(
                    "repot startup location", snapshot.Map, startupDestination, token);

                if (sync.IsReady && FindRepotRouteAtPosition(selection.Step!, sync.State) < 0)
                    shopDestination = shopDestinations.FirstOrDefault(destination => destination.Matches(sync.State));
            }
            else if (RefreshPositionAfterLogin)
            {
                var loginDestination = DestinationValidationContext.ForMap(snapshot.Map, "login world entry");
                sync = await _positionSync.SynchronizeAsync(snapshot.Map, loginDestination, token);
            }
            else if (_positionSync.HasPendingTransition)
            {
                _log("[Startup] A position transition is still pending — validating it before any startup decision.");
                sync = await _positionSync.SynchronizeAsync(snapshot.Map, token);
            }
            else if (IsStartupLocationAtDeclaredBaseline(snapshot))
            {
                _log("[Startup] The player stands at a configured start location — no post-transition freshness proof is needed.");
                sync = await _positionSync.EnsurePositionReadyAsync(
                    "startup location detection",
                    snapshot.Map,
                    token);
            }
            else if (ProfileDeclaresStartBaseline)
            {
                // The player is NOT standing where the profile says the run starts. This is
                // exactly the case where the game may still expose the previous map's X/Y
                // after a portal (COT map 36 with Etana coordinates). Treat the observation
                // as a post-transition position: anchor a transition on it and require
                // PositionSync to prove the coordinates are live (bounded mini-W refresh) or
                // stop the startup instead of guessing a waypoint.
                string declaredBaseline = _profile.EnableStartPositionCheck
                    ? $"map {_profile.ProtectionMapNumber} at ({_profile.StartPositionX},{_profile.StartPositionY}) " +
                      $"within tolerance {Math.Max(0, _profile.StartPositionTolerance)}"
                    : $"map {_profile.ProtectionMapNumber} (profile start-position check disabled)";
                _log($"[Startup] The player is not at the profile's declared baseline ({declaredBaseline}) — " +
                     "proving that the observed coordinates belong to the current map before selecting an action.");
                _positionSync.BeginTransition(
                    $"startup location detection (map {snapshot.Map})",
                    snapshot);
                sync = await _positionSync.SynchronizeAsync(snapshot.Map, token);
            }
            else
            {
                // No spawn baseline configured: keep the normal, context-free readiness check
                // (a coherent read is enough when nothing points at a transition).
                sync = await _positionSync.EnsurePositionReadyAsync(
                    "startup location detection",
                    snapshot.Map,
                    token);
            }

            if (token.IsCancellationRequested || _stopRequested)
                return null;

            if (repotByPosition && !sync.IsReady)
            {
                RepotStartUnconfirmed = true;
                _log($"[Repot] Could not match the current position to a configured start. {sync.State.Describe()}.");
            }

            if (!sync.IsReady)
            {
                _log($"[Startup] Position NOT validated ({sync.Kind}: {sync.Message}; {sync.State.Describe()}) — " +
                     "no waypoint will be selected from this position.");
                return null;
            }

            if (!IsStartupLocationReadCoherent(sync.State))
            {
                _log($"[Startup] Post-validation snapshot is incomplete ({DescribeStartupLocationFailure(sync.State)}).");
                return null;
            }

            if (sync.State.Map != snapshot.Map)
            {
                _log($"[Startup] Map changed during position validation ({snapshot.Map} -> {sync.State.Map}).");
                return null;
            }

            if (shopDestination is { ExpectedX: int shopX, ExpectedY: int shopY })
            {
                _hasRepotPoint = true;
                _repotPointMap = sync.State.Map;
                _repotPointX = shopX;
                _repotPointY = shopY;
                _log("[Startup] Resuming Repot at the shop. The route walk is already complete.");
            }

            _log($"[Startup] Position validated: {sync.State.Describe()} DestinationStatus={sync.DestinationStatus}.");
            return sync.State;
        }

        private int ResolveStartupRouteIndex(BotStartupSelection selection, PlayerStateSnapshot state)
            => SelectsRepotRouteByPosition(selection.Step)
                ? FindRepotRouteAtPosition(selection.Step!, state)
                : selection.RouteIndex;

        // Set the candidate route's camera before the mini-W position refresh at startup.
        private void ApplyStartupRouteStartCameraBeforeWRefresh(BotFlowStep? step, int routeIndex)
        {
            if (step == null)
                return;

            List<BotRouteStep>? routes = BotStartupActionSelector.GetCandidateRoutes(step);
            if (routeIndex < 0 || routes == null || routeIndex >= routes.Count)
                return;

            BotRouteStep? route = routes[routeIndex];
            if (route == null || string.IsNullOrWhiteSpace(route.PathFile))
                return;

            ApplyRouteStartCameraBeforeWRefresh(route, "Startup");
        }

        /// <summary>
        /// Writes a route's first positional waypoint start camera before any
        /// position-freshness W refresh can be sent for that route. Logged with the exact
        /// previous yaw so the ordering is provable from the bot log.
        /// </summary>
        private void ApplyRouteStartCameraBeforeWRefresh(BotRouteStep route, string context)
        {
            if (route == null || string.IsNullOrWhiteSpace(route.PathFile))
                return;

            int? angleBits = _pathLoader.LoadFirstPositionalStartCameraAngleBits(route.PathFile);
            if (!angleBits.HasValue)
                return;

            string before = _memoryService.TryGetCameraAngleBits(out int beforeBits)
                ? CameraAngleValue.Describe(beforeBits)
                : "unreadable";
            bool applied = _pathRunner.WCameraController != null
                ? _pathRunner.WCameraController.TrySetCameraAngleBits(angleBits.Value)
                : _memoryService.TrySetCameraAngleBits(angleBits.Value);
            string description = CameraAngleValue.Describe(angleBits);

            if (applied)
            {
                _log($"[StartCam] {context} — route '{route.PathFile}' first waypoint camera {description} applied BEFORE the position-refresh W (was {before}).");
            }
            else
            {
                _log($"[StartCam] {context} — route '{route.PathFile}' first waypoint camera {description} could NOT be applied before the position-refresh W (was {before}); a refresh W would run on the old camera.");
            }
        }

        /// <summary>
        /// True when a startup location read is usable: the player pointer, the map read, a
        /// nonzero map number and the X/Y read all succeeded in the SAME snapshot.
        /// </summary>
        private static bool IsStartupLocationReadCoherent(PlayerStateSnapshot snapshot)
        {
            return snapshot.HasCoherentState &&
                   snapshot.PlayerPointerReadSucceeded &&
                   snapshot.MapReadSucceeded &&
                   snapshot.Map != 0 &&
                   snapshot.PositionReadSucceeded;
        }

        private static string DescribeStartupLocationFailure(PlayerStateSnapshot snapshot)
        {
            if (!snapshot.PlayerPointerReadSucceeded)
                return "player pointer read failed";
            if (!snapshot.MapReadSucceeded)
                return "map read failed";
            if (snapshot.Map == 0)
                return "map read returned 0 (not a valid map)";
            if (!snapshot.PositionReadSucceeded)
                return "X/Y read failed";
            return snapshot.Describe();
        }

        /// <summary>
        /// True when the profile declares the map its run is based on
        /// (<see cref="BotProfile.ProtectionMapNumber"/>). Such a profile says "the bot belongs
        /// to this map", so a startup anywhere else is treated as a post-transition location
        /// whose coordinates must be proven live instead of being trusted from a coherent read
        /// alone. Profiles without a protection map use the plain readiness check.
        /// </summary>
        private bool ProfileDeclaresStartBaseline => _profile.ProtectionMapNumber > 0;

        /// <summary>
        /// True when the snapshot already satisfies the profile's configured start position
        /// (same map + coordinates within the configured tolerance) — i.e. the profile's own
        /// start gate would pass, so no post-transition freshness proof is required. Only an
        /// ENABLED profile start check declares such a position; without it the liveness proof
        /// still runs for a map-based start.
        /// </summary>
        private bool IsStartupLocationAtDeclaredBaseline(PlayerStateSnapshot snapshot)
        {
            if (!ProfileDeclaresStartBaseline || !_profile.EnableStartPositionCheck)
                return false;

            return StartPositionMatches(
                snapshot,
                _profile.StartPositionX,
                _profile.StartPositionY,
                _profile.ProtectionMapNumber,
                Math.Max(0, _profile.StartPositionTolerance),
                out _,
                out _);
        }

        /// <summary>
        /// True when the one-shot startup entry belongs to THIS flow step + route, i.e. the next
        /// execution of this route is the initial resume of the map selected at startup.
        /// </summary>
        private bool IsStartupRouteEntry(BotFlowStep step, int routeIndex)
            => _startupRouteEntry is { } entry &&
               ReferenceEquals(entry.Step, step) &&
               entry.RouteIndex == routeIndex;

        /// <summary>
        /// Consumes the one-shot startup entry exception. It must not survive into retries,
        /// later route executions, repots or workflow cycles, so it is cleared as soon as the
        /// initial route execution has been validated.
        /// </summary>
        private void ConsumeStartupRouteEntry(BotFlowStep step, int routeIndex)
        {
            if (!IsStartupRouteEntry(step, routeIndex))
                return;

            _startupRouteEntry = null;
            _log($"[Startup] The one-shot startup route entry for '{DescribeStep(step)}' (route {routeIndex + 1}) is consumed — " +
                 "all further route entries use the normal configured start protection.");
        }

        /// <summary>
        /// Discards the one-shot startup entry when the workflow position no longer points at the
        /// selected step, so it can never bypass protection for an unrelated later action.
        /// </summary>
        private void DropForeignStartupRouteEntry(BotFlowStep step)
        {
            if (_startupRouteEntry is not { } entry)
                return;
            if (ReferenceEquals(entry.Step, step))
                return;

            _startupRouteEntry = null;
            _log("[Startup] The one-shot startup route entry was discarded because the workflow position moved to a different step before that route started.");
        }

        /// <summary>
        /// Startup-entry variant of the route start gates. The startup detection selected this
        /// route BECAUSE the player already stands on its map, and the startup location was
        /// validated, so the route's configured ENTRANCE coordinates are not demanded (they only
        /// describe one valid point of the hunting route). The map invariant and a validated,
        /// trustworthy position stay mandatory, and no teleport is ever attempted here.
        /// </summary>
        private async Task<bool> EnsureStartupRouteEntryValidatedAsync(
            BotRouteStep route,
            int startupMap,
            string stageName,
            CancellationToken token)
        {
            if (route == null)
                return false;

            int expectedMap = route.ProtectionMapNumber > 0
                ? route.ProtectionMapNumber
                : startupMap;

            if (expectedMap <= 0)
            {
                _log($"[Startup] {stageName} route '{route.PathFile}' has no usable map invariant (route map {route.ProtectionMapNumber}, startup map {startupMap}) — refusing to start the route.");
                return false;
            }

            if (startupMap > 0 && startupMap != expectedMap)
            {
                _log($"[Startup] {stageName} route '{route.PathFile}' validates map {expectedMap} but the startup location is map {startupMap} — refusing to start the route.");
                return false;
            }

            DestinationValidationContext destination = DestinationValidationContext.ForMap(
                expectedMap,
                $"startup {stageName} entry '{route.PathFile}'");

            PositionSyncResult sync = await _positionSync.EnsurePositionReadyAsync(
                $"{stageName} startup entry '{route.PathFile}'",
                expectedMap,
                destination,
                token);

            if (token.IsCancellationRequested)
                return false;

            if (sync.Kind == PositionSyncResultKind.Ready && sync.State.Map == expectedMap)
            {
                _log($"[Startup] {stageName} route '{route.PathFile}' entry validated on map {sync.State.Map} at ({sync.State.X},{sync.State.Y}) " +
                     $"(DestinationStatus={sync.DestinationStatus}). The configured entrance position ({route.StartPositionX},{route.StartPositionY}) is not required for this initial startup resume; " +
                     "MovementSystem resynchronizes to the appropriate waypoint.");
                return true;
            }

            _log($"[Startup] {stageName} route '{route.PathFile}' entry NOT validated ({sync.Kind}: {sync.Message}; {sync.State.Describe()}) — " +
                 "the path runner stays blocked so no waypoint is selected from unvalidated coordinates.");
            return false;
        }

        private async Task<bool> RunRouteStartProtectionAsync(
            BotRouteStep route, string stageName, CancellationToken token)
        {
            if (!route.StartCheckEnabled)
                return true;

            int tolerance = Math.Max(0, route.StartPositionTolerance);
            var destination = DestinationValidationContext.ForPosition(
                route.ProtectionMapNumber,
                route.StartPositionX,
                route.StartPositionY,
                Math.Max(BotConstants.Delays.PositionSyncDestinationValidationRadiusTiles, tolerance),
                $"{stageName} route '{route.PathFile}' start");
            _log($"[StartProtection] Checking {destination.Describe()} Tolerance={tolerance}.");

            PositionSyncResult sync = await _positionSync.EnsurePositionReadyAsync(
                "StartProtection", route.ProtectionMapNumber, destination, token);
            if (token.IsCancellationRequested || IsDeathRecoveryRequested)
                return false;

            _log($"[StartProtection] PositionSync {sync.Kind.ToString().ToUpperInvariant()} ({sync.Message}; {sync.State.Describe()}).");
            string cause;
            if (sync.IsValidated)
            {
                if (StartPositionMatches(sync.State, route.StartPositionX, route.StartPositionY,
                    route.ProtectionMapNumber, tolerance, out bool mapMatches, out bool positionMatches))
                {
                    _log("[StartProtection] PASS");
                    return true;
                }

                cause = $"protected start mismatch (map matches: {mapMatches}, position matches: {positionMatches})";
                _log($"[StartProtection] Genuine mismatch confirmed: {cause}.");
            }
            else
            {
                cause = $"{sync.Kind}: {sync.Message}";
                _log("[StartProtection] Destination validation UNCONFIRMED. Start check postponed. Town teleport BLOCKED: position validity not established.");
            }

            _routeStartFailure = ($"{stageName} route '{route.PathFile}', {cause}", destination, sync);
            return false;
        }

        private static bool StartPositionMatches(
            PlayerStateSnapshot state,
            int startX,
            int startY,
            int mapNumber,
            int tolerance,
            out bool mapMatches,
            out bool positionMatches)
        {
            mapMatches = mapNumber <= 0 || (state.MapReadSucceeded && state.Map == mapNumber);
            positionMatches = state.PositionReadSucceeded &&
                              Math.Abs((int)state.X - startX) <= tolerance &&
                              Math.Abs((int)state.Y - startY) <= tolerance;
            return mapMatches && positionMatches;
        }

        /// <summary>
        /// Takes a fresh snapshot and captures a low-HP-potions screenshot when the
        /// teleport is needed because of low HP potions. Used right before teleporting
        /// from the Repot step (which can be reached without going through ExpLoop,
        /// e.g. the flow starts with an empty potion stock).
        /// </summary>
        private void CaptureLowHpPotionsScreenshotIfNeeded()
        {
            try
            {
                var snapshot = _memoryService.GetSnapshot();
                ApplyClassRepotSettings();
                if (_repotDetector.IsLowHpPotions(snapshot))
                    CaptureLowHpPotionsScreenshot(snapshot);
            }
            catch (Exception ex)
            {
                _log($"[Repot] Failed to check HP potions before screenshot: {ex.Message}");
            }
        }

        /// <summary>
        /// Captures ALL screens (full virtual screen across every monitor) and saves it
        /// to Screenshots/LowHpPotions/ when the bot needs to teleport because of low HP potions.
        /// </summary>
        private void CaptureLowHpPotionsScreenshot(GameSnapshot snapshot)
        {
            try
            {
                _log($"[Repot] Low HP potions ({snapshot.HpPotions} <= {_repotDetector.MinHpPotions}) — capturing screenshot before teleport.");

                var virtualScreen = System.Windows.Forms.SystemInformation.VirtualScreen;

                using (Bitmap bitmap = new Bitmap(virtualScreen.Width, virtualScreen.Height))
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.CopyFromScreen(virtualScreen.X, virtualScreen.Y, 0, 0, bitmap.Size);

                    string screenshotsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "Screenshots", "LowHpPotions");
                    Directory.CreateDirectory(screenshotsDir);

                    string fileName = $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.png";
                    string filePath = Path.Combine(screenshotsDir, fileName);

                    bitmap.Save(filePath, ImageFormat.Png);
                    _log($"[Repot] Low HP potions screenshot saved: {filePath}");
                }
            }
            catch (Exception ex)
            {
                _log($"[Repot] Failed to capture low HP potions screenshot: {ex.Message}");
            }
        }

        /// <summary>
        /// Position-based repot steps accept any of their configured starts as town
        /// arrival evidence. Other steps use the profile's town baseline when configured.
        /// </summary>
        private DestinationValidationContext? CreateTownDestinationValidationContext()
        {
            if (GetNextRepotStep() is { SelectRepotRouteByStartPosition: true } step)
                return CreateRepotStartDestination(step);

            if (!_profile.EnableStartPositionCheck)
                return null;

            if (_profile.ProtectionMapNumber <= 0)
                return null;

            if (_profile.StartPositionX == 0 && _profile.StartPositionY == 0)
                return null;

            return DestinationValidationContext.ForStartPosition(
                _profile.ProtectionMapNumber,
                _profile.StartPositionX,
                _profile.StartPositionY,
                "town start position (profile)");
        }

        private BotFlowStep? GetNextRepotStep()
        {
            var steps = _profile.FlowSteps;
            if (steps == null || steps.Count == 0)
                return null;

            int current = _flowIndex >= 0 && _flowIndex < steps.Count ? _flowIndex : 0;
            for (int offset = 0; offset < steps.Count; offset++)
            {
                var step = steps[(current + offset) % steps.Count];
                if (step?.Type == BotFlowStepType.Repot)
                    return step;
            }

            return null;
        }

        private static bool SelectsRepotRouteByPosition(BotFlowStep? step)
            => step is { Type: BotFlowStepType.Repot, SelectRepotRouteByStartPosition: true };

        private IEnumerable<DestinationValidationContext> GetRepotShopDestinations(BotFlowStep step, int map)
        {
            foreach (var route in step.RepotPaths ?? [])
            {
                if (CreateRepotRouteStartContext(step, route)?.ExpectedMap != map)
                    continue;

                var waypoints = _pathLoader.LoadSegment(route.PathFile);
                if (waypoints is not { Count: > 1 } || waypoints[^1].IsOperationStep)
                    continue;

                var endpoint = waypoints[^1];
                yield return DestinationValidationContext.ForPositionWithinDistance(
                    map, (int)Math.Round(endpoint.X), (int)Math.Round(endpoint.Y),
                    (int)BotConstants.Movement.RouteResyncNearWaypointDistance, $"{route.PathFile} shop endpoint");
            }
        }

        private static DestinationValidationContext CreateRepotStartDestination(BotFlowStep step)
        {
            var starts = (step.RepotPaths ?? new List<BotRouteStep>())
                .Select(route => CreateRepotRouteStartContext(step, route))
                .OfType<DestinationValidationContext>()
                .ToArray();
            return DestinationValidationContext.ForAnyOf(starts, "configured repot starts");
        }

        private static DestinationValidationContext? CreateRepotRouteStartContext(BotFlowStep step, BotRouteStep? route)
        {
            if (route == null || string.IsNullOrWhiteSpace(route.PathFile) || route.StartPositionTolerance < 0 ||
                (route.StartPositionX == 0 && route.StartPositionY == 0))
                return null;

            int map = BotStartupActionSelector.ResolveStartMap(route.StartMapNumber, step.StartMapNumber);
            return map > 0
                ? DestinationValidationContext.ForPosition(map, route.StartPositionX, route.StartPositionY,
                    route.StartPositionTolerance, route.PathFile)
                : null;
        }

        private int FindRepotRouteAtPosition(BotFlowStep step, PlayerStateSnapshot state)
        {
            if (!state.HasCoherentState || step.RepotPaths == null)
                return -1;

            int bestIndex = -1;
            double bestDistance = double.PositiveInfinity;
            long bestLastUsed = long.MaxValue;
            for (int i = 0; i < step.RepotPaths.Count; i++)
            {
                var start = CreateRepotRouteStartContext(step, step.RepotPaths[i]);
                if (start == null || !start.Matches(state))
                    continue;

                double dx = (double)state.X - start.ExpectedX!.Value;
                double dy = (double)state.Y - start.ExpectedY!.Value;
                double distance = dx * dx + dy * dy;
                long lastUsed = _repotRouteLastUsed.GetValueOrDefault((step, i));
                if (distance < bestDistance || (distance == bestDistance && lastUsed < bestLastUsed))
                {
                    bestIndex = i;
                    bestDistance = distance;
                    bestLastUsed = lastUsed;
                }
            }

            return bestIndex;
        }

        private void ApplyRepotStartCameraBeforeTownTeleportWRefresh()
        {
            if (GetNextRepotStep() is { SelectRepotRouteByStartPosition: true } positionBasedStep)
            {
                // This reading only informs camera setup for W. The post-W position
                // decides which route the bot walks.
                int candidate = FindRepotRouteAtPosition(positionBasedStep, _positionSync.CaptureCurrentState());
                if (candidate >= 0)
                    ApplyRouteStartCameraBeforeWRefresh(positionBasedStep.RepotPaths[candidate], "TeleportToCity");
                return;
            }

            var repotStep = _profile.FlowSteps?.FirstOrDefault(
                step => step != null && step.Type == BotFlowStepType.Repot);
            var routes = repotStep?.RepotPaths;
            if (routes == null || routes.Count == 0)
                return;

            int index = _repotPathIndex;
            if (index < 0 || index >= routes.Count)
                index = 0;

            ApplyRouteStartCameraBeforeWRefresh(routes[index], "TeleportToCity");
        }

        /// <summary>
        /// Teleports to the city with the profile's teleport key, waits for the game UI
        /// to settle and validates the post-transition position. A screenshot is captured
        /// right after the teleport scroll is triggered (before the town loads) into
        /// Screenshots/TownPortals. The pre-teleport snapshot is marked BEFORE the key is
        /// sent so stale city coordinates can be detected instead of being compared with
        /// the route start.
        ///
        /// The transition is marked as a MANDATORY W refresh: an in-town teleport can keep
        /// the same map and publish a partially stale coordinate, so
        /// <see cref="PositionSyncService"/> always presses W, re-reads the settled
        /// position and validates it before the route / RouteResync may start from it.
        /// </summary>
        private async Task<bool> TeleportToCity(CancellationToken token)
        {
            await WaitIfPausedAsync(token);
            if (token.IsCancellationRequested) return false;

            byte vk = (byte)_profile.TeleportKey;
            byte scan = (byte)_profile.TeleportScanCode;

            _lastTownTeleportSync = null;
            _repotRouteRetry = null;
            _positionSync.MarkTransitionImminent("TeleportToCity", requireWRefresh: true);

            bool arrived;
            if (TownTeleportOverride is { } townTeleport)
            {
                _log("[Teleport] Town teleport input/arrival provided by the override; the post-teleport position validation still runs.");
                arrived = await townTeleport(token);
            }
            else
            {
                // Make sure the game window is focused before injecting the teleport
                // key, otherwise keybd_event may deliver the keypress to another window.
                _focusGameWindow();

                _log($"[Teleport] Pressing key (vk={vk}) for town teleport...");
                keybd_event(vk, scan, 0, 0);
                try
                {
                    await PausableDelayAsync(BotConstants.Delays.TeleportKeyDownMs, token);
                }
                finally
                {
                    // Stop/cancellation during the key-down interval must never leave the
                    // teleport key physically held or allow another phase to inherit it.
                    keybd_event(vk, scan, KEYEVENTF_KEYUP, 0);
                }

                token.ThrowIfCancellationRequested();
                // Screenshot immediately after the teleport scroll is triggered — before the
                // town starts loading — so the image shows the state at the moment of teleport.
                ScreenshotService.CaptureFullScreen(ScreenshotService.TownPortalsFolder, _log, "[Teleport]");

                arrived = false;
                for (int i = 0; i < BotConstants.Delays.TeleportWaitIterations; i++)
                {
                    await PausableDelayAsync(BotConstants.Delays.TeleportWaitIterationMs, token);
                    if (_memoryService.GetIsInCity())
                    {
                        _log("[Teleport] Arrived in city.");
                        arrived = true;
                        break;
                    }
                }

                if (!arrived)
                    _log("[Teleport] Teleport wait timeout — proceeding anyway.");

                // The game UI (loading screen → world render) needs time to finish after the
                // in-city flag becomes readable. Starting to move immediately makes the client
                // ignore input and the bot misreads the still-loading state as stuck (action=1).
                _log($"[Teleport] Waiting {BotConstants.Delays.PostTeleportUiLoadMs} ms for the game UI to load...");
                await PausableDelayAsync(BotConstants.Delays.PostTeleportUiLoadMs, token);
            }

            // The town teleport is validated against its OWN destination: the arrival flag
            // plus a coherent, fresh position on whatever map the town is. When the profile
            // declares its town baseline, that baseline is the destination expectation, so
            // a same-map teleport to the same spawn with a blocked W is not rejected as
            // stale merely because the coordinates did not change. The route start of the
            // location we teleported AWAY from is never used here.
            DestinationValidationContext? townDestination = CreateTownDestinationValidationContext();

            // The mandatory W refresh below is the first W after the teleport. Set the next
            // repot path's configured start camera first, so the refresh is pressed at the
            // angle the repot leg must use instead of the previous exp/scan yaw.
            ApplyRepotStartCameraBeforeTownTeleportWRefresh();

            _log($"[Teleport] Waiting for PositionSync after town teleport... InCity={_memoryService.GetIsInCity()} Destination={(townDestination != null ? townDestination.Describe() : "none")}");
            PositionSyncResult sync = await _positionSync.SynchronizeAsync(expectedMap: 0, destination: townDestination, token);
            _lastTownTeleportSync = sync;
            if (token.IsCancellationRequested)
                return false;

            if (sync.IsReady)
            {
                _log($"[Teleport] Town destination validated: {sync.State.Describe()} InCity={_memoryService.GetIsInCity()} DestinationStatus={sync.DestinationStatus}.");
                return true;
            }

            _log($"[Teleport] PositionSync {sync.Kind.ToString().ToUpperInvariant()} — {sync.Message} ({sync.State.Describe()}). Movement/start checks stay blocked until the position is validated.");
            return false;
        }
    }
}
