using System.Diagnostics;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    public partial class MovementSystem
    {
        internal delegate bool ReadMovementDesync(out MovementDesyncInfo result);
        internal ReadMovementDesync? DequeueMovementDesync { get; init; }
        internal bool IsMovementDesyncReturnActive => _movementDesyncActive;

        private readonly DateTime _movementRouteStartedAtUtc = DateTime.UtcNow;
        private const int DesyncLegTimeoutSeconds = 5;
        private volatile bool _movementDesyncActive;
        private MovementDesyncInfo? _movementDesync;
        private Queue<Waypoint>? _movementDesyncRoute;
        private int _movementDesyncMap;
        private bool _movementDesyncFailed;
        private bool _movementDesyncForward;
        private bool _movementDesyncUnstuckUsed;
        private int _movementDesyncResumeHint;
        private float _movementDesyncBestDistance = float.PositiveInfinity;
        private TimeSpan? _movementDesyncProgressAt;

        private bool TickMovementDesyncReturn(CancellationToken token)
        {
            if (DequeueMovementDesync == null || _initialPath.Count == 0)
                return false;

            if (PauseController?.IsPaused == true)
            {
                SuspendMovementDesyncInput();
                return _movementDesyncActive;
            }

            MovementDesyncInfo? request = null;
            // Bound the drain so a backlog cannot monopolize an update tick.
            for (int i = 0; i < 32 && DequeueMovementDesync(out var warning); i++)
            {
                if (warning.DetectedAtUtc >= _movementRouteStartedAtUtc)
                    request = warning;
            }

            if (request != null && (!_movementDesyncActive
                || _movementDesync is not { } current
                || (current.TargetX, current.TargetY) != (request.TargetX, request.TargetY)))
                BeginMovementDesyncReturn(request);

            if (!_movementDesyncActive || _movementDesync == null)
                return false;
            if (_movementDesyncFailed)
                return true;

            var player = _memoryService.GetPlayerStateSnapshot();
            if (player.MapReadSucceeded && player.Map > 0 && _movementDesyncMap > 0 && player.Map != _movementDesyncMap)
                return HoldMovementDesync("map changed during the return");

            if (!player.HasCoherentState || _memoryService.ReadHpForPlayer(player.PlayerBase) is not > 0
                || !_memoryService.TryGetIsInCity(out bool inCity) || !IsAutoBuffGameForeground()
                || LootSystemRef?.IsInputQuiescentForMovementDesync == false)
            {
                SuspendMovementDesyncInput();
                return true;
            }

            var precise = _routeHasPreciseWaypoints ? _memoryService.ReadPrecisePlayerPosition(player, player.Map) : null;
            if (_routeHasPreciseWaypoints && !precise.HasValue)
            {
                SuspendMovementDesyncInput();
                return true;
            }

            var position = precise ?? ((float)player.X, (float)player.Y);
            if (player.X == _movementDesync.TargetX && player.Y == _movementDesync.TargetY)
            {
                CompleteMovementDesyncReturn(position.Item1, position.Item2, inCity);
                return true;
            }

            if (_movementDesyncRoute == null)
            {
                _movementDesyncMap = player.Map;
                var (route, entry, exit, returnDistance) = MovementDesyncRoute.Create(
                    _initialPath, position.Item1, position.Item2, _movementDesyncResumeHint,
                    LoopPath && IsClosedLoop(), inCity, _movementDesync.TargetX, _movementDesync.TargetY);
                if (route == null)
                    return HoldMovementDesync("no usable section of the current route");
                _movementDesyncRoute = route;
                _movementDesyncResumeHint = exit;
                var entryPoint = _initialPath[entry];
                _log(FormattableString.Invariant(
                    $"[MovementDesync] OnlyMove return. Start=({position.Item1:F2},{position.Item2:F2}), entry=#{entry + 1} ({entryPoint.X:F2},{entryPoint.Y:F2}), exit=#{exit + 1}, target=({_movementDesync.TargetX},{_movementDesync.TargetY}), distance={returnDistance:F2}, steps={route.Count}."));
            }

            var target = _movementDesyncRoute.Peek();
            if (!MovementDesyncRoute.AllowsZone(target, inCity))
                return HoldMovementDesync("the next waypoint is outside the current zone");

            var (x, y) = target.UsesPrecisePosition && precise.HasValue ? precise.Value : ((float)player.X, (float)player.Y);
            float distance = GeometryUtils.Distance(x, y, target.X, target.Y);
            if (_movementDesyncRoute.Count > 1 && distance <= GeometryUtils.GetWaypointReachThreshold(MovementPrecision.Exact))
            {
                _reverseDiagonalRecovery.Stop();
                StopMoving();
                _movementDesyncRoute.Dequeue();
                ResetMovementDesyncLeg();
                return true;
            }

            token.ThrowIfCancellationRequested();
            var pause = PauseController;
            TimeSpan? now = pause == null ? Stopwatch.GetElapsedTime(0) : pause.GetActiveElapsedTime();
            if (!now.HasValue)
            {
                SuspendMovementDesyncInput();
                return true;
            }

            if (_reverseDiagonalRecovery.IsActive)
            {
                var result = _reverseDiagonalRecovery.Tick(x, y);
                if (result == RecoveryResult.InProgress)
                    ApplyCameraBearing(_reverseDiagonalRecovery.CurrentBearingDeg);
                else if (result == RecoveryResult.Recovered)
                {
                    StopMoving();
                    RearmMovementDesyncLeg();
                    _log("[MovementDesync] Unstuck moved the character. Retrying the current leg.");
                }
                else
                    return TryMovementDesyncFallback($"unstuck failed near ({target.X:F1}, {target.Y:F1})");
                return true;
            }

            if (!_movementDesyncProgressAt.HasValue || distance < _movementDesyncBestDistance - 0.1f)
            {
                _movementDesyncProgressAt = now;
                _movementDesyncBestDistance = distance;
            }
            else if (now.Value - _movementDesyncProgressAt.Value >= TimeSpan.FromSeconds(DesyncLegTimeoutSeconds))
            {
                if (_movementDesyncUnstuckUsed)
                    return TryMovementDesyncFallback($"no progress after unstuck towards ({target.X:F1}, {target.Y:F1})");

                _movementDesyncUnstuckUsed = true;
                StopMoving();
                _log($"[MovementDesync] Starting unstuck after no progress towards ({target.X:F1}, {target.Y:F1}).");
                _reverseDiagonalRecovery.Start(x, y, target.X, target.Y, null, null);
                ApplyCameraBearing(_reverseDiagonalRecovery.CurrentBearingDeg);
                return true;
            }

            MoveTowards(x, y, target.X, target.Y, ResolveSteeringMode(target.SteeringMode, _steeringMode));
            return true;
        }

        private void SuspendMovementDesyncInput()
        {
            if (!_movementDesyncActive)
                return;

            if (_reverseDiagonalRecovery.IsActive)
            {
                _reverseDiagonalRecovery.Stop();
                _movementDesyncUnstuckUsed = false;
                RearmMovementDesyncLeg();
            }
            StopMoving();
            _movementDesyncProgressAt = null;
        }

        private bool TryMovementDesyncFallback(string reason)
        {
            if (_movementDesyncRoute is not { Count: > 1 } route)
                return HoldMovementDesync(reason);

            // The final tile is already part of the return route. If the detour is blocked,
            // give that tile one direct approach, with its own progress and recovery budget.
            var destination = route.Last();
            StopMoving();
            route.Clear();
            route.Enqueue(destination);
            ResetMovementDesyncLeg();
            _log($"[MovementDesync] Route leg blocked ({reason}). Trying the requested tile directly.");
            return true;
        }

        private void BeginMovementDesyncReturn(MovementDesyncInfo request)
        {
            if (!_movementDesyncActive)
            {
                _movementDesyncForward = _loopForward;
                _movementDesyncResumeHint = GetCurrentWaypointIndex(LoopPath && !IsClosedLoop() && !_loopForward);
                _movementDesyncMap = _currentMapId;
            }

            _movementDesync = request;
            _movementDesyncRoute = null;
            _movementDesyncFailed = false;
            _movementDesyncActive = true;
            _finalStandbyActive = false;
            _zoneBlockedSince = DateTime.MinValue;
            StopMoving();
            ReleaseCombatKeys();
            SynchronizeAutomaticLootPolicy();
            ReleaseLootBarrierForDisabledPolicy("movement desync return");
            CancelWaypointSpecialRecovery();
            ResetStuckAndUnstuckState("movement desync return");
            ClearCombatRetargetSearch();
            ResetMovementDesyncLeg();
        }

        private void ResetMovementDesyncLeg()
        {
            _movementDesyncUnstuckUsed = false;
            RearmMovementDesyncLeg();
        }

        private void RearmMovementDesyncLeg()
        {
            _movementDesyncBestDistance = float.PositiveInfinity;
            _movementDesyncProgressAt = null;
            ClearStartCameraAngleApplication();
            ResetBearingState();
            RearmInitialHeadingAlignment("movement desync return");
        }

        private bool HoldMovementDesync(string reason)
        {
            _reverseDiagonalRecovery.Stop();
            StopMoving();
            _movementDesyncFailed = true;
            _log($"[MovementDesync] Return failed ({reason}). Route held.");
            return true;
        }

        private void CompleteMovementDesyncReturn(float x, float y, bool inCity)
        {
            int resume = MovementDesyncRoute.FindNearest(_initialPath, x, y, inCity, _movementDesyncResumeHint);
            if (resume < 0)
            {
                HoldMovementDesync("no waypoint to resume");
                return;
            }

            _reverseDiagonalRecovery.Stop();
            StopMoving();
            _loopForward = _movementDesyncForward;
            _finalStandbyActive = false;
            _initialResyncDone = true;
            _resampleRoutePositionAfterOperation = false;
            RebuildWaypointQueue(resume, _initialPath[resume], preserveLeadingMethodSteps: false, forceRebuild: true);
            ResetMovementDesyncLeg();
            _log($"[MovementDesync] Return succeeded at ({_movementDesync!.TargetX},{_movementDesync.TargetY}). Resuming at waypoint {resume + 1}, direction={(_loopForward ? "forward" : "backward")}.");
            _movementDesyncRoute = null;
            _movementDesync = null;
            _movementDesyncActive = false;
            SynchronizeAutomaticLootPolicy();
        }
    }
}
