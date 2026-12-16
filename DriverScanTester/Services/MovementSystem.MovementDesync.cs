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
        private const int DesyncLegTimeoutSeconds = 12;
        private volatile bool _movementDesyncActive;
        private MovementDesyncInfo? _movementDesync;
        private Queue<Waypoint>? _movementDesyncRoute;
        private int _movementDesyncMap;
        private bool _movementDesyncFailed;
        private bool _movementDesyncForward;
        private int _movementDesyncResumeHint;
        private float _movementDesyncBestDistance = float.PositiveInfinity;
        private TimeSpan? _movementDesyncProgressAt;

        private bool TickMovementDesyncReturn(CancellationToken token)
        {
            if (DequeueMovementDesync == null || _initialPath.Count == 0)
                return false;

            if (PauseController?.IsPaused == true)
            {
                if (_movementDesyncActive)
                    StopMoving();
                return _movementDesyncActive;
            }

            MovementDesyncInfo? request = null;
            // Bound the drain so a backlog cannot monopolize an update tick.
            for (int i = 0; i < 32 && DequeueMovementDesync(out var warning); i++)
            {
                if (warning.DetectedAtUtc >= _movementRouteStartedAtUtc)
                    request = warning;
            }

            if (request != null && (!_movementDesyncActive || _movementDesyncFailed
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
                StopMoving();
                _movementDesyncProgressAt = null;
                return true;
            }

            var precise = _routeHasPreciseWaypoints ? _memoryService.ReadPrecisePlayerPosition(player, player.Map) : null;
            if (_routeHasPreciseWaypoints && !precise.HasValue)
            {
                StopMoving();
                _movementDesyncProgressAt = null;
                return true;
            }

            var position = precise ?? ((float)player.X, (float)player.Y);
            if (_movementDesyncRoute == null)
            {
                _movementDesyncMap = player.Map;
                int entry = MovementDesyncRoute.FindNearest(_initialPath, position.Item1, position.Item2, inCity, _movementDesyncResumeHint);
                int exit = MovementDesyncRoute.FindNearest(_initialPath, _movementDesync.TargetX, _movementDesync.TargetY, inCity, entry);
                _movementDesyncRoute = MovementDesyncRoute.Create(_initialPath, entry, exit, LoopPath && IsClosedLoop(),
                    inCity, _movementDesync.TargetX, _movementDesync.TargetY);
                if (_movementDesyncRoute == null)
                    return HoldMovementDesync("no usable section of the current route");
                _movementDesyncResumeHint = exit;
                _log($"[MovementDesync] OnlyMove return. Route waypoint {entry + 1} -> {exit + 1}, then ({_movementDesync.TargetX},{_movementDesync.TargetY}).");
            }

            var target = _movementDesyncRoute.Peek();
            if (!MovementDesyncRoute.AllowsZone(target, inCity))
                return HoldMovementDesync("the next waypoint is outside the current zone");

            bool finalLeg = _movementDesyncRoute.Count == 1;
            var (x, y) = target.UsesPrecisePosition && precise.HasValue ? precise.Value : ((float)player.X, (float)player.Y);
            float distance = GeometryUtils.Distance(x, y, target.X, target.Y);
            bool reached = finalLeg
                ? player.X == _movementDesync.TargetX && player.Y == _movementDesync.TargetY
                : distance <= GeometryUtils.GetWaypointReachThreshold(MovementPrecision.Exact);
            if (reached)
            {
                StopMoving();
                if (finalLeg)
                    CompleteMovementDesyncReturn(position.Item1, position.Item2, inCity);
                else
                {
                    _movementDesyncRoute.Dequeue();
                    ResetMovementDesyncLeg();
                }
                return true;
            }

            TimeSpan now = PauseController?.GetActiveElapsedTime() ?? Stopwatch.GetElapsedTime(0);
            if (!_movementDesyncProgressAt.HasValue || distance < _movementDesyncBestDistance - 0.1f)
            {
                _movementDesyncProgressAt = now;
                _movementDesyncBestDistance = distance;
            }
            else if (now - _movementDesyncProgressAt.Value >= TimeSpan.FromSeconds(DesyncLegTimeoutSeconds))
            {
                return HoldMovementDesync($"no progress towards ({target.X:F1},{target.Y:F1})");
            }

            token.ThrowIfCancellationRequested();
            MoveTowards(x, y, target.X, target.Y, ResolveSteeringMode(target.SteeringMode, _steeringMode));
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
            _movementDesyncBestDistance = float.PositiveInfinity;
            _movementDesyncProgressAt = null;
            ClearStartCameraAngleApplication();
            ResetBearingState();
            RearmInitialHeadingAlignment("movement desync return");
        }

        private bool HoldMovementDesync(string reason)
        {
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
