using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests
{
    public sealed class WaypointRecoveryCompatibilityTests
    {
        private static GameMemoryService CreateStubMemory(Action<string> log)
        {
            GameMemoryService.ReadMemoryDelegate read =
                (uint pid, ulong address, byte[] buffer, out uint bytesRead) =>
                {
                    bytesRead = 0;
                    return false;
                };
            GameMemoryService.WriteMemoryDelegate write =
                (uint pid, ulong address, byte[] buffer, out uint bytesWritten) =>
                {
                    bytesWritten = 0;
                    return false;
                };
            return new GameMemoryService(0, read, write, 0, 8, log);
        }

        private static MovementSystem CreateMovement(
            Action<string> log,
            bool enableSpecialRecoveries = true,
            WaypointRecoveryExecutor? executor = null)
        {
            var memory = CreateStubMemory(log);
            var path = new List<Waypoint>
            {
                new Waypoint(5000, 5000, MovementPrecision.Medium, BotMode.OnlyMove)
            };
            return new MovementSystem(
                memory,
                log,
                5000,
                5000,
                customPath: path,
                loopPath: true,
                enableWaypointSpecialRecoveries: enableSpecialRecoveries,
                waypointRecoveryExecutor: executor)
            {
                InternalRepotEnabled = false
            };
        }

        [Fact]
        public void AuxiliaryRecoveryRunnerUsesSharedWCameraControllerAndDirectCameraSteering()
        {
            var log = new List<string>();
            GameMemoryService memory = CreateStubMemory(log.Add);
            using var cameraController = new WKeyCameraController(memory, log.Add);
            var pathLoader = new SavedPathLoader(log.Add);
            var itemSeller = new ItemSellerService(memory, log.Add, cameraController);
            var positionSync = new PositionSyncService(
                memory, log.Add, () => { }, wKeyCameraController: cameraController);
            var recovery = new WaypointRecoveryExecutor(
                memory,
                pathLoader,
                itemSeller,
                new BotProfile(),
                log.Add,
                () => { },
                positionSync,
                cameraController);

            FieldInfo field = typeof(WaypointRecoveryExecutor).GetField(
                "_auxiliaryPathRunner", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Auxiliary PathRunner field was not found.");
            var auxiliary = Assert.IsType<PathRunnerService>(field.GetValue(recovery));
            FieldInfo steeringField = typeof(PathRunnerService).GetField(
                "_steeringMode", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("PathRunner steering field was not found.");

            Assert.Same(cameraController, auxiliary.WCameraController);
            Assert.Equal(MovementSteeringMode.DirectCamera, steeringField.GetValue(auxiliary));
        }

        private static async Task DispatchAsync(
            MovementSystem movement,
            Waypoint target,
            CancellationToken token = default)
        {
            var method = typeof(MovementSystem).GetMethod(
                "HandleConfirmedNavigationStuckAsync",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);
            var task = (Task?)method!.Invoke(
                movement,
                new object[] { 100f, 100f, target, token, "Test" });
            Assert.NotNull(task);
            await task!;
        }

        [Fact]
        public void LegacyPathPointJsonUsesDefaultRecoveryValues()
        {
            var segment = JsonSerializer.Deserialize<PathSegment>(
                "{\"Name\":\"legacy\",\"Points\":[{\"X\":1,\"Y\":2}]}" );

            Assert.NotNull(segment);
            var point = Assert.Single(segment!.Points);
            Assert.Equal(WaypointStuckRecoveryType.Default, point.StuckRecoveryType);
            Assert.Equal("", point.StuckRecoveryOperation);
            Assert.Equal("", point.StuckRecoveryPath);
            Assert.Equal(PathPoint.DefaultCameraDistanceLock, point.StuckRecoveryMobCameraDistance);
            Assert.Equal("", point.OnArrivalOperation);
            Assert.False(point.IsOperationStep);
            Assert.Null(point.SteeringMode);
        }

        [Fact]
        public void ExplicitPerPointSteeringModeSurvivesJsonRoundTrip()
        {
            var segment = new PathSegment
            {
                Name = "steering",
                Points = new List<PathPoint>
                {
                    new PathPoint(1, 2, steeringMode: MovementSteeringMode.DirectCamera),
                    new PathPoint(3, 4, steeringMode: MovementSteeringMode.KeyboardTurn)
                }
            };

            string json = JsonSerializer.Serialize(segment);
            var loaded = JsonSerializer.Deserialize<PathSegment>(json);

            Assert.NotNull(loaded);
            Assert.Equal(MovementSteeringMode.DirectCamera, loaded!.Points[0].SteeringMode);
            Assert.Equal(MovementSteeringMode.KeyboardTurn, loaded.Points[1].SteeringMode);
        }

        [Fact]
        public async Task MethodStepRunsUnconditionallyRegardlessOfPlayerPosition()
        {
            var lines = new List<string>();
            var memory = CreateStubMemory(lines.Add);
            var path = new List<Waypoint>
            {
                new Waypoint(0, 0, MovementPrecision.Medium, BotMode.OnlyMove,
                    onArrivalOperation: "EtanaRepotUnstuck",
                    isOperationStep: true),
                new Waypoint(5000, 5000, MovementPrecision.Medium, BotMode.OnlyMove)
            };
            var movement = new MovementSystem(
                memory,
                lines.Add,
                5000,
                5000,
                customPath: path,
                loopPath: false,
                enableWaypointSpecialRecoveries: true)
            {
                InternalRepotEnabled = false
            };

            var advance = typeof(MovementSystem).GetMethod(
                "AdvanceReachedWaypoints",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(advance);
            // Player stands at (100,100) — thousands of tiles from every point.
            // A positional waypoint would NOT advance here; the method step must
            // still fire unconditionally as the 1st path point.
            var advancedObj = advance!.Invoke(movement, new object[] { 100f, 100f, CancellationToken.None });
            Assert.NotNull(advancedObj);
            Assert.True(await (Task<bool>)advancedObj!);
            Assert.Contains(lines, line => line.Contains("method-step") && line.Contains("EtanaRepotUnstuck"));
            Assert.Contains(lines, line => line.Contains("no recovery executor"));
        }

        [Fact]
        public async Task InitialResyncPreservesLeadingMethodStep()
        {
            // Exact scenario from the Etana repot log: a method step is the 1st path
            // point, the player stands at the teleport landing (213,213). The initial
            // resync must NOT drop the method step — it has to stay at the head of
            // the rebuilt queue and execute with no position check.
            var lines = new List<string>();
            var memory = CreateStubMemory(lines.Add);
            var path = new List<Waypoint>
            {
                new Waypoint(0, 0, MovementPrecision.Medium, BotMode.OnlyMove,
                    onArrivalOperation: "EtanaRepotUnstuck",
                    isOperationStep: true),
                new Waypoint(227, 213, MovementPrecision.Accurate, BotMode.OnlyMove),
                new Waypoint(250, 198, MovementPrecision.Accurate, BotMode.OnlyMove),
                new Waypoint(263, 196, MovementPrecision.Accurate, BotMode.OnlyMove)
            };
            var movement = new MovementSystem(
                memory,
                lines.Add,
                263,
                196,
                customPath: path,
                loopPath: false,
                enableWaypointSpecialRecoveries: true)
            {
                InternalRepotEnabled = false
            };

            var resync = typeof(MovementSystem).GetMethod(
                "RouteResyncFromCurrentPosition",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(resync);
            resync!.Invoke(movement, new object[] { 213f, 213f, true });
            Assert.Contains(lines, line => line.Contains("Preserved 1 leading method-step"));

            var advance = typeof(MovementSystem).GetMethod(
                "AdvanceReachedWaypoints",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(advance);
            var advancedObj = advance!.Invoke(movement, new object[] { 213f, 213f, CancellationToken.None });
            Assert.NotNull(advancedObj);
            Assert.True(await (Task<bool>)advancedObj!);
            Assert.Contains(lines, line => line.Contains("method-step") && line.Contains("EtanaRepotUnstuck"));
        }

        [Theory]
        [InlineData(185f, 101f)] // Near a segment already passed on the return leg.
        [InlineData(180f, 120f)] // Far enough from the route to use the nearest waypoint.
        public async Task PostCombatResyncDoesNotRevisitPassedWaypointsOnTheReturnLeg(float x, float y)
        {
            var path = new List<Waypoint>
            {
                new Waypoint(100, 100, MovementPrecision.Accurate, BotMode.OnlyMove),
                new Waypoint(120, 100, MovementPrecision.Accurate, BotMode.OnlyMove),
                new Waypoint(140, 100, MovementPrecision.Accurate, BotMode.OnlyMove),
                new Waypoint(160, 100, MovementPrecision.Accurate, BotMode.OnlyMove),
                new Waypoint(180, 100, MovementPrecision.Accurate, BotMode.OnlyMove),
                new Waypoint(200, 100, MovementPrecision.Accurate, BotMode.OnlyMove)
            };
            Action<string> log = _ => { };
            var movement = new MovementSystem(CreateStubMemory(log), log, 200, 100,
                customPath: path, loopPath: true);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var advance = typeof(MovementSystem).GetMethod("AdvanceReachedWaypoints", flags)!;
            var resync = typeof(MovementSystem).GetMethod("RouteResyncFromCurrentPosition", flags)!;
            var queue = Assert.IsType<Queue<Waypoint>>(
                typeof(MovementSystem).GetField("_waypoints", flags)!.GetValue(movement));

            foreach (var waypoint in path)
                Assert.True(await (Task<bool>)advance.Invoke(movement, new object[] { waypoint.X, waypoint.Y, CancellationToken.None })!);
            Assert.True(await (Task<bool>)advance.Invoke(movement, new object[] { 180f, 100f, CancellationToken.None })!);

            resync.Invoke(movement, new object[] { x, y, false });
            Assert.Equal(new[] { path[3], path[2], path[1], path[0] }, queue.ToArray());

            resync.Invoke(movement, new object[] { 130f, 101f, false });
            Assert.Equal(new[] { path[1], path[0] }, queue.ToArray());

            Assert.True(await (Task<bool>)advance.Invoke(movement, new object[] { 120f, 100f, CancellationToken.None })!);
            Assert.True(await (Task<bool>)advance.Invoke(movement, new object[] { 100f, 100f, CancellationToken.None })!);
            Assert.Equal(path.GetRange(1, path.Count - 1).ToArray(), queue.ToArray());
        }

        [Theory]
        [InlineData(110f, 101f)]
        [InlineData(100f, 120f)]
        public async Task PostCombatResyncUsesTheRepeatedWaypointOnTheCurrentLeg(float x, float y)
        {
            var start = new Waypoint(100, 100, MovementPrecision.Accurate, BotMode.OnlyMove);
            var repeated = new Waypoint(120, 100, MovementPrecision.Accurate, BotMode.OnlyMove);
            var turn = new Waypoint(140, 100, MovementPrecision.Accurate, BotMode.OnlyMove);
            var path = new[] { start, repeated, turn, repeated, start };
            Action<string> log = _ => { };
            var movement = new MovementSystem(CreateStubMemory(log), log, 100, 100,
                customPath: path, loopPath: true);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var advance = typeof(MovementSystem).GetMethod("AdvanceReachedWaypoints", flags)!;
            var resync = typeof(MovementSystem).GetMethod("RouteResyncFromCurrentPosition", flags)!;
            var queue = Assert.IsType<Queue<Waypoint>>(
                typeof(MovementSystem).GetField("_waypoints", flags)!.GetValue(movement));

            foreach (var waypoint in new[] { start, repeated, turn })
                Assert.True(await (Task<bool>)advance.Invoke(movement, new object[] { waypoint.X, waypoint.Y, CancellationToken.None })!);

            resync.Invoke(movement, new object[] { x, y, false });
            Assert.Equal(start, Assert.Single(queue));
        }

        [Theory]
        [InlineData(-51, false)]
        [InlineData(51, false)]
        [InlineData(-51, true)]
        [InlineData(51, true)]
        public void ExpLoopPostCombatResyncLimitsWaypointOffsetOnBothLegs(int playerOffset, bool backward)
        {
            var path = new List<Waypoint>();
            for (int i = 0; i <= 120; i++)
                path.Add(new Waypoint(100 + i, 100, MovementPrecision.Accurate, BotMode.OnlyMove));

            Action<string> log = _ => { };
            var movement = new MovementSystem(CreateStubMemory(log), log, 220, 100,
                customPath: path, loopPath: true) { ExpHuntLoopMode = true };
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            const int current = 60;
            typeof(MovementSystem).GetField("_loopForward", flags)!.SetValue(movement, !backward);
            var queue = Assert.IsType<Queue<Waypoint>>(
                typeof(MovementSystem).GetField("_waypoints", flags)!.GetValue(movement));
            queue.Clear();
            for (int i = current; i >= 0 && i < path.Count; i += backward ? -1 : 1)
                queue.Enqueue(path[i]);

            var player = path[current + playerOffset];
            typeof(MovementSystem).GetMethod("RouteResyncFromCurrentPosition", flags)!
                .Invoke(movement, new object[] { player.X, player.Y, false });

            int expected = current + Math.Sign(playerOffset) * 50;
            Assert.Equal(path[expected], queue.Dequeue());
            Assert.Equal(path[expected + (backward ? -1 : 1)], queue.Peek());
        }

        [Fact]
        public void InitialResyncAtTheRouteEndTargetsTheTerminalWaypointInsteadOfWalkingBack()
        {
            // Exact scenario from the shop-closed repot log: the character already stands at
            // the repot point (= the route's last waypoint) and the route is re-run from the
            // top. The initial resync used to keep the untouched queue pointing at waypoint #1,
            // so the character walked all the way back to the route's beginning (across the
            // town) before walking to the shop again. It must instead target the terminal
            // waypoint so the ordinary reach check completes the route where it stands.
            var lines = new List<string>();
            var memory = CreateStubMemory(lines.Add);
            var path = new List<Waypoint>
            {
                new Waypoint(222, 213, MovementPrecision.Accurate, BotMode.OnlyMove),
                new Waypoint(230, 212, MovementPrecision.Accurate, BotMode.OnlyMove),
                new Waypoint(240, 212, MovementPrecision.Accurate, BotMode.OnlyMove),
                new Waypoint(250, 200, MovementPrecision.Accurate, BotMode.OnlyMove),
                new Waypoint(264, 195, MovementPrecision.Accurate, BotMode.OnlyMove)
            };
            var movement = new MovementSystem(
                memory,
                lines.Add,
                264,
                195,
                customPath: path,
                loopPath: false,
                enableWaypointSpecialRecoveries: true)
            {
                InternalRepotEnabled = false
            };

            var resync = typeof(MovementSystem).GetMethod(
                "RouteResyncFromCurrentPosition",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(resync);
            resync!.Invoke(movement, new object[] { 263f, 195f, true });

            Assert.Contains(lines, line => line.Contains("already-near-last-waypoint"));
            Assert.Contains(lines, line => line.Contains("targeting terminal waypoint #5 (264"));

            // The rebuilt queue must point at the terminal waypoint, never back at #1.
            var queueField = typeof(MovementSystem).GetField(
                "_waypoints", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(queueField);
            var queue = Assert.IsAssignableFrom<System.Collections.Generic.IEnumerable<Waypoint>>(
                queueField!.GetValue(movement));
            var targets = new List<Waypoint>(queue);
            Assert.Single(targets);
            Assert.Equal(264, targets[0].X, 1);
            Assert.Equal(195, targets[0].Y, 1);
        }

        [Fact]
        public void LegacyWaypointConstructorDefaultsToStandardRecovery()
        {
            var waypoint = new Waypoint(1, 2, MovementPrecision.Medium, BotMode.OnlyMove);

            Assert.Equal(WaypointStuckRecoveryType.Default, waypoint.StuckRecoveryType);
            Assert.Equal("", waypoint.StuckRecoveryOperation);
            Assert.Equal("", waypoint.StuckRecoveryPath);
            Assert.Equal(Waypoint.DefaultCameraDistanceLock, waypoint.StuckRecoveryMobCameraDistance);
        }

        [Fact]
        public void ExplicitRecoveryConfigurationSurvivesPointToWaypointValues()
        {
            var point = new PathPoint(
                1,
                2,
                MovementPrecision.Accurate,
                BotMode.MoveAndAttack,
                16900,
                70,
                ZoneRestriction.Both,
                WaypointStuckRecoveryType.Operation,
                "Enter_COT",
                "Escape.json",
                16880);
            var waypoint = new Waypoint(
                point.X,
                point.Y,
                point.Precision,
                point.Mode,
                point.CameraDistanceLock,
                point.AttackDisengageDistance,
                point.ZoneRestriction,
                point.StuckRecoveryType,
                point.StuckRecoveryOperation,
                point.StuckRecoveryPath,
                point.StuckRecoveryMobCameraDistance);

            Assert.Equal(WaypointStuckRecoveryType.Operation, waypoint.StuckRecoveryType);
            Assert.Equal("Enter_COT", waypoint.StuckRecoveryOperation);
            Assert.Equal("Escape.json", waypoint.StuckRecoveryPath);
            Assert.Equal((short)16880, waypoint.StuckRecoveryMobCameraDistance);
        }

        [Fact]
        public async Task DefaultDispatchStartsExistingReverseDiagonalRecovery()
        {
            var lines = new List<string>();
            var movement = CreateMovement(lines.Add);
            var target = new Waypoint(5000, 5000, MovementPrecision.Medium, BotMode.OnlyMove);

            await DispatchAsync(movement, target);

            Assert.Contains(lines, line => line.Contains("[ReverseDiagonal] Started."));
            Assert.DoesNotContain(lines, line => line.Contains("configured=Default"));

            // Normal movement defaults to keyboard steering, but default unstuck still
            // invokes the direct-camera recovery primitive (not an A/D key-down).
            var steeringModeField = typeof(MovementSystem).GetField(
                "_steeringMode", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(steeringModeField);
            Assert.Equal(MovementSteeringMode.KeyboardTurn, steeringModeField!.GetValue(movement));
            Assert.Contains(lines, line => line.Contains("[Camera] Apply") && line.Contains("(no W)"));
            Assert.DoesNotContain(lines, line => line.Contains("[Steering]") && line.Contains(" down."));
        }

        [Fact]
        public async Task DisabledSpecialRecoveryUsesExistingDefaultPath()
        {
            var lines = new List<string>();
            var movement = CreateMovement(lines.Add, enableSpecialRecoveries: false);
            var target = new Waypoint(
                5000,
                5000,
                MovementPrecision.Medium,
                BotMode.OnlyMove,
                stuckRecoveryType: WaypointStuckRecoveryType.Operation,
                stuckRecoveryOperation: "Enter_COT");

            await DispatchAsync(movement, target);

            Assert.Contains(lines, line => line.Contains("[ReverseDiagonal] Started."));
            Assert.DoesNotContain(lines, line => line.Contains("[WaypointRecovery] Stuck"));
        }

        [Fact]
        public async Task SpecialRecoveryIsNotRepeatedWithoutRealProgress()
        {
            var lines = new List<string>();
            var movement = CreateMovement(lines.Add);
            var target = new Waypoint(
                5000,
                5000,
                MovementPrecision.Medium,
                BotMode.OnlyMove,
                stuckRecoveryType: WaypointStuckRecoveryType.Operation,
                stuckRecoveryOperation: "Enter_COT");

            await DispatchAsync(movement, target);
            await DispatchAsync(movement, target);

            Assert.Contains(lines, line => line.Contains("Special recovery failed"));
            Assert.Contains(lines, line => line.Contains("already attempted at this stuck location"));
        }

        [Fact]
        public async Task CancelledSpecialRecoveryCleansActiveStateAndInputOwnership()
        {
            var lines = new List<string>();
            var memory = CreateStubMemory(lines.Add);
            var loader = new SavedPathLoader(lines.Add);
            var executor = new WaypointRecoveryExecutor(
                memory,
                loader,
                new ItemSellerService(memory, lines.Add),
                new BotProfile(),
                lines.Add,
                () => { });
            var movement = CreateMovement(lines.Add, executor: executor);
            var target = new Waypoint(
                5000,
                5000,
                MovementPrecision.Medium,
                BotMode.OnlyMove,
                stuckRecoveryType: WaypointStuckRecoveryType.Operation,
                stuckRecoveryOperation: "Wait");

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => DispatchAsync(movement, target, cts.Token));

            Assert.False(movement.IsWaypointSpecialRecoveryActive);
            Assert.False(movement.IsAttackKeyHeld);
        }

        [Fact]
        public async Task AttackMobDispatchActivatesTickDrivenRecoveryWithoutW()
        {
            var lines = new List<string>();
            var movement = CreateMovement(lines.Add);
            var target = new Waypoint(
                5000,
                5000,
                MovementPrecision.Medium,
                BotMode.OnlyMove,
                stuckRecoveryType: WaypointStuckRecoveryType.AttackMob,
                stuckRecoveryMobCameraDistance: 16880);

            await DispatchAsync(movement, target);

            Assert.True(movement.IsWaypointSpecialRecoveryActive);
            Assert.Contains(lines, line => line.Contains("[WaypointRecovery] AttackMob started"));
            Assert.DoesNotContain(lines, line => line.Contains("[ReverseDiagonal] Started."));

            movement.CancelWaypointSpecialRecovery();

            Assert.False(movement.IsWaypointSpecialRecoveryActive);
            Assert.False(movement.IsAttackKeyHeld);
        }

        [Fact]
        public async Task AttackMobOwnedSkillThreeIsReleasedByExistingCleanup()
        {
            var lines = new List<string>();
            var movement = CreateMovement(lines.Add);
            var target = new Waypoint(
                5000,
                5000,
                MovementPrecision.Medium,
                BotMode.OnlyMove,
                stuckRecoveryType: WaypointStuckRecoveryType.AttackMob,
                stuckRecoveryMobCameraDistance: 16880);

            await DispatchAsync(movement, target);
            Assert.True(movement.IsWaypointSpecialRecoveryActive);

            // Simulate the exact ownership state right after the recovery logs
            // "[Key] 3 hold (attack skill)" — same flag, no parallel tracking.
            var field = typeof(MovementSystem).GetField(
                "_isSkillThreeHeld", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            field!.SetValue(movement, true);
            Assert.True(movement.IsAttackKeyHeld);

            movement.CancelWaypointSpecialRecovery();

            Assert.False(movement.IsWaypointSpecialRecoveryActive);
            Assert.False(movement.IsAttackKeyHeld);
            Assert.Contains(lines, line => line.Contains("[Key] 3 up"));
        }

        [Fact]
        public async Task WaypointAdvanceResetsGuardSoSpecialBecomesEligibleAgain()
        {
            var lines = new List<string>();
            var memory = CreateStubMemory(lines.Add);
            var path = new List<Waypoint>
            {
                new Waypoint(5000, 5000, MovementPrecision.Medium, BotMode.OnlyMove,
                    stuckRecoveryType: WaypointStuckRecoveryType.Operation,
                    stuckRecoveryOperation: "Enter_COT"),
                new Waypoint(5100, 5100, MovementPrecision.Medium, BotMode.OnlyMove,
                    stuckRecoveryType: WaypointStuckRecoveryType.Operation,
                    stuckRecoveryOperation: "Enter_COT")
            };
            var movement = new MovementSystem(
                memory,
                lines.Add,
                5100,
                5100,
                customPath: path,
                loopPath: true,
                enableWaypointSpecialRecoveries: true)
            {
                InternalRepotEnabled = false
            };

            var firstTarget = path[0];
            var secondTarget = path[1];

            // First stuck: the special attempt is allowed (executor missing → failure
            // fallback) and the one-attempt guard is armed.
            await DispatchAsync(movement, firstTarget);
            Assert.Contains(lines, line => line.Contains("configured=Operation"));
            Assert.Contains(lines, line => line.Contains("Special recovery failed"));

            // Advance before the second failure stops the route at the two-attempt limit.
            // SpecialRecoveryIsNotRepeatedWithoutRealProgress covers the repeated stall.
            var guard = typeof(MovementSystem).GetField("_specialRecoveryAttempted",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.True((bool)guard.GetValue(movement)!);
            int configuredLogsAfterFirstEpisode = lines.Count(
                line => line.Contains("configured=Operation"));
            Assert.Equal(1, configuredLogsAfterFirstEpisode);

            // The waypoint is actually advanced/dequeued (player stands on it) —
            // AdvanceReachedWaypoints resets the special-attempt guard and the queue
            // keeps the next real waypoint of the loop path.
            var advance = typeof(MovementSystem).GetMethod(
                "AdvanceReachedWaypoints",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(advance);
            var advancedObj = advance!.Invoke(movement, new object[] { 5000f, 5000f, CancellationToken.None });
            Assert.NotNull(advancedObj);
            Assert.True(await (Task<bool>)advancedObj!);
            Assert.False((bool)guard.GetValue(movement)!);

            // After the waypoint change the special recovery must be eligible again.
            await DispatchAsync(movement, secondTarget);
            Assert.Contains(lines, line => line.Contains("configured=Operation"));
            Assert.True(lines.Count(line => line.Contains("configured=Operation")) > configuredLogsAfterFirstEpisode);
        }

        [Fact]
        public async Task WorkflowRepotRequestAbortsRouteWithExplicitReason()
        {
            var lines = new List<string>();
            var movement = CreateMovement(lines.Add);
            Assert.False(movement.InternalRepotEnabled);
            var target = new Waypoint(
                5000,
                5000,
                MovementPrecision.Medium,
                BotMode.OnlyMove,
                stuckRecoveryType: WaypointStuckRecoveryType.Repot);

            await DispatchAsync(movement, target);

            Assert.True(movement.IsWaypointRepotRequested);
            Assert.False(movement.IsWaypointSpecialRecoveryActive);
            Assert.DoesNotContain(lines, line => line.Contains("[ReverseDiagonal] Started."));
            Assert.Contains(lines, line => line.Contains("[WaypointRecovery] Repot requested by waypoint"));
        }

        [Fact]
        public async Task EmptyMethodStepWarnsLoudlyInsteadOfSilentlySkipping()
        {
            var lines = new List<string>();
            var memory = CreateStubMemory(lines.Add);
            var path = new List<Waypoint>
            {
                new Waypoint(0, 0, MovementPrecision.Medium, BotMode.OnlyMove,
                    onArrivalOperation: "",
                    isOperationStep: true),
                new Waypoint(5000, 5000, MovementPrecision.Medium, BotMode.OnlyMove)
            };
            var movement = new MovementSystem(
                memory,
                lines.Add,
                5000,
                5000,
                customPath: path,
                loopPath: false,
                enableWaypointSpecialRecoveries: true)
            {
                InternalRepotEnabled = false
            };

            var advance = typeof(MovementSystem).GetMethod(
                "AdvanceReachedWaypoints",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(advance);
            var advancedObj = advance!.Invoke(movement, new object[] { 100f, 100f, CancellationToken.None });
            Assert.NotNull(advancedObj);
            Assert.True(await (Task<bool>)advancedObj!);
            Assert.Contains(lines, line => line.Contains("WARNING") && line.Contains("NO method assigned"));
        }
    }
}
