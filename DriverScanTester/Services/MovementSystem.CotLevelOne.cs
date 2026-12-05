namespace DriverScanTester.Services
{
    public partial class MovementSystem
    {
        private const float CotWallCrossingY = 117f;
        private const float CotWallWestX = 164f;
        private const float CotWallEastX = 221f;
        private const int CotHeadingVerificationAttempts = 40;

        private static readonly (float X, float Y)[] CotEastPassage =
            [(224f, 109f), (225f, 117f), (225f, 122f)];
        private static readonly (float X, float Y)[] CotLowerCornerPassage =
            [(62f, 30f), (63f, 34f)];

        private int _cotApproachPointsRemaining;
        private int _cotHeadingVerificationFailures;
        private (float X, float Y)? _cotStalledAttackPosition;

        private bool IsCotLevelOneRoute =>
            _currentMapId == CotLevel1Map &&
            string.Equals(System.IO.Path.GetFileNameWithoutExtension(RouteLabel),
                "COT LEVEL 1", StringComparison.OrdinalIgnoreCase);

        private static bool CrossesCotWall(float x, float y, Waypoint target)
        {
            if (Math.Min(y, target.Y) >= CotWallCrossingY || Math.Max(y, target.Y) <= CotWallCrossingY)
                return false;

            float t = (CotWallCrossingY - y) / (target.Y - y);
            float crossingX = x + (target.X - x) * t;
            return crossingX is >= CotWallWestX and < CotWallEastX;
        }

        private void PrepareCotApproach(float x, float y)
        {
            if (!IsCotLevelOneRoute || _cotApproachPointsRemaining != 0 ||
                _isUnstuckRoutineActive || _combatManaBacktrackWaypointsRemaining != 0 ||
                _lootNavigationBarrierHoldsInput || _lootBarrier.IsBlockingNavigation)
                return;

            Waypoint target = _waypoints.Peek();
            if (target.IsOperationStep)
                return;

            IEnumerable<(float X, float Y)> passage;
            if (CrossesCotWall(x, y, target))
            {
                passage = y < CotWallCrossingY ? CotEastPassage : CotEastPassage.Reverse();
            }
            else if (x is >= 56f and <= 60f && y is >= 29f and <= 33f &&
                     target.X is >= 50f and <= 73f && target.Y >= 34f)
            {
                // The lower approach runs around the end of the wall before turning north.
                passage = CotLowerCornerPassage;
            }
            else
            {
                return;
            }

            Waypoint[] remaining = _waypoints.ToArray();
            _waypoints.Clear();
            foreach (var point in passage)
            {
                if (point == (target.X, target.Y))
                    continue;

                _waypoints.Enqueue(new Waypoint(
                    point.X, point.Y, MovementPrecision.Accurate, BotMode.OnlyMove,
                    target.CameraDistanceLock, target.AttackDisengageDistance, target.ZoneRestriction,
                    steeringMode: MovementSteeringMode.DirectCamera,
                    disableAllLoot: target.DisableAllLoot,
                    ignoreAlliancePlayers: target.IgnoreAlliancePlayers,
                    ignoreEmpirePlayers: target.IgnoreEmpirePlayers));
                _cotApproachPointsRemaining++;
            }
            foreach (Waypoint waypoint in remaining)
                _waypoints.Enqueue(waypoint);

            StopMoving();
            ClearStartCameraAngleApplication();
            ResetBearingState();
            ResetActionStuckTracking();
            _lastMoveProgressPos = null;
            _lastMoveProgressTime = DateTime.MinValue;
            _log($"[COT 1] Taking the recorded passage from ({x:F1},{y:F1}) before continuing to ({target.X:F1},{target.Y:F1}).");
        }

        private bool RequiresVerifiedCotHeading(Waypoint waypoint) =>
            IsCotLevelOneRoute && waypoint.Mode == BotMode.OnlyMove &&
            waypoint.Precision == MovementPrecision.Accurate &&
            waypoint.SteeringMode == MovementSteeringMode.DirectCamera &&
            !waypoint.StartCameraAngleBits.HasValue;

        private void MoveThroughCotPassage(float x, float y, Waypoint target, CancellationToken token)
        {
            if (token.IsCancellationRequested || Volatile.Read(ref _stopRequested) != 0 ||
                _lootNavigationBarrierHoldsInput || !IsGameClientForegroundForRecovery())
            {
                _cotHeadingVerificationFailures = 0;
                StopMoving();
                return;
            }

            // Recompute the bearing from the live position on every tick through the passage.
            float desiredBearing = GeometryUtils.GetBearingToTargetDeg(x, y, target.X, target.Y);
            if (_heldTurnKey != TurnKeyState.None || _keyboardFastTurnMouseActive)
                ReleaseTurnKey("COT passage alignment");

            if (_memoryService.TryGetCameraAngleBits(out int angleBits) &&
                float.IsFinite(BitConverter.Int32BitsToSingle(angleBits)) &&
                IsInitialHeadingAligned(
                    GeometryUtils.ConvertRadiansToBearingDeg(BitConverter.Int32BitsToSingle(angleBits)),
                    desiredBearing))
            {
                if (_cotHeadingVerificationFailures > 0)
                    _log($"[COT 1] Heading verified for ({target.X:F1},{target.Y:F1}) at {desiredBearing:F1}°.");
                _cotHeadingVerificationFailures = 0;
                _lastSetBearingDeg = desiredBearing;
                if (TryStartMoving())
                {
                    _initialHeadingAlignmentPending = false;
                    _initialHeadingAlignmentInProgress = false;
                }
                return;
            }

            if (_isMovingForward)
                StopMoving();

            if (++_cotHeadingVerificationFailures >= CotHeadingVerificationAttempts)
            {
                _cotHeadingVerificationFailures = 0;
                EscalateNavigationFailure(
                    $"COT passage heading could not be verified for ({target.X:F1},{target.Y:F1})", token);
                return;
            }

            TrySetCameraAngle(GeometryUtils.ConvertBearingToRadians(desiredBearing));
        }

        private bool TryContinueCotRouteAfterStalledAttack(
            CombatAction action, int targetId, float x, float y)
        {
            if (!IsCotLevelOneRoute || action is not (CombatAction.Unstuck or CombatAction.RepositionAndRetry) ||
                targetId <= 0 || _isUnstuckRoutineActive || _waypoints.Count == 0 ||
                _lootNavigationBarrierHoldsInput || _lootBarrier.IsBlockingNavigation)
                return false;

            Waypoint waypoint = _waypoints.Peek();
            bool reached = GeometryUtils.Distance(x, y, waypoint.X, waypoint.Y) <=
                GetEffectiveWaypointReachThreshold(waypoint);
            if (waypoint.IsOperationStep || !(CrossesCotWall(x, y, waypoint) ||
                reached && (_waypoints.Count > 1 || LoopPath)))
                return false;

            CancelMobGrouping("COT route continuation after stalled attack");
            BlockDotOpeningForRecovery("COT route continuation after stalled attack");
            ReleaseCombatKeys();
            ClearCombatRetargetSearch();
            _resumeCombatSkillAfterGrouping = false;
            _combatHandler.ResetState();
            _combatHandler.AvoidTarget(targetId);
            _repositionRetryCount = 0;
            _lastRepositionPos = null;
            _cotStalledAttackPosition = (x, y);
            _log($"[COT 1] Stalled attack against target {targetId}. Continuing the ordered route from ({x:F1},{y:F1}).");
            return true;
        }

        private void ConfirmCotRouteMovement(float x, float y)
        {
            if (_cotStalledAttackPosition is not { } start ||
                !_isMovingForward || _isUnstuckRoutineActive ||
                GeometryUtils.Distance(x, y, start.X, start.Y) < NAVIGATION_PROGRESS_MIN_DISTANCE)
                return;

            _cotStalledAttackPosition = null;
            _log("[COT 1] Route movement confirmed after stalled attack.");
        }
    }
}
