using System.Numerics;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    public partial class MovementSystem
    {
        // Initial gap limit matches the existing EXP context trail, pending live tuning.
        private const float ExpTrailMaxStep = 25f;
        private readonly bool _routeHasCombatWaypoints;

        // Sample before reaching the base, even when only the next leg allows combat.
        private bool TrailRecoveryEnabled => ExpHuntLoopMode ||
            (!LoopPath && !StopOnNavigationStuck && _routeHasCombatWaypoints);

        private static bool IsCombatTrailWaypoint(Waypoint point) =>
            !point.IsOperationStep && point.Mode is BotMode.MoveAndAttack or BotMode.MoveAndAttackAndLoot;

        private bool CanTraceLeg(Waypoint next) =>
            ExpHuntLoopMode ? !next.IsOperationStep : IsCombatTrailWaypoint(next);
        private ExpBreadcrumbTrail? _expTrail;
        private bool _expTrailInCity;
        private bool _expTrailUsesPrecisePosition;

        private string ExpTrailRouteId => string.IsNullOrWhiteSpace(RouteLabel) ? "<unnamed>" : RouteLabel;

        private bool CanSampleExpTrail =>
            TrailRecoveryEnabled && _expContextSampleUsable && _currentMapId > 0 &&
            !_expTrailInCity && !_waypointRepotRequested && !_goalReached && _pendingExpReturn == null &&
            !IsRecoveryInputOwnershipActive && !IsReportAndGoBackRequested &&
            !_combatGateReturnActive && !ExpContextReturnActive &&
            !_combatRecoveryMovementAuthorized && _combatManaBacktrackWaypointsRemaining == 0;

        // Combat can retarget the queue several times before the first physical arrival.
        // Keep the real starting position separate from reached waypoint bookkeeping.
        private Vector2? _travelStart;
        private bool _travelStartRecorded;

        private void BeginTravelStartTrail(float legacyX, float legacyY)
        {
            if (ExpHuntLoopMode || _travelStartRecorded || !CanSampleExpTrail || _lastReachedWaypoint.HasValue ||
                _expTrail != null || !_waypoints.TryPeek(out var next) || !CanTraceLeg(next))
                return;
            int index = GetCurrentWaypointIndex(false);
            if (index < 0)
                return;
            BeginExpTrail(null, legacyX, legacyY);
            if (_expTrail is { } trail)
            {
                _travelStartRecorded = true;
                _nextIndexAfterReturn = index;
                _log($"[ExpReturn] Recording from travel start {trail.Leg.Base}, resume waypoint #{index + 1}.");
            }
        }

        private void BeginExpTrail(Waypoint? reached, float legacyX, float legacyY)
        {
            if (!CanSampleExpTrail || !_waypoints.TryPeek(out var next) || !CanTraceLeg(next))
                return;

            // Use one coordinate source for the entire leg, including mixed-mode routes.
            _expTrailUsesPrecisePosition = next.UsesPrecisePosition;
            if (_expTrailUsesPrecisePosition && !_preciseRoutePosition.HasValue)
                return;
            var (x, y) = PositionForWaypoint(next, legacyX, legacyY);
            var origin = new Vector2(reached?.X ?? x, reached?.Y ?? y);
            if (!float.IsFinite(x) || !float.IsFinite(y) ||
                !float.IsFinite(origin.X) || !float.IsFinite(origin.Y) ||
                !float.IsFinite(next.X) || !float.IsFinite(next.Y))
                return;

            var leg = new ExpRouteLeg(ExpTrailRouteId, _currentMapId,
                origin, new(next.X, next.Y));
            _travelStart = reached.HasValue ? null : origin;
            _expTrail = new ExpBreadcrumbTrail(leg, new(x, y), ExpTrailMaxStep);
            if (Volatile.Read(ref _stopRequested) != 0)
                ClearExpTrail();
        }

        private void RetargetExpTrail()
        {
            if (_expTrail is not { } trail)
                return;
            if (!_waypoints.TryPeek(out var next) || !CanTraceLeg(next) ||
                next.UsesPrecisePosition != _expTrailUsesPrecisePosition ||
                trail.Leg.RouteId != ExpTrailRouteId || trail.Leg.MapId != _currentMapId)
            {
                ClearExpTrail();
                return;
            }
            trail.Retarget(new(next.X, next.Y));
        }

        private void RecordExpAttack(float x, float y) => ObserveExpTrail(x, y, TrailEvent.AttackStarted);

        private void ObserveExpTrail(float x, float y, TrailEvent kind = TrailEvent.Movement)
        {
            if (_expTrail is not { } trail)
                return;
            if (trail.Leg.MapId != _currentMapId || trail.Leg.RouteId != ExpTrailRouteId || !TrailRecoveryEnabled)
            {
                ClearExpTrail();
                return;
            }
            if (!CanSampleExpTrail)
                return;
            if (_expTrailUsesPrecisePosition)
            {
                if (_preciseRoutePosition is not { } precise)
                    return;
                (x, y) = precise;
            }

            trail.Observe(new Vector2(x, y), kind);
            if (!trail.IsContinuous)
                ClearExpTrail();
        }

        private void FinishExpTrailCombat()
        {
            if (_expTrail is { } trail && CanSampleExpTrail)
                trail.FinishCombat();
        }

        private void ClearExpTrail()
        {
            _travelStart = null;
            _pendingExpReturn = null;
            Interlocked.Exchange(ref _expTrail, null)?.Invalidate();
        }
    }
}
