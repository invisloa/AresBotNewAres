using System.Diagnostics;
using System.Numerics;

namespace DriverScanTester.Services;

internal enum ExpReturnResult { Unavailable, Deferred, Interrupted, Arrived, Blocked, TimedOut }

public partial class MovementSystem
{
    private sealed record PendingExpReturn(string Reason, ExpRouteLeg Leg, IReadOnlyList<Vector2> Samples);
    private PendingExpReturn? _pendingExpReturn;
    private bool _expReturnDeferredLogged;

    // Both final navigation failure paths enqueue here. Complete the current recovery
    // tick first, particularly when combat borrowed movement from a loot request.
    private bool TryQueueExpReturn(Waypoint target, string reason, CancellationToken token)
    {
        if (!ExpHuntLoopMode || StopOnNavigationStuck || IsNavigationStuck ||
            _expTrailInCity || _waypointRepotRequested || IsReportAndGoBackRequested ||
            _combatManaBacktrackWaypointsRemaining > 0 || _cotApproachPointsRemaining > 0 ||
            _navigationFailureEscalationRequested || _goalReached || token.IsCancellationRequested ||
            Volatile.Read(ref _stopRequested) != 0 || _expTrail is not { IsContinuous: true } trail ||
            !_waypoints.TryPeek(out var current) || !current.Equals(target) ||
            !TryGetReturnLeg(target, out var leg))
            return false;
        if (_pendingExpReturn != null)
            return true;

        var samples = trail.SnapshotForReturn(leg);
        if (samples.Count < 2)
            return false;

        _pendingExpReturn = new(reason, leg, samples);
        _expReturnDeferredLogged = false;
        _reverseDiagonalRecovery.Stop();
        _isUnstuckRoutineActive = false;
        EndCombatRecoveryMovement("EXP trail return pending");
        StopMoving();
        ReleaseCombatKeys();
        ReleaseRecoveryOwnership("navigation limit reached, EXP return pending");
        _log($"[ExpReturn] Queued route={leg.RouteId} map={leg.MapId} leg={leg.Base}->{leg.Target} " +
             $"samples={samples.Count} attacks={trail.AttackCount} reason={reason}.");
        return true;
    }

    private bool TryGetReturnLeg(Waypoint target, out ExpRouteLeg leg)
    {
        leg = default;
        if (target.IsOperationStep || target.UsesPrecisePosition != _expTrailUsesPrecisePosition ||
            _lastReachedWaypoint is not { } origin)
            return false;
        leg = new ExpRouteLeg(ExpTrailRouteId, _currentMapId,
            new(origin.X, origin.Y), new(target.X, target.Y));
        return true;
    }

    private async Task<bool> DispatchPendingExpReturnAsync(CancellationToken token)
    {
        if (_pendingExpReturn is not { } pending)
            return false;
        if (!_waypoints.TryPeek(out var target) || !TryGetReturnLeg(target, out var currentLeg) ||
            currentLeg != pending.Leg || _expTrail?.Leg != currentLeg || !ExpHuntLoopMode)
        {
            _pendingExpReturn = null;
            _log("[ExpReturn] Dropped pending return after a change of route or destination.");
            return false;
        }

        // A mandatory request can require the normal loot/target handoff code below
        // this call in Update. Do not starve it by holding every tick here.
        RefreshLootBarrier();
        if (_lootNavigationBarrierHoldsInput || _lootBarrier.IsBlockingNavigation ||
            _combatGateReturnActive || _combatRecoveryMovementAuthorized || ExpContextReturnActive ||
            _reverseDiagonalRecovery.IsActive || _combatManaBacktrackWaypointsRemaining > 0)
            return false;

        var result = await TryReturnAlongExpTrailAsync(token);
        token.ThrowIfCancellationRequested();
        if (result == ExpReturnResult.Deferred)
        {
            if (!_expReturnDeferredLogged)
            {
                _log("[ExpReturn] Waiting for movement ownership or a valid player sample. Attempt preserved.");
                _expReturnDeferredLogged = true;
            }
            return true;
        }

        // The return consumes its trail on completion, so a second stall on this leg
        // cannot start another attempt. Only reaching a new base creates a fresh trail.
        _pendingExpReturn = null;
        if (result is ExpReturnResult.Blocked or ExpReturnResult.TimedOut or ExpReturnResult.Unavailable)
        {
            if (Volatile.Read(ref _stopRequested) == 0 && !_waypointRepotRequested &&
                !IsReportAndGoBackRequested && !_navigationFailureEscalationRequested &&
                !_mapTransitionGuardActive && !_mapTransitionConfirmed)
                EscalateNavigationFailure($"{pending.Reason}; EXP return {result}", token);
        }
        else if (result == ExpReturnResult.Interrupted)
            _log("[ExpReturn] Interrupted. Yielding to the normal route and safety checks.");
        return true;
    }

    internal async Task<ExpReturnResult> TryReturnAlongExpTrailAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ExpHuntLoopMode || _expTrail is not { IsContinuous: true } trail ||
            !_waypoints.TryPeek(out var target) || !TryGetReturnLeg(target, out var leg))
            return ExpReturnResult.Unavailable;

        var snapshot = _pendingExpReturn is { } pending && pending.Leg == leg
            ? pending.Samples
            : trail.SnapshotForReturn(leg);
        if (snapshot.Count < 2)
            return ExpReturnResult.Unavailable;

        if (IsWaypointSpecialRecoveryActive || _reverseDiagonalRecovery.IsActive ||
            _combatGateReturnActive || ExpContextReturnActive || _combatRecoveryMovementAuthorized ||
            _combatManaBacktrackWaypointsRemaining > 0 || ExpReturnInputBlocked())
            return ExpReturnResult.Deferred;

        var result = ExpReturnResult.Interrupted;
        bool alreadyOwned = _recoveryOwnershipHeld;
        bool prepared = false;
        try
        {
            AcquireRecoveryOwnership("EXP trail return");
            if (ExpReturnInputBlocked())
                return ExpReturnResult.Deferred;

            var read = ReadExpReturnPosition(trail, target, out var start);
            if (read.HasValue)
                return read.Value;
            if (Vector2.Distance(start, snapshot[0]) > ExpTrailMaxStep)
            {
                ClearExpTrail();
                return ExpReturnResult.Unavailable;
            }

            token.ThrowIfCancellationRequested();
            PrepareSpecialRecovery(target);
            prepared = true;
            ClearStartCameraAngleApplication();
            ResetBearingState();
            var path = new ExpTrailReturn(snapshot);
            var timer = Stopwatch.StartNew();
            _log($"[ExpReturn] Starting return along {snapshot.Count} samples to {snapshot[^1]}.");
            result = await WalkExpTrailAsync(trail, target, path, start, timer, token);
            _log($"[ExpReturn] {result}, sample={path.Index + 1}/{snapshot.Count}, elapsed={timer.Elapsed.TotalSeconds:F1}s.");
            return result;
        }
        finally
        {
            if (prepared || _isWaypointSpecialRecoveryActive)
                ClearExpTrail();
            if (_isWaypointSpecialRecoveryActive)
            {
                bool arrived = result == ExpReturnResult.Arrived;
                if (arrived)
                    target = RestoreRouteAfterReturn(target);
                FinishSpecialRecovery(target, arrived, retracedWaypointLeg: true,
                    restoreCamera: result != ExpReturnResult.Interrupted);
                _connectionWatchdog.Reset();
                if (arrived)
                {
                    ResetNavigationProgressTracking();
                    _consecutiveStuckAttempts = 0;
                    _lastStuckAttemptPos = null;
                    RearmInitialHeadingAlignment("EXP trail return completed");
                }
            }
            else if (!prepared && !alreadyOwned && !_mapTransitionGuardActive)
                ReleaseRecoveryOwnership("EXP trail return not active");
        }
    }

    private bool ExpReturnInputBlocked() =>
        PauseController?.IsPaused == true || MobGroupingPausePredicate?.Invoke() == true ||
        !IsGameClientForegroundForRecovery() || _lootNavigationBarrierHoldsInput ||
        LootCollectionStillOwnsInput() ||
        (_wKeyCameraController != null && _wKeyCameraOwner != null &&
         !_wKeyCameraController.CanUseExclusiveMovement(_wKeyCameraOwner));

    // A missing sample must never be treated as a position or a navigation failure.
    private ExpReturnResult? ReadExpReturnPosition(ExpBreadcrumbTrail trail, Waypoint target, out Vector2 position)
    {
        position = default;
        if (Volatile.Read(ref _stopRequested) != 0 || _goalReached || !ExpHuntLoopMode ||
            _waypointRepotRequested || IsReportAndGoBackRequested || _navigationFailureEscalationRequested ||
            _mapTransitionGuardActive || _mapTransitionConfirmed || _expTrail != trail ||
            !trail.IsContinuous || trail.Leg.RouteId != ExpTrailRouteId || _currentMapId != trail.Leg.MapId ||
            !_waypoints.TryPeek(out var current) || !current.Equals(target))
            return ExpReturnResult.Interrupted;

        var state = _memoryService.GetPlayerStateSnapshot();
        if (!state.HasCoherentState || !_memoryService.TryGetIsInCity(out bool inCity))
            return ExpReturnResult.Deferred;
        if (inCity || state.Map != trail.Leg.MapId || !ExpCombatContextTracker.SamePlayer(_expContextPlayer, state))
        {
            ClearExpTrail();
            return ExpReturnResult.Interrupted;
        }

        var hp = _memoryService.ReadHpForPlayer(state.PlayerBase);
        if (hp is null)
            return ExpReturnResult.Deferred;
        if (hp <= 0 || IsExpContextHpCritical(hp.Value))
            return ExpReturnResult.Interrupted;

        if (target.UsesPrecisePosition)
        {
            if (_memoryService.ReadPrecisePlayerPosition(state, state.Map) is not { } precise ||
                !float.IsFinite(precise.X) || !float.IsFinite(precise.Y))
                return ExpReturnResult.Deferred;
            position = new(precise.X, precise.Y);
        }
        else
            position = new(state.X, state.Y);
        return null;
    }

    private async Task<ExpReturnResult> WalkExpTrailAsync(ExpBreadcrumbTrail trail, Waypoint target,
        ExpTrailReturn path, Vector2 previous, Stopwatch timer, CancellationToken token)
    {
        var steering = new RecoverySteering();
        TimeSpan? diagonalUntil = null;
        var nextRepotCheck = TimeSpan.FromSeconds(1);
        while (timer.Elapsed < ExpTrailReturn.Limit)
        {
            token.ThrowIfCancellationRequested();
            if (!_isWaypointSpecialRecoveryActive || ExpReturnInputBlocked() ||
                (steering.Started && !_isMovingForward))
                return ExpReturnResult.Interrupted;

            var read = ReadExpReturnPosition(trail, target, out var position);
            if (read.HasValue || Vector2.Distance(previous, position) > ExpTrailMaxStep)
                return ExpReturnResult.Interrupted;
            previous = position;
            var now = timer.Elapsed;
            // Update is awaiting this walk. Keep the legacy potion check alive;
            // workflow paths have a separate coordinator that cancels the route.
            if (InternalRepotEnabled && now >= nextRepotCheck)
            {
                nextRepotCheck = now + TimeSpan.FromSeconds(1);
                if (_repotHelper.EvaluateRepotTick(InternalRepotEnabled) != RepotAction.None)
                    return ExpReturnResult.Interrupted;
            }
            if (diagonalUntil.HasValue && now >= diagonalUntil.Value)
            {
                StopMoving();
                diagonalUntil = null;
                steering = new RecoverySteering();
                path.ResumeAfterUnstuck();
            }
            if (!diagonalUntil.HasValue)
            {
                var step = path.Update(position, now);
                switch (step)
                {
                    case ExpReturnStep.Arrived: return ExpReturnResult.Arrived;
                    case ExpReturnStep.Blocked: return ExpReturnResult.Blocked;
                    case ExpReturnStep.TimedOut: return ExpReturnResult.TimedOut;
                }

                var aim = path.SteeringTarget(position);
                float bearing = GeometryUtils.GetBearingToTargetDeg(position.X, position.Y, aim.X, aim.Y);
                if (step == ExpReturnStep.Unstuck)
                {
                    // A single short diagonal, independent of the normal navigation failure counter.
                    StopMoving();
                    steering = new RecoverySteering();
                    bearing = GeometryUtils.GetBearingToTargetDeg(position.X, position.Y, path.Target.X, path.Target.Y);
                    bearing = GeometryUtils.NormalizeBearingDeg(bearing + BotConstants.ReverseDiagonal.AttemptOffsets[0]);
                    diagonalUntil = now + TimeSpan.FromMilliseconds(BotConstants.ReverseDiagonal.AttemptMs);
                    _log($"[ExpReturn] Local unstuck at sample {path.Index + 1}.");
                }
                token.ThrowIfCancellationRequested();
                if (!TrySteerRecovery(steering, bearing, position, path.Target, aim))
                    return ExpReturnResult.Interrupted;
            }
            await Task.Delay(BotConstants.Combat.CombatRepositionPollMs, token);
        }
        return ExpReturnResult.TimedOut;
    }
}
