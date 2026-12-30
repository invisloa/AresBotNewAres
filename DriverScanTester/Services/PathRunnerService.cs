using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    public enum PathRunStopReason
    {
        None,
        Completed,
        Cancelled,
        ZoneBlocked,
        CityStuck,
        WaypointRepotRequested,
        ReportAndGoBack,
        NavigationFailure,
        PositionUnavailable,
        RouteRecoveryFailed,

        /// <summary>
        /// A confirmed unexpected map change invalidated the route's map invariant.
        /// The route is permanently dead for this execution; the coordinator must
        /// synchronize the post-transition position before any new action.
        /// </summary>
        MapTransition,
        Error,
        GameUnresponsive,
        NavigationStuck
    }

    /// <summary>
    /// Runs a MovementSystem on a given set of waypoints.
    /// The configured steering mode is the default for waypoints without their own
    /// per-point override (KeyboardTurn/WAD by default); a waypoint's
    /// <see cref="Waypoint.SteeringMode"/> wins when set.
    /// Abstracts away the MovementSystem lifecycle so both the old MainViewModel
    /// and the new BotWorkflowCoordinator can use it.
    /// </summary>
    public class PathRunnerService
    {
        private readonly GameMemoryService _memoryService;
        private readonly Action<string> _log;
        private readonly bool _enableWaypointSpecialRecoveries;
        private readonly MovementSteeringMode _steeringMode;
        private MovementSystem? _movementSystem;
        private readonly object _runLock = new();
        private CancellationTokenSource? _activeRunCts;

        /// <summary>
        /// Shared pause switch. When set, the path loop suspends in place (inputs
        /// released) without discarding the MovementSystem, so resume continues with
        /// the same waypoint queue. Null = never paused.
        /// </summary>
        public BotPauseController? PauseController { get; set; }

        public MovementSystem? CurrentMovement => _movementSystem;
        public WKeyCameraController? WCameraController { get; }
        public WaypointRecoveryExecutor? WaypointRecoveryExecutor { get; set; }
        public Action<string>? OnGameUnresponsiveDetected { get; set; }
        internal MovementSystem.ReadMovementDesync? DequeueMovementDesync { get; init; }
        public PathRunStopReason LastStopReason { get; private set; } = PathRunStopReason.None;

        /// <summary>
        /// True while <see cref="RunPathAsync"/> owns this runner. A caller that would start
        /// its own path on a shared runner (e.g. a custom operation moving the player) must
        /// check this first: starting a second run would replace the active movement system
        /// and leave two movement owners.
        /// </summary>
        public bool IsRunning
        {
            get { lock (_runLock) return _activeRunCts != null; }
        }

        public PathRunnerService(
            GameMemoryService memoryService,
            Action<string> log,
            bool enableWaypointSpecialRecoveries = true,
            MovementSteeringMode steeringMode = MovementSteeringMode.KeyboardTurn,
            WKeyCameraController? wKeyCameraController = null)
        {
            _memoryService = memoryService;
            _log = log;
            _enableWaypointSpecialRecoveries = enableWaypointSpecialRecoveries;
            _steeringMode = steeringMode;
            WCameraController = wKeyCameraController;
        }

        /// <summary>
        /// Runs a set of waypoints until the path is completed or cancelled.
        /// For looped paths (exp loop), it runs indefinitely until cancellation.
        /// </summary>
        /// <param name="waypoints">The list of waypoints to follow.</param>
        /// <param name="loop">If true, the path loops continuously (for exp hunting).</param>
        /// <param name="token">Cancellation token to stop execution.</param>
        /// <param name="expectedMap">Route map invariant (route ProtectionMapNumber).
        /// 0 = no restriction (multi-map travel compatibility).</param>
        /// <param name="routeLabel">Optional route name used in [ExpMapGuard] diagnostics.</param>
        /// <param name="disableAllLoot">Profile-level override: when true this run performs
        /// no automatic loot work. The per-waypoint path-level flags are carried on the
        /// waypoints themselves and are never written back into saved path data.</param>
        /// <param name="ignoreAlliancePlayers">Profile-level override: when true, Alliance
        /// (green) player markers are ignored for the whole run in addition to the
        /// per-waypoint path-level flag.</param>
        /// <param name="ignoreEmpirePlayers">Profile-level override: when true, Empire
        /// (yellow) player markers are ignored for the whole run in addition to the
        /// per-waypoint path-level flag.</param>
        /// <param name="expHuntLoop">Explicit EXP-loop flag. True only when the active workflow
        /// step is <c>ExpLoop</c> (BotWorkflowCoordinator.ExecuteExpLoopStepAsync). It is passed
        /// to <see cref="MovementSystem.ExpHuntLoopMode"/> and requires the profile switch to
        /// enable the mana regen skill (key 6) — a looped travel route is never
        /// EXP hunting, so this is never inferred from <c>loop</c>.</param>
        /// <param name="enableManaRegen">Profile switch for Mage mana regeneration;
        /// false for old profiles and all non-EXP routes.</param>
        /// <param name="dotOpeningByClass">Per-class DoT opening configuration of the active
        /// profile. It applies to combat waypoints on Path and ExpLoop routes.</param>
        /// <param name="autoBuffController">Workflow state shared by normal profile routes, including travel and EXP.</param>
        /// <param name="lootPriority">Whether the profile prioritizes loot over combat.</param>
        /// <param name="shouldStopOnOtherPlayerMarker">Live setting for the route's optional player-marker response.</param>
        /// <param name="otherPlayerMarkerDetected">Host response to a confirmed other-player marker.</param>
        /// <param name="expectMapTransition">Stops the walk locally if movement becomes unresponsive
        /// so the caller can wait for a portal to finish loading.</param>
        /// <param name="monitorWaypointWeight">Monitors weight while the path is active and returns true for a repot.</param>
        /// <param name="stopOnNavigationStuck">Returns control to the caller on the first confirmed navigation stall.</param>
        /// <returns>True if the path completed normally (non-loop); false if cancelled.</returns>
        public async Task<bool> RunPathAsync(
            List<Waypoint> waypoints,
            bool loop,
            CancellationToken token,
            int expectedMap = 0,
            string routeLabel = "",
            bool disableAllLoot = false,
            bool ignoreAlliancePlayers = false,
            bool ignoreEmpirePlayers = false,
            bool expHuntLoop = false,
            bool enableManaRegen = false,
            IReadOnlyDictionary<PlayerClass, DotOpeningSettings>? dotOpeningByClass = null,
            AutoBuffController? autoBuffController = null,
            bool lootPriority = false,
            Func<bool>? shouldStopOnOtherPlayerMarker = null,
            Action? otherPlayerMarkerDetected = null,
            bool expectMapTransition = false,
            Func<MovementSystem, CancellationToken, Task<bool>>? monitorWaypointWeight = null,
            bool stopOnNavigationStuck = false)
        {
            LastStopReason = PathRunStopReason.None;
            if (waypoints == null || waypoints.Count == 0)
            {
                _log("[PathRunner] No waypoints provided.");
                LastStopReason = PathRunStopReason.Error;
                return false;
            }

            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            CancellationToken runToken = runCts.Token;
            lock (_runLock)
                _activeRunCts = runCts;

            // Determine initial mode from first waypoint
            var initialMode = waypoints[0].Mode;

            // Copy the class settings so profile edits cannot mutate an active route.
            IReadOnlyDictionary<PlayerClass, DotOpeningSettings>? routeDotOpening = null;
            if (dotOpeningByClass != null)
            {
                var copy = new Dictionary<PlayerClass, DotOpeningSettings>();
                foreach (var entry in dotOpeningByClass)
                {
                    if (entry.Value == null)
                        continue;
                    copy[entry.Key] = new DotOpeningSettings
                    {
                        Enabled = entry.Value.Enabled,
                        SkillKey = entry.Value.SkillKey,
                        AttackDurationMs = entry.Value.AttackDurationMs
                    };
                }
                routeDotOpening = copy;
            }

            MovementSystem movementSystem;
            try
            {
                movementSystem = new MovementSystem(
                    _memoryService,
                    _log,
                    targetX: waypoints[^1].X,
                    targetY: waypoints[^1].Y,
                    precision: MovementPrecision.Medium,
                    customPath: waypoints,
                    initialMode: initialMode,
                    loopPath: loop,
                    enableWaypointSpecialRecoveries: _enableWaypointSpecialRecoveries,
                    steeringMode: _steeringMode,
                    wKeyCameraController: WCameraController)
                {
                    InternalRepotEnabled = false, // External coordinator handles repot
                    WaypointRecoveryExecutor = WaypointRecoveryExecutor,
                    PauseController = PauseController,
                    DequeueMovementDesync = DequeueMovementDesync,
                    MobGroupingPausePredicate = () => PauseController?.IsPaused == true,
                    OnGameUnresponsiveDetected = expectMapTransition
                        ? null
                        : reason => OnGameUnresponsiveDetected?.Invoke(reason),
                    // Route map invariant: a route with an expected map must never keep
                    // navigating old-map waypoints after the player leaves that map.
                    ExpectedMap = expectedMap,
                    RouteLabel = routeLabel,
                    StopOnNavigationStuck = stopOnNavigationStuck,
                    DisableAllLootOverride = disableAllLoot,
                    IgnoreAlliancePlayersOverride = ignoreAlliancePlayers,
                    IgnoreEmpirePlayersOverride = ignoreEmpirePlayers,
                    // Explicit EXP-loop flag: enables the mana regen skill only
                    // for the workflow ExpLoop step with a combat waypoint mode.
                    ExpHuntLoopMode = expHuntLoop,
                    EnableManaRegen = enableManaRegen,
                    DotOpeningByClass = routeDotOpening,
                    AutoBuffController = autoBuffController,
                    LootPriorityMode = lootPriority
                };
            }
            catch
            {
                lock (_runLock)
                {
                    if (ReferenceEquals(_activeRunCts, runCts))
                        _activeRunCts = null;
                }
                throw;
            }
            _movementSystem = movementSystem;

            using CancellationTokenRegistration stopRegistration = runToken.Register(movementSystem.Stop);
            using var lootCts = CancellationTokenSource.CreateLinkedTokenSource(runToken);
            LootSystem? lootSystem = null;
            Task? lootTask = null;
            Task<bool>? weightTask = null;
            try
            {
                bool hasLootWaypoint = !disableAllLoot && waypoints.Any(w =>
                    !w.DisableAllLoot && (w.Mode is BotMode.MoveAndAttack or BotMode.MoveAndAttackAndLoot));
                bool needsMarkerResponse = otherPlayerMarkerDetected != null && waypoints.Any(w =>
                    w.Mode is BotMode.MoveAndAttack or BotMode.MoveAndAttackAndLoot);
                if (hasLootWaypoint || needsMarkerResponse)
                {
                    var routeLoot = new LootSystem(_memoryService, _log, WCameraController)
                    {
                        LootPriorityMode = lootPriority && hasLootWaypoint,
                        AutomaticLootDisabled = movementSystem.IsAutomaticLootDisabled,
                        PinkLootOnlyMode = !movementSystem.IsAutomaticLootDisabled &&
                            initialMode == BotMode.MoveAndAttack,
                        MoveAndAttackAndLootMode = !movementSystem.IsAutomaticLootDisabled &&
                            initialMode == BotMode.MoveAndAttackAndLoot,
                        IsPlayerDetectionEnabled = () => movementSystem.IsOtherPlayerDetectionEnabled,
                        ShouldIgnoreOtherPlayerMarker = movementSystem.ShouldIgnoreOtherPlayerMarker,
                        ShouldStopOnOtherPlayerMarker = shouldStopOnOtherPlayerMarker,
                        OtherPlayerMarkerDetected = otherPlayerMarkerDetected
                    };
                    lootSystem = routeLoot;
                    movementSystem.LootSystemRef = routeLoot;

                    if (hasLootWaypoint)
                    {
                        lootTask = Task.Run(() => UpdateRouteLootAsync(movementSystem, routeLoot,
                            needsMarkerResponse, lootCts.Token));
                        _log("[PathRunner] Loot system attached to combat waypoints.");
                    }
                }

                _log($"[PathRunner] Started path with {waypoints.Count} points, loop={loop}.");
                _log("[PathRunner] Entering main loop.");
                bool pauseLogged = false;
                while (!runToken.IsCancellationRequested)
                {
                    if (lootTask?.IsCompleted == true)
                    {
                        LastStopReason = PathRunStopReason.Error;
                        return false;
                    }

                    // Pause checkpoint: hold the route in place. MovementSystem keeps its
                    // waypoint queue, so resume continues with the same waypoint.
                    if (PauseController?.IsPaused == true)
                    {
                        if (!pauseLogged)
                        {
                            _log("[PathRunner] Paused — holding route position.");
                            pauseLogged = true;
                        }
                        movementSystem?.CancelMobGrouping("bot paused");
                        movementSystem?.PauseDotSweepInput();
                        movementSystem?.StopMoving();
                        movementSystem?.ReleaseCombatKeys();
                        await PauseController.WaitIfPausedAsync(runToken);
                        if (runToken.IsCancellationRequested) break;
                        _log("[PathRunner] Resumed — continuing route.");
                        pauseLogged = false;
                        continue;
                    }

                    await movementSystem.Update(runToken);

                    if (expectMapTransition && movementSystem.IsGameUnresponsiveDetected)
                    {
                        LastStopReason = PathRunStopReason.GameUnresponsive;
                        return false;
                    }

                    // A confirmed unexpected map change permanently invalidates the route.
                    // Abort before any recovery/combat/loot logic can act on old-map
                    // waypoints; the coordinator synchronizes the new position and runs
                    // the existing recovery workflow.
                    if (movementSystem.IsMapRouteInvalidated)
                    {
                        LastStopReason = PathRunStopReason.MapTransition;
                        _log($"[PathRunner] Route '{routeLabel}' invalidated — unexpected map " +
                             $"change confirmed (expected={movementSystem.ExpectedMap}, " +
                             $"observed={movementSystem.ConfirmedTransitionMap}); aborting path.");
                        return false;
                    }

                    // ReportAndGoBack teleport: the old route is dead. Abort immediately
                    // (no 10s ZoneBlock wait, no city-poll delay) so the coordinator can
                    // discard the stale Exp queue and start Repot from its first command.
                    if (movementSystem.IsReportAndGoBackRequested)
                    {
                        LastStopReason = PathRunStopReason.ReportAndGoBack;
                        _log("[PathRunner] ReportAndGoBack teleport requested — aborting path (coordinator will start Repot from scratch).");
                        return false;
                    }

                    if (movementSystem.HasRouteRecoveryFailed)
                    {
                        LastStopReason = PathRunStopReason.RouteRecoveryFailed;
                        _log("[PathRunner] Route recovery failed. Stopping the path.");
                        return false;
                    }

                    if (movementSystem.IsRoutePositionUnavailable)
                    {
                        LastStopReason = PathRunStopReason.PositionUnavailable;
                        _log("[PathRunner] Route position could not be established or recovered. Stopping the path.");
                        return false;
                    }

                    if (movementSystem.IsNavigationFailureEscalationRequested)
                    {
                        LastStopReason = PathRunStopReason.NavigationFailure;
                        _log("[PathRunner] Navigation failure escalation requested — aborting the blocked route for the coordinator's existing town/repot workflow.");
                        return false;
                    }

                    if (movementSystem.IsNavigationStuck)
                    {
                        LastStopReason = PathRunStopReason.NavigationStuck;
                        return false;
                    }

                    if (movementSystem.IsWaypointRepotRequested)
                    {
                        LastStopReason = PathRunStopReason.WaypointRepotRequested;
                        _log("[WaypointRecovery] Workflow route stopped for waypoint Repot request.");
                        return false;
                    }

                    // Check for terminal stop AFTER update so standby mode keeps running.
                    if (movementSystem.IsGoalReached)
                    {
                        _log("[PathRunner] Path completed (goal reached terminal).");
                        LastStopReason = PathRunStopReason.Completed;
                        return true;
                    }

                    // Non-loop routes in workflow mode never set the internal goal flag
                    // (InternalRepotEnabled=false); entering final-waypoint standby IS the
                    // completion signal for them. Loop paths never keep standby active
                    // (they re-enqueue), so this only fires for non-loop routes.
                    if (!loop && movementSystem.IsFinalStandbyActive)
                    {
                        _log("[PathRunner] Path completed (final waypoint standby).");
                        LastStopReason = PathRunStopReason.Completed;
                        return true;
                    }

                    weightTask ??= monitorWaypointWeight?.Invoke(movementSystem, lootCts.Token);
                    if (weightTask?.IsCompleted == true && await weightTask)
                    {
                        LastStopReason = PathRunStopReason.WaypointRepotRequested;
                        _log("[PathRunner] Route stopped for waypoint weight repot.");
                        return false;
                    }

                    // Zone-block watchdog: when the player is in a zone the current waypoints
                    // forbid (e.g. teleported to the city while the route expects the
                    // wilderness), the movement system stops and would idle here forever.
                    // Abort after a sustained block so the coordinator can restart from the
                    // city (go repot → travel back out).
                    if (movementSystem.IsZoneBlocked &&
                        movementSystem.ZoneBlockedDuration.TotalMilliseconds >= BotConstants.Delays.ZoneBlockAbortMs)
                    {
                        LastStopReason = PathRunStopReason.ZoneBlocked;
                        _log($"[PathRunner] Zone-blocked for {movementSystem.ZoneBlockedDuration.TotalSeconds:F0}s — aborting path (player likely in the wrong zone).");
                        return false;
                    }

                    // City-stuck watchdog: in workflow mode the in-city stuck escalation
                    // signals a route that cannot complete. Abort so the coordinator retries
                    // from the city instead of idling for 10 minutes.
                    if (movementSystem.IsCityStuckFatal)
                    {
                        _log("[PathRunner] City-stuck escalation fired — aborting path (coordinator will retry from the city).");
                        LastStopReason = PathRunStopReason.CityStuck;
                        return false;
                    }

                    int tickIntervalMs = movementSystem.TickIntervalMs;
                    await (PauseController != null
                        ? PauseController.PausableDelayAsync(tickIntervalMs, runToken)
                        : Task.Delay(tickIntervalMs, runToken));
                }
                _log("[PathRunner] Loop exited due to cancellation request.");
                LastStopReason = PathRunStopReason.Cancelled;
            }
            catch (OperationCanceledException) when (runToken.IsCancellationRequested)
            {
                // Expected on cancellation
                LastStopReason = PathRunStopReason.Cancelled;
            }
            catch (Exception ex)
            {
                _log($"[PathRunner] Error: {ex.Message}");
                LastStopReason = PathRunStopReason.Error;
            }
            finally
            {
                try
                {
                    lootCts.Cancel();
                    movementSystem.Stop();
                    if (lootTask != null)
                        await lootTask;
                    if (weightTask != null)
                    {
                        try { await weightTask; }
                        catch (OperationCanceledException) when (lootCts.IsCancellationRequested) { }
                        catch (Exception ex) { _log($"[PathRunner] Waypoint weight check failed: {ex.Message}"); }
                    }

                    movementSystem?.SaveLocalMap();
                    movementSystem?.CancelMobGrouping("path runner stopped");
                    movementSystem?.CancelWaypointSpecialRecovery();
                    // Release movement and combat ownership before the caller starts
                    // another phase, including EXP interruptions that hold attack.
                    movementSystem?.ReleaseCombatKeys();
                    movementSystem?.ReleaseCameraOwnership();
                    movementSystem?.DisposeMobGroupingDetector();
                }
                finally
                {
                    if (lootSystem != null)
                    {
                        movementSystem.LootSystemRef = null;
                        lootSystem.Dispose();
                    }
                    lock (_runLock)
                    {
                        if (ReferenceEquals(_activeRunCts, runCts))
                            _activeRunCts = null;
                    }
                }
                _log($"[PathRunner] final stop reason={LastStopReason}.");
                _log("[PathRunner] Path stopped.");
            }

            return false;
        }

        private async Task UpdateRouteLootAsync(
            MovementSystem movement, LootSystem loot, bool scanPlayerMarkers, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (PauseController != null)
                        await PauseController.WaitIfPausedAsync(token);
                    token.ThrowIfCancellationRequested();

                    if (!movement.IsAutoBuffCastActive)
                    {
                        BotMode mode = movement.CurrentLootMode;
                        bool disabled = movement.IsAutomaticLootDisabled;
                        bool canLoot = !disabled && !movement.IsRecoveryInputOwnershipActive &&
                            !movement.IsWaypointSpecialRecoveryActive &&
                            (mode is BotMode.MoveAndAttack or BotMode.MoveAndAttackAndLoot);
                        loot.PinkLootOnlyMode = canLoot && mode == BotMode.MoveAndAttack;
                        loot.MoveAndAttackAndLootMode = canLoot && mode == BotMode.MoveAndAttackAndLoot;
                        loot.PlayerMarkerScanEnabled = canLoot && scanPlayerMarkers;

                        if (canLoot)
                            await loot.Update(token);
                    }

                    await (PauseController != null
                        ? PauseController.PausableDelayAsync(BotConstants.Delays.LootUpdateMs, token)
                        : Task.Delay(BotConstants.Delays.LootUpdateMs, token));
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _log($"[PathRunner] Loot system error: {ex.Message}");
            }
        }

        /// <summary>
        /// Stops the current movement immediately and persists any pending navigation data.
        /// Also releases combat-owned held keys (attack skill 3) through the existing
        /// ownership mechanism, so an externally requested stop can never leave the
        /// attack key held for the next workflow phase. Idempotent.
        /// </summary>
        public void Stop()
        {
            lock (_runLock)
                _activeRunCts?.Cancel();
            _movementSystem?.SaveLocalMap();
            _movementSystem?.Stop();
            _movementSystem?.CancelMobGrouping("path runner stop requested");
            _movementSystem?.CancelWaypointSpecialRecovery();
            _movementSystem?.ReleaseCombatKeys();
            _movementSystem?.ReleaseCameraOwnership();
        }
    }
}
