using System;
using System.Collections.Generic;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    public partial class MovementSystem
    {
        private static readonly TimeSpan ExpContextReturnLimit = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan ExpContextNoProgressLimit = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan ExpContextSearchAtAnchorLimit = TimeSpan.FromSeconds(6);
        private const float ExpContextPointReach = 3f;
        private const int ExpContextCriticalHpPercent = 25;

        private readonly ExpCombatContextTracker _expCombatContext = new();
        private Queue<PlayerStateSnapshot>? _expContextReturnTrail;
        private PlayerStateSnapshot _expContextPlayer;
        private bool _expContextSampleUsable;
        private TimeSpan _expContextNow;
        private int _expContextMaxHp;
        private TimeSpan _expContextRefreshMaxHpAt;
        private TimeSpan _expContextReturnStarted;
        private TimeSpan? _expContextArrivedAt;
        private TimeSpan _expContextLastProgress;
        private float _expContextBestDistance;
        private bool _expContextRouteResyncPending;

        private bool ExpContextReturnActive => _expContextReturnTrail != null;

        private (float X, float Y, bool Success) ReadMovementPosition()
        {
            if (!ExpHuntLoopMode)
                return _memoryService.GetPlayerPosition();

            var player = _memoryService.GetPlayerStateSnapshot();
            if (player.HasCoherentState && !ExpCombatContextTracker.SamePlayer(_expContextPlayer, player))
            {
                ResetExpCombatContext();
                _expContextMaxHp = 0;
                _expContextRefreshMaxHpAt = TimeSpan.Zero;
            }

            _expContextSampleUsable = player.HasCoherentState && player.Map == _currentMapId;
            if (!_expContextSampleUsable)
            {
                _expCombatContext.ResetSearch();
                if (ExpContextReturnActive)
                    ReleaseExpContextInput();
            }
            else
                _expContextPlayer = player;

            // Normal EXP movement has its own map guard. Missing map data must not start
            // the position-read watchdog when X/Y are present.
            return (player.X, player.Y, player.PositionReadSucceeded);
        }

        private bool UpdateExpContextReturn(TimeSpan now)
        {
            _expContextNow = now;
            if (!_expContextSampleUsable)
                return ExpContextReturnActive;

            if (!ExpContextReturnActive)
            {
                _expCombatContext.TrackPosition(_expContextPlayer, now);
                return false;
            }

            if (!IsGameClientForegroundForRecovery())
            {
                ReleaseExpContextInput();
                return true;
            }

            short? hp = _memoryService.ReadHpForPlayer(_expContextPlayer.PlayerBase);
            if (hp is <= 0)
            {
                ReleaseExpContextInput();
                return true;
            }

            if (hp.HasValue && IsExpContextHpCritical(hp.Value))
                return RequestExpContextRepot($"HP critical ({hp}/{_expContextMaxHp})");
            if (now - _expContextReturnStarted >= ExpContextReturnLimit)
                return RequestExpContextRepot("return timed out");
            if (_expContextArrivedAt is { } arrived && now - arrived >= ExpContextSearchAtAnchorLimit)
                return RequestExpContextRepot("no working attack near the last combat position");

            return false;
        }

        private bool ObserveExpContextSearch(bool targetRead, int targetId)
        {
            if (!ExpHuntLoopMode || !_expContextSampleUsable || ExpContextReturnActive)
                return false;

            if (!_isMovingForward || !targetRead || targetId > 0 ||
                !IsDotOpeningCombatMode(CurrentMode) || _finalStandbyActive || _waypoints.Count == 0 ||
                _waypoints.Peek().IsOperationStep || _attackSuppressedForCurrentWaypoint ||
                IsManaRegenCastControlOwnedByRecovery() || _manaRegenActive || _isUnstuckRoutineActive ||
                _combatManaBacktrackWaypointsRemaining > 0 || _reverseDiagonalRecovery.IsActive ||
                _postKillTargetReleaseId > 0 || _lootBarrier.IsBlockingNavigation ||
                LootCollectionStillOwnsInput() || IsMobGroupingSequenceActive)
            {
                _expCombatContext.ResetSearch();
                return false;
            }

            if (_expContextNow >= _expContextRefreshMaxHpAt)
            {
                var maxStats = _memoryService.GetMaxHpMana();
                if (maxStats.MaxHpReadSucceeded && maxStats.MaxHp > 0 &&
                    maxStats.PlayerBase == _expContextPlayer.PlayerBase && maxStats.MaxHp != _expContextMaxHp)
                {
                    _expContextMaxHp = maxStats.MaxHp;
                    _expCombatContext.ResetSearch();
                }
                _expContextRefreshMaxHpAt = _expContextNow + TimeSpan.FromSeconds(_expContextMaxHp > 0 ? 10 : 1);
            }

            short? hp = _memoryService.ReadHpForPlayer(_expContextPlayer.PlayerBase);
            int loss = _expCombatContext.ObserveSearch(_expContextPlayer, _expContextNow, hp, _expContextMaxHp);
            if (loss == 0 || hp is not short currentHp || !IsGameClientForegroundForRecovery())
                return false;

            if (IsExpContextHpCritical(currentHp))
                return RequestExpContextRepot($"lost {loss} HP without a target and HP is critical ({hp}/{_expContextMaxHp})");
            if (_expCombatContext.Anchor is not { } anchor)
                return false;

            _expContextReturnTrail = _expCombatContext.BuildReturnTrail();
            _expContextReturnStarted = _expContextNow;
            _expContextArrivedAt = null;
            _expContextLastProgress = _expContextNow;
            _expContextBestDistance = float.MaxValue;
            _manaRegenActive = false;
            ClearManaRegenCastOpportunity("returning to last working combat position", log: false);
            CancelDotOpening("returning to last working combat position");
            StopMoving();
            ResetCombatStateForWaypointChange();
            ClearStartCameraAngleApplication();
            ResetBearingState();
            RearmInitialHeadingAlignment("return to last working combat position");
            _log($"[ExpContext] Lost {loss} HP without a target (HP={hp}/{_expContextMaxHp}); map={anchor.Map} " +
                $"position=({_expContextPlayer.X},{_expContextPlayer.Y}) anchor=({anchor.X},{anchor.Y}) " +
                $"returnPoints={_expContextReturnTrail.Count}.");
            return true;
        }

        private bool TickExpContextReturn(float x, float y)
        {
            if (_expContextReturnTrail is not { } trail)
                return false;
            if (_waypoints.Count == 0)
                return RequestExpContextRepot("route ended before the return completed");

            while (trail.TryPeek(out var point))
            {
                float distance = GeometryUtils.Distance(x, y, point.X, point.Y);
                if (distance > ExpContextPointReach)
                {
                    if (distance <= _expContextBestDistance - 1f)
                    {
                        _expContextBestDistance = distance;
                        _expContextLastProgress = _expContextNow;
                    }
                    else if (_expContextNow - _expContextLastProgress >= ExpContextNoProgressLimit)
                        return RequestExpContextRepot("no progress along the return trail");

                    // Breadcrumbs are close together. Keep correcting the bearing if an
                    // update overshoots a point instead of freezing the waypoint heading.
                    var steering = ResolveSteeringMode(_waypoints.Peek().SteeringMode, _steeringMode);
                    float bearing = ComputeMoveTowardsBearingDeg(x, y, point.X, point.Y);
                    if (!_initialHeadingAlignmentPending || !TryAlignInitialHeading(bearing, steering))
                        ApplySteeringBearing(bearing, steering);
                    return true;
                }

                trail.Dequeue();
                _expContextBestDistance = float.MaxValue;
                _combatRetargetFailed = false;
                ResetBearingState();
            }

            if (_isMovingForward || _heldTurnKey != TurnKeyState.None || _keyboardFastTurnMouseActive)
                StopMoving();
            if (!_expContextArrivedAt.HasValue)
            {
                _expContextArrivedAt = _expContextNow;
                _log($"[ExpContext] Reached last combat position at ({x:F1},{y:F1}) on map {_expContextPlayer.Map}; checking for a working attack.");
            }
            return true;
        }

        private void RecordExpContextCombat(int targetId)
        {
            if (!ExpHuntLoopMode || !_expContextSampleUsable ||
                !_memoryService.TryGetSelectedTargetId(out int selectedTarget) || selectedTarget != targetId)
                return;

            if (ExpContextReturnActive)
            {
                _log($"[ExpContext] Attack consumed mana on target {targetId} at " +
                    $"({_expContextPlayer.X},{_expContextPlayer.Y}) on map {_expContextPlayer.Map}; resuming exp.");
                StopMoving();
                ResetBearingState();
                ResetNavigationProgressTracking();
                ResetActionStuckTracking();
                _lastReachedWaypoint = null;
                RearmInitialHeadingAlignment("exp combat recovered");
                _combatHandler.ClearTargetAvoidance();
                _routeResyncPendingAfterCombat = true;
                _expContextRouteResyncPending = true;
                _expContextReturnTrail = null;
            }
            _expCombatContext.ConfirmCombat(_expContextPlayer, _expContextNow);
        }

        private bool SkipStalledExpContextTarget(int targetId)
        {
            if (!ExpContextReturnActive)
                return false;

            CancelDotOpening("attack stalled during exp return");
            ReleaseCombatKeys();
            _combatHandler.ResetState();
            if (targetId > 0)
                _combatHandler.AvoidTarget(targetId);
            _log($"[ExpContext] No verified attack on target {targetId}; continuing the return.");
            return true;
        }

        internal static int ConstrainExpContextResumeIndex(
            IReadOnlyList<Waypoint> path, int current, int candidate, bool backward)
        {
            if (current < 0 || current == candidate)
                return candidate;
            if (HasOperation(path[current]))
                return current;

            int step = Math.Sign(candidate - current);
            int afterCandidate = candidate + step;
            bool resumingForwardAlongLeg = step == (backward ? -1 : 1);
            for (int i = current + step; i != afterCandidate; i += step)
            {
                if (HasOperation(path[i]))
                    return resumingForwardAlongLeg && !path[i].IsOperationStep ? i : i - step;
            }
            return candidate;

            static bool HasOperation(Waypoint point)
                => point.IsOperationStep || !string.IsNullOrWhiteSpace(point.OnArrivalOperation);
        }

        private bool IsExpContextHpCritical(int hp)
            => _expContextMaxHp > 0 && hp * 100 <= _expContextMaxHp * ExpContextCriticalHpPercent;

        private bool RequestExpContextRepot(string reason)
        {
            _log($"[ExpContext] Requesting Repot: {reason}.");
            ResetExpCombatContext();
            CancelDotOpening("exp combat context requested Repot");
            ReleaseCombatKeys();
            StopMoving();
            _waypointRepotRequested = true;
            return true;
        }

        private void ResetExpCombatContext()
        {
            _expContextRouteResyncPending = false;
            if (ExpContextReturnActive)
            {
                ReleaseExpContextInput();
                _expContextReturnTrail = null;
            }
            _expCombatContext.Reset();
        }

        private void ReleaseExpContextInput()
        {
            if (_isMovingForward || _heldTurnKey != TurnKeyState.None || _keyboardFastTurnMouseActive)
                StopMoving();
            ReleaseCombatKeys();
        }
    }
}
