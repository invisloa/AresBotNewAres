using System.Numerics;

namespace DriverScanTester.Services
{
    public partial class MovementSystem
    {
        // Initial gap limit matches the existing EXP context trail, pending live tuning.
        private const float ExpTrailMaxStep = 25f;
        private ExpBreadcrumbTrail? _expTrail;
        private bool _expTrailInCity;
        private bool _expTrailUsesPrecisePosition;

        private string ExpTrailRouteId => string.IsNullOrWhiteSpace(RouteLabel) ? "<unnamed>" : RouteLabel;

        private bool CanSampleExpTrail =>
            ExpHuntLoopMode && _expContextSampleUsable && _currentMapId > 0 &&
            !_expTrailInCity && !_waypointRepotRequested && !_goalReached && _pendingExpReturn == null &&
            !IsRecoveryInputOwnershipActive && !IsReportAndGoBackRequested &&
            !_combatGateReturnActive && !ExpContextReturnActive &&
            !_combatRecoveryMovementAuthorized && _combatManaBacktrackWaypointsRemaining == 0;

        private void BeginExpTrail(Waypoint reached, float legacyX, float legacyY)
        {
            if (!CanSampleExpTrail || !_waypoints.TryPeek(out var next) || next.IsOperationStep)
                return;

            // Use one coordinate source for the entire leg, including mixed-mode routes.
            _expTrailUsesPrecisePosition = next.UsesPrecisePosition;
            if (_expTrailUsesPrecisePosition && !_preciseRoutePosition.HasValue)
                return;
            var (x, y) = PositionForWaypoint(next, legacyX, legacyY);
            if (!float.IsFinite(x) || !float.IsFinite(y) ||
                !float.IsFinite(reached.X) || !float.IsFinite(reached.Y) ||
                !float.IsFinite(next.X) || !float.IsFinite(next.Y))
                return;

            var leg = new ExpRouteLeg(ExpTrailRouteId, _currentMapId,
                new(reached.X, reached.Y), new(next.X, next.Y));
            _expTrail = new ExpBreadcrumbTrail(leg, new(x, y), ExpTrailMaxStep);
            if (Volatile.Read(ref _stopRequested) != 0)
                ClearExpTrail();
        }

        private void RetargetExpTrail()
        {
            if (_expTrail is not { } trail)
                return;
            if (!_waypoints.TryPeek(out var next) || next.IsOperationStep ||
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
            if (trail.Leg.MapId != _currentMapId || trail.Leg.RouteId != ExpTrailRouteId || !ExpHuntLoopMode)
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
            _pendingExpReturn = null;
            Interlocked.Exchange(ref _expTrail, null)?.Invalidate();
        }
    }
}
