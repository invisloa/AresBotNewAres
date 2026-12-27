using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Services;
using static DriverScanTester.Services.LootSystem;
using Xunit;

namespace DriverScanTester.Tests
{
    // These tests measure real input deadlines and need an uncontended test worker.
    [CollectionDefinition("Movement timing", DisableParallelization = true)]
    public sealed class MovementTimingCollection { }

    /// <summary>
    /// Regression coverage for the combat-owned physical recovery authorization.
    ///
    /// Bug this guards: in MoveAndAttackAndLoot a post-kill mandatory loot request stays
    /// Deferred while combat holds a selected mob. That request keeps the navigation
    /// barrier active, which used to suppress BOTH <c>ApplyCameraBearing</c> and
    /// <c>StartMoving</c>. <c>RepositionAndRetryAttack</c> nevertheless waited the full
    /// 2500 ms and then TABbed into the same phantom target, so the character never
    /// physically moved (observed: StartMoving suppressed at 01:29:08.635, attack
    /// retried at 01:29:11.144, position unchanged). ReverseDiagonalRecovery (combat
    /// unstuck) failed the same way because its forward input is the StartMoving
    /// delegate.
    ///
    /// Correct behaviour: only a combat-owned recovery may drive camera + W, only for
    /// the exact Deferred PostKill request generation and only while a valid mob is
    /// selected. Ordinary waypoint navigation stays blocked, the obligation keeps its
    /// request id and stays Deferred, and a reposition only counts when real
    /// displacement was observed.
    ///
    /// Test strategy: movement key/TAB events and the game-foreground check are
    /// overridden in a test subclass, so no real key-down is injected into user32 (the
    /// established convention of this project's tests). Player position and the selected
    /// target come from a stubbed memory reader.
    /// </summary>
    [Collection("Movement timing")]
    public sealed class CombatRecoveryAuthorizationTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        private static Task StartCombatUnstuck(MovementSystem movement, float x, float y) =>
            (Task)InvokePrivate(movement, "StartCombatUnstuckAsync", x, y, CancellationToken.None)!;

        // ── Stub memory ─────────────────────────────────────────────────────────

        private sealed class CombatMemoryStub
        {
            private const ulong PlayerPtrOffset = BotConstants.MemoryOffsets.PlayerPtr;
            private const ulong PlayerBase = 0x100000;
            private const ulong CameraBase = 0x200000;

            public int TargetId = 5000;   // valid mob (< MaxMobTargetId)
            public bool TargetReadAvailable = true;
            public int MapId;
            public short? Hp;
            public short? MaxHp;
            public byte Action = 39;      // attacking (non-idle)
            public Func<(short X, short Y)> Position = () => ((short)100, (short)100);
            public Func<short>? ReadX;
            public bool CameraAvailable;
            public int CameraAngleBits;

            public GameMemoryService Create(Action<string> log)
            {
                GameMemoryService.ReadMemoryDelegate read =
                    (uint pid, ulong address, byte[] buffer, out uint bytesRead) =>
                    {
                        bytesRead = 0;

                        if (address == PlayerPtrOffset)
                            return Fill(buffer, BitConverter.GetBytes(PlayerBase), out bytesRead);

                        if (CameraAvailable && address == BotConstants.MemoryOffsets.CameraPtr)
                            return Fill(buffer, BitConverter.GetBytes(CameraBase), out bytesRead);

                        if (CameraAvailable && address == CameraBase + BotConstants.MemoryOffsets.CameraAngle)
                            return Fill(buffer, BitConverter.GetBytes(CameraAngleBits), out bytesRead);

                        if (address == PlayerBase + BotConstants.MemoryOffsets.TargetSelected)
                            return TargetReadAvailable && Fill(buffer, BitConverter.GetBytes(TargetId), out bytesRead);

                        if (address == PlayerBase + BotConstants.MemoryOffsets.CurrentMap)
                            return Fill(buffer, BitConverter.GetBytes(MapId), out bytesRead);

                        if (address == PlayerBase + BotConstants.MemoryOffsets.Hp && Hp is short hp)
                            return Fill(buffer, BitConverter.GetBytes(hp), out bytesRead);

                        if (address == PlayerBase + BotConstants.MemoryOffsets.MaxHp && MaxHp is short maxHp)
                            return Fill(buffer, BitConverter.GetBytes(maxHp), out bytesRead);

                        if (address == PlayerBase + BotConstants.MemoryOffsets.CurrentAction)
                        {
                            buffer[0] = Action;
                            bytesRead = 1;
                            return true;
                        }

                        if (address == PlayerBase + BotConstants.MemoryOffsets.Animation1)
                            return Fill(buffer, BitConverter.GetBytes((short)0), out bytesRead);

                        if (address == PlayerBase + BotConstants.MemoryOffsets.X)
                        {
                            short x = ReadX?.Invoke() ?? Position().X;
                            return Fill(buffer, BitConverter.GetBytes(x), out bytesRead);
                        }

                        if (address == PlayerBase + BotConstants.MemoryOffsets.Y)
                        {
                            (_, short y) = Position();
                            return Fill(buffer, BitConverter.GetBytes(y), out bytesRead);
                        }

                        return false;
                    };

                GameMemoryService.WriteMemoryDelegate write =
                    (uint pid, ulong address, byte[] buffer, out uint bytesWritten) =>
                    {
                        bytesWritten = 0;
                        if (!CameraAvailable || address != CameraBase + BotConstants.MemoryOffsets.CameraAngle)
                            return false;
                        CameraAngleBits = BitConverter.ToInt32(buffer);
                        bytesWritten = sizeof(int);
                        return true;
                    };

                return new GameMemoryService(0, read, write, 0, 8, log);
            }

            private static bool Fill(byte[] buffer, byte[] data, out uint bytesRead)
            {
                Buffer.BlockCopy(data, 0, buffer, 0, data.Length);
                bytesRead = (uint)data.Length;
                return true;
            }
        }

        // ── Test movement system (records input instead of injecting it) ────────

        private sealed class TestMovementSystem : MovementSystem
        {
            public TestMovementSystem(
                GameMemoryService memory,
                Action<string> log,
                IEnumerable<Waypoint> path,
                Func<int>? targetId = null)
                : base(memory, log, 1000, 1000, customPath: path, loopPath: false,
                    targetSafety: CombatSafetyFixtures.WithPresence(
                        targetId ?? (() => 5000), new StubCombatPlayerPresenceScanner()))
            {
            }

            /// <summary>Simulated game focus state for the recovery focus guard.</summary>
            public bool Foreground { get; set; } = true;

            public int ForwardKeyDowns { get; private set; }
            public int ForwardKeyUps { get; private set; }
            public int TargetCyclePresses { get; private set; }
            public Action? OnTargetCycle { get; set; }
            public Action? OnForwardKeyDown { get; set; }

            protected override bool IsGameClientForegroundForRecovery() => Foreground;
            protected override void SendSyntheticBackwardKeyEvent(bool keyUp) { }
            protected override void SendTurnKeyEvent(bool leftA, bool keyUp) { }
            protected override void SaveStuckScreenshot() { }

            protected override void SendSyntheticForwardKeyEvent(bool keyUp)
            {
                if (keyUp)
                    ForwardKeyUps++;
                else
                {
                    ForwardKeyDowns++;
                    OnForwardKeyDown?.Invoke();
                }
            }

            protected override void SendTargetCycleKey()
            {
                TargetCyclePresses++;
                OnTargetCycle?.Invoke();
            }
        }

        // ── Scenario fixture ───────────────────────────────────────────────────

        private sealed class Scenario : IDisposable
        {
            public CombatMemoryStub Stub { get; }
            public List<string> Log { get; } = new();
            public LootSystem Loot { get; }
            public TestMovementSystem Movement { get; }
            public long RequestId { get; private set; }

            public Scenario(BotMode mode = BotMode.MoveAndAttackAndLoot, params Waypoint[] path)
            {
                Stub = new CombatMemoryStub();
                GameMemoryService memory = Stub.Create(Log.Add);
                Loot = new LootSystem(memory, Log.Add);
                Waypoint[] waypoints = path.Length > 0
                    ? path
                    : new[] { new Waypoint(1000, 1000, MovementPrecision.Medium, mode) };
                Movement = new TestMovementSystem(memory, Log.Add, waypoints, () => Stub.TargetId)
                {
                    LootSystemRef = Loot,
                    InternalRepotEnabled = false
                };
            }

            /// <summary>Arms a real post-kill obligation through the production entry point.</summary>
            public void ArmPostKill()
            {
                InvokePrivate(Movement, "ArmMandatoryLootBarrier", LootBarrierReason.PostKill);
                RequestId = Movement.LootBarrier.RequestId;
            }

            public void ArmTravelVerification()
            {
                RequestId = Loot.BeginMandatoryLootRequest(LootBarrierReason.TravelCandidateVerification);
                RefreshBarrier();
            }

            /// <summary>Defers the armed obligation because combat holds a selected mob.</summary>
            public void DeferForCombat()
            {
                InvokePrivate(Loot, "ServiceMandatoryLootRequest", true);
                InvokePrivate(Movement, "RefreshLootBarrier");
            }

            public void RefreshBarrier() => InvokePrivate(Movement, "RefreshLootBarrier");

            public LootRequestStatus Status()
            {
                Assert.True(Loot.TryGetMandatoryLootRequestStatus(RequestId, out LootRequestStatus status));
                return status;
            }

            public bool ForwardKeyDownObserved => Movement.ForwardKeyDowns > 0;

            public void Dispose() => Loot.Dispose();
        }

        private static Waypoint MediumWaypoint(float x, float y, BotMode mode = BotMode.MoveAndAttack)
            => new(x, y, MovementPrecision.Medium, mode);

        /// <summary>
        /// Deterministic position source for the waypoint-aware reposition tests. The stub reads
        /// X and Y separately, so one scripted sample is served per two reads.
        /// </summary>
        private sealed class PositionTrajectory
        {
            private readonly (short X, short Y)[] _samples;
            private readonly List<(short X, short Y)> _observed = new();
            private int _reads;

            public PositionTrajectory(params (short X, short Y)[] samples) => _samples = samples;

            public IReadOnlyList<(short X, short Y)> Observed => _observed;

            public (short X, short Y) Next()
            {
                int index = Math.Min(_reads / 2, _samples.Length - 1);
                if (_reads % 2 == 0)
                    _observed.Add(_samples[index]);
                _reads++;
                return _samples[index];
            }
        }

        private static float DistanceTo(float x, float y, float targetX, float targetY)
            => (float)Math.Sqrt((x - targetX) * (x - targetX) + (y - targetY) * (y - targetY));

        private static object? InvokePrivate(object target, string method, params object?[] args)
        {
            Type type = target is MovementSystem ? typeof(MovementSystem) : target.GetType();
            MethodInfo info = type.GetMethod(method, PrivateInstance)
                ?? throw new InvalidOperationException($"Method {method} not found on {type.Name}.");
            return info.Invoke(target, args);
        }

        private static Task StartReposition(MovementSystem movement, float x, float y, CancellationToken token)
        {
            var task = (Task?)InvokePrivate(movement, "RepositionAndRetryAttack", x, y, token);
            Assert.NotNull(task);
            return task!;
        }

        private static bool InvokeTryStartMoving(MovementSystem movement)
            => (bool)InvokePrivate(movement, "TryStartMoving")!;

        private static bool InvokeTryBeginCombatRecovery(MovementSystem movement, string reason)
            => (bool)InvokePrivate(movement, "TryBeginCombatRecoveryMovement", reason)!;

        private static bool BarrierHoldsInput(MovementSystem movement)
        {
            FieldInfo field = typeof(MovementSystem).GetField("_lootNavigationBarrierHoldsInput", PrivateInstance)
                ?? throw new InvalidOperationException("barrier input field not found");
            return (bool)field.GetValue(movement)!;
        }

        private static bool IsMovingForward(MovementSystem movement)
        {
            FieldInfo field = typeof(MovementSystem).GetField("_isMovingForward", PrivateInstance)
                ?? throw new InvalidOperationException("_isMovingForward not found");
            return (bool)field.GetValue(movement)!;
        }

        private static bool IsUnstuckRoutineActive(MovementSystem movement)
        {
            FieldInfo field = typeof(MovementSystem).GetField("_isUnstuckRoutineActive", PrivateInstance)
                ?? throw new InvalidOperationException("_isUnstuckRoutineActive not found");
            return (bool)field.GetValue(movement)!;
        }

        private static bool IsReverseDiagonalActive(MovementSystem movement)
        {
            FieldInfo field = typeof(MovementSystem).GetField("_reverseDiagonalRecovery", PrivateInstance)
                ?? throw new InvalidOperationException("_reverseDiagonalRecovery not found");
            object recovery = field.GetValue(movement)!;
            PropertyInfo property = recovery.GetType().GetProperty("IsActive")
                ?? throw new InvalidOperationException("IsActive not found");
            return (bool)property.GetValue(recovery)!;
        }

        private static int RepositionRetryCount(MovementSystem movement)
        {
            FieldInfo field = typeof(MovementSystem).GetField("_repositionRetryCount", PrivateInstance)
                ?? throw new InvalidOperationException("_repositionRetryCount not found");
            return (int)field.GetValue(movement)!;
        }

        private static (float X, float Y)? LastRepositionPos(MovementSystem movement)
        {
            FieldInfo field = typeof(MovementSystem).GetField("_lastRepositionPos", PrivateInstance)
                ?? throw new InvalidOperationException("_lastRepositionPos not found");
            return ((float X, float Y)?)field.GetValue(movement);
        }

        private static bool IsCombatRecoverySuspended(MovementSystem movement)
        {
            FieldInfo field = typeof(MovementSystem).GetField("_combatRecoverySuspendedByLootHold", PrivateInstance)
                ?? throw new InvalidOperationException("_combatRecoverySuspendedByLootHold not found");
            return (bool)field.GetValue(movement)!;
        }

        /// <summary>
        /// Reads the combat handler's attack-episode flag. CombatHandler.ResetState sets it to
        /// false, so it proves whether a failed/aborted reposition reset the combat baseline.
        /// </summary>
        private static bool GetWasAttacking(MovementSystem movement)
        {
            FieldInfo handlerField = typeof(MovementSystem).GetField("_combatHandler", PrivateInstance)
                ?? throw new InvalidOperationException("_combatHandler not found");
            object handler = handlerField.GetValue(movement)!;
            FieldInfo field = typeof(CombatHandler).GetField("_wasAttacking", PrivateInstance)
                ?? throw new InvalidOperationException("_wasAttacking not found");
            return (bool)field.GetValue(handler)!;
        }

        private static void SetWasAttacking(MovementSystem movement, bool value)
        {
            FieldInfo handlerField = typeof(MovementSystem).GetField("_combatHandler", PrivateInstance)
                ?? throw new InvalidOperationException("_combatHandler not found");
            object handler = handlerField.GetValue(movement)!;
            FieldInfo field = typeof(CombatHandler).GetField("_wasAttacking", PrivateInstance)
                ?? throw new InvalidOperationException("_wasAttacking not found");
            field.SetValue(handler, value);
        }

        private static LootScanPassOutcome ValidEmptyOutcome()
            => new(LootScanPassResult.NoItem, LootScanPassResult.NoItem,
                LootScanPassResult.NoItem, CameraVerified: true, "test empty pass");

        [Fact]
        public async Task ExpReturnLosingAnUnverifiedTargetDoesNotCreatePostKillLoot()
        {
            using var scenario = new Scenario(BotMode.MoveAndAttackAndLoot,
                MediumWaypoint(110, 110, BotMode.MoveAndAttackAndLoot));
            var movement = scenario.Movement;
            PrepareExpReturn(scenario);
            SetWasAttacking(movement, true);

            await movement.Update(CancellationToken.None);

            Assert.False(movement.LootBarrier.IsActive);
            Assert.False(movement.IsWaypointRepotRequested);
            Assert.Contains(scenario.Log, line => line.Contains("No verified attack on target"));
            Assert.False(GetWasAttacking(movement));
        }

        [Fact]
        public async Task ExpReturnWithoutAWorkingAttackHandsOffToRepotAfterTheAnchorSearch()
        {
            using var scenario = new Scenario();
            var movement = scenario.Movement;
            PrepareExpReturn(scenario);
            typeof(MovementSystem).GetField("_expContextArrivedAt", PrivateInstance)!
                .SetValue(movement, TimeSpan.FromMilliseconds(Environment.TickCount64) - TimeSpan.FromSeconds(7));

            await movement.Update(CancellationToken.None);

            Assert.True(movement.IsWaypointRepotRequested);
            Assert.False(IsMovingForward(movement));
            Assert.Contains(scenario.Log, line => line.Contains("no working attack near the last combat position"));
        }

        [Theory]
        [InlineData(BotMode.MoveAndAttack, true, true)]
        [InlineData(BotMode.MoveAndAttack, false, true)]
        [InlineData(BotMode.MoveAndAttackAndLoot, true, false)]
        [InlineData(BotMode.OnlyMove, true, false)]
        public void EmptyExpSearchRequestsRepotAt75SecondsOnlyInMoveAndAttack(
            BotMode mode, bool hasCombatAnchor, bool shouldRepot)
        {
            using var scenario = new Scenario(mode, MediumWaypoint(900, 200, mode));
            PrepareExpReturn(scenario);
            var movement = scenario.Movement;
            var movementType = typeof(MovementSystem);
            var trail = movementType.GetField("_expContextReturnTrail", PrivateInstance)!;
            trail.SetValue(movement, null);
            movementType.GetField("_isMovingForward", PrivateInstance)!.SetValue(movement, true);
            var tracker = (ExpCombatContextTracker)movementType.GetField("_expCombatContext", PrivateInstance)!
                .GetValue(movement)!;
            var anchor = scenario.Stub.Create(scenario.Log.Add).GetPlayerStateSnapshot();
            if (hasCombatAnchor)
                tracker.ConfirmCombat(anchor, TimeSpan.Zero);

            for (int second = 0; second <= 75; second++)
            {
                short x = (short)(anchor.X + second * 8);
                scenario.Stub.Position = () => (x, anchor.Y);
                TimeSpan now = TimeSpan.FromSeconds(second);
                InvokePrivate(movement, "ReadMovementPosition");
                Assert.False((bool)InvokePrivate(movement, "UpdateExpContextReturn", now)!);
                bool handled = (bool)InvokePrivate(movement, "ObserveExpContextSearch", true, -1)!;
                bool repotNow = shouldRepot && second == 75;
                Assert.Equal(repotNow, handled);
                Assert.Equal(repotNow, movement.IsWaypointRepotRequested);
                Assert.Null(trail.GetValue(movement));
                tracker.RecordTabAttempt(now);
            }

            Assert.Equal(!shouldRepot, IsMovingForward(movement));
            Assert.Equal(shouldRepot, scenario.Log.Any(line =>
                line.Contains("[ExpContext] Requesting Repot: No target after 75s")));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void DamageJustAfterAKillKeepsExpMovingUnlessHpIsCritical(bool critical)
        {
            using var scenario = new Scenario(BotMode.MoveAndAttack, MediumWaypoint(900, 200));
            PrepareExpReturn(scenario);
            var movement = scenario.Movement;
            var movementType = typeof(MovementSystem);
            var trail = movementType.GetField("_expContextReturnTrail", PrivateInstance)!;
            trail.SetValue(movement, null);
            movementType.GetField("_isMovingForward", PrivateInstance)!.SetValue(movement, true);
            var tracker = (ExpCombatContextTracker)movementType.GetField("_expCombatContext", PrivateInstance)!
                .GetValue(movement)!;
            tracker.ConfirmCombat(scenario.Stub.Create(scenario.Log.Add).GetPlayerStateSnapshot(), TimeSpan.Zero);
            scenario.Stub.MaxHp = 2176;

            for (int second = 0; second <= (critical ? 4 : 26); second++)
            {
                short x = (short)(100 + second * 5);
                scenario.Stub.Position = () => (x, 100);
                scenario.Stub.Hp = second switch
                {
                    4 when critical => 500,
                    24 or 25 => 1346,
                    26 => 1240,
                    _ => 1453
                };
                var now = TimeSpan.FromSeconds(second);
                InvokePrivate(movement, "ReadMovementPosition");
                InvokePrivate(movement, "UpdateExpContextReturn", now);
                if (second == 0)
                    InvokePrivate(movement, "BeginExpContextPostKillGrace");
                bool handled = (bool)InvokePrivate(movement, "ObserveExpContextSearch", true, -1)!;
                Assert.Equal(critical ? second == 4 : second == 26, handled);
                tracker.RecordTabAttempt(now);
            }

            Assert.Equal(critical, movement.IsWaypointRepotRequested);
            Assert.Equal(critical, trail.GetValue(movement) is null);
        }

        [Fact]
        public void ExpPositionRemainsReadableWhenMapIsZero()
        {
            using var scenario = new Scenario();
            scenario.Movement.ExpHuntLoopMode = true;
            scenario.Stub.MapId = 0;

            var sample = ((float X, float Y, bool Success))InvokePrivate(scenario.Movement, "ReadMovementPosition")!;

            Assert.Equal((100f, 100f, true), sample);
        }

        [Fact]
        public void ExpHpReadCannotUseAReplacementPlayerObject()
        {
            var memory = new CombatMemoryStub { Hp = 341 }.Create(_ => { });
            ulong playerBase = memory.GetPlayerStateSnapshot().PlayerBase;

            Assert.Equal((short?)341, memory.ReadHpForPlayer(playerBase));
            Assert.Null(memory.ReadHpForPlayer(playerBase + 100));
        }

        private static void PrepareExpReturn(Scenario scenario)
        {
            scenario.Stub.MapId = 45;
            scenario.Stub.TargetId = -1;
            var movement = scenario.Movement;
            movement.ExpHuntLoopMode = true;
            movement.AllowSpeedPotionBuff = false;
            typeof(MovementSystem).GetField("_currentMapId", PrivateInstance)!.SetValue(movement, 45);
            InvokePrivate(movement, "ReadMovementPosition");
            var trail = new Queue<PlayerStateSnapshot>();
            trail.Enqueue(scenario.Stub.Create(scenario.Log.Add).GetPlayerStateSnapshot());
            typeof(MovementSystem).GetField("_expContextReturnTrail", PrivateInstance)!.SetValue(movement, trail);
            typeof(MovementSystem).GetField("_expContextReturnStarted", PrivateInstance)!
                .SetValue(movement, TimeSpan.FromMilliseconds(Environment.TickCount64));
        }

        private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition() && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            Assert.True(condition(), "condition was not reached in time");
        }

        // ── 1. Authorized recovery: camera + real W under the Deferred hold ─────

        [Fact]
        public async Task DeferredPostKillWithSelectedMobAuthorizesCameraAndForwardMovement()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();

            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
            Assert.True(BarrierHoldsInput(scenario.Movement));
            Assert.True(scenario.Movement.IsLootNavigationBlocked);

            // Real displacement while W is held: the stub walks the player away.
            short step = 0;
            scenario.Stub.Position = () => ((short)(100 + (step += 2)), (short)100);

            await StartReposition(scenario.Movement, 100, 100, CancellationToken.None);

            Assert.True(scenario.Movement.ForwardKeyDowns > 0,
                "Authorized combat recovery must press W despite the loot navigation hold.");
            Assert.Contains(scenario.Log, l => l.Contains("[Camera] Apply brg=", StringComparison.Ordinal));
            Assert.Contains(scenario.Log, l => l.Contains("[CombatRecovery] Authorized physical recovery movement", StringComparison.Ordinal));
            Assert.Contains(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));
            Assert.Equal(1, scenario.Movement.TargetCyclePresses);
            Assert.False(IsMovingForward(scenario.Movement));

            // The obligation keeps its id and stays Deferred — never completed by movement.
            LootRequestStatus status = scenario.Status();
            Assert.Equal(LootRequestState.Deferred, status.State);
            Assert.Equal(scenario.RequestId, status.RequestId);
            Assert.False(status.CameraVerified);
            Assert.True(BarrierHoldsInput(scenario.Movement));
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
            Assert.False(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));
        }

        // ── 2. No displacement → no retry, no fake success ──────────────────────

        [Fact]
        public async Task PositionWithoutDisplacementNeverCountsAsAReposition()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();

            // Static position: W is accepted but the character never actually moves.
            scenario.Stub.Position = () => ((short)102, (short)61);

            await StartReposition(scenario.Movement, 102, 61, CancellationToken.None);

            Assert.True(scenario.Movement.ForwardKeyDowns > 0);
            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.Contains(scenario.Log, l => l.Contains("Reposition failed — moved only", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Retrying attack", StringComparison.Ordinal));
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
        }

        // ── 3. Denied input → no 2500 ms wait, no TAB ──────────────────────────

        [Fact]
        public async Task DeniedRecoveryInputDoesNotWaitOrRetarget()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();

            // No valid mob selected: combat recovery is not authorized.
            scenario.Stub.TargetId = 0;

            var stopwatch = Stopwatch.StartNew();
            await StartReposition(scenario.Movement, 100, 100, CancellationToken.None);
            stopwatch.Stop();

            Assert.True(stopwatch.ElapsedMilliseconds < 1000,
                $"Denied recovery must not wait the 2500 ms reposition budget (took {stopwatch.ElapsedMilliseconds} ms).");
            Assert.Equal(0, scenario.Movement.ForwardKeyDowns);
            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.Contains(scenario.Log, l => l.Contains("Reposition denied", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Retrying attack", StringComparison.Ordinal));
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
            Assert.True(BarrierHoldsInput(scenario.Movement));
        }

        // ── 4. Pending / Running obligations never authorize movement ──────────

        [Fact]
        public void PendingOrRunningMandatoryLootBlocksForcedMovement()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();

            // Pending
            Assert.Equal(LootRequestState.Pending, scenario.Status().State);
            Assert.False(InvokeTryBeginCombatRecovery(scenario.Movement, "pending test"));
            Assert.False(InvokeTryStartMoving(scenario.Movement));
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.Equal(0, scenario.Movement.ForwardKeyDowns);

            // Running
            scenario.Loot.NotifyNavigationHeld(scenario.RequestId);
            InvokePrivate(scenario.Loot, "ServiceMandatoryLootRequest", false);
            Assert.Equal(LootRequestState.Running, scenario.Status().State);

            scenario.RefreshBarrier();
            Assert.False(InvokeTryBeginCombatRecovery(scenario.Movement, "running test"));
            Assert.False(InvokeTryStartMoving(scenario.Movement));
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.Equal(0, scenario.Movement.ForwardKeyDowns);
            Assert.False(scenario.Loot.TryBeginCombatRecoveryMovement(scenario.RequestId));
        }

        // ── 5. Deferred obligation resumes and completes after combat ──────────

        [Fact]
        public void StationaryLootCannotStartWhileCombatRecoveryHoldsTheCharacter()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();

            // Authorize through the production grant path (selected mob + Deferred PostKill).
            Assert.True(InvokeTryBeginCombatRecovery(scenario.Movement, "handoff test"));
            Assert.True(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));

            // Race window: the target disappears while the recovery still holds W.
            scenario.Stub.TargetId = 0;
            InvokePrivate(scenario.Loot, "ServiceMandatoryLootRequest", false);

            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
            Assert.Equal(scenario.RequestId, scenario.Status().RequestId);
            Assert.False(scenario.Loot.IsLootCycleActive);
            Assert.False(scenario.Loot.IsScanActive);

            // Releasing the handoff lets the same deferred obligation resume normally.
            InvokePrivate(scenario.Movement, "EndCombatRecoveryMovement", "test release");
            Assert.False(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));

            InvokePrivate(scenario.Loot, "ServiceMandatoryLootRequest", false);
            Assert.Equal(LootRequestState.Running, scenario.Status().State);
            Assert.Equal(scenario.RequestId, scenario.Status().RequestId);
        }

        [Fact]
        public async Task DeferredObligationStaysDeferredDuringRecoveryThenCompletesAfterCombat()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();

            short step = 0;
            scenario.Stub.Position = () => ((short)(100 + (step += 3)), (short)100);
            await StartReposition(scenario.Movement, 100, 100, CancellationToken.None);

            // Still the same deferred generation, camera never verified by movement.
            LootRequestStatus afterRecovery = scenario.Status();
            Assert.Equal(LootRequestState.Deferred, afterRecovery.State);
            Assert.Equal(scenario.RequestId, afterRecovery.RequestId);
            Assert.False(afterRecovery.CameraVerified);

            // Combat ends: the loot system may now run its stationary verified cycle.
            scenario.Stub.TargetId = 0;
            scenario.RefreshBarrier();
            InvokePrivate(scenario.Loot, "ServiceMandatoryLootRequest", false);

            Assert.Equal(LootRequestState.Running, scenario.Status().State);
            Assert.Equal(scenario.RequestId, scenario.Status().RequestId);

            InvokePrivate(scenario.Loot, "CompleteMandatoryLootRequest", scenario.RequestId, ValidEmptyOutcome());
            LootRequestStatus completed = scenario.Status();
            Assert.Equal(LootRequestState.Completed, completed.State);
            Assert.Equal(scenario.RequestId, completed.RequestId);
            Assert.True(completed.CameraVerified);

            scenario.RefreshBarrier();
            Assert.False(scenario.Movement.IsLootNavigationBlocked);
            Assert.False(BarrierHoldsInput(scenario.Movement));
        }

        // ── 6. Abort on target loss / focus loss / phase transition / cancel ──

        [Fact]
        public async Task RecoveryAbortsImmediatelyWhenTheTargetDisappears()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();
            scenario.Stub.Position = () => ((short)100, (short)100);

            var stopwatch = Stopwatch.StartNew();
            Task reposition = StartReposition(scenario.Movement, 100, 100, CancellationToken.None);
            await Task.Delay(150);
            scenario.Stub.TargetId = 0;
            await reposition;
            stopwatch.Stop();

            Assert.True(stopwatch.ElapsedMilliseconds < 2400,
                $"Target loss must abort the reposition before the 2500 ms budget (took {stopwatch.ElapsedMilliseconds} ms).");
            Assert.Contains(scenario.Log, l => l.Contains("Reposition aborted", StringComparison.Ordinal));
            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
        }

        [Fact]
        public async Task RecoveryAbortsImmediatelyWhenFocusIsLost()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();
            scenario.Stub.Position = () => ((short)100, (short)100);

            var stopwatch = Stopwatch.StartNew();
            Task reposition = StartReposition(scenario.Movement, 100, 100, CancellationToken.None);
            await Task.Delay(150);
            scenario.Movement.Foreground = false;
            await reposition;
            stopwatch.Stop();

            Assert.True(stopwatch.ElapsedMilliseconds < 2400);
            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
            Assert.False(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
        }

        [Fact]
        public async Task RecoveryAbortsWhenTheMandatoryRequestLeavesDeferred()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();
            scenario.Stub.Position = () => ((short)100, (short)100);

            Task reposition = StartReposition(scenario.Movement, 100, 100, CancellationToken.None);
            await WaitUntilAsync(() => scenario.Movement.ForwardKeyDowns > 0, 1000);

            scenario.Loot.CancelMandatoryLootRequest(scenario.RequestId, "stop");
            await reposition;

            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
            Assert.False(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));
            Assert.Equal(LootRequestState.Cancelled, scenario.Status().State);
        }

        [Fact]
        public async Task RecoveryCancellationReleasesForwardInput()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();
            scenario.Stub.Position = () => ((short)100, (short)100);

            using var cancellation = new CancellationTokenSource();
            Task reposition = StartReposition(scenario.Movement, 100, 100, cancellation.Token);
            await WaitUntilAsync(() => scenario.Movement.ForwardKeyDowns > 0, 1000);

            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reposition);

            Assert.False(IsMovingForward(scenario.Movement));
            Assert.True(scenario.Movement.ForwardKeyUps > 0);
            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
        }

        // ── 7. Combat unstuck / ReverseDiagonal under the Deferred barrier ─────

        [Fact]
        public async Task TravelVerificationDeferredByTarget831LetsCombatRecoverAtReachedWaypoint()
        {
            using var scenario = new Scenario(
                BotMode.MoveAndAttackAndLoot, MediumWaypoint(85, 73, BotMode.MoveAndAttackAndLoot));
            scenario.ArmTravelVerification();
            InvokePrivate(scenario.Loot, "ServiceMandatoryLootRequest", false);
            scenario.RefreshBarrier();
            Assert.Equal(LootRequestState.Running, scenario.Status().State);
            Assert.False(InvokeTryBeginCombatRecovery(scenario.Movement, "combat unstuck"));

            scenario.Stub.TargetId = 831;
            scenario.DeferForCombat();
            Assert.False(InvokeTryStartMoving(scenario.Movement));

            // The stall occurred 4.47 units from a waypoint with a five-unit reach threshold.
            await StartReposition(scenario.Movement, 89, 71, CancellationToken.None);
            Assert.True(IsUnstuckRoutineActive(scenario.Movement));
            Assert.True(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));

            await Task.Delay(220);
            InvokePrivate(scenario.Movement, "TickCombatRecoveryUnderLootHold", 89f, 71f);
            Assert.True(scenario.Movement.ForwardKeyDowns > 0);

            await Task.Delay(220);
            InvokePrivate(scenario.Movement, "TickCombatRecoveryUnderLootHold", 85f, 71f);
            await Task.Delay(320);
            InvokePrivate(scenario.Movement, "TickCombatRecoveryUnderLootHold", 85f, 71f);

            Assert.False(IsUnstuckRoutineActive(scenario.Movement));
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.False(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));
            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.True(BarrierHoldsInput(scenario.Movement));
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);

            scenario.Stub.TargetId = 0;
            InvokePrivate(scenario.Loot, "ServiceMandatoryLootRequest", false);
            Assert.Equal(LootRequestState.Running, scenario.Status().State);
        }

        [Fact]
        public async Task CombatUnstuckReverseDiagonalRecoversUnderDeferredBarrier()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();
            Assert.True(BarrierHoldsInput(scenario.Movement));

            await StartCombatUnstuck(scenario.Movement, 100f, 100f);

            Assert.True(scenario.Movement.IsCombatRecoveryMovementAuthorized,
                "Combat unstuck must be authorized while a mob is selected and the post-kill request is Deferred.");
            Assert.True(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));
            Assert.True(IsUnstuckRoutineActive(scenario.Movement));

            // Drive the production hold path: camera settle (200 ms) → W → displacement.
            await Task.Delay(220);
            InvokePrivate(scenario.Movement, "TickCombatRecoveryUnderLootHold", 100f, 100f);
            Assert.True(scenario.Movement.ForwardKeyDowns > 0,
                "ReverseDiagonal must be able to press W under the Deferred barrier.");

            await Task.Delay(220);
            InvokePrivate(scenario.Movement, "TickCombatRecoveryUnderLootHold", 100f, 104f);

            await Task.Delay(320);
            InvokePrivate(scenario.Movement, "TickCombatRecoveryUnderLootHold", 100f, 104f);

            Assert.Contains(scenario.Log, l => l.Contains("[ReverseDiagonal] recovered under the mandatory loot hold", StringComparison.Ordinal));
            Assert.False(IsUnstuckRoutineActive(scenario.Movement));
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
            Assert.False(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.True(BarrierHoldsInput(scenario.Movement));
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
        }

        [Fact]
        public async Task CombatUnstuckAbortsWhenTheTargetIsLostDuringRecovery()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();

            await StartCombatUnstuck(scenario.Movement, 100f, 100f);
            Assert.True(scenario.Movement.IsCombatRecoveryMovementAuthorized);

            await Task.Delay(220);
            InvokePrivate(scenario.Movement, "TickCombatRecoveryUnderLootHold", 100f, 100f);

            scenario.Stub.TargetId = 0;
            InvokePrivate(scenario.Movement, "TickCombatRecoveryUnderLootHold", 100f, 100f);

            Assert.Contains(scenario.Log, l => l.Contains("Recovery aborted", StringComparison.Ordinal));
            Assert.False(IsUnstuckRoutineActive(scenario.Movement));
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
            Assert.False(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
        }

        // ── 8. No ordinary navigation leak while the barrier is active ─────────

        [Fact]
        public void OrdinaryWaypointInputStaysBlockedWithoutAnExplicitAuthorization()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();

            // A mob is selected and the request is Deferred, but no combat recovery is
            // running: ordinary navigation must still be fully blocked.
            Assert.True(scenario.Stub.TargetId > 0);
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);

            InvokePrivate(scenario.Movement, "StartMoving");
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.Equal(0, scenario.Movement.ForwardKeyDowns);

            InvokePrivate(scenario.Movement, "ApplyCameraBearing", 90f);
            Assert.DoesNotContain(scenario.Log, l => l.Contains("[Camera] Apply brg=", StringComparison.Ordinal));
            Assert.False(IsMovingForward(scenario.Movement));

            Assert.True(BarrierHoldsInput(scenario.Movement));
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
        }

        // ── 9. Unrestricted repositioning without a mandatory loot barrier ─────

        [Theory]
        [InlineData(BotMode.MoveAndAttack)]
        [InlineData(BotMode.MoveAndAttackAndLoot)]
        public async Task RepositionIsUnrestrictedWhenNoMandatoryLootRequestExists(BotMode mode)
        {
            using var scenario = new Scenario(mode);
            Assert.False(BarrierHoldsInput(scenario.Movement));
            Assert.False(scenario.Movement.IsLootNavigationBlocked);

            short step = 0;
            scenario.Stub.Position = () => ((short)(100 + (step += 2)), (short)100);
            SetWasAttacking(scenario.Movement, true);

            var stopwatch = Stopwatch.StartNew();
            await StartReposition(scenario.Movement, 100, 100, CancellationToken.None);
            stopwatch.Stop();

            // The full reposition budget is walked (the old regression aborted after the first
            // 50 ms poll because no combat-recovery authorization existed to lose).
            Assert.True(stopwatch.ElapsedMilliseconds >= BotConstants.Combat.CombatRepositionDurationMs - 250,
                $"Unrestricted repositioning must run the full budget (took {stopwatch.ElapsedMilliseconds} ms).");
            Assert.True(scenario.Movement.ForwardKeyDowns > 0);
            Assert.Contains(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));
            Assert.Equal(1, scenario.Movement.TargetCyclePresses);
            Assert.False(GetWasAttacking(scenario.Movement), "A successful reposition resets the combat baseline for the retry.");
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
        }

        // ── 10. Denied authorization: combat unstuck is never activated ────────

        [Fact]
        public async Task DeniedAuthorizationNeverLeavesAnActiveUnstuckThatCannotAdvance()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();

            // No selected mob: the mandatory hold refuses the recovery authorization.
            scenario.Stub.TargetId = 0;

            await StartCombatUnstuck(scenario.Movement, 100f, 100f);

            Assert.False(IsReverseDiagonalActive(scenario.Movement));
            Assert.False(IsUnstuckRoutineActive(scenario.Movement));
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
            Assert.False(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
            Assert.Contains(scenario.Log, l => l.Contains("Combat unstuck not started (1/4)", StringComparison.Ordinal));
            Assert.False(IsCombatRecoverySuspended(scenario.Movement));
            Assert.Equal(0, scenario.Movement.ForwardKeyDowns);
        }

        [Fact]
        public async Task FailedAuthorizationThenCombatUnstuckIsBoundedAndReleasesCleanly()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();
            scenario.Stub.TargetId = 0;

            // Denied reposition: no movement, no TAB, quick return.
            await StartReposition(scenario.Movement, 100, 100, CancellationToken.None);
            Assert.Equal(0, scenario.Movement.ForwardKeyDowns);
            Assert.Equal(0, scenario.Movement.TargetCyclePresses);

            // Denied combat unstuck: never activates a recovery that cannot run.
            await StartCombatUnstuck(scenario.Movement, 100f, 100f);
            Assert.False(IsReverseDiagonalActive(scenario.Movement));
            Assert.False(IsUnstuckRoutineActive(scenario.Movement));

            // Bounded: the fourth denial trips the suspension instead of retrying forever.
            await StartCombatUnstuck(scenario.Movement, 100f, 100f);
            await StartCombatUnstuck(scenario.Movement, 100f, 100f);
            await StartCombatUnstuck(scenario.Movement, 100f, 100f);

            Assert.True(IsCombatRecoverySuspended(scenario.Movement));
            Assert.Contains(scenario.Log, l => l.Contains("combat unstuck cannot run under the mandatory loot hold", StringComparison.Ordinal));
            Assert.False(IsReverseDiagonalActive(scenario.Movement));
            Assert.False(IsUnstuckRoutineActive(scenario.Movement));
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);

            // Suspended repositioning stays quiet: no W, no TAB.
            var stopwatch = Stopwatch.StartNew();
            await StartReposition(scenario.Movement, 100, 100, CancellationToken.None);
            Assert.True(stopwatch.ElapsedMilliseconds < 1000);
            Assert.Equal(0, scenario.Movement.ForwardKeyDowns);
            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.Contains(scenario.Log, l => l.Contains("Combat recovery movement suspended", StringComparison.Ordinal));

            // Once the obligation completes, the hold releases and the normal recovery chain
            // becomes available again.
            scenario.Loot.NotifyNavigationHeld(scenario.RequestId);
            InvokePrivate(scenario.Loot, "ServiceMandatoryLootRequest", false);
            Assert.Equal(LootRequestState.Running, scenario.Status().State);
            InvokePrivate(scenario.Loot, "CompleteMandatoryLootRequest", scenario.RequestId, ValidEmptyOutcome());
            scenario.RefreshBarrier();
            Assert.Equal(LootRequestState.Completed, scenario.Status().State);
            Assert.False(BarrierHoldsInput(scenario.Movement));

            await StartCombatUnstuck(scenario.Movement, 100f, 100f);
            Assert.False(IsCombatRecoverySuspended(scenario.Movement));
            Assert.True(IsReverseDiagonalActive(scenario.Movement));
            Assert.True(IsUnstuckRoutineActive(scenario.Movement));
        }

        // ── 11. Abort after real movement: never reset, never TAB ──────────────

        [Fact]
        public async Task TargetLossAfterMeaningfulMovementNeverResetsOrRetabs()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();

            var stopwatch = Stopwatch.StartNew();
            float maxMoved = 0f;
            scenario.Stub.Position = () =>
            {
                short x = (short)(100 + Math.Min(20, (int)(stopwatch.ElapsedMilliseconds / 40)));
                maxMoved = Math.Max(maxMoved, x - 100f);
                return (x, (short)100);
            };
            SetWasAttacking(scenario.Movement, true);

            Task reposition = StartReposition(scenario.Movement, 100, 100, CancellationToken.None);
            await Task.Delay(220);
            Assert.True(maxMoved > BotConstants.ReverseDiagonal.SuccessDisplacement,
                "the scenario must have produced meaningful movement before the target is lost");

            scenario.Stub.TargetId = 0;
            await reposition;

            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.Contains(scenario.Log, l => l.Contains("Reposition aborted", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Retrying attack", StringComparison.Ordinal));
            Assert.True(GetWasAttacking(scenario.Movement),
                "an aborted reposition must not reset the combat baseline");
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
        }

        [Fact]
        public async Task FocusLossAfterMeaningfulMovementNeverResetsOrRetabs()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();

            var stopwatch = Stopwatch.StartNew();
            float maxMoved = 0f;
            scenario.Stub.Position = () =>
            {
                short x = (short)(100 + Math.Min(20, (int)(stopwatch.ElapsedMilliseconds / 40)));
                maxMoved = Math.Max(maxMoved, x - 100f);
                return (x, (short)100);
            };
            SetWasAttacking(scenario.Movement, true);

            Task reposition = StartReposition(scenario.Movement, 100, 100, CancellationToken.None);
            await Task.Delay(220);
            Assert.True(maxMoved > BotConstants.ReverseDiagonal.SuccessDisplacement);

            scenario.Movement.Foreground = false;
            await reposition;

            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.True(GetWasAttacking(scenario.Movement));
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
            Assert.False(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
        }

        [Fact]
        public async Task LootStateChangeAfterMeaningfulMovementNeverResetsOrRetabs()
        {
            using var scenario = new Scenario();
            scenario.ArmPostKill();
            scenario.DeferForCombat();

            var stopwatch = Stopwatch.StartNew();
            float maxMoved = 0f;
            scenario.Stub.Position = () =>
            {
                short x = (short)(100 + Math.Min(20, (int)(stopwatch.ElapsedMilliseconds / 40)));
                maxMoved = Math.Max(maxMoved, x - 100f);
                return (x, (short)100);
            };
            SetWasAttacking(scenario.Movement, true);

            Task reposition = StartReposition(scenario.Movement, 100, 100, CancellationToken.None);
            await Task.Delay(220);
            Assert.True(maxMoved > BotConstants.ReverseDiagonal.SuccessDisplacement);

            scenario.Loot.CancelMandatoryLootRequest(scenario.RequestId, "test phase change");
            await reposition;

            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.True(GetWasAttacking(scenario.Movement));
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
            Assert.False(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));
            Assert.Equal(LootRequestState.Cancelled, scenario.Status().State);
        }

        // ── 12. Final position decides success, not the historical maximum ─────

        [Fact]
        public async Task DisplacementLostBeforeTheEndIsNotASuccessfulReposition()
        {
            using var scenario = new Scenario(BotMode.MoveAndAttack);

            var stopwatch = Stopwatch.StartNew();
            float maxMoved = 0f;
            scenario.Stub.Position = () =>
            {
                // Walk away for the first second, then return to the start position.
                bool away = stopwatch.ElapsedMilliseconds < 1000;
                short x = away ? (short)112 : (short)100;
                short y = away ? (short)100 : (short)61;
                maxMoved = Math.Max(maxMoved, (float)Math.Sqrt((x - 100) * (x - 100) + (y - 61) * (y - 61)));
                return (x, y);
            };
            SetWasAttacking(scenario.Movement, true);

            await StartReposition(scenario.Movement, 100, 61, CancellationToken.None);

            Assert.True(maxMoved > BotConstants.ReverseDiagonal.SuccessDisplacement,
                "the scenario must have walked beyond the displacement threshold before returning");
            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.Contains(scenario.Log, l => l.Contains("Reposition failed — moved only", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Retrying attack", StringComparison.Ordinal));
            Assert.True(GetWasAttacking(scenario.Movement));
            Assert.False(IsMovingForward(scenario.Movement));
        }

        // ── 13. Escalation accounting after one successful move ────────────────

        [Fact]
        public async Task StalledRecoveriesAfterOneSuccessfulMoveStillEscalate()
        {
            using var scenario = new Scenario(BotMode.MoveAndAttack);

            // Attempt 1 really moves the player (unrestricted, no loot barrier).
            scenario.Stub.Position = () => ((short)150, (short)100);
            await StartReposition(scenario.Movement, 100, 100, CancellationToken.None);

            Assert.Equal(1, RepositionRetryCount(scenario.Movement));
            Assert.Equal((100f, 100f), LastRepositionPos(scenario.Movement)!.Value);
            Assert.Contains(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));

            // Attempt 2 starts from the new position and cannot move any further: the baseline
            // must advance, otherwise the old pre-move baseline keeps resetting the counter.
            await StartReposition(scenario.Movement, 150, 100, CancellationToken.None);
            Assert.Equal(1, RepositionRetryCount(scenario.Movement));
            Assert.Equal((150f, 100f), LastRepositionPos(scenario.Movement)!.Value);

            // Attempts 3 and 4 from the unchanged position accumulate the failure count.
            await StartReposition(scenario.Movement, 150, 100, CancellationToken.None);
            Assert.Equal(2, RepositionRetryCount(scenario.Movement));

            await StartReposition(scenario.Movement, 150, 100, CancellationToken.None);
            Assert.Equal(3, RepositionRetryCount(scenario.Movement));

            // Attempt 5 reaches the bounded escalation and starts the standard unstuck.
            await StartReposition(scenario.Movement, 150, 100, CancellationToken.None);
            Assert.Contains(scenario.Log, l => l.Contains("reposition attempts without escaping the broken target", StringComparison.Ordinal));
            Assert.Equal(0, RepositionRetryCount(scenario.Movement));
            Assert.Null(LastRepositionPos(scenario.Movement));
            Assert.True(IsReverseDiagonalActive(scenario.Movement));
            Assert.True(IsUnstuckRoutineActive(scenario.Movement));
        }

        // ── 14. Waypoint-distance-aware movement termination ───────────────────

        [Fact]
        public async Task NearbyWaypointStopsForwardMovementAtItsReachThreshold()
        {
            using var scenario = new Scenario(BotMode.MoveAndAttack, MediumWaypoint(100, 100));

            // Starts 8 units away from a Medium (5 unit) waypoint and walks straight at it.
            var trajectory = new PositionTrajectory(
                (92, 100), (93, 100), (94, 100), (95, 100), (96, 100), (97, 100));
            scenario.Stub.Position = () => trajectory.Next();
            SetWasAttacking(scenario.Movement, true);

            var stopwatch = Stopwatch.StartNew();
            await StartReposition(scenario.Movement, 92, 100, CancellationToken.None);
            stopwatch.Stop();

            Assert.True(stopwatch.ElapsedMilliseconds < BotConstants.Combat.CombatRepositionDurationMs / 2,
                $"Entering the waypoint threshold must end the walk early (took {stopwatch.ElapsedMilliseconds} ms).");
            Assert.True(scenario.Movement.ForwardKeyDowns > 0);
            Assert.True(scenario.Movement.ForwardKeyUps > 0, "W must be released as soon as the waypoint is reached.");
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.Contains(scenario.Log, l => l.Contains("termination=WaypointReached", StringComparison.Ordinal));
            Assert.Contains(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));
            Assert.Equal(1, scenario.Movement.TargetCyclePresses);
            Assert.False(GetWasAttacking(scenario.Movement), "A verified reposition resets the combat baseline.");
        }

        [Fact]
        public async Task AlreadyInsideTheWaypointThresholdDoesNotWalkOrCountAFailedAttempt()
        {
            using var scenario = new Scenario(BotMode.MoveAndAttack, MediumWaypoint(100, 100));

            // 3 units away from a Medium (5 unit) waypoint: there is nothing to walk to.
            scenario.Stub.Position = () => ((short)97, (short)100);
            SetWasAttacking(scenario.Movement, true);

            var stopwatch = Stopwatch.StartNew();
            await StartReposition(scenario.Movement, 97, 100, CancellationToken.None);
            stopwatch.Stop();

            Assert.True(stopwatch.ElapsedMilliseconds < 500,
                $"An already-reached waypoint must not spend the reposition budget (took {stopwatch.ElapsedMilliseconds} ms).");
            Assert.Equal(0, scenario.Movement.ForwardKeyDowns);

            // The target cycle is intentionally NOT performed here: CombatHandler marks the
            // target as temporarily avoided when it requests the recovery, and its next
            // evaluation TABs instead of re-attacking the phantom target. This method must
            // therefore stay side-effect free and must not count a failed attempt (the old
            // behaviour fired four no-op attempts in ~400 ms and escalated to unstuck).
            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.Contains(scenario.Log, l => l.Contains("Reposition not needed", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Retrying attack", StringComparison.Ordinal));
            Assert.True(GetWasAttacking(scenario.Movement), "Being nearby is not a physical reposition and must not fake success.");
            Assert.False(IsMovingForward(scenario.Movement));
            // Nothing walked, so the escalation counter is not advanced by this no-op.
            Assert.Equal(0, RepositionRetryCount(scenario.Movement));
        }

        [Fact]
        public async Task FarWaypointKeepsTheFullBudgetAndProgressTowardItIsASuccess()
        {
            using var scenario = new Scenario(BotMode.MoveAndAttack, MediumWaypoint(1000, 1000));

            int step = 0;
            scenario.Stub.Position = () => ((short)(100 + (step += 1)), (short)100);

            var stopwatch = Stopwatch.StartNew();
            await StartReposition(scenario.Movement, 100, 100, CancellationToken.None);
            stopwatch.Stop();

            Assert.True(stopwatch.ElapsedMilliseconds >= BotConstants.Combat.CombatRepositionDurationMs - 250,
                $"An unreached far waypoint must still use the whole budget (took {stopwatch.ElapsedMilliseconds} ms).");
            Assert.Contains(scenario.Log, l => l.Contains("termination=DurationLimit", StringComparison.Ordinal));
            Assert.Contains(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));
            Assert.Equal(1, scenario.Movement.TargetCyclePresses);
        }

        // ── 15. Overshoot regression: the logged (171,135) → (154,145) walk ────

        [Fact]
        public async Task WalkTowardTheLoggedWaypointStopsOnEntryInsteadOfOvershooting()
        {
            using var scenario = new Scenario(BotMode.MoveAndAttack, MediumWaypoint(164, 139));

            // Reproduces the production log: the character walked through the waypoint and out
            // to (154,145), back to (168,136) and away again to (158,143).
            var trajectory = new PositionTrajectory(
                (171, 135), (170, 136), (167, 137), (162, 140), (158, 143), (154, 145), (168, 136), (158, 143));
            scenario.Stub.Position = () => trajectory.Next();

            var stopwatch = Stopwatch.StartNew();
            await StartReposition(scenario.Movement, 171, 135, CancellationToken.None);
            stopwatch.Stop();

            float initialDistance = DistanceTo(171, 135, 164, 139);
            float maxObservedDistance = trajectory.Observed.Max(p => DistanceTo(p.X, p.Y, 164, 139));
            (short lastX, short lastY) = trajectory.Observed[^1];

            Assert.True(maxObservedDistance <= initialDistance + 0.01f,
                $"The walk must never continue past the waypoint (max observed distance {maxObservedDistance:F2}, start {initialDistance:F2}).");
            Assert.True(DistanceTo(lastX, lastY, 164, 139) <= BotConstants.WaypointThresholds.Medium,
                $"Movement must end inside the waypoint reach threshold (ended at ({lastX},{lastY})).");
            Assert.True(trajectory.Observed.Count <= 3,
                $"No further position samples may be taken once the waypoint is reached (took {trajectory.Observed.Count}).");
            Assert.True(stopwatch.ElapsedMilliseconds < 1000,
                $"The walk must stop immediately, not after the 2500 ms budget (took {stopwatch.ElapsedMilliseconds} ms).");
            Assert.Contains(scenario.Log, l => l.Contains("termination=WaypointReached", StringComparison.Ordinal));
            Assert.Contains(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));
            Assert.False(IsMovingForward(scenario.Movement));
        }

        // ── 16. Movement that is not waypoint progress is not a reposition ─────

        [Fact]
        public async Task MovingAwayFromTheWaypointIsNeverASuccessfulReposition()
        {
            using var scenario = new Scenario(BotMode.MoveAndAttack, MediumWaypoint(100, 100));

            // 10 units away from the waypoint, ends 20 units away: 10 units of displacement.
            scenario.Stub.Position = () => ((short)120, (short)100);
            SetWasAttacking(scenario.Movement, true);

            await StartReposition(scenario.Movement, 110, 100, CancellationToken.None);

            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.Contains(scenario.Log, l => l.Contains("moved away from the waypoint", StringComparison.Ordinal));
            Assert.Contains(scenario.Log, l => l.Contains("termination=DurationLimit", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Retrying attack", StringComparison.Ordinal));
            Assert.True(GetWasAttacking(scenario.Movement), "A failed reposition must not reset the combat baseline.");
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.True(scenario.Movement.ForwardKeyUps > 0);
        }

        [Fact]
        public async Task SidewaysMovementWithoutWaypointProgressIsNeverASuccessfulReposition()
        {
            using var scenario = new Scenario(BotMode.MoveAndAttack, MediumWaypoint(100, 100));

            // 4.12 units of displacement, but only 0.15 units closer to the waypoint (< 0.50).
            scenario.Stub.Position = () => ((short)109, (short)104);
            SetWasAttacking(scenario.Movement, true);

            await StartReposition(scenario.Movement, 110, 100, CancellationToken.None);

            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.Contains(scenario.Log, l => l.Contains("no meaningful progress toward the waypoint", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("moved away from the waypoint", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));
            Assert.True(GetWasAttacking(scenario.Movement));
            Assert.False(IsMovingForward(scenario.Movement));
        }

        [Fact]
        public async Task WalkingOutAndBackToTheStartIsNotASuccessfulReposition()
        {
            using var scenario = new Scenario(BotMode.MoveAndAttack, MediumWaypoint(100, 100));

            var stopwatch = Stopwatch.StartNew();
            float maxMoved = 0f;
            scenario.Stub.Position = () =>
            {
                // Walk 20 units away for the first second, then return to the start position.
                bool away = stopwatch.ElapsedMilliseconds < 1000;
                short x = away ? (short)130 : (short)110;
                maxMoved = Math.Max(maxMoved, Math.Abs(x - 110f));
                return (x, (short)100);
            };
            SetWasAttacking(scenario.Movement, true);

            await StartReposition(scenario.Movement, 110, 100, CancellationToken.None);

            Assert.True(maxMoved > BotConstants.ReverseDiagonal.SuccessDisplacement,
                "the scenario must have walked beyond the displacement threshold before returning");
            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.Contains(scenario.Log, l => l.Contains("Reposition failed — moved only", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Retrying attack", StringComparison.Ordinal));
            Assert.True(GetWasAttacking(scenario.Movement));
            Assert.False(IsMovingForward(scenario.Movement));
        }

        // ── 17. Retry escalation ignores movement away from the waypoint ───────

        [Fact]
        public async Task MovementAwayFromTheWaypointNeverResetsTheRepositionRetryCounter()
        {
            using var scenario = new Scenario(BotMode.MoveAndAttack, MediumWaypoint(100, 100));

            // Attempt 1 walks from (110,100) to (120,100): away from the waypoint.
            scenario.Stub.Position = () => ((short)120, (short)100);
            await StartReposition(scenario.Movement, 110, 100, CancellationToken.None);
            Assert.Equal(1, RepositionRetryCount(scenario.Movement));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));

            // Attempt 2 starts 10 units further away and moves 10 more units away. The old
            // >3 unit displacement rule reset the counter here and postponed the escalation.
            scenario.Stub.Position = () => ((short)130, (short)100);
            await StartReposition(scenario.Movement, 120, 100, CancellationToken.None);
            Assert.Equal(2, RepositionRetryCount(scenario.Movement));

            // Attempt 3 accumulates the third failure.
            scenario.Stub.Position = () => ((short)140, (short)100);
            await StartReposition(scenario.Movement, 130, 100, CancellationToken.None);
            Assert.Equal(3, RepositionRetryCount(scenario.Movement));

            // Attempt 4 reaches the bounded escalation and starts the standard unstuck.
            await StartReposition(scenario.Movement, 140, 100, CancellationToken.None);
            Assert.Contains(scenario.Log, l => l.Contains("reposition attempts without escaping the broken target", StringComparison.Ordinal));
            Assert.Equal(0, RepositionRetryCount(scenario.Movement));
            Assert.Null(LastRepositionPos(scenario.Movement));
            Assert.True(IsReverseDiagonalActive(scenario.Movement));
        }

        // ── 18. Authorized recovery finishing early keeps the loot obligation ──

        [Theory]
        [InlineData(0, true)]
        [InlineData(5000, true)]
        [InlineData(0, false)]
        public async Task CombatRetryHandsLootBackOnlyAfterAReadableEmptyTarget(int targetAfterTab, bool targetReadable)
        {
            using var scenario = new Scenario(
                BotMode.MoveAndAttackAndLoot, MediumWaypoint(100, 100, BotMode.MoveAndAttackAndLoot));
            scenario.ArmPostKill();
            scenario.DeferForCombat();
            FieldInfo withheld = typeof(MovementSystem).GetField("_postKillNormalLootWithheld", PrivateInstance)!;
            withheld.SetValue(scenario.Movement, true);
            scenario.Stub.Position = () => ((short)96, (short)100);
            scenario.Movement.OnTargetCycle = () =>
            {
                scenario.Stub.TargetId = targetAfterTab;
                scenario.Stub.TargetReadAvailable = targetReadable;
            };

            await StartReposition(scenario.Movement, 92, 100, CancellationToken.None);

            bool expectedResume = targetAfterTab == 0 && targetReadable;
            Assert.Equal(1, scenario.Movement.TargetCyclePresses);
            Assert.Equal(!expectedResume, (bool)withheld.GetValue(scenario.Movement)!);
            Assert.Equal(expectedResume, scenario.Log.Exists(line => line.Contains("reason=no target after combat reposition")));
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
            Assert.True(scenario.Movement.LootBarrier.IsBlockingNavigation);
        }

        [Theory]
        [InlineData(WaypointStuckRecoveryType.Default, false)]
        [InlineData(WaypointStuckRecoveryType.ReturnToLastReachedWaypoint, false)]
        [InlineData(WaypointStuckRecoveryType.Default, true)]
        public async Task FirstUnstuckRestoresTheImmediateSuccessorAfterAQueueResync(
            WaypointStuckRecoveryType recoveryType, bool combatStuck)
        {
            var stub = new CombatMemoryStub { MapId = 36, TargetId = 0, CameraAvailable = true };
            var log = new List<string>();
            var previous = MediumWaypoint(100, 100, BotMode.OnlyMove);
            var skipped = MediumWaypoint(120, 100, BotMode.OnlyMove);
            var blocked = new Waypoint(140, 100, MovementPrecision.Medium, BotMode.OnlyMove,
                stuckRecoveryType: recoveryType);
            var movement = new TestMovementSystem(stub.Create(log.Add), log.Add, new[] { previous, skipped, blocked });
            Assert.True(await (Task<bool>)InvokePrivate(movement,
                "AdvanceReachedWaypoints", 100f, 100f, CancellationToken.None)!);

            InvokePrivate(movement, "RebuildWaypointQueueFromIndex", 2, skipped, false);
            short x = 132;
            var legStarts = new List<(short X, float Bearing)>();
            movement.OnForwardKeyDown = () => legStarts.Add((x,
                GeometryUtils.ConvertRadiansToBearingDeg(BitConverter.Int32BitsToSingle(stub.CameraAngleBits))));
            stub.ReadX = () =>
            {
                if (!IsMovingForward(movement))
                    return x;
                x = movement.ForwardKeyDowns switch
                {
                    1 => x == 132 ? (short)102 : (short)101,
                    2 => 120,
                    _ => x
                };
                return x;
            };

            if (combatStuck)
                await StartCombatUnstuck(movement, 132f, 100f);
            else
                await (Task)InvokePrivate(movement, "HandleConfirmedNavigationStuckAsync",
                    132f, 100f, blocked, CancellationToken.None, "test")!;

            var queue = (Queue<Waypoint>)typeof(MovementSystem).GetField("_waypoints", PrivateInstance)!.GetValue(movement)!;
            Assert.Equal(new[] { skipped, blocked }, queue.ToArray());
            Assert.Collection(legStarts,
                back => { Assert.Equal(132, back.X); Assert.Equal(270f, back.Bearing, 1); },
                retry => { Assert.Equal(101, retry.X); Assert.Equal(90f, retry.Bearing, 1); });
            Assert.False(IsMovingForward(movement));
            Assert.Contains(log, line => line.Contains("Waypoint retrace succeeded"));
            Assert.False(IsReverseDiagonalActive(movement));

            // The restored successor owns the retry until it is consumed.
            InvokePrivate(movement, "ResetSpecialRecoveryAttempt");
            await (Task)InvokePrivate(movement, "HandleConfirmedNavigationStuckAsync",
                132f, 100f, skipped, CancellationToken.None, "test")!;
            Assert.Single(log.FindAll(line => line.Contains("Returning to last reached waypoint")));
            Assert.Contains(log, line => line.Contains("using standard unstuck"));
            Assert.True(IsReverseDiagonalActive(movement));
            movement.Stop();
        }

        [Fact]
        public async Task StalledRetryUsesStandardUnstuckFromTheNewPosition()
        {
            var stub = new CombatMemoryStub { MapId = 36, TargetId = 0, CameraAvailable = true };
            var log = new List<string>();
            var previous = MediumWaypoint(100, 100, BotMode.OnlyMove);
            var blocked = MediumWaypoint(140, 100, BotMode.OnlyMove);
            var movement = new TestMovementSystem(stub.Create(log.Add), log.Add, new[] { previous, blocked });
            Assert.True(await (Task<bool>)InvokePrivate(movement,
                "AdvanceReachedWaypoints", 100f, 100f, CancellationToken.None)!);

            stub.ReadX = () => movement.ForwardKeyDowns switch { 0 => 132, 1 => 100, _ => 120 };
            await (Task)InvokePrivate(movement, "HandleConfirmedNavigationStuckAsync",
                132f, 100f, blocked, CancellationToken.None, "test")!;

            Assert.Equal(2, movement.ForwardKeyDowns);
            Assert.False(IsMovingForward(movement));
            Assert.Contains(log, line => line.Contains("Waypoint retrace failed") && line.Contains("falling back"));
            Assert.True(IsReverseDiagonalActive(movement));
            var lastAttemptPosition = typeof(MovementSystem).GetField("_lastStuckAttemptPos", PrivateInstance)!;
            Assert.Equal((120f, 100f), lastAttemptPosition.GetValue(movement));
            movement.Stop();
        }

        [Fact]
        public async Task CancellingAWaypointReturnReleasesMovement()
        {
            var stub = new CombatMemoryStub { MapId = 36, TargetId = 0, CameraAvailable = true };
            var log = new List<string>();
            var previous = MediumWaypoint(100, 100, BotMode.OnlyMove);
            var blocked = new Waypoint(140, 100, MovementPrecision.Medium, BotMode.OnlyMove,
                stuckRecoveryType: WaypointStuckRecoveryType.ReturnToLastReachedWaypoint);
            var movement = new TestMovementSystem(stub.Create(log.Add), log.Add, new[] { previous, blocked });
            Assert.True(await (Task<bool>)InvokePrivate(movement,
                "AdvanceReachedWaypoints", 100f, 100f, CancellationToken.None)!);

            stub.Position = () => ((short)132, (short)100);
            using var cancellation = new CancellationTokenSource();
            var recovery = (Task)InvokePrivate(movement, "HandleConfirmedNavigationStuckAsync",
                132f, 100f, blocked, cancellation.Token, "test")!;
            Assert.True(IsMovingForward(movement));
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recovery);
            Assert.False(IsMovingForward(movement));
            Assert.False(movement.IsWaypointSpecialRecoveryActive);
            Assert.DoesNotContain(log, line => line.Contains("falling back to standard unstuck"));
        }

        [Fact]
        public async Task AuthorizedRepositionReachingTheWaypointEarlyKeepsTheDeferredObligation()
        {
            using var scenario = new Scenario(
                BotMode.MoveAndAttackAndLoot, MediumWaypoint(100, 100, BotMode.MoveAndAttackAndLoot));
            scenario.ArmPostKill();
            scenario.DeferForCombat();

            // Starts 8 units away and the first poll already reports 4 units: W is released
            // immediately and the authorization is handed back untouched.
            scenario.Stub.Position = () => ((short)96, (short)100);

            var stopwatch = Stopwatch.StartNew();
            await StartReposition(scenario.Movement, 92, 100, CancellationToken.None);
            stopwatch.Stop();

            Assert.True(stopwatch.ElapsedMilliseconds < 1500,
                $"Reaching the waypoint must not wait for the budget (took {stopwatch.ElapsedMilliseconds} ms).");
            Assert.True(scenario.Movement.ForwardKeyDowns > 0);
            Assert.True(scenario.Movement.ForwardKeyUps > 0);
            Assert.False(IsMovingForward(scenario.Movement));
            Assert.Contains(scenario.Log, l => l.Contains("Reposition confirmed by", StringComparison.Ordinal));
            Assert.Contains(scenario.Log, l => l.Contains("termination=WaypointReached", StringComparison.Ordinal));
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
            Assert.False(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));

            // The preserved obligation is neither completed nor cancelled by the movement.
            LootRequestStatus status = scenario.Status();
            Assert.Equal(LootRequestState.Deferred, status.State);
            Assert.Equal(scenario.RequestId, status.RequestId);
            Assert.False(status.CameraVerified);
            Assert.True(BarrierHoldsInput(scenario.Movement));
        }

        // ── 19. Cancellation / authorization loss during a waypoint walk ───────

        [Fact]
        public async Task CancellationWhileWalkingToANearbyWaypointReleasesForwardInput()
        {
            using var scenario = new Scenario(BotMode.MoveAndAttack, MediumWaypoint(100, 100));

            // Stays 8 units away: the walk never reaches the 5 unit threshold on its own.
            scenario.Stub.Position = () => ((short)92, (short)100);

            using var cancellation = new CancellationTokenSource();
            Task reposition = StartReposition(scenario.Movement, 92, 100, cancellation.Token);
            await WaitUntilAsync(() => scenario.Movement.ForwardKeyDowns > 0, 1000);

            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reposition);

            Assert.False(IsMovingForward(scenario.Movement));
            Assert.True(scenario.Movement.ForwardKeyUps > 0);
            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.Contains(scenario.Log, l => l.Contains("termination=Cancelled", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Retrying attack", StringComparison.Ordinal));
        }

        [Fact]
        public async Task AuthorizationLossWhileWalkingToANearbyWaypointReleasesForwardInput()
        {
            using var scenario = new Scenario(
                BotMode.MoveAndAttackAndLoot, MediumWaypoint(100, 100, BotMode.MoveAndAttackAndLoot));
            scenario.ArmPostKill();
            scenario.DeferForCombat();
            scenario.Stub.Position = () => ((short)92, (short)100);

            Task reposition = StartReposition(scenario.Movement, 92, 100, CancellationToken.None);
            await WaitUntilAsync(() => scenario.Movement.ForwardKeyDowns > 0, 1000);

            scenario.Stub.TargetId = 0;
            await reposition;

            Assert.False(IsMovingForward(scenario.Movement));
            Assert.True(scenario.Movement.ForwardKeyUps > 0);
            Assert.Equal(0, scenario.Movement.TargetCyclePresses);
            Assert.Contains(scenario.Log, l => l.Contains("Reposition aborted", StringComparison.Ordinal));
            Assert.Contains(scenario.Log, l => l.Contains("termination=AuthorizationLost", StringComparison.Ordinal));
            Assert.DoesNotContain(scenario.Log, l => l.Contains("Retrying attack", StringComparison.Ordinal));
            Assert.False(scenario.Movement.IsCombatRecoveryMovementAuthorized);
            Assert.False(scenario.Loot.IsCombatRecoveryMovementActiveFor(scenario.RequestId));
            Assert.Equal(LootRequestState.Deferred, scenario.Status().State);
        }
    }
}
