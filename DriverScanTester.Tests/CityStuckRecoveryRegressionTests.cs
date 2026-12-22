using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests
{
    /// <summary>
    /// Regression coverage for the confirmed city stuck loop:
    /// STUCK 1/2 -> reverse diagonal physically succeeds -> counter was reset -> repeat.
    /// Physical recovery success must never reset the navigation failure count for the
    /// same unresolved waypoint, and the city route must stop after 2 attempts so the
    /// coordinator can wait 10 minutes, reset and start again from the Repot step.
    /// </summary>
    public sealed class CityStuckRecoveryRegressionTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        private static readonly MethodInfo HandleStuckMethod = typeof(MovementSystem).GetMethod(
            "HandleConfirmedNavigationStuckAsync",
            PrivateInstance) ?? throw new InvalidOperationException("HandleConfirmedNavigationStuckAsync not found.");

        private static readonly MethodInfo AdvanceMethod = typeof(MovementSystem).GetMethod(
            "AdvanceReachedWaypoints",
            PrivateInstance) ?? throw new InvalidOperationException("AdvanceReachedWaypoints not found.");

        private static readonly MethodInfo RebuildQueueMethod = typeof(MovementSystem).GetMethod(
            "RebuildWaypointQueueFromIndex",
            PrivateInstance) ?? throw new InvalidOperationException("RebuildWaypointQueueFromIndex not found.");

        private static readonly FieldInfo StuckCountField = typeof(MovementSystem).GetField(
            "_consecutiveStuckAttempts",
            PrivateInstance) ?? throw new InvalidOperationException("_consecutiveStuckAttempts not found.");

        private static readonly FieldInfo RecoveryField = typeof(MovementSystem).GetField(
            "_reverseDiagonalRecovery",
            PrivateInstance) ?? throw new InvalidOperationException("_reverseDiagonalRecovery not found.");

        private static readonly FieldInfo CityFatalField = typeof(MovementSystem).GetField(
            "_isCityStuckFatal",
            PrivateInstance) ?? throw new InvalidOperationException("_isCityStuckFatal not found.");

        private static readonly FieldInfo NavigationFailureEscalationField = typeof(MovementSystem).GetField(
            "_navigationFailureEscalationRequested",
            PrivateInstance) ?? throw new InvalidOperationException("_navigationFailureEscalationRequested not found.");

        private static readonly FieldInfo MovingForwardField = typeof(MovementSystem).GetField(
            "_isMovingForward",
            PrivateInstance) ?? throw new InvalidOperationException("_isMovingForward not found.");

        private static readonly FieldInfo IgnoreStuckUntilField = typeof(MovementSystem).GetField(
            "_ignoreStuckUntil",
            PrivateInstance) ?? throw new InvalidOperationException("_ignoreStuckUntil not found.");

        private static readonly FieldInfo InitialHeadingAlignmentField = typeof(MovementSystem).GetField(
            "_initialHeadingAlignmentPending",
            PrivateInstance) ?? throw new InvalidOperationException("_initialHeadingAlignmentPending not found.");

        private static readonly FieldInfo InitialResyncDoneField = typeof(MovementSystem).GetField(
            "_initialResyncDone",
            PrivateInstance) ?? throw new InvalidOperationException("_initialResyncDone not found.");

        private static readonly FieldInfo LastMoveProgressTimeField = typeof(MovementSystem).GetField(
            "_lastMoveProgressTime",
            PrivateInstance) ?? throw new InvalidOperationException("_lastMoveProgressTime not found.");

        private static readonly FieldInfo BestWaypointDistanceField = typeof(MovementSystem).GetField(
            "_bestWaypointDistance",
            PrivateInstance) ?? throw new InvalidOperationException("_bestWaypointDistance not found.");

        private static readonly FieldInfo LastNavigationProgressTimeField = typeof(MovementSystem).GetField(
            "_lastNavigationProgressTime",
            PrivateInstance) ?? throw new InvalidOperationException("_lastNavigationProgressTime not found.");

        private static readonly MethodInfo UpdateNavigationProgressMethod = typeof(MovementSystem).GetMethod(
            "UpdateNavigationProgress",
            PrivateInstance) ?? throw new InvalidOperationException("UpdateNavigationProgress not found.");

        private static readonly MethodInfo WaitOutInCityStuckAndResetMethod = typeof(BotWorkflowCoordinator).GetMethod(
            "WaitOutInCityStuckAndResetAsync",
            PrivateInstance) ?? throw new InvalidOperationException("WaitOutInCityStuckAndResetAsync not found.");

        private static readonly FieldInfo RecoveryStageStartField = typeof(ReverseDiagonalRecovery).GetField(
            "_stageStartTime",
            PrivateInstance) ?? throw new InvalidOperationException("_stageStartTime not found.");

        private static readonly FieldInfo CityAttemptLimitField = typeof(MovementSystem).GetField(
            "STUCK_MAX_ATTEMPTS_IN_CITY",
            BindingFlags.Static | BindingFlags.NonPublic) ?? throw new InvalidOperationException("STUCK_MAX_ATTEMPTS_IN_CITY not found.");

        private static readonly FieldInfo OutsideAttemptLimitField = typeof(MovementSystem).GetField(
            "STUCK_MAX_ATTEMPTS_OUTSIDE",
            BindingFlags.Static | BindingFlags.NonPublic) ?? throw new InvalidOperationException("STUCK_MAX_ATTEMPTS_OUTSIDE not found.");

        private static MovementSystem CreateMovement(
            SimulatedGameMemory simulation,
            Action<string> log,
            List<Waypoint>? path = null,
            bool inCity = true)
        {
            simulation.InCity = inCity;
            path ??= new List<Waypoint>
            {
                new Waypoint(265, 196, MovementPrecision.Accurate, BotMode.OnlyMove,
                    zoneRestriction: ZoneRestriction.Both)
            };

            return new TestMovementSystem(
                simulation.CreateMemory(log),
                log,
                path[^1].X,
                path[^1].Y,
                path);
        }

        /// <summary>
        /// Fast, input-free PositionSync used by the coordinator recovery tests. The W
        /// refresh is a no-op unless a test supplies its own simulation, so no real key
        /// is ever injected and the mandatory post-teleport refresh stays deterministic.
        /// </summary>
        private static PositionSyncService CreateFastPositionSync(GameMemoryService memory, List<string> lines)
            => new(
                memory,
                lines.Add,
                () => { },
                _ => Task.CompletedTask,
                new PositionSyncOptions
                {
                    MapConfirmationTimeoutMs = 200,
                    MapStableReadCount = 1,
                    PollMs = 1,
                    SettleTimeoutMs = 20,
                    WRefreshSettleTimeoutMs = 20,
                    WRefreshPollMs = 1,
                    MaxWRefreshAttempts = 1,
                    WRefreshStableReadCount = 1,
                    WRefreshRetryDelayMs = 1,
                    MaxTransitionRestarts = 0,
                    NudgeKeyDownMs = 1
                });

        private static int GetStuckCount(MovementSystem movement)
            => (int)(StuckCountField.GetValue(movement) ?? 0);

        private static ReverseDiagonalRecovery GetRecovery(MovementSystem movement)
            => (ReverseDiagonalRecovery)(RecoveryField.GetValue(movement)
                ?? throw new InvalidOperationException("Recovery instance missing."));

        private static bool IsRecoveryActive(MovementSystem movement)
            => GetRecovery(movement).IsActive;

        private static async Task DispatchStuckAsync(MovementSystem movement, Waypoint target, float x = 262f, float y = 188f)
        {
            var task = (Task?)HandleStuckMethod.Invoke(
                movement,
                new object[] { x, y, target, CancellationToken.None, "RegressionTest" });
            Assert.NotNull(task);
            await task!;
        }

        private static async Task<bool> UpdateNavigationProgressAsync(
            MovementSystem movement,
            Waypoint target,
            float x,
            float y)
        {
            var task = (Task<bool>?)UpdateNavigationProgressMethod.Invoke(
                movement,
                new object[] { target, x, y, CancellationToken.None });
            Assert.NotNull(task);
            return await task!;
        }

        private static DateTime GetNavigationProgressTime(MovementSystem movement)
            => (DateTime)(LastNavigationProgressTimeField.GetValue(movement) ?? DateTime.MinValue);

        private static List<Waypoint> CreateReportedRoute() => new()
        {
            new Waypoint(325, 166, MovementPrecision.Accurate, BotMode.OnlyMove,
                zoneRestriction: ZoneRestriction.Both),
            new Waypoint(335, 143, MovementPrecision.Accurate, BotMode.OnlyMove,
                zoneRestriction: ZoneRestriction.Both)
        };

        private static SyntheticInputPathMovementSystem CreateReportedMovement(
            SimulatedGameMemory simulation,
            Action<string> log,
            float x = 326f,
            float y = 164f,
            byte action = 75)
        {
            simulation.X = x;
            simulation.Y = y;
            simulation.Action = action;
            simulation.InCity = false;
            var movement = new SyntheticInputPathMovementSystem(
                simulation.CreateMemory(log),
                log,
                CreateReportedRoute());
            // The reported run was already navigating WP5; the initial route-resync
            // optimisation (unrelated to this regression) is skipped so the active
            // waypoint stays the exact reproduction target.
            InitialResyncDoneField.SetValue(movement, true);
            return movement;
        }

        /// <summary>
        /// Forces the current recovery stage to look old, then runs one real
        /// MovementSystem.Update tick. This drives the actual recovery state machine
        /// (camera settle -> W -> movement window -> success cooldown) deterministically.
        /// </summary>
        private static async Task TickRecoveryUpdateAsync(MovementSystem movement)
        {
            ReverseDiagonalRecovery recovery = GetRecovery(movement);
            RecoveryStageStartField.SetValue(recovery, DateTime.Now.AddSeconds(-5));
            await movement.Update(CancellationToken.None);
        }

        private static async Task DriveSuccessfulRecoveryAsync(
            MovementSystem movement,
            SimulatedGameMemory simulation,
            float recoveryX,
            float recoveryY,
            float displacedX,
            float displacedY)
        {
            simulation.X = recoveryX;
            simulation.Y = recoveryY;
            await TickRecoveryUpdateAsync(movement); // camera settle -> W pressed, attempt baseline

            simulation.X = displacedX;
            simulation.Y = displacedY;
            await TickRecoveryUpdateAsync(movement); // physical displacement -> success cooldown

            await TickRecoveryUpdateAsync(movement); // cooldown -> Recovered
        }

        private static async Task DriveFailedRecoveryAsync(
            MovementSystem movement,
            SimulatedGameMemory simulation,
            float x,
            float y)
        {
            simulation.X = x;
            simulation.Y = y;

            for (int attempt = 0; attempt < BotConstants.ReverseDiagonal.MaxAttempts; attempt++)
            {
                await TickRecoveryUpdateAsync(movement); // camera settle -> W pressed
                await TickRecoveryUpdateAsync(movement); // no displacement -> next/failed
            }
        }

        [Fact]
        public async Task SuccessfulPhysicalRecoveryPreservesNavigationFailuresAndSecondCityStuckStopsTheRoute()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory();
            var target = new Waypoint(265, 196, MovementPrecision.Accurate, BotMode.OnlyMove,
                zoneRestriction: ZoneRestriction.Both);
            var movement = new SyntheticInputPathMovementSystem(simulation.CreateMemory(lines.Add),
                lines.Add, new List<Waypoint> { target });

            // ── Stuck event 1: physical recovery succeeds, navigation failure stays 1/2 ──
            await DispatchStuckAsync(movement, target);
            Assert.Equal(1, GetStuckCount(movement));
            Assert.Equal(1, movement.StuckScreenshotCount);

            await DriveSuccessfulRecoveryAsync(movement, simulation, 262, 188, 256, 188);

            Assert.Equal(1, GetStuckCount(movement));
            Assert.False(IsRecoveryActive(movement));
            // A successful physical unstuck never escalates, so the coordinator never runs
            // the town teleport / cooldown recovery for it.
            Assert.False(movement.IsNavigationFailureEscalationRequested);
            Assert.Contains(lines, line => line.Contains("PhysicalRecoverySucceeded=True"));
            Assert.Contains(lines, line => line.Contains("navigation failure count preserved: 1/2"));

            // ── Stuck event 2: the city limit (2) is reached — the route stops instead of
            //    hammering a third recovery in the same spot. ──
            await DispatchStuckAsync(movement, target);

            Assert.Equal(2, movement.StuckScreenshotCount);
            Assert.True(movement.IsNavigationFailureEscalationRequested);
            Assert.Contains(lines, line => line.Contains("Attempt=2/2"));
            Assert.Contains(lines, line => line.Contains("navigation failure limit reached"));
            Assert.Contains(lines, line => line.Contains("the coordinator waits 10 min"));
            Assert.False(IsRecoveryActive(movement));

            int startedBeforeThirdDispatch = lines.Count(line => line.Contains("[ReverseDiagonal] Started."));
            await DispatchStuckAsync(movement, target);

            Assert.Equal(2, movement.StuckScreenshotCount);
            Assert.True(movement.IsNavigationFailureEscalationRequested);
            Assert.False(IsRecoveryActive(movement));
            Assert.DoesNotContain(lines, line => line.Contains("Attempt=3/2"));
            Assert.Equal(startedBeforeThirdDispatch, lines.Count(line => line.Contains("[ReverseDiagonal] Started.")));
        }

        [Fact]
        public async Task StuckScreenshotUsesNorthAndTopDownThenRestoresTheCamera()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory
            {
                CameraAngle = BotConstants.CardinalDirections.E,
                CameraDistance = BotConstants.Camera.OtherPlayerMarkerScanDistance
            };
            int originalYaw = BitConverter.SingleToInt32Bits(simulation.CameraAngle);
            short originalPitch = simulation.CameraPitch;
            short originalDistance = simulation.CameraDistance;
            var target = new Waypoint(265, 196, MovementPrecision.Accurate, BotMode.OnlyMove);
            var movement = new SyntheticInputPathMovementSystem(simulation.CreateMemory(lines.Add),
                lines.Add, new List<Waypoint> { target }) { StopOnNavigationStuck = true };
            MovingForwardField.SetValue(movement, true);

            await DispatchStuckAsync(movement, target);

            Assert.Equal(1, movement.StuckScreenshotCount);
            Assert.Equal((BotConstants.CameraAngleBits.North_0Deg, BotConstants.Camera.StationaryVerticalLock,
                BotConstants.Camera.DefaultDistanceLock, false),
                movement.StuckScreenshotView);
            Assert.Equal(originalYaw, BitConverter.SingleToInt32Bits(simulation.CameraAngle));
            Assert.Equal(originalPitch, simulation.CameraPitch);
            Assert.Equal(originalDistance, simulation.CameraDistance);
            Assert.Contains(lines, line => line.Contains("Position=(262,188)") &&
                                           line.Contains("originalYaw=" + originalYaw));
        }

        [Fact]
        public void CotCombatResyncKeepsTheOriginalTargetFromTheOppositeSideOfTheWall()
        {
            var log = new List<string>();
            var path = new[]
            {
                new Waypoint(192, 126, MovementPrecision.Medium, BotMode.MoveAndAttackAndLoot),
                new Waypoint(205, 127, MovementPrecision.Medium, BotMode.MoveAndAttackAndLoot),
                new Waypoint(225, 98, MovementPrecision.Medium, BotMode.MoveAndAttackAndLoot),
                new Waypoint(228, 93, MovementPrecision.Medium, BotMode.MoveAndAttackAndLoot)
            };
            var movement = CreateCotMovement(new SimulatedGameMemory { X = 186, Y = 102 }, log, path);
            Queue<Waypoint> queue = CotQueue(movement);
            queue.Dequeue();
            queue.Dequeue();

            var resync = typeof(MovementSystem).GetMethod("RouteResyncFromCurrentPosition", PrivateInstance)!;
            Assert.Equal("SameTarget", resync.Invoke(movement, new object[] { 186f, 102f, false })!.ToString());
            Assert.Equal(path[2..], queue.ToArray());
        }

        [Theory]
        [InlineData(188f, 113f, 192f, 126f, 109f, 122f)]
        [InlineData(192f, 126f, 188f, 113f, 122f, 109f)]
        public async Task CotRouteKeepsTheBlockedWaypointAndUsesThePassageInBothDirections(
            float x, float y, float targetX, float targetY, float entryY, float exitY)
        {
            var log = new List<string>();
            var target = new Waypoint(targetX, targetY, MovementPrecision.Medium, BotMode.MoveAndAttackAndLoot);
            var next = new Waypoint(225, 98, MovementPrecision.Medium, BotMode.MoveAndAttackAndLoot);
            var movement = CreateCotMovement(new SimulatedGameMemory { X = x, Y = y }, log, target, next);
            StuckCountField.SetValue(movement, 2);

            var resync = typeof(MovementSystem).GetMethod("RouteResyncFromCurrentPosition", PrivateInstance)!;
            Assert.Equal("SameTarget", resync.Invoke(movement, new object[] { x, y, false })!.ToString());
            Assert.Equal(2, GetStuckCount(movement));
            Assert.Equal(new[] { target, next }, CotQueue(movement).ToArray());

            Assert.False(await AdvanceCotWaypointsAsync(movement, x, y));
            Waypoint[] queue = CotQueue(movement).ToArray();
            Assert.Equal(new[] { entryY, 117f, exitY, targetY, next.Y }, queue.Select(p => p.Y));
            Assert.Equal(2, GetStuckCount(movement));
            Assert.All(queue.Take(3), point =>
            {
                Assert.Equal(BotMode.OnlyMove, point.Mode);
                Assert.Equal(MovementPrecision.Accurate, point.Precision);
                Assert.Equal(MovementSteeringMode.DirectCamera, point.SteeringMode);
            });

            foreach (Waypoint point in queue.Take(3))
                Assert.True(await AdvanceCotWaypointsAsync(movement, point.X, point.Y));
            Assert.Equal(new[] { target, next }, CotQueue(movement).ToArray());
        }

        [Fact]
        public async Task CotLowerCornerPrependsTheApproachFromTheObstructedSide()
        {
            var target = new Waypoint(63, 38, MovementPrecision.Accurate, BotMode.OnlyMove);
            var movement = CreateCotMovement(new SimulatedGameMemory { X = 59, Y = 32 }, new(), target);

            Assert.False(await AdvanceCotWaypointsAsync(movement, 59, 32));
            Assert.Equal(new[] { (62f, 30f), (63f, 34f), (63f, 38f) },
                CotQueue(movement).Select(point => (point.X, point.Y)));

            var travel = CreateCotMovement(new SimulatedGameMemory { X = 59, Y = 32 }, new(), target);
            travel.RouteLabel = "COT_GO_LVL_2.json";
            Assert.False(await AdvanceCotWaypointsAsync(travel, 59, 32));
            Assert.Equal(target, Assert.Single(CotQueue(travel)));
        }

        [Fact]
        public async Task CotPassageReleasesWAndVerifiesTheCorrectedHeadingBeforeMoving()
        {
            var log = new List<string>();
            var simulation = new SimulatedGameMemory
            {
                X = 225,
                Y = 52,
                Action = 27,
                CameraAngle = GeometryUtils.ConvertBearingToRadians(37.7f)
            };
            var target = new Waypoint(221, 48, MovementPrecision.Accurate, BotMode.OnlyMove,
                steeringMode: MovementSteeringMode.DirectCamera);
            var movement = CreateCotMovement(simulation, log, target);

            await movement.Update(CancellationToken.None);
            Assert.False((bool)MovingForwardField.GetValue(movement)!);
            await movement.Update(CancellationToken.None);
            Assert.True((bool)MovingForwardField.GetValue(movement)!);

            simulation.X = 222;
            simulation.Y = 54;
            await movement.Update(CancellationToken.None);
            Assert.False((bool)MovingForwardField.GetValue(movement)!);
            await movement.Update(CancellationToken.None);
            Assert.True((bool)MovingForwardField.GetValue(movement)!);
            Assert.Equal(2, log.Count(line => line.Contains("[COT 1] Heading verified")));
        }

        [Fact]
        public async Task CotStalledAttackAtReachedWaypointResumesUntilActualRouteProgress()
        {
            var log = new List<string>();
            var simulation = new SimulatedGameMemory { X = 113, Y = 54, Action = 27 };
            var reached = new Waypoint(113, 49, MovementPrecision.Medium, BotMode.MoveAndAttackAndLoot);
            var next = new Waypoint(107, 52, MovementPrecision.Medium, BotMode.OnlyMove);
            var movement = CreateCotMovement(simulation, log, reached, next);
            var resume = typeof(MovementSystem).GetMethod("TryContinueCotRouteAfterStalledAttack", PrivateInstance)!;

            Assert.Equal(true, resume.Invoke(movement,
                new object[] { CombatAction.RepositionAndRetry, 16355, 113f, 54f }));
            await movement.Update(CancellationToken.None);

            Assert.Equal(next, Assert.Single(CotQueue(movement)));
            Assert.False(IsRecoveryActive(movement));
            Assert.True((bool)MovingForwardField.GetValue(movement)!);
            Assert.DoesNotContain(log, line => line.Contains("Route movement confirmed after stalled attack"));

            simulation.X = 112;
            simulation.Y = 53;
            await movement.Update(CancellationToken.None);
            Assert.Contains(log, line => line.Contains("Route movement confirmed after stalled attack"));
        }

        private static SyntheticInputPathMovementSystem CreateCotMovement(
            SimulatedGameMemory simulation, List<string> log, params Waypoint[] path)
        {
            simulation.Map = 36;
            simulation.InCity = false;
            var movement = new SyntheticInputPathMovementSystem(simulation.CreateMemory(log.Add), log.Add, path.ToList())
            {
                RouteLabel = "COT LEVEL 1.json",
                AllowSpeedPotionBuff = false
            };
            InitialResyncDoneField.SetValue(movement, true);
            InitialHeadingAlignmentField.SetValue(movement, false);
            return movement;
        }

        private static Queue<Waypoint> CotQueue(MovementSystem movement) =>
            (Queue<Waypoint>)typeof(MovementSystem).GetField("_waypoints", PrivateInstance)!.GetValue(movement)!;

        private static Task<bool> AdvanceCotWaypointsAsync(MovementSystem movement, float x, float y) =>
            (Task<bool>)AdvanceMethod.Invoke(movement, new object[] { x, y, CancellationToken.None })!;

        [Fact]
        public async Task CotCornerRecoveryRequiresLateralClearanceAndForwardMovement()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory { Map = 36, InCity = false };
            var target = new Waypoint(262, 220, MovementPrecision.Medium, BotMode.OnlyMove);
            var movement = new SyntheticInputPathMovementSystem(simulation.CreateMemory(lines.Add),
                lines.Add, new List<Waypoint> { target });

            await DispatchStuckAsync(movement, target);
            Assert.InRange(GetRecovery(movement).CurrentBearingDeg, 109.9f, 110.1f);
            await TickRecoveryUpdateAsync(movement);

            simulation.X = 263;
            await movement.Update(CancellationToken.None);
            Assert.DoesNotContain(lines, line => line.Contains("Testing forward movement"));

            simulation.X = 266;
            await movement.Update(CancellationToken.None);
            Assert.Contains(lines, line => line.Contains("Testing forward movement"));
            await TickRecoveryUpdateAsync(movement);

            simulation.Y = 190;
            await movement.Update(CancellationToken.None);
            Assert.True(IsRecoveryActive(movement));

            simulation.Y = 193;
            await movement.Update(CancellationToken.None);
            Assert.False(IsRecoveryActive(movement));
            Assert.False((bool)MovingForwardField.GetValue(movement)!);
            Assert.Equal(1, GetStuckCount(movement));
            Assert.Equal(1, movement.StuckScreenshotCount);
            Assert.Contains(lines, line => line.Contains("Cleared corner"));
        }

        [Fact]
        public async Task CotCornerRecoveryTriesTheOppositeSideBeforeReverseDiagonal()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory { Map = 36, InCity = false };
            var target = new Waypoint(262, 220, MovementPrecision.Medium, BotMode.OnlyMove);
            var movement = new SyntheticInputPathMovementSystem(simulation.CreateMemory(lines.Add),
                lines.Add, new List<Waypoint> { target });

            await DispatchStuckAsync(movement, target);
            await TickRecoveryUpdateAsync(movement);
            await TickRecoveryUpdateAsync(movement);
            Assert.InRange(GetRecovery(movement).CurrentBearingDeg, 249.9f, 250.1f);

            await TickRecoveryUpdateAsync(movement);
            await TickRecoveryUpdateAsync(movement);
            Assert.InRange(GetRecovery(movement).CurrentBearingDeg, 134.9f, 135.1f);
            Assert.Equal(1, GetStuckCount(movement));
            Assert.Equal(1, movement.StuckScreenshotCount);
            Assert.Contains(lines, line => line.Contains("Both sides tried"));
            Assert.Contains(lines, line => line.Contains("[ReverseDiagonal] Started."));
            movement.Stop();
        }

        [Theory]
        [InlineData(216f, 228f, 61f, 217f, 49f, 226f, 49f, 166.3f)]
        [InlineData(222f, 228f, 61f, 224f, 49f, 226f, 49f, 146.9f)]
        [InlineData(222f, 212f, 44f, 226f, 51f, 222f, 48f, 118.0f)]
        public async Task CotCornerAt22253TakesTheSouthDetour(float startX, float targetX, float targetY,
            float sidestepX, float sidestepY, float exitX, float exitY, float sidestepBearing)
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory { Map = 36, InCity = false, X = startX, Y = 53f };
            var target = new Waypoint(targetX, targetY, MovementPrecision.Medium, BotMode.OnlyMove);
            var movement = new SyntheticInputPathMovementSystem(simulation.CreateMemory(lines.Add),
                lines.Add, new List<Waypoint> { target });

            await DispatchStuckAsync(movement, target, simulation.X, simulation.Y);
            Assert.InRange(GetRecovery(movement).CurrentBearingDeg, sidestepBearing - 0.1f, sidestepBearing + 0.1f);
            await TickRecoveryUpdateAsync(movement);

            simulation.X = sidestepX;
            simulation.Y = sidestepY;
            await movement.Update(CancellationToken.None);
            Assert.Contains(lines, line => line.Contains("Following detour via"));
            float exitBearing = GeometryUtils.GetBearingToTargetDeg(sidestepX, sidestepY, exitX, exitY);
            Assert.Equal(exitBearing, GetRecovery(movement).CurrentBearingDeg);
            await TickRecoveryUpdateAsync(movement);
            Assert.True(IsRecoveryActive(movement));

            simulation.X = exitX;
            simulation.Y = exitY;
            await movement.Update(CancellationToken.None);
            Assert.False(IsRecoveryActive(movement));
            Assert.False((bool)MovingForwardField.GetValue(movement)!);
            Assert.Equal(1, GetStuckCount(movement));
            Assert.DoesNotContain(lines, line => line.Contains("Attempt 2/2"));
            Assert.Contains(lines, line => line.Contains("Reached detour point"));
        }

        [Fact]
        public async Task RepeatedCotCombatUnstuckNearTheSameWaypointUsesCornerRecovery()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory { Map = 36, InCity = false };
            var target = new Waypoint(262, 220, MovementPrecision.Medium, BotMode.OnlyMove);
            var movement = new SyntheticInputPathMovementSystem(simulation.CreateMemory(lines.Add),
                lines.Add, new List<Waypoint> { target });
            var startCombatUnstuck = typeof(MovementSystem).GetMethod("StartCombatUnstuckAsync", PrivateInstance)!;

            await (Task)startCombatUnstuck.Invoke(movement, new object[] { 262f, 188f, CancellationToken.None })!;
            Assert.Contains(lines, line => line.Contains("[ReverseDiagonal] Started."));
            Assert.DoesNotContain(lines, line => line.Contains("[CornerRecovery]"));
            await DriveSuccessfulRecoveryAsync(movement, simulation, 262f, 188f, 265f, 185f);

            await (Task)startCombatUnstuck.Invoke(movement, new object[] { 265f, 185f, CancellationToken.None })!;
            Assert.Contains(lines, line => line.Contains("[CornerRecovery] Attempt 1/2"));
            Assert.Equal(2, GetStuckCount(movement));
            Assert.Equal(2, movement.StuckScreenshotCount);
            movement.Stop();
        }

        [Fact]
        public async Task ReachingTheBlockedWaypointResetsNavigationFailuresForTheNextWaypoint()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory();
            var first = new Waypoint(265, 196, MovementPrecision.Accurate, BotMode.OnlyMove,
                zoneRestriction: ZoneRestriction.Both);
            var second = new Waypoint(300, 300, MovementPrecision.Accurate, BotMode.OnlyMove,
                zoneRestriction: ZoneRestriction.Both);
            var movement = CreateMovement(simulation, lines.Add, new List<Waypoint> { first, second });

            await DispatchStuckAsync(movement, first);
            Assert.Equal(1, GetStuckCount(movement));

            // Same-target route resynchronization must not wipe the failure history.
            object? resyncResult = RebuildQueueMethod.Invoke(
                movement,
                new object[] { 0, first, false });
            Assert.NotNull(resyncResult);
            Assert.Equal("SameTarget", resyncResult!.ToString());
            Assert.Equal(1, GetStuckCount(movement));
            Assert.Contains(lines, line => line.Contains("Rebuild skipped: same target"));

            var advancedTask = (Task<bool>)AdvanceMethod.Invoke(
                movement,
                new object[] { 265f, 196f, CancellationToken.None })!;
            Assert.True(await advancedTask);

            Assert.Equal(0, GetStuckCount(movement));
            Assert.Contains(lines, line => line.Contains("Navigation failure count reset") &&
                                           line.Contains("reached"));

            // The next waypoint starts with a clean history: a new stuck is 1/2, not 2/2.
            await DispatchStuckAsync(movement, second);
            Assert.Equal(1, GetStuckCount(movement));
        }

        [Fact]
        public async Task OutsideNavigationEscalatesAfterThreeFailuresForTheSameWaypoint()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory();
            var target = new Waypoint(265, 196, MovementPrecision.Accurate, BotMode.OnlyMove);
            var movement = CreateMovement(simulation, lines.Add, new List<Waypoint> { target }, inCity: false);

            await DispatchStuckAsync(movement, target);
            await DispatchStuckAsync(movement, target);
            Assert.Equal(2, GetStuckCount(movement));
            Assert.False(movement.IsNavigationFailureEscalationRequested);

            await DispatchStuckAsync(movement, target);

            Assert.True(movement.IsNavigationFailureEscalationRequested);
            Assert.Equal(3, GetStuckCount(movement));
            Assert.Contains(lines, line => line.Contains("Attempt=3/3"));
            Assert.Contains(lines, line => line.Contains("[NavigationFailure] Escalating"));
            Assert.Equal(2, (int)CityAttemptLimitField.GetRawConstantValue()!);
            Assert.Equal(3, (int)OutsideAttemptLimitField.GetRawConstantValue()!);
            Assert.False(movement.IsReportAndGoBackRequested);
        }

        [Fact]
        public async Task ActionStuckAndNoProgressDetectionUseTheSameFailureAccounting()
        {
            // ── Action-based detector: idle samples covering the 200 ms debounce window ──
            // The waypoint is OnlyMove, so the movement host runs the fast 50 ms tick and
            // the detector needs 4 consecutive idle samples (4 × 50 ms = 200 ms) — the same
            // wall-clock window as the legacy 2 × 100 ms.
            var actionLines = new List<string>();
            var actionSimulation = new SimulatedGameMemory { Action = 25 };
            var actionTarget = new Waypoint(
                265, 196, MovementPrecision.Accurate, BotMode.OnlyMove,
                zoneRestriction: ZoneRestriction.Both);
            var actionMovement = new SyntheticInputPathMovementSystem(actionSimulation.CreateMemory(actionLines.Add),
                actionLines.Add, new List<Waypoint> { actionTarget });

            MovingForwardField.SetValue(actionMovement, true);
            IgnoreStuckUntilField.SetValue(actionMovement, DateTime.Now.AddSeconds(-1));
            InitialHeadingAlignmentField.SetValue(actionMovement, false);

            await actionMovement.Update(CancellationToken.None); // idle sample 1/4
            await actionMovement.Update(CancellationToken.None); // idle sample 2/4
            await actionMovement.Update(CancellationToken.None); // idle sample 3/4
            Assert.Equal(0, GetStuckCount(actionMovement));
            Assert.Equal(0, actionMovement.StuckScreenshotCount);
            await actionMovement.Update(CancellationToken.None); // idle sample 4/4 — confirmed ActionStuck

            Assert.Equal(1, GetStuckCount(actionMovement));
            Assert.Equal(1, actionMovement.StuckScreenshotCount);
            Assert.True(IsRecoveryActive(actionMovement));
            Assert.Contains(actionLines, line => line.Contains("[ActionStuck]"));

            // ── Position-based NoProgress detector: action claims running, position frozen ──
            var noProgressLines = new List<string>();
            var noProgressSimulation = new SimulatedGameMemory { Action = 27 };
            var noProgressTarget = new Waypoint(
                265, 196, MovementPrecision.Accurate, BotMode.OnlyMove,
                zoneRestriction: ZoneRestriction.Both);
            var noProgressMovement = new SyntheticInputPathMovementSystem(noProgressSimulation.CreateMemory(noProgressLines.Add),
                noProgressLines.Add, new List<Waypoint> { noProgressTarget });

            MovingForwardField.SetValue(noProgressMovement, true);
            IgnoreStuckUntilField.SetValue(noProgressMovement, DateTime.Now.AddSeconds(-1));
            InitialHeadingAlignmentField.SetValue(noProgressMovement, false);

            await noProgressMovement.Update(CancellationToken.None); // establish progress baseline
            Assert.Equal(0, noProgressMovement.StuckScreenshotCount);
            LastMoveProgressTimeField.SetValue(
                noProgressMovement,
                DateTime.Now.AddMilliseconds(-(BotConstants.Movement.NoProgressTimeoutMs + 500)));
            await noProgressMovement.Update(CancellationToken.None); // confirmed NoProgress

            Assert.Equal(1, GetStuckCount(noProgressMovement));
            Assert.Equal(1, noProgressMovement.StuckScreenshotCount);
            Assert.True(IsRecoveryActive(noProgressMovement));
            Assert.Contains(noProgressLines, line => line.Contains("[NoProgress]"));
        }

        [Fact]
        public async Task FailedReverseDiagonalRecoveryCannotResetNavigationFailureHistory()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory();
            var target = new Waypoint(265, 196, MovementPrecision.Accurate, BotMode.OnlyMove,
                zoneRestriction: ZoneRestriction.Both);
            var movement = CreateMovement(simulation, lines.Add, new List<Waypoint> { target });

            await DispatchStuckAsync(movement, target);
            Assert.Equal(1, GetStuckCount(movement));

            await DriveFailedRecoveryAsync(movement, simulation, 262, 188);

            Assert.False(IsRecoveryActive(movement));
            Assert.Equal(1, GetStuckCount(movement));
            Assert.Contains(lines, line => line.Contains("PhysicalRecoverySucceeded=False") && line.Contains("preserved: 1/2"));

            // A second stuck event increments; the failed recovery did not wipe history.
            await DispatchStuckAsync(movement, target);
            Assert.Equal(2, GetStuckCount(movement));
        }

        [Fact]
        public async Task SuccessfulPhysicalRecoveryFollowedByMeaningfulProgressStartsANewFailureBudget()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory { InCity = false };
            var target = new Waypoint(265, 196, MovementPrecision.Accurate,
                BotMode.MoveAndAttackAndLoot, zoneRestriction: ZoneRestriction.Both);
            var movement = CreateMovement(simulation, lines.Add, new List<Waypoint> { target }, inCity: false);

            await DispatchStuckAsync(movement, target);
            await DriveSuccessfulRecoveryAsync(movement, simulation, 262, 188, 256, 188);

            Assert.Equal(1, GetStuckCount(movement));
            Assert.Contains(lines, line => line.Contains("PhysicalRecoverySucceeded=True"));
            Assert.Contains(lines, line => line.Contains("NavigationRecovered=False"));
            Assert.False(movement.IsNavigationFailureEscalationRequested);

            // Only ordinary route progress that beats the pre-collision best proves
            // navigation resumed. That confirmed progress also resolves the previous
            // blockage, so the next ActionStuck must not be treated as its continuation.
            Assert.False(await UpdateNavigationProgressAsync(movement, target, 264f, 190f));
            Assert.Equal(0, GetStuckCount(movement));
            Assert.Contains(lines, line => line.Contains("NavigationRecovered=True"));
            Assert.Contains(lines, line => line.Contains("navigation failure count reset (was 1)"));

            // The next genuine stuck starts a fresh unstuck budget instead of escaping
            // to 2/2 (the reported city incident) without another recovery attempt.
            await DispatchStuckAsync(movement, target);
            Assert.Equal(1, GetStuckCount(movement));
            Assert.True(IsRecoveryActive(movement));
            Assert.False(movement.IsNavigationFailureEscalationRequested);
        }

        [Fact]
        public async Task BacktrackingAndReapproachingTheSameCollisionDoesNotResetNavigationClockOrBestDistance()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory { InCity = false };
            var target = new Waypoint(265, 196, MovementPrecision.Accurate, BotMode.OnlyMove,
                zoneRestriction: ZoneRestriction.Both);
            var movement = CreateMovement(simulation, lines.Add, new List<Waypoint> { target }, inCity: false);

            await DispatchStuckAsync(movement, target);
            float bestAtCollision = (float)BestWaypointDistanceField.GetValue(movement)!;
            DateTime timerAtCollision = (DateTime)LastNavigationProgressTimeField.GetValue(movement)!;

            // Simulate ReverseDiagonal backing away, then returning toward the same wall.
            Assert.False(await UpdateNavigationProgressAsync(movement, target, 256f, 188f));
            Assert.False(await UpdateNavigationProgressAsync(movement, target, 262.5f, 188f));

            float bestAfterRecovery = (float)BestWaypointDistanceField.GetValue(movement)!;
            Assert.True(bestAfterRecovery < bestAtCollision); // the physical best is retained
            Assert.Equal(timerAtCollision, (DateTime)LastNavigationProgressTimeField.GetValue(movement)!);

            // Returning to the old collision position is worse than the recovery best,
            // so it cannot refresh the navigation timer.
            Assert.False(await UpdateNavigationProgressAsync(movement, target, 262f, 188f));
            Assert.Equal(bestAfterRecovery, (float)BestWaypointDistanceField.GetValue(movement)!);
            Assert.Equal(timerAtCollision, (DateTime)LastNavigationProgressTimeField.GetValue(movement)!);
            Assert.Equal(1, GetStuckCount(movement));

            await DispatchStuckAsync(movement, target);
            Assert.Equal(2, GetStuckCount(movement));
            Assert.False(movement.IsNavigationFailureEscalationRequested);
        }

        [Fact]
        public async Task FifteenSecondsWithoutNavigationProgressEscalatesToRepotWorkflow()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory { InCity = false };
            var target = new Waypoint(265, 196, MovementPrecision.Accurate, BotMode.MoveAndAttackAndLoot,
                zoneRestriction: ZoneRestriction.Both);
            var movement = CreateMovement(simulation, lines.Add, new List<Waypoint> { target }, inCity: false);
            await DispatchStuckAsync(movement, target);
            LastNavigationProgressTimeField.SetValue(movement, DateTime.UtcNow.AddSeconds(-16));

            bool escalated = await UpdateNavigationProgressAsync(movement, target, 262f, 188f);

            Assert.True(escalated);
            Assert.True(movement.IsNavigationFailureEscalationRequested);
            Assert.Contains(lines, line => line.Contains("no genuine waypoint progress for"));
        }

        [Fact]
        public async Task StationaryNearWaypointStartsNavigationClockAndInvokesExistingUnstuck()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory();
            MovementSystem movement = CreateReportedMovement(simulation, lines.Add);

            IgnoreStuckUntilField.SetValue(movement, DateTime.Now.AddSeconds(-1));
            InitialHeadingAlignmentField.SetValue(movement, false);

            // Tick 1 requests forward movement (W down), tick 2 opens the navigation
            // window. This is the exact reported state: Fwd=True, Act=75, distance 2.24.
            await movement.Update(CancellationToken.None);
            await movement.Update(CancellationToken.None);

            Assert.False(IsRecoveryActive(movement));
            Assert.Equal(0, GetStuckCount(movement));
            DateTime windowStart = GetNavigationProgressTime(movement);
            Assert.NotEqual(DateTime.MinValue, windowStart);

            // The player stays at (326,164) for longer than the existing navigation
            // no-progress timeout.
            LastNavigationProgressTimeField.SetValue(movement, DateTime.UtcNow.AddSeconds(-16));
            await movement.Update(CancellationToken.None);

            Assert.Equal(1, GetStuckCount(movement));
            Assert.True(IsRecoveryActive(movement));
            Assert.False(movement.IsNavigationFailureEscalationRequested);
            Assert.Contains(lines, line => line.Contains("[NavigationStall]") &&
                                           line.Contains("325") &&
                                           line.Contains("166") &&
                                           line.Contains("noProgress=") &&
                                           line.Contains("invoking existing unstuck"));
            Assert.Contains(lines, line => line.Contains("[Unstuck]") && line.Contains("Attempt=1/3"));
            Assert.Contains(lines, line => line.Contains("[ReverseDiagonal] Started."));
            Assert.DoesNotContain(lines, line => line.Contains("[ConnectionWatchdog]"));
        }

        [Fact]
        public async Task GenuineMovementTowardWaypointDoesNotTriggerUnstuck()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory();
            MovementSystem movement = CreateReportedMovement(simulation, lines.Add, x: 340f, y: 166f);
            Waypoint wp5 = CreateReportedRoute()[0];
            MovingForwardField.SetValue(movement, true);

            Assert.False(await UpdateNavigationProgressAsync(movement, wp5, 340f, 166f));
            LastNavigationProgressTimeField.SetValue(movement, DateTime.UtcNow.AddSeconds(-16));

            // 2.0 units closer is meaningful progress and refreshes the window.
            Assert.False(await UpdateNavigationProgressAsync(movement, wp5, 338f, 166f));
            DateTime refreshed = GetNavigationProgressTime(movement);
            Assert.True(refreshed > DateTime.UtcNow.AddSeconds(-2));
            Assert.False(IsRecoveryActive(movement));
            Assert.Equal(0, GetStuckCount(movement));
            Assert.DoesNotContain(lines, line => line.Contains("[NavigationStall]"));

            // Further normal approach also stays quiet.
            LastNavigationProgressTimeField.SetValue(movement, DateTime.UtcNow.AddSeconds(-10));
            Assert.False(await UpdateNavigationProgressAsync(movement, wp5, 335f, 166f));
            Assert.Equal(0, GetStuckCount(movement));
        }

        [Fact]
        public async Task SmallCoordinateFluctuationsCannotSuppressTheNavigationStall()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory();
            MovementSystem movement = CreateReportedMovement(simulation, lines.Add);
            Waypoint wp5 = CreateReportedRoute()[0];
            MovingForwardField.SetValue(movement, true);

            Assert.False(await UpdateNavigationProgressAsync(movement, wp5, 326f, 164f));
            LastNavigationProgressTimeField.SetValue(movement, DateTime.UtcNow.AddSeconds(-10));
            DateTime before = GetNavigationProgressTime(movement);

            // Fluctuations that do not improve waypoint distance by 1.0 must not reset
            // the no-progress clock.
            Assert.False(await UpdateNavigationProgressAsync(movement, wp5, 327f, 165f));
            Assert.False(await UpdateNavigationProgressAsync(movement, wp5, 327f, 164f));
            Assert.False(await UpdateNavigationProgressAsync(movement, wp5, 326f, 164f));
            Assert.Equal(before, GetNavigationProgressTime(movement));
            Assert.Equal(0, GetStuckCount(movement));

            LastNavigationProgressTimeField.SetValue(movement, DateTime.UtcNow.AddSeconds(-16));
            Assert.True(await UpdateNavigationProgressAsync(movement, wp5, 326f, 164f));
            Assert.Equal(1, GetStuckCount(movement));
            Assert.True(IsRecoveryActive(movement));
            Assert.Contains(lines, line => line.Contains("[NavigationStall]"));
        }

        [Fact]
        public async Task VerifiedRecoveryResumesNavigationAndAdvancesTheWaypoint()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory();
            MovementSystem movement = CreateReportedMovement(simulation, lines.Add);

            IgnoreStuckUntilField.SetValue(movement, DateTime.Now.AddSeconds(-1));
            InitialHeadingAlignmentField.SetValue(movement, false);
            await movement.Update(CancellationToken.None);
            await movement.Update(CancellationToken.None);
            LastNavigationProgressTimeField.SetValue(movement, DateTime.UtcNow.AddSeconds(-16));
            await movement.Update(CancellationToken.None);
            Assert.True(IsRecoveryActive(movement));

            // ReverseDiagonal verifies real displacement before reporting success.
            await DriveSuccessfulRecoveryAsync(movement, simulation, 326f, 164f, 330f, 164f);
            Assert.False(IsRecoveryActive(movement));
            Assert.Contains(lines, line => line.Contains("PhysicalRecoverySucceeded=True"));
            Assert.Equal(1, GetStuckCount(movement));

            // Route movement resumes: reaching WP5 within its acceptance radius advances
            // to WP6, which is the only proof that navigation actually resumed.
            simulation.X = 324f;
            simulation.Y = 165f;
            await movement.Update(CancellationToken.None);

            Assert.Contains(lines, line => line.Contains("325") && line.Contains("166") && line.Contains("reached"));
            Assert.Contains(lines, line => line.Contains("Tracking waypoint=WP2") &&
                                           line.Contains("335") && line.Contains("143"));
            Assert.Equal(0, GetStuckCount(movement));
            Assert.False(movement.IsNavigationFailureEscalationRequested);
        }

        [Fact]
        public async Task FailedRecoveryFallsBackToTheExistingBoundedEscalation()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory();
            var movement = CreateReportedMovement(simulation, lines.Add);
            Waypoint wp5 = CreateReportedRoute()[0];

            IgnoreStuckUntilField.SetValue(movement, DateTime.Now.AddSeconds(-1));
            InitialHeadingAlignmentField.SetValue(movement, false);
            await movement.Update(CancellationToken.None);
            await movement.Update(CancellationToken.None);
            LastNavigationProgressTimeField.SetValue(movement, DateTime.UtcNow.AddSeconds(-16));
            await movement.Update(CancellationToken.None);
            Assert.Equal(1, GetStuckCount(movement));

            // The maneuver produces no meaningful movement: the existing recovery
            // exhausts its own bounded attempts and preserves the failure history.
            await DriveFailedRecoveryAsync(movement, simulation, 326f, 164f);
            Assert.False(IsRecoveryActive(movement));
            Assert.Equal(1, GetStuckCount(movement));
            Assert.Equal(1, movement.StuckScreenshotCount);
            Assert.Contains(lines, line => line.Contains("PhysicalRecoverySucceeded=False"));
            Assert.False(movement.IsNavigationFailureEscalationRequested);

            // Navigation resumes with W held but still cannot progress: the existing
            // navigation-failure fallback runs instead of looping the failed maneuver.
            MovingForwardField.SetValue(movement, true);
            LastNavigationProgressTimeField.SetValue(movement, DateTime.UtcNow.AddSeconds(-16));
            Assert.True(await UpdateNavigationProgressAsync(movement, wp5, 326f, 164f),
                string.Join(Environment.NewLine, lines));

            Assert.True(movement.IsNavigationFailureEscalationRequested);
            Assert.Equal(2, movement.StuckScreenshotCount);
            Assert.Contains(lines, line => line.Contains("no genuine waypoint progress for"));
            Assert.DoesNotContain(lines, line => line.Contains("Attempt=2/3"));
        }

        [Fact]
        public async Task PlayerInsideAcceptanceRadiusAdvancesWithoutRecovery()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory();
            MovementSystem movement = CreateReportedMovement(simulation, lines.Add, x: 325f, y: 167f);

            IgnoreStuckUntilField.SetValue(movement, DateTime.Now.AddSeconds(-1));
            InitialHeadingAlignmentField.SetValue(movement, false);
            await movement.Update(CancellationToken.None);

            Assert.Contains(lines, line => line.Contains("325") && line.Contains("166") && line.Contains("reached"));
            Assert.Contains(lines, line => line.Contains("Tracking waypoint=WP") &&
                                           line.Contains("335") && line.Contains("143"));
            Assert.Equal(0, GetStuckCount(movement));
            Assert.False(IsRecoveryActive(movement));
            Assert.DoesNotContain(lines, line => line.Contains("[NavigationStall]"));
        }

        [Fact]
        public async Task IntentionalStationaryNavigationDoesNotCountAsAStall()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory();
            MovementSystem movement = CreateReportedMovement(simulation, lines.Add);
            Waypoint wp5 = CreateReportedRoute()[0];
            MovingForwardField.SetValue(movement, false);

            // A stale window from an earlier movement phase must be discarded while
            // navigation intentionally holds input (loot/combat hold, first-step turn).
            LastNavigationProgressTimeField.SetValue(movement, DateTime.UtcNow.AddSeconds(-30));
            Assert.False(await UpdateNavigationProgressAsync(movement, wp5, 326f, 164f));
            Assert.Equal(DateTime.MinValue, GetNavigationProgressTime(movement));
            Assert.Equal(0, GetStuckCount(movement));
            Assert.False(IsRecoveryActive(movement));

            // When forward movement resumes the window restarts from that moment.
            MovingForwardField.SetValue(movement, true);
            Assert.False(await UpdateNavigationProgressAsync(movement, wp5, 326f, 164f));
            DateTime resumed = GetNavigationProgressTime(movement);
            Assert.NotEqual(DateTime.MinValue, resumed);
            Assert.True(resumed > DateTime.UtcNow.AddSeconds(-2));
            Assert.Equal(0, GetStuckCount(movement));

            // The restarted window still detects a stationary player after the timeout.
            LastNavigationProgressTimeField.SetValue(movement, DateTime.UtcNow.AddSeconds(-16));
            Assert.True(await UpdateNavigationProgressAsync(movement, wp5, 326f, 164f));
            Assert.Equal(1, GetStuckCount(movement));
        }

        [Fact]
        public void NavigationRecoveryRunsBeforeTheConnectionWatchdogAndDoesNotHideRealDisconnects()
        {
            var watchdog = new GameConnectionWatchdog();
            DateTime start = new(2026, 10, 28, 2, 58, 1, DateTimeKind.Utc);

            // 02:58:01 -> player stationary at (326,164) with W requested.
            Assert.False(watchdog.Observe(true, 326f, 164f, start));
            Assert.False(watchdog.Observe(true, 326f, 164f, start.AddSeconds(14.9)));

            // 02:58:16 -> the navigation recovery (which runs at 15s, before this 30s
            // watchdog) verifies real displacement; the watchdog restarts its interval.
            Assert.False(watchdog.Observe(true, 324f, 163f, start.AddSeconds(16)));
            Assert.False(watchdog.Observe(true, 324f, 163f, start.AddSeconds(45.9)));

            // A genuine 30-second unresponsive interval still stops the bot.
            Assert.True(watchdog.Observe(true, 324f, 163f, start.AddSeconds(46)));
        }

        [Fact]
        public async Task PauseDuringReverseDiagonalDoesNotCountTowardTheConnectionTimeout()
        {
            var lines = new List<string>();
            var clock = new ManualTimeProvider();
            var pause = new BotPauseController(clock);
            var simulation = new SimulatedGameMemory { InCity = false };
            var target = new Waypoint(265, 196, MovementPrecision.Accurate, BotMode.OnlyMove,
                zoneRestriction: ZoneRestriction.Both);
            var movement = new InputRecordingMovementSystem(
                simulation.CreateMemory(lines.Add), lines.Add, target)
            {
                PauseController = pause,
                AllowSpeedPotionBuff = false
            };
            var failures = new List<string>();
            movement.OnGameUnresponsiveDetected = failures.Add;

            await DispatchStuckAsync(movement, target);
            await TickRecoveryUpdateAsync(movement);
            Assert.Contains("W-down", movement.InputEvents);
            clock.Advance(TimeSpan.FromSeconds(2));
            pause.Pause();
            movement.StopMoving();
            clock.Advance(TimeSpan.FromSeconds(83));
            pause.Resume();
            Assert.True(IsRecoveryActive(movement));

            await movement.Update(CancellationToken.None);
            Assert.Empty(failures);

            clock.Advance(TimeSpan.FromMilliseconds(27_999));
            await movement.Update(CancellationToken.None);
            Assert.Empty(failures);

            clock.Advance(TimeSpan.FromMilliseconds(1));
            await movement.Update(CancellationToken.None);
            Assert.Contains("30 seconds", Assert.Single(failures));
        }

        [Fact]
        public async Task ManualStopDuringReverseDiagonalReleasesInputsAndPreventsAnotherWDown()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory { InCity = false };
            var target = new Waypoint(265, 196, MovementPrecision.Accurate, BotMode.OnlyMove,
                zoneRestriction: ZoneRestriction.Both);
            var movement = new InputRecordingMovementSystem(
                simulation.CreateMemory(lines.Add), lines.Add, target);

            await DispatchStuckAsync(movement, target);
            await TickRecoveryUpdateAsync(movement);
            Assert.Contains("W-down", movement.InputEvents);

            movement.Stop();
            int wDownsAtStop = movement.InputEvents.Count(input => input == "W-down");
            await TickRecoveryUpdateAsync(movement);

            Assert.False(IsRecoveryActive(movement));
            Assert.False(movement.IsNavigationFailureEscalationRequested);
            Assert.False((bool)(typeof(MovementSystem).GetField("_isUnstuckRoutineActive", PrivateInstance)!.GetValue(movement) ?? true));
            Assert.Equal(wDownsAtStop, movement.InputEvents.Count(input => input == "W-down"));
            Assert.Contains("W-up", movement.InputEvents);
            Assert.Contains("A-up", movement.InputEvents);
            Assert.Contains("D-up", movement.InputEvents);
            Assert.Contains("S-up", movement.InputEvents);
        }

        [Fact]
        public async Task CoordinatorStopsWaitsAndRestartsFromRepotAfterCityStuck()
        {
            string saveDirectory = Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "SavedPaths"));
            Directory.CreateDirectory(saveDirectory);

            string pathFile = $"CityStuckRegression_{Guid.NewGuid():N}.json";
            string fullPath = Path.Combine(saveDirectory, pathFile);
            File.WriteAllText(fullPath,
                "{\"Name\":\"city-stuck-regression\",\"Points\":[" +
                "{\"X\":265,\"Y\":196,\"Precision\":2,\"Mode\":0}," +
                "{\"X\":300,\"Y\":300,\"Precision\":2,\"Mode\":0}]}");

            try
            {
                var lines = new List<string>();
                var simulation = new SimulatedGameMemory { InCity = true, X = 100, Y = 100 };
                var memory = simulation.CreateMemory(lines.Add);
                var pathLoader = new SavedPathLoader(lines.Add);
                var pathRunner = new PathRunnerService(
                    memory,
                    lines.Add,
                    enableWaypointSpecialRecoveries: false,
                    steeringMode: MovementSteeringMode.DirectCamera);
                var repotSystem = new RepotSystem(memory, lines.Add);
                var repotDetector = new RepotDetectorService(lines.Add);
                var itemSeller = new ItemSellerService(memory, lines.Add);
                var profile = new BotProfile { Name = "city-stuck-regression" };
                var operationContext = new OperationContext(
                    memory,
                    pathRunner,
                    itemSeller,
                    profile,
                    lines.Add,
                    () => { });
                var operationRunner = new OperationRunnerService(operationContext, lines.Add);
                var positionSync = CreateFastPositionSync(memory, lines);
                var coordinator = new BotWorkflowCoordinator(
                    memory,
                    repotSystem,
                    repotDetector,
                    pathLoader,
                    pathRunner,
                    operationRunner,
                    profile,
                    lines.Add,
                    () => { },
                    positionSync)
                {
                    // Keep the regression suite fast: the production default is 10 minutes.
                    InCityStuckResetDelayMs = 5
                };

                int townTeleports = 0;
                coordinator.TownTeleportOverride = _ =>
                {
                    townTeleports++;
                    // Simulated successful Scroll to Town: the player really left the
                    // stuck spot (100,100) and the town position is validated afterwards.
                    simulation.X = 211;
                    simulation.Y = 210;
                    simulation.InCity = true;
                    return Task.FromResult(true);
                };

                var repotStep = new BotFlowStep
                {
                    Type = BotFlowStepType.Repot,
                    RepotPaths = new List<BotRouteStep>
                    {
                        new BotRouteStep { PathFile = pathFile }
                    }
                };
                profile.FlowSteps = new List<BotFlowStep> { repotStep };

                // City-stuck escalation (2 unstuck attempts in the city) must not burn more
                // route retries: the workflow stops, teleports to town, waits, resets and
                // restarts at Repot. The teleport MUST happen before the cooldown.
                Assert.False(await RunRepotStepWithInjectedCityStuckAsync(coordinator, pathRunner, repotStep));
                Assert.Equal(PathRunStopReason.CityStuck, pathRunner.LastStopReason);
                Assert.Equal(1, townTeleports);
                // The validated town transition is complete, so the Repot step that runs
                // next must not issue a second town teleport for the same transition.
                Assert.False(positionSync.HasPendingTransition);
                Assert.Equal(PositionSyncState.PositionReady, positionSync.State);
                Assert.Equal(0, GetMoveToRepotRetryCount(coordinator));
                Assert.NotEqual(BotPhase.Failed, coordinator.CurrentPhase);
                Assert.Contains(lines, line => line.Contains("in-city unstuck limit reached"));
                Assert.Contains(lines, line => line.Contains("[Recovery] Stopping current path"));
                Assert.Contains(lines, line => line.Contains("[Recovery] Executing Scroll to Town"));
                Assert.Contains(lines, line => line.Contains("[Recovery] Teleport verification: SUCCESS"));
                Assert.Contains(lines, line => line.Contains("[Recovery] Player safely returned to town"));
                Assert.Contains(lines, line => line.Contains("[Recovery] Starting") && line.Contains("cooldown in town"));
                Assert.Contains(lines, line => line.Contains("[Recovery] Cooldown completed"));
                Assert.Contains(lines, line => line.Contains("[Recovery] Restarting profile from Repot step"));
                Assert.Contains(lines, line => line.Contains("Going to the Repot step and starting again"));
                Assert.Contains(lines, line => line.Contains("Redirecting workflow to Repot step 1/1"));
                Assert.DoesNotContain(lines, line => line.Contains("Could not reach the repot point"));
                int teleportIndex = lines.FindIndex(line => line.Contains("[Recovery] Teleport verification: SUCCESS"));
                int cooldownIndex = lines.FindIndex(line => line.Contains("[Recovery] Starting") && line.Contains("cooldown in town"));
                Assert.True(teleportIndex >= 0 && teleportIndex < cooldownIndex,
                    "The town teleport must be verified BEFORE the cooldown starts.");
            }
            finally
            {
                try { File.Delete(fullPath); } catch { }
            }
        }

        [Fact]
        public async Task RepotPathThatCannotBeLoadedStillFailsAfterBoundedRetries()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory { InCity = true, X = 100, Y = 100 };
            var memory = simulation.CreateMemory(lines.Add);
            var pathLoader = new SavedPathLoader(lines.Add);
            var pathRunner = new PathRunnerService(
                memory,
                lines.Add,
                enableWaypointSpecialRecoveries: false,
                steeringMode: MovementSteeringMode.DirectCamera);
            var repotSystem = new RepotSystem(memory, lines.Add);
            var repotDetector = new RepotDetectorService(lines.Add);
            var itemSeller = new ItemSellerService(memory, lines.Add);
            var profile = new BotProfile { Name = "missing-repot-path" };
            var operationContext = new OperationContext(memory, pathRunner, itemSeller, profile, lines.Add, () => { });
            var operationRunner = new OperationRunnerService(operationContext, lines.Add);
            var coordinator = new BotWorkflowCoordinator(
                memory, repotSystem, repotDetector, pathLoader, pathRunner, operationRunner,
                profile, lines.Add, () => { })
            {
                InCityStuckResetDelayMs = 5
            };

            var repotStep = new BotFlowStep
            {
                Type = BotFlowStepType.Repot,
                RepotPaths = new List<BotRouteStep>
                {
                    new BotRouteStep { PathFile = $"MissingRepotPath_{Guid.NewGuid():N}.json" }
                }
            };
            profile.FlowSteps = new List<BotFlowStep> { repotStep };

            for (int attempt = 1; attempt <= BotConstants.Repot.MaxMoveToRepotRetries; attempt++)
            {
                var task = (Task<bool>?)ExecuteRepotStepMethod.Invoke(
                    coordinator,
                    new object[] { repotStep, CancellationToken.None });
                Assert.NotNull(task);
                Assert.False(await task!);
            }

            Assert.Equal(0, GetMoveToRepotRetryCount(coordinator));
            Assert.Equal(BotPhase.Failed, coordinator.CurrentPhase);
            Assert.Contains(lines, line =>
                line.Contains($"Could not reach the repot point after {BotConstants.Repot.MaxMoveToRepotRetries} tries"));
        }

        private static readonly MethodInfo ExecuteRepotStepMethod = typeof(BotWorkflowCoordinator).GetMethod(
            "ExecuteRepotStepAsync",
            PrivateInstance) ?? throw new InvalidOperationException("ExecuteRepotStepAsync not found.");

        private static readonly FieldInfo MoveToRepotRetryField = typeof(BotWorkflowCoordinator).GetField(
            "_moveToRepotRetryCount",
            PrivateInstance) ?? throw new InvalidOperationException("_moveToRepotRetryCount not found.");

        private static readonly FieldInfo ShopClosedRestartCountField = typeof(BotWorkflowCoordinator).GetField(
            "_shopClosedRepotRestartCount",
            PrivateInstance) ?? throw new InvalidOperationException("_shopClosedRepotRestartCount not found.");

        private static readonly FieldInfo FlowIndexField = typeof(BotWorkflowCoordinator).GetField(
            "_flowIndex",
            PrivateInstance) ?? throw new InvalidOperationException("_flowIndex not found.");

        private static int GetFlowIndex(BotWorkflowCoordinator coordinator)
            => (int)(FlowIndexField.GetValue(coordinator) ?? -1);

        private static int GetShopClosedRestartCount(BotWorkflowCoordinator coordinator)
            => (int)(ShopClosedRestartCountField.GetValue(coordinator) ?? 0);

        private static async Task<bool> RunRepotStepAsync(
            BotWorkflowCoordinator coordinator,
            BotFlowStep step,
            CancellationToken token = default)
        {
            var task = (Task<bool>?)ExecuteRepotStepMethod.Invoke(
                coordinator,
                new object[] { step, token });
            Assert.NotNull(task);
            return await task!;
        }

        /// <summary>
        /// Test-only RepotSystem: reproduces the production failure where the shop window
        /// disappears in the middle of the repot sequence (a missed click closed it). The
        /// real <see cref="RepotSystem.RepotAsync"/> would move the real mouse, so the test
        /// throws the very same <see cref="ShopWindowClosedException"/> the per-click gate
        /// throws before it sends a click.
        /// </summary>
        private sealed class ShopClosingRepotSystem : RepotSystem
        {
            public ShopClosingRepotSystem(GameMemoryService memory, Action<string> log)
                : base(memory, log)
            {
            }

            public override Task<RepotInventoryResult> RepotAsync(
                CancellationToken token,
                Func<int, CancellationToken, Task>? delayAsync = null)
                => throw new ShopWindowClosedException(
                    "Shop window closed before 'potion buy click for slot 1' (a missed click closed it).");
        }

        [Fact]
        public async Task StorageEnabledWithoutDepositProcedureRejectsStartup()
        {
            var (coordinator, _, lines) = CreateCityStuckRecoveryHarness();
            coordinator.ActiveProfile.StorageHouseEnabled = true;
            bool started = false;

            await coordinator.StartAsync(onStarted: () => started = true);

            Assert.False(started);
            Assert.Equal(BotPhase.Failed, coordinator.CurrentPhase);
            Assert.Equal(BotWorkflowCoordinator.StartupEntryOutcome.Failed, coordinator.StartupEntryFailure);
            Assert.Contains(lines, line => line.Contains("deposit procedure is not configured"));
        }

        [Theory]
        [InlineData(true, true, true, false, false, false, 1, 2, true, false)]
        [InlineData(true, true, true, false, true, false, 1, 3, true, false)]
        [InlineData(true, true, false, false, false, false, 1, 1, false, false)]
        [InlineData(true, true, true, true, false, false, 1, 1, false, false)]
        [InlineData(true, true, true, false, false, true, 0, 1, false, false)]
        [InlineData(true, false, true, false, false, false, 0, 1, true, false)]
        [InlineData(false, true, true, false, false, false, 0, 1, true, false)]
        [InlineData(true, true, true, false, false, false, 1, 1, false, true)]
        public async Task StorageVisitSitsBetweenTwoFullRepots(
            bool enabled, bool highValue, bool depositSucceeds, bool blockReturn, bool retryBuy, bool wrongReturnEndpoint,
            int expectedDeposits, int expectedRepots, bool expectedAdvance, bool cancelDeposit)
        {
            string directory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "SavedPaths"));
            Directory.CreateDirectory(directory);
            string[] routes = new[] { "repot", "storage-in", "storage-out" }
                .Select(role => $"StorageVisit_{role}_{Guid.NewGuid():N}.json").ToArray();
            try
            {
                foreach (string route in routes)
                    File.WriteAllText(Path.Combine(directory, route),
                        """{"Name":"storage-test","Points":[{"X":100,"Y":100,"Precision":2,"Mode":0,"ZoneRestriction":2}]}""");
                if (wrongReturnEndpoint)
                {
                    File.WriteAllText(Path.Combine(directory, routes[2]),
                        """{"Name":"storage-test","Points":[{"X":200,"Y":100,"Precision":2,"Mode":0,"ZoneRestriction":2}]}""");
                }

                var lines = new List<string>();
                var events = new List<string>();
                var simulation = new SimulatedGameMemory { InCity = true, X = 100, Y = 100 };
                var memory = simulation.CreateMemory(lines.Add);
                var pathRunner = new PathRunnerService(memory, lines.Add,
                    enableWaypointSpecialRecoveries: false, steeringMode: MovementSteeringMode.DirectCamera);
                var repot = new RecordingStorageRepotSystem(memory, lines.Add, events, highValue, retryBuy);
                var step = new BotFlowStep
                {
                    Type = BotFlowStepType.Repot,
                    RepotPaths = new List<BotRouteStep> { new() { PathFile = routes[0] } },
                    GoToStorageHouse = new BotRouteStep { PathFile = routes[1] },
                    GoOutFromStorageHouse = new BotRouteStep { PathFile = routes[2] }
                };
                var profile = new BotProfile
                {
                    Name = "storage test",
                    StorageHouseEnabled = enabled,
                    FlowSteps = new List<BotFlowStep> { step, new() { Type = BotFlowStepType.Repot } },
                    HpBuyTarget = 0, ManaBuyTarget = 0, RedBuyTarget = 0, WhiteBuyTarget = 0
                };
                var operationContext = new OperationContext(memory, pathRunner, new ItemSellerService(memory, lines.Add),
                    profile, lines.Add, () => { });
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var coordinator = new BotWorkflowCoordinator(
                    memory, repot, new RepotDetectorService(lines.Add), new SavedPathLoader(lines.Add), pathRunner,
                    new OperationRunnerService(operationContext, lines.Add), profile, lines.Add, () => { },
                    CreateFastPositionSync(memory, lines))
                {
                    ShopClosedRestartDelayMs = 5,
                    DropItemsToStorageHouseAsync = _ =>
                    {
                        Assert.Contains(lines, line => line.Contains(routes[1]) && line.Contains("starting route"));
                        Assert.DoesNotContain(lines, line => line.Contains(routes[2]) && line.Contains("starting route"));
                        events.Add("deposit");
                        if (blockReturn)
                            step.GoOutFromStorageHouse.StartMapNumber = simulation.Map + 1;
                        if (cancelDeposit)
                            timeout.Cancel();
                        return Task.FromResult(depositSucceeds);
                    }
                };

                if (cancelDeposit)
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(
                        () => RunRepotStepAsync(coordinator, step, timeout.Token));
                    Assert.Equal(new[] { "repot", "deposit" }, events);
                    Assert.DoesNotContain(lines, line => line.Contains(routes[2]) && line.Contains("starting route"));
                    return;
                }

                bool advance = await RunRepotStepAsync(coordinator, step, timeout.Token);
                if (retryBuy)
                {
                    Assert.False(advance);
                    Assert.DoesNotContain(lines, line => line.Contains("Redirecting workflow to Repot step 2"));
                    advance = await RunRepotStepAsync(coordinator, step, timeout.Token);
                }

                Assert.Equal(expectedAdvance, advance);
                Assert.Equal(expectedDeposits, events.Count(entry => entry == "deposit"));
                Assert.Equal(expectedRepots, events.Count(entry => entry == "repot"));
                Assert.Equal("repot", events[0]);
                if (expectedDeposits > 0)
                    Assert.Equal("deposit", events[1]);
                if (expectedRepots > 1)
                    Assert.Contains(lines, line => line.Contains(routes[2]) && line.Contains("starting route"));
                if (wrongReturnEndpoint)
                    Assert.DoesNotContain(lines, line => line.Contains("starting route"));
                if (!expectedAdvance)
                    Assert.Equal(wrongReturnEndpoint ? BotPhase.Failed : BotPhase.Repot, coordinator.CurrentPhase);
            }
            finally
            {
                foreach (string route in routes)
                    File.Delete(Path.Combine(directory, route));
            }
        }

        private sealed class RecordingStorageRepotSystem(
            GameMemoryService memory, Action<string> log, List<string> events, bool highValue, bool retryBuy)
            : RepotSystem(memory, log)
        {
            private int _calls;

            public override Task<RepotInventoryResult> RepotAsync(
                CancellationToken token,
                Func<int, CancellationToken, Task>? delayAsync = null)
            {
                events.Add("repot");
                if (++_calls == 2 && retryBuy)
                    throw new ShopWindowClosedException("Test shop closure after storage.");

                return Task.FromResult(highValue
                    ? RepotInventoryResult.ItemsOutsideFirstRowFound
                    : RepotInventoryResult.NoItemsOutsideFirstRow);
            }
        }

        private static int GetMoveToRepotRetryCount(BotWorkflowCoordinator coordinator)
            => (int)(MoveToRepotRetryField.GetValue(coordinator) ?? 0);

        /// <summary>
        /// Test-only RepotSystem: the shop window disappears during the FIRST sell/buy
        /// sequence (a missed click closed it) and every later call completes normally.
        /// </summary>
        private sealed class ShopClosingOnceRepotSystem : RepotSystem
        {
            private int _calls;

            public ShopClosingOnceRepotSystem(GameMemoryService memory, Action<string> log)
                : base(memory, log)
            {
            }

            public int Calls => Volatile.Read(ref _calls);

            public override Task<RepotInventoryResult> RepotAsync(
                CancellationToken token,
                Func<int, CancellationToken, Task>? delayAsync = null)
            {
                if (Interlocked.Increment(ref _calls) == 1)
                {
                    throw new ShopWindowClosedException(
                        "Shop window closed before 'potion buy click for slot 1' (a missed click closed it).");
                }
                return Task.FromResult(RepotInventoryResult.NoItemsOutsideFirstRow);
            }
        }

        [Fact]
        public async Task NavigationFailureInsideTheCityWaitsResetsAndRestartsFromRepot()
        {
            string saveDirectory = Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "SavedPaths"));
            Directory.CreateDirectory(saveDirectory);
            string pathFile = $"NavigationFailureRepot_{Guid.NewGuid():N}.json";
            string fullPath = Path.Combine(saveDirectory, pathFile);
            File.WriteAllText(fullPath,
                "{\"Name\":\"navigation-failure-repot\",\"Points\":[{\"X\":265,\"Y\":196,\"Precision\":2,\"Mode\":0}]}" );

            try
            {
                var lines = new List<string>();
                var simulation = new SimulatedGameMemory { InCity = true, X = 100, Y = 100 };
                var memory = simulation.CreateMemory(lines.Add);
                var pathLoader = new SavedPathLoader(lines.Add);
                var pathRunner = new PathRunnerService(
                    memory,
                    lines.Add,
                    enableWaypointSpecialRecoveries: false,
                    steeringMode: MovementSteeringMode.DirectCamera);
                var repotSystem = new RepotSystem(memory, lines.Add);
                var repotDetector = new RepotDetectorService(lines.Add);
                var itemSeller = new ItemSellerService(memory, lines.Add);
                var profile = new BotProfile { Name = "navigation-failure-recovery" };
                var operationContext = new OperationContext(memory, pathRunner, itemSeller, profile, lines.Add, () => { });
                var operationRunner = new OperationRunnerService(operationContext, lines.Add);
                var positionSync = CreateFastPositionSync(memory, lines);
                var coordinator = new BotWorkflowCoordinator(
                    memory, repotSystem, repotDetector, pathLoader, pathRunner, operationRunner,
                    profile, lines.Add, () => { }, positionSync)
                {
                    InCityStuckResetDelayMs = 5
                };

                int townTeleports = 0;
                coordinator.TownTeleportOverride = _ =>
                {
                    townTeleports++;
                    simulation.X = 211;
                    simulation.Y = 210;
                    simulation.InCity = true;
                    return Task.FromResult(true);
                };

                var repotStep = new BotFlowStep
                {
                    Type = BotFlowStepType.Repot,
                    RepotPaths = new List<BotRouteStep> { new() { PathFile = pathFile } }
                };
                profile.FlowSteps = new List<BotFlowStep> { repotStep };

                // A navigation failure inside the city is the in-city unstuck limit: no more
                // back-to-back repot retries — teleport to town first, then wait, reset and
                // start again.
                Assert.False(await RunRepotStepWithInjectedNavigationFailureAsync(coordinator, pathRunner, repotStep));
                Assert.Equal(PathRunStopReason.NavigationFailure, pathRunner.LastStopReason);
                Assert.Equal(1, townTeleports);
                Assert.Equal(0, GetMoveToRepotRetryCount(coordinator));
                Assert.NotEqual(BotPhase.Failed, coordinator.CurrentPhase);
                Assert.Contains(lines, line => line.Contains("in-city unstuck limit reached"));
                Assert.Contains(lines, line => line.Contains("[Recovery] Teleport verification: SUCCESS"));
                Assert.Contains(lines, line => line.Contains("[Recovery] Player safely returned to town"));
                Assert.Contains(lines, line => line.Contains("Going to the Repot step and starting again"));
                Assert.DoesNotContain(lines, line => line.Contains("Could not reach the repot point"));
                int teleportIndex = lines.FindIndex(line => line.Contains("[Recovery] Teleport verification: SUCCESS"));
                int cooldownIndex = lines.FindIndex(line => line.Contains("[Recovery] Starting") && line.Contains("cooldown in town"));
                Assert.True(teleportIndex >= 0 && teleportIndex < cooldownIndex,
                    "The town teleport must be verified BEFORE the cooldown starts.");
            }
            finally
            {
                try { File.Delete(fullPath); } catch { }
            }
        }

        // ════════════════════════════════════════════════════════════════
        //  SHOP WINDOW CLOSED MID-REPOT
        //  A missed click during sell/buy closes the shop window. Every remaining
        //  predefined absolute click would then land in the game world (= walk there)
        //  and send the character to strange, extreme places. The repot must abort
        //  before the next click, wait ~1 min, then restart from the top.
        // ════════════════════════════════════════════════════════════════

        [Fact]
        public async Task BuyPotionsAbortsBeforeAnyClickWhenTheShopWindowIsClosed()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory { InCity = true, X = 100, Y = 100, Map = ItemSellerService.MapEtana };
            var memory = simulation.CreateMemory(lines.Add);
            var repotSystem = new RepotSystem(memory, lines.Add);

            var ex = await Assert.ThrowsAsync<ShopWindowClosedException>(
                () => repotSystem.BuyPotionsAsync(CancellationToken.None));

            Assert.Contains("Shop window closed before", ex.Message);
            Assert.Contains(lines, line => line.Contains("Shop window is CLOSED before"));
            // No buy/quantity click was started: the abort happens before the first click.
            Assert.DoesNotContain(lines, line => line.Contains("Buying") && line.Contains("potions (profile target"));
        }

        [Fact]
        public void ItemSellerClickGateAbortsWhenTheShopWindowIsClosed()
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory { InCity = true, X = 100, Y = 100 };
            var memory = simulation.CreateMemory(lines.Add);
            var itemSeller = new ItemSellerService(memory, lines.Add);

            MethodInfo? gate = typeof(ItemSellerService).GetMethod(
                "EnsureShopOpenForClick", PrivateInstance);
            Assert.NotNull(gate);

            var ex = Assert.Throws<TargetInvocationException>(() =>
                gate!.Invoke(itemSeller, new object[] { "sell click for inventory slot 10" }));
            Assert.IsType<ShopWindowClosedException>(ex.InnerException);
            Assert.Contains("Shop window is CLOSED before", string.Join("=>", lines));
        }

        [Fact]
        public async Task ShopWindowClosedMidRepotWaitsAndRestartsTheRepotFromTheTop()
        {
            string saveDirectory = Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "SavedPaths"));
            Directory.CreateDirectory(saveDirectory);
            string pathFile = $"ShopClosedRepot_{Guid.NewGuid():N}.json";
            string fullPath = Path.Combine(saveDirectory, pathFile);
            // The route ends where the player already stands, so the existing route runner
            // completes it immediately and the repot sequence runs.
            File.WriteAllText(fullPath,
                "{\"Name\":\"shop-closed-repot\",\"Points\":[{\"X\":100,\"Y\":100,\"Precision\":2,\"Mode\":0,\"ZoneRestriction\":2}]}");

            try
            {
                var lines = new List<string>();
                var simulation = new SimulatedGameMemory { InCity = true, X = 100, Y = 100 };
                var memory = simulation.CreateMemory(lines.Add);
                var pathLoader = new SavedPathLoader(lines.Add);
                var pathRunner = new PathRunnerService(
                    memory,
                    lines.Add,
                    enableWaypointSpecialRecoveries: false,
                    steeringMode: MovementSteeringMode.DirectCamera);
                var repotSystem = new ShopClosingRepotSystem(memory, lines.Add);
                var repotDetector = new RepotDetectorService(lines.Add);
                var itemSeller = new ItemSellerService(memory, lines.Add);
                var profile = new BotProfile { Name = "shop-closed-repot" };
                var operationContext = new OperationContext(memory, pathRunner, itemSeller, profile, lines.Add, () => { });
                var operationRunner = new OperationRunnerService(operationContext, lines.Add);
                var positionSync = CreateFastPositionSync(memory, lines);
                var coordinator = new BotWorkflowCoordinator(
                    memory, repotSystem, repotDetector, pathLoader, pathRunner, operationRunner,
                    profile, lines.Add, () => { }, positionSync)
                {
                    // Keep the regression suite fast: the production default is 1 minute.
                    ShopClosedRestartDelayMs = 5
                };

                var repotStep = new BotFlowStep
                {
                    Type = BotFlowStepType.Repot,
                    RepotPaths = new List<BotRouteStep> { new() { PathFile = pathFile } }
                };
                profile.FlowSteps = new List<BotFlowStep> { repotStep };

                Assert.False(await RunRepotStepAsync(coordinator, repotStep));

                // The step is repeated (not advanced, not failed) and the workflow waits
                // before the restart instead of clicking further.
                Assert.NotEqual(BotPhase.Failed, coordinator.CurrentPhase);
                Assert.True(GetShopClosedRestartCount(coordinator) == 1,
                    "Expected exactly one shop-closed repot restart." + Environment.NewLine +
                    string.Join(Environment.NewLine, lines.TakeLast(40)));
                Assert.Equal(0, GetMoveToRepotRetryCount(coordinator));
                Assert.Contains(lines, line => line.Contains("Shop window closed mid-repot"));
                Assert.Contains(lines, line => line.Contains("restarting the whole profile cycle from the Repot step"));
                Assert.Contains(lines, line => line.Contains("No shop window left open"));
                Assert.Contains(lines, line => line.Contains("restarting the profile cycle from the Repot step."));
                Assert.DoesNotContain(lines, line => line.Contains("[Repot] Repot completed"));

                // The restart is a FULL profile-cycle restart: the flow is redirected to the
                // Repot step, exactly like an exp-triggered repot (low potions / full
                // inventory) — never "continue inside the current step".
                Assert.Equal(0, GetFlowIndex(coordinator));

                int waitIndex = lines.FindIndex(line => line.Contains("restarting the whole profile cycle from the Repot step"));
                int restartIndex = lines.FindIndex(line => line.Contains("restarting the profile cycle from the Repot step."));
                Assert.True(waitIndex >= 0 && waitIndex < restartIndex,
                    "The restart delay must run before the cycle is restarted.");
            }
            finally
            {
                try { File.Delete(fullPath); } catch { }
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(4)]
        public async Task RepotRestartedAtTheShopSkipsTheWalkAndChecksWhiteStock(int whiteTarget)
        {
            string saveDirectory = Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "SavedPaths"));
            Directory.CreateDirectory(saveDirectory);
            string pathFile = $"ShopClosedRepotNoWalk_{Guid.NewGuid():N}.json";
            string fullPath = Path.Combine(saveDirectory, pathFile);
            // The route ends where the player already stands, so the first run completes it
            // immediately and the repot sequence runs.
            File.WriteAllText(fullPath,
                "{\"Name\":\"shop-closed-no-walk\",\"Points\":[{\"X\":100,\"Y\":100,\"Precision\":2,\"Mode\":0,\"ZoneRestriction\":2}]}");

            try
            {
                var lines = new List<string>();
                var simulation = new SimulatedGameMemory { InCity = true, X = 100, Y = 100 };
                var memory = simulation.CreateMemory(lines.Add);
                var pathLoader = new SavedPathLoader(lines.Add);
                var pathRunner = new PathRunnerService(
                    memory,
                    lines.Add,
                    enableWaypointSpecialRecoveries: false,
                    steeringMode: MovementSteeringMode.DirectCamera);
                var repotSystem = new ShopClosingOnceRepotSystem(memory, lines.Add);
                var repotDetector = new RepotDetectorService(lines.Add);
                var itemSeller = new ItemSellerService(memory, lines.Add);
                var profile = new BotProfile
                {
                    Name = "shop-closed-no-walk",
                    SavedProfilePath = Path.ChangeExtension(fullPath, ".profile.json"),
                    // The simulator has no potion counts. A positive White target
                    // exercises the outcome after the in-shop retry budget is spent.
                    HpBuyTarget = 0,
                    ManaBuyTarget = 0,
                    RedBuyTarget = 0,
                    WhiteBuyTarget = whiteTarget
                };
                var operationContext = new OperationContext(memory, pathRunner, itemSeller, profile, lines.Add, () => { });
                var operationRunner = new OperationRunnerService(operationContext, lines.Add);
                var positionSync = CreateFastPositionSync(memory, lines);
                var coordinator = new BotWorkflowCoordinator(
                    memory, repotSystem, repotDetector, pathLoader, pathRunner, operationRunner,
                    profile, lines.Add, () => { }, positionSync)
                {
                    ShopClosedRestartDelayMs = 5,
                    PotionRetryDelayMs = 1,
                    RecoverRuntimeFailures = true
                };

                var repotStep = new BotFlowStep
                {
                    Type = BotFlowStepType.Repot,
                    RepotPaths = new List<BotRouteStep> { new() { PathFile = pathFile } }
                };
                profile.FlowSteps = new List<BotFlowStep> { repotStep };
                var buffSettings = profile.GetOrCreateAutoBuffSettings(PlayerClass.Archer);
                buffSettings.Enabled = true;
                buffSettings.Buffs.Add(new AutoBuffEntry { Name = "ms", VirtualKey = '5' });
                var autoBuff = Assert.IsType<AutoBuffController>(AutoBuffController.Create(profile, lines.Add));
                var buff = Assert.Single(autoBuff.GetBuffs(PlayerClass.Archer));
                buff.LearningAttempted = true;
                typeof(BotWorkflowCoordinator).GetField("_autoBuffController", PrivateInstance)!
                    .SetValue(coordinator, autoBuff);

                // 1st run: the walk completes, then the shop window closes mid sequence.
                Assert.False(await RunRepotStepAsync(coordinator, repotStep));
                Assert.Equal(1, repotSystem.Calls);
                Assert.True(buff.LearningAttempted);
                int routeRuns = lines.Count(line => line.Contains("[Coordinator] Repot path — loading path"));
                Assert.Equal(1, routeRuns);
                Assert.DoesNotContain(lines, line => line.Contains("still at the repot point"));

                // 2nd run (the shop-closed restart, exactly like a fresh profile cycle): the
                // character still stands at the repot point, so the repot route must NOT be
                // walked again from its first waypoint — the sell/buy sequence runs right away.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                Assert.Equal(whiteTarget == 0, await RunRepotStepAsync(coordinator, repotStep, timeout.Token));
                Assert.Equal(2, repotSystem.Calls);
                Assert.Equal(whiteTarget > 0, buff.LearningAttempted);
                Assert.Contains(lines, line => line.Contains("still at the repot point") && line.Contains("skipping repot path"));
                Assert.Equal(routeRuns, lines.Count(line => line.Contains("[Coordinator] Repot path — loading path")));
                Assert.Contains(lines, line => line.Contains("[Repot] Repot completed."));
                if (whiteTarget > 0)
                {
                    Assert.Contains(lines, line => line.Contains("before redoing the full repot"));
                    for (int attempt = 1; attempt < BotConstants.Repot.MaxPostRepotVerifyRetries; attempt++)
                        Assert.False(await RunRepotStepAsync(coordinator, repotStep, timeout.Token));
                    Assert.Equal(BotPhase.RestartingForRepot, coordinator.CurrentPhase);
                    Assert.Equal(0, coordinator.PotionRecoveryStep);
                    Assert.False(coordinator.PotionRecoveryExhausted);
                    for (int attempt = 0; attempt < BotConstants.Repot.MaxPostRepotVerifyRetries; attempt++)
                        Assert.False(await RunRepotStepAsync(coordinator, repotStep, timeout.Token));
                    Assert.Equal(BotPhase.Failed, coordinator.CurrentPhase);
                    Assert.True(coordinator.PotionRecoveryExhausted);
                    Assert.Single(lines, line => line.Contains("Requesting a full game restart"));
                }
            }
            finally
            {
                try { File.Delete(fullPath); } catch { }
            }
        }

        [Fact]
        public async Task RepeatedShopWindowClosedRepotsFailAfterTheBoundedRestartBudget()
        {
            string saveDirectory = Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "SavedPaths"));
            Directory.CreateDirectory(saveDirectory);
            string pathFile = $"ShopClosedRepotBudget_{Guid.NewGuid():N}.json";
            string fullPath = Path.Combine(saveDirectory, pathFile);
            File.WriteAllText(fullPath,
                "{\"Name\":\"shop-closed-budget\",\"Points\":[{\"X\":100,\"Y\":100,\"Precision\":2,\"Mode\":0,\"ZoneRestriction\":2}]}");

            try
            {
                var lines = new List<string>();
                var simulation = new SimulatedGameMemory { InCity = true, X = 100, Y = 100 };
                var memory = simulation.CreateMemory(lines.Add);
                var pathLoader = new SavedPathLoader(lines.Add);
                var pathRunner = new PathRunnerService(
                    memory,
                    lines.Add,
                    enableWaypointSpecialRecoveries: false,
                    steeringMode: MovementSteeringMode.DirectCamera);
                var repotSystem = new ShopClosingRepotSystem(memory, lines.Add);
                var repotDetector = new RepotDetectorService(lines.Add);
                var itemSeller = new ItemSellerService(memory, lines.Add);
                var profile = new BotProfile { Name = "shop-closed-budget" };
                var operationContext = new OperationContext(memory, pathRunner, itemSeller, profile, lines.Add, () => { });
                var operationRunner = new OperationRunnerService(operationContext, lines.Add);
                var positionSync = CreateFastPositionSync(memory, lines);
                var coordinator = new BotWorkflowCoordinator(
                    memory, repotSystem, repotDetector, pathLoader, pathRunner, operationRunner,
                    profile, lines.Add, () => { }, positionSync)
                {
                    ShopClosedRestartDelayMs = 5
                };

                var repotStep = new BotFlowStep
                {
                    Type = BotFlowStepType.Repot,
                    RepotPaths = new List<BotRouteStep> { new() { PathFile = pathFile } }
                };
                profile.FlowSteps = new List<BotFlowStep> { repotStep };

                for (int attempt = 1; attempt <= BotConstants.Repot.MaxShopClosedRestarts; attempt++)
                {
                    Assert.False(await RunRepotStepAsync(coordinator, repotStep));
                    Assert.NotEqual(BotPhase.Failed, coordinator.CurrentPhase);
                    Assert.True(GetShopClosedRestartCount(coordinator) == attempt,
                        $"Expected {attempt} shop-closed repot restart(s)." + Environment.NewLine +
                        string.Join(Environment.NewLine, lines.TakeLast(40)));
                }

                // One restart too many: fail visibly instead of restarting forever.
                Assert.False(await RunRepotStepAsync(coordinator, repotStep));
                Assert.Equal(BotPhase.Failed, coordinator.CurrentPhase);
                Assert.Equal(0, GetShopClosedRestartCount(coordinator));
                Assert.Contains(lines, line => line.Contains($"Shop window closed mid-repot {BotConstants.Repot.MaxShopClosedRestarts + 1} times in a row"));
            }
            finally
            {
                try { File.Delete(fullPath); } catch { }
            }
        }

        [Fact]
        public async Task CityStuckRecoveryWithoutValidatedTownTeleportFailsInsteadOfWaitingAtTheStuckSpot()
        {
            var (coordinator, _, lines) = CreateCityStuckRecoveryHarness(maxTeleportRetries: 2);
            coordinator.InCityStuckResetDelayMs = 5;

            int townTeleports = 0;
            coordinator.TownTeleportOverride = _ =>
            {
                townTeleports++;
                // The scroll never changes the map/position: the mandatory post-teleport
                // W refresh at the stuck spot must NOT be accepted as a town arrival.
                return Task.FromResult(false);
            };

            Assert.True(await RunWaitOutInCityStuckRecoveryAsync(coordinator, CancellationToken.None));

            Assert.Equal(2, townTeleports);
            Assert.Equal(BotPhase.Failed, coordinator.CurrentPhase);
            Assert.Contains(lines, line => line.Contains("[Recovery] Teleport verification: FAILED"));
            Assert.Contains(lines, line => line.Contains("Scroll to Town failed after 2/2 attempts"));
            Assert.Contains(lines, line => line.Contains("Terminal recovery failure"));
            Assert.DoesNotContain(lines, line => line.Contains("cooldown in town"));
            Assert.DoesNotContain(lines, line => line.Contains("Cooldown completed"));
            Assert.DoesNotContain(lines, line => line.Contains("Redirecting workflow to Repot step"));
        }

        [Fact]
        public async Task CityStuckRecoveryDoesNotAcceptAStuckSpotWRefreshAsTownArrival()
        {
            // PositionSync reports READY because the bounded W refresh moved the player by
            // one tile, but the position is still inside the stuck location neighbourhood.
            // The recovery must not start the cooldown based on that false positive.
            var (coordinator, _, lines) = CreateCityStuckRecoveryHarness(
                maxTeleportRetries: 2,
                onWRefresh: simulation => simulation.X += 1);
            coordinator.InCityStuckResetDelayMs = 5;
            coordinator.TownTeleportOverride = _ => Task.FromResult(true);

            Assert.True(await RunWaitOutInCityStuckRecoveryAsync(coordinator, CancellationToken.None));

            Assert.Equal(BotPhase.Failed, coordinator.CurrentPhase);
            Assert.Contains(lines, line => line.Contains("still inside the stuck location neighbourhood"));
            Assert.Contains(lines, line => line.Contains("Terminal recovery failure"));
            Assert.DoesNotContain(lines, line => line.Contains("cooldown in town"));
            Assert.DoesNotContain(lines, line => line.Contains("Cooldown completed"));
        }

        [Fact]
        public async Task CityStuckRecoveryNearTownSpawnIsVerifiedByDestinationWithoutRepeatedTeleports()
        {
            // Reproduces the confirmed incident: the player is stuck at (219,211), the
            // town teleport returns to the SAME map near the town spawn and the mandatory
            // W refresh only moves to (215,213) — still inside the old stuck neighbourhood.
            // The profile town baseline (214,212) is the destination evidence, so this is
            // a verified town arrival and MUST NOT trigger another teleport or Failed.
            var (coordinator, simulation, lines) = CreateCityStuckRecoveryHarness(
                onWRefresh: sim =>
                {
                    sim.X = 215;
                    sim.Y = 213;
                },
                townStartMap: 35,
                townStartX: 214,
                townStartY: 212);
            coordinator.InCityStuckResetDelayMs = 5;
            simulation.Map = 35;
            simulation.X = 219;
            simulation.Y = 211;

            int townTeleports = 0;
            coordinator.TownTeleportOverride = _ =>
            {
                townTeleports++;
                // Same map, near the previous stuck location: exactly the incident.
                simulation.X = 219;
                simulation.Y = 213;
                simulation.InCity = true;
                return Task.FromResult(true);
            };

            Assert.True(await RunWaitOutInCityStuckRecoveryAsync(coordinator, CancellationToken.None));

            Assert.Equal(1, townTeleports);
            Assert.NotEqual(BotPhase.Failed, coordinator.CurrentPhase);
            Assert.Contains(lines, line => line.Contains("[Recovery] Teleport verification: SUCCESS"));
            Assert.Contains(lines, line => line.Contains("DestinationMatched=True"));
            Assert.Contains(lines, line => line.Contains("[Recovery] Player safely returned to town"));
            Assert.Contains(lines, line => line.Contains("[Recovery] Cooldown completed"));
            Assert.Contains(lines, line => line.Contains("Redirecting workflow to Repot step"));
            Assert.DoesNotContain(lines, line => line.Contains("still inside the stuck location neighbourhood"));
            Assert.DoesNotContain(lines, line => line.Contains("Terminal recovery failure"));
        }

        [Fact]
        public async Task CityStuckRecoveryAcceptsAStableTownSpawnWhenWIsBlocked()
        {
            // The player is already on the town spawn when the city recovery starts and W
            // cannot move (blocked spawn). Unchanged coordinates are not stale proof when
            // the settled position matches the known town destination.
            var (coordinator, simulation, lines) = CreateCityStuckRecoveryHarness(
                townStartMap: 35,
                townStartX: 214,
                townStartY: 213);
            coordinator.InCityStuckResetDelayMs = 5;
            simulation.Map = 35;
            simulation.X = 215;
            simulation.Y = 213;

            int townTeleports = 0;
            coordinator.TownTeleportOverride = _ =>
            {
                townTeleports++;
                simulation.InCity = true;
                return Task.FromResult(true);
            };

            Assert.True(await RunWaitOutInCityStuckRecoveryAsync(coordinator, CancellationToken.None));

            Assert.Equal(1, townTeleports);
            Assert.NotEqual(BotPhase.Failed, coordinator.CurrentPhase);
            Assert.Contains(lines, line =>
                line.Contains("the W press produced no coordinate change") &&
                line.Contains("matches the destination expectation"));
            Assert.Contains(lines, line => line.Contains("[Recovery] Teleport verification: SUCCESS"));
            Assert.Contains(lines, line => line.Contains("[Recovery] Cooldown completed"));
            Assert.Contains(lines, line => line.Contains("Redirecting workflow to Repot step"));
            Assert.DoesNotContain(lines, line => line.Contains("Terminal recovery failure"));
        }

        [Fact]
        public async Task ManualStopDuringCityStuckTeleportCancelsWithoutStartingTheCooldown()
        {
            var (coordinator, _, lines) = CreateCityStuckRecoveryHarness(maxTeleportRetries: 2);
            var teleportStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            coordinator.TownTeleportOverride = async token =>
            {
                teleportStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return true;
            };

            using var cts = new CancellationTokenSource();
            Task<bool> recovery = RunWaitOutInCityStuckRecoveryAsync(coordinator, cts.Token);

            Assert.Same(teleportStarted.Task, await Task.WhenAny(teleportStarted.Task, Task.Delay(5000)));
            cts.Cancel();

            Assert.Same(recovery, await Task.WhenAny(recovery, Task.Delay(5000)));
            Assert.True(await recovery);
            Assert.Contains(lines, line => line.Contains("cancelled before the cooldown started"));
            Assert.DoesNotContain(lines, line => line.Contains("cooldown in town"));
            Assert.DoesNotContain(lines, line => line.Contains("Redirecting workflow"));
        }

        [Fact]
        public async Task ManualStopDuringCityStuckCooldownCancelsBeforeResetAndRepot()
        {
            var (coordinator, simulation, lines) = CreateCityStuckRecoveryHarness();
            coordinator.InCityStuckResetDelayMs = 5000;
            coordinator.TownTeleportOverride = _ =>
            {
                simulation.X = 211;
                simulation.Y = 210;
                simulation.InCity = true;
                return Task.FromResult(true);
            };

            using var cts = new CancellationTokenSource();
            Task<bool> recovery = RunWaitOutInCityStuckRecoveryAsync(coordinator, cts.Token);

            bool cooldownStarted = SpinWait.SpinUntil(
                () => lines.Any(line => line.Contains("[Recovery] Starting") && line.Contains("cooldown in town")),
                5000);
            Assert.True(cooldownStarted, string.Join(Environment.NewLine, lines));

            cts.Cancel();
            Assert.Same(recovery, await Task.WhenAny(recovery, Task.Delay(5000)));
            Assert.True(await recovery);
            Assert.Contains(lines, line => line.Contains("City-stuck cooldown cancelled"));
            Assert.DoesNotContain(lines, line => line.Contains("Cooldown completed"));
            Assert.DoesNotContain(lines, line => line.Contains("Redirecting workflow"));
        }

        /// <summary>
        /// Coordinator harness for the recovery-only tests: real services, a fast
        /// input-free PositionSync and a minimal profile whose only flow step is Repot.
        /// </summary>
        private static (BotWorkflowCoordinator Coordinator, SimulatedGameMemory Simulation, List<string> Lines)
            CreateCityStuckRecoveryHarness(
                int maxTeleportRetries = 2,
                Action<SimulatedGameMemory>? onWRefresh = null,
                int? townStartMap = null,
                int townStartX = 0,
                int townStartY = 0)
        {
            var lines = new List<string>();
            var simulation = new SimulatedGameMemory { InCity = true, X = 100, Y = 100 };
            var memory = simulation.CreateMemory(lines.Add);
            var pathLoader = new SavedPathLoader(lines.Add);
            var pathRunner = new PathRunnerService(
                memory,
                lines.Add,
                enableWaypointSpecialRecoveries: false,
                steeringMode: MovementSteeringMode.DirectCamera);
            var itemSeller = new ItemSellerService(memory, lines.Add);
            var profile = new BotProfile
            {
                Name = "city-stuck-recovery",
                MaxTeleportRetries = maxTeleportRetries
            };
            if (townStartMap.HasValue)
            {
                profile.EnableStartPositionCheck = true;
                profile.ProtectionMapNumber = townStartMap.Value;
                profile.StartPositionX = townStartX;
                profile.StartPositionY = townStartY;
            }
            var operationContext = new OperationContext(
                memory, pathRunner, itemSeller, profile, lines.Add, () => { });
            var operationRunner = new OperationRunnerService(operationContext, lines.Add);
            var positionSync = new PositionSyncService(
                memory,
                lines.Add,
                () => { },
                _ =>
                {
                    onWRefresh?.Invoke(simulation);
                    return Task.CompletedTask;
                },
                new PositionSyncOptions
                {
                    MapConfirmationTimeoutMs = 200,
                    MapStableReadCount = 1,
                    PollMs = 1,
                    SettleTimeoutMs = 20,
                    WRefreshSettleTimeoutMs = 20,
                    WRefreshPollMs = 1,
                    MaxWRefreshAttempts = 1,
                    WRefreshStableReadCount = 1,
                    WRefreshRetryDelayMs = 1,
                    MaxTransitionRestarts = 0,
                    NudgeKeyDownMs = 1
                });
            var coordinator = new BotWorkflowCoordinator(
                memory,
                new RepotSystem(memory, lines.Add),
                new RepotDetectorService(lines.Add),
                pathLoader,
                pathRunner,
                operationRunner,
                profile,
                lines.Add,
                () => { },
                positionSync)
            {
                InCityStuckResetDelayMs = 5
            };
            profile.FlowSteps = new List<BotFlowStep>
            {
                new() { Type = BotFlowStepType.Repot }
            };

            return (coordinator, simulation, lines);
        }

        private static Task<bool> RunWaitOutInCityStuckRecoveryAsync(
            BotWorkflowCoordinator coordinator,
            CancellationToken token)
        {
            var task = (Task<bool>?)WaitOutInCityStuckAndResetMethod.Invoke(
                coordinator,
                new object[] { "Path step", token });
            Assert.NotNull(task);
            return task!;
        }

        /// <summary>
        /// Runs the real coordinator Repot step (real PathRunner + real MovementSystem) and
        /// injects the workflow city-stuck fatal flag into the newly created movement system.
        /// This covers the boundary: MovementSystem fatal -> PathRunner.LastStopReason.CityStuck
        /// -> coordinator stop/wait/reset/restart-from-Repot.
        /// </summary>
        private static async Task<bool> RunRepotStepWithInjectedCityStuckAsync(
            BotWorkflowCoordinator coordinator,
            PathRunnerService pathRunner,
            BotFlowStep step)
        {
            MovementSystem? previousMovement = pathRunner.CurrentMovement;
            var task = (Task<bool>?)ExecuteRepotStepMethod.Invoke(
                coordinator,
                new object[] { step, CancellationToken.None });
            Assert.NotNull(task);

            bool started = SpinWait.SpinUntil(
                () => pathRunner.CurrentMovement != null &&
                      !ReferenceEquals(pathRunner.CurrentMovement, previousMovement),
                5000);
            Assert.True(started, "Coordinator did not start a new MovementSystem for the repot path.");

            CityFatalField.SetValue(pathRunner.CurrentMovement!, true);
            return await task!;
        }

        private static async Task<bool> RunRepotStepWithInjectedNavigationFailureAsync(
            BotWorkflowCoordinator coordinator,
            PathRunnerService pathRunner,
            BotFlowStep step)
        {
            MovementSystem? previousMovement = pathRunner.CurrentMovement;
            var task = (Task<bool>?)ExecuteRepotStepMethod.Invoke(
                coordinator,
                new object[] { step, CancellationToken.None });
            Assert.NotNull(task);

            bool started = SpinWait.SpinUntil(
                () => pathRunner.CurrentMovement != null &&
                      !ReferenceEquals(pathRunner.CurrentMovement, previousMovement),
                5000);
            Assert.True(started, "Coordinator did not start a new MovementSystem for the repot path.");

            NavigationFailureEscalationField.SetValue(pathRunner.CurrentMovement!, true);
            return await task!;
        }

        /// <summary>
        /// Test-only MovementSystem that suppresses the real full-screen stuck screenshot.
        /// Everything else runs through the production implementation unchanged.
        /// </summary>
        private sealed class InputRecordingMovementSystem : MovementSystem
        {
            public List<string> InputEvents { get; } = new();

            public InputRecordingMovementSystem(
                GameMemoryService memory,
                Action<string> log,
                Waypoint target)
                : base(
                    memory,
                    log,
                    target.X,
                    target.Y,
                    customPath: new List<Waypoint> { target },
                    loopPath: false,
                    enableWaypointSpecialRecoveries: true)
            {
                InternalRepotEnabled = false;
            }

            protected override void SendSyntheticForwardKeyEvent(bool keyUp)
                => InputEvents.Add(keyUp ? "W-up" : "W-down");

            protected override void SendSyntheticBackwardKeyEvent(bool keyUp)
                => InputEvents.Add(keyUp ? "S-up" : "S-down");

            protected override void SendTurnKeyEvent(bool leftA, bool keyUp)
                => InputEvents.Add($"{(leftA ? "A" : "D")}-{(keyUp ? "up" : "down")}");

            protected override void CaptureStuckScreenshot()
            {
                // Regression tests must not capture the desktop.
            }
        }

        private sealed class ManualTimeProvider : TimeProvider
        {
            private long _timestamp;

            public override long TimestampFrequency => TimeSpan.TicksPerSecond;
            public override long GetTimestamp() => _timestamp;
            public void Advance(TimeSpan duration) => _timestamp += duration.Ticks;
        }

        private sealed class TestMovementSystem : MovementSystem
        {
            public TestMovementSystem(
                GameMemoryService memory,
                Action<string> log,
                float targetX,
                float targetY,
                List<Waypoint> path)
                : base(
                    memory,
                    log,
                    targetX,
                    targetY,
                    customPath: path,
                    loopPath: false,
                    enableWaypointSpecialRecoveries: true)
            {
                InternalRepotEnabled = false;
            }

            protected override void CaptureStuckScreenshot()
            {
                // Regression tests must not capture the desktop.
            }
        }

        /// <summary>
        /// Multi-waypoint movement used by the navigation-progress regression tests.
        /// Synthetic key events are suppressed so tests never touch the real keyboard.
        /// </summary>
        private sealed class SyntheticInputPathMovementSystem : MovementSystem
        {
            private readonly GameMemoryService _memory;
            public int StuckScreenshotCount { get; private set; }
            public (int Yaw, short Pitch, short Distance, bool MovingForward) StuckScreenshotView { get; private set; }

            public SyntheticInputPathMovementSystem(
                GameMemoryService memory,
                Action<string> log,
                List<Waypoint> path)
                : base(
                    memory,
                    log,
                    path[^1].X,
                    path[^1].Y,
                    customPath: path,
                    loopPath: false,
                    enableWaypointSpecialRecoveries: true)
            {
                _memory = memory;
                InternalRepotEnabled = false;
            }

            protected override void SendSyntheticForwardKeyEvent(bool keyUp) { }

            protected override void SendSyntheticBackwardKeyEvent(bool keyUp) { }

            protected override void SendTurnKeyEvent(bool leftA, bool keyUp) { }

            protected override bool IsGameClientForegroundForRecovery() => true;

            protected override void SaveStuckScreenshot()
            {
                StuckScreenshotCount++;
                _memory.TryGetCameraAngleBits(out int yaw);
                _memory.TryGetCameraVerticalLock(out short pitch);
                _memory.TryGetCameraDistance(out short distance);
                StuckScreenshotView = (yaw, pitch, distance, (bool)MovingForwardField.GetValue(this)!);
            }
        }

        /// <summary>
        /// Minimal memory simulation for movement tests: a stable map, configurable player
        /// position/city flag, current action and camera. Unknown player/camera offsets read
        /// as zero so the full MovementSystem.Update tick can run without a live game.
        /// </summary>
        private sealed class SimulatedGameMemory
        {
            public const ulong ModuleBase = 0x100000;
            private const ulong PlayerBase = 0x200000;
            private const ulong CameraBase = 0x300000;
            private const ulong PlayerRange = 0x2000;
            private const ulong CameraRange = 0x400;

            public float X = 262f;
            public float Y = 188f;
            public int Map = 1;
            public bool InCity = true;
            public byte Action = 25;
            public float CameraAngle;
            public short CameraDistance = BotConstants.Camera.DefaultDistanceLock;
            public short CameraPitch = BotConstants.Camera.MovementVerticalLock;

            public GameMemoryService CreateMemory(Action<string> log)
                => new GameMemoryService(0, Read, Write, ModuleBase, 8, log);

            private bool Read(uint pid, ulong address, byte[] buffer, out uint bytesRead)
            {
                bytesRead = 0;
                if (buffer.Length == 0)
                    return false;

                if (address == ModuleBase + BotConstants.MemoryOffsets.PlayerPtr)
                    return Copy(buffer, BitConverter.GetBytes(PlayerBase), out bytesRead);

                if (address == ModuleBase + BotConstants.MemoryOffsets.CameraPtr)
                    return Copy(buffer, BitConverter.GetBytes(CameraBase), out bytesRead);

                if (address >= PlayerBase && address < PlayerBase + PlayerRange)
                {
                    ulong offset = address - PlayerBase;
                    byte[] value = offset switch
                    {
                        BotConstants.MemoryOffsets.X => BitConverter.GetBytes((short)MathF.Round(X)),
                        BotConstants.MemoryOffsets.Y => BitConverter.GetBytes((short)MathF.Round(Y)),
                        BotConstants.MemoryOffsets.IsInCity => BitConverter.GetBytes(InCity ? 1 : 0),
                        BotConstants.MemoryOffsets.CurrentMap => BitConverter.GetBytes(Map),
                        BotConstants.MemoryOffsets.CurrentAction => new[] { Action },
                        BotConstants.MemoryOffsets.TargetSelected => BitConverter.GetBytes(0),
                        BotConstants.MemoryOffsets.Animation1 => BitConverter.GetBytes(0),
                        BotConstants.MemoryOffsets.Animation2 => BitConverter.GetBytes(0),
                        BotConstants.MemoryOffsets.Hp => BitConverter.GetBytes((short)1000),
                        BotConstants.MemoryOffsets.Mana => BitConverter.GetBytes((short)1000),
                        BotConstants.MemoryOffsets.MaxHp => BitConverter.GetBytes((short)1000),
                        BotConstants.MemoryOffsets.MaxMp => BitConverter.GetBytes((short)1000),
                        BotConstants.MemoryOffsets.AttackSpeed1 => BitConverter.GetBytes((short)0),
                        BotConstants.MemoryOffsets.AttackSpeed2 => BitConverter.GetBytes((short)0),
                        _ => Array.Empty<byte>()
                    };
                    return Copy(buffer, value, out bytesRead);
                }

                if (address >= CameraBase && address < CameraBase + CameraRange)
                {
                    ulong offset = address - CameraBase;
                    byte[] value = offset switch
                    {
                        BotConstants.MemoryOffsets.CameraAngle => BitConverter.GetBytes(CameraAngle),
                        BotConstants.MemoryOffsets.CameraDistance => BitConverter.GetBytes(CameraDistance),
                        BotConstants.MemoryOffsets.CameraVerticalLockOffset => BitConverter.GetBytes(CameraPitch),
                        _ => Array.Empty<byte>()
                    };
                    return Copy(buffer, value, out bytesRead);
                }

                return false;
            }

            private bool Write(uint pid, ulong address, byte[] buffer, out uint bytesWritten)
            {
                bytesWritten = (uint)buffer.Length;
                if (address >= CameraBase && address < CameraBase + CameraRange)
                {
                    ulong offset = address - CameraBase;
                    if (offset == BotConstants.MemoryOffsets.CameraAngle && buffer.Length == 4)
                        CameraAngle = BitConverter.ToSingle(buffer, 0);
                    else if (offset == BotConstants.MemoryOffsets.CameraDistance && buffer.Length == 2)
                        CameraDistance = BitConverter.ToInt16(buffer, 0);
                    else if (offset == BotConstants.MemoryOffsets.CameraVerticalLockOffset && buffer.Length == 2)
                        CameraPitch = BitConverter.ToInt16(buffer, 0);
                    return true;
                }

                return true;
            }

            private static bool Copy(byte[] buffer, byte[] value, out uint bytesRead)
            {
                Array.Clear(buffer, 0, buffer.Length);
                int count = Math.Min(buffer.Length, value.Length);
                if (count > 0)
                    Array.Copy(value, buffer, count);
                bytesRead = (uint)buffer.Length;
                return true;
            }
        }
    }
}
