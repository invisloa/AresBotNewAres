using System.Numerics;

namespace DriverScanTester.Services;

public partial class MovementSystem
{
    private const int MaxPostCombatWaypointJump = 30;
    private int _lastReachedRouteIndex = -1;
    private int _fightReferenceIndex;
    private ExpBreadcrumbTrail? _fightTrail;

    private bool CanHaveLargeRouteJump =>
        _routeHasCombatWaypoints && _initialPath.Count > MaxPostCombatWaypointJump + 1;

    // Called once per pending resync, even if the player switches targets or retries a skill.
    // The reference index measures route progress. The trail starts at the real player position.
    private void BeginFightTrail()
    {
        _fightTrail = null;
        if (!CanHaveLargeRouteJump || !_expContextSampleUsable || _expTrailInCity ||
            ExpContextReturnActive || !_waypoints.TryPeek(out var target) || target.IsOperationStep ||
            (_routeHasPreciseWaypoints && !_preciseRoutePosition.HasValue))
            return;

        int current = GetCurrentWaypointIndex(LoopPath && !IsClosedLoop() && !_loopForward);
        _fightReferenceIndex = _lastReachedRouteIndex >= 0 ? _lastReachedRouteIndex :
            FindNearestWaypointIndex(_expContextPlayer.X, _expContextPlayer.Y, 0,
                _initialPath.Count - 1, current, avoidCotWall: false);
        if (_fightReferenceIndex < 0)
            return;

        var (x, y) = PositionForWaypoint(target, _expContextPlayer.X, _expContextPlayer.Y);
        var origin = new Vector2(x, y);
        var leg = new ExpRouteLeg(ExpTrailRouteId, _currentMapId, origin, new(target.X, target.Y));
        _fightTrail = new ExpBreadcrumbTrail(leg, origin, ExpTrailMaxStep);
        _fightTrail.Observe(origin, TrailEvent.AttackStarted);
    }

    private void ObserveFightTrail()
    {
        if (_fightTrail is not { } trail)
            return;
        if (!_routeResyncPendingAfterCombat || _expTrailInCity || trail.Leg.MapId != _currentMapId ||
            trail.Leg.RouteId != ExpTrailRouteId || !_waypoints.TryPeek(out var target) ||
            target.IsOperationStep || trail.Leg.Target != new Vector2(target.X, target.Y))
        {
            _fightTrail = null;
            return;
        }
        if (target.UsesPrecisePosition && !_preciseRoutePosition.HasValue)
            return;
        var (x, y) = PositionForWaypoint(target, _expContextPlayer.X, _expContextPlayer.Y);
        trail.Observe(new Vector2(x, y));
    }

    private async Task<bool> TryReturnBeforeRouteResyncAsync(CancellationToken token)
    {
        if (_fightTrail is not { } trail || _expContextRouteResyncPending ||
            !_waypoints.TryPeek(out var target) || _goalReached || _repotHelper.IsReportAndGoBackActive)
            return false;
        if (!_expContextSampleUsable || (_routeHasPreciseWaypoints && !_preciseRoutePosition.HasValue))
        {
            StopMoving();
            return true;
        }

        int nearest = FindNearestWaypointIndex(_expContextPlayer.X, _expContextPlayer.Y, 0,
            _initialPath.Count - 1, _fightReferenceIndex, avoidCotWall: false);
        if (nearest < 0)
            return false;

        // Standalone operations occupy queue entries but are not spatial waypoints.
        int jump = 0;
        for (int i = Math.Min(nearest, _fightReferenceIndex) + 1; i <= Math.Max(nearest, _fightReferenceIndex); i++)
            if (!_initialPath[i].IsOperationStep)
                jump++;
        if (jump <= MaxPostCombatWaypointJump)
            return false;

        token.ThrowIfCancellationRequested();
        _log($"[PostCombatReturn] WP#{_fightReferenceIndex + 1} -> nearest WP#{nearest + 1}, " +
             $"jump={jump}, returning to {trail.Leg.Base} on map {trail.Leg.MapId}.");
        var (x, y) = PositionForWaypoint(target, _expContextPlayer.X, _expContextPlayer.Y);
        var result = Vector2.Distance(new(x, y), trail.Leg.Base) <= 1f
            ? ExpReturnResult.Arrived
            : await TryWalkRecordedTrailAsync(trail, target, trail.SnapshotForReturn(trail.Leg), token);
        if (result == ExpReturnResult.Deferred)
            return true;

        // Never rebuild the queue from the remote side of the obstacle.
        _fightTrail = null;
        _routeResyncPendingAfterCombat = false;
        _log($"[PostCombatReturn] {result}; kept the original route target ({target.X},{target.Y}).");
        if (result is ExpReturnResult.Blocked or ExpReturnResult.TimedOut)
            EscalateNavigationFailure($"post-combat return {result}", token);
        return true;
    }
}
