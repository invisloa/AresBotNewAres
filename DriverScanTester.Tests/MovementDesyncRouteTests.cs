using System.Reflection;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;
using Offsets = DriverScanTester.BotConstants.MemoryOffsets;

namespace DriverScanTester.Tests;

public sealed class MovementDesyncRouteTests
{
    [Fact]
    public void OpenRouteRetracesEveryPositionalWaypointAndOnlyThenTargetsTheRequestedTile()
    {
        Waypoint[] path =
        [
            Point(10, 0), Point(20, 10), Point(30, 0),
            new Waypoint(999, 999, MovementPrecision.Exact, BotMode.OnlyMove, isOperationStep: true),
            Point(40, 10)
        ];
        path[2].OnArrivalOperation = "some operation";
        path[2].StartCameraAngleBits = 123;

        var (route, entry, exit, _) = MovementDesyncRoute.Create(path, 40, 11, 4, false, false, 11, 0);
        Assert.Equal(4, entry);
        Assert.Equal(0, exit);
        Assert.NotNull(route);

        Assert.Equal(new[] { (40f, 10f), (30f, 0f), (20f, 10f), (10f, 0f), (11f, 0f) },
            route.Select(point => (point.X, point.Y)));
        Assert.All(route, point =>
        {
            Assert.Equal(BotMode.OnlyMove, point.Mode);
            Assert.True(point.DisableAllLoot);
            Assert.Empty(point.OnArrivalOperation);
            Assert.Null(point.StartCameraAngleBits);
        });
        Assert.Equal(BotMode.MoveAndAttackAndLoot, path[2].Mode);
        Assert.Equal("some operation", path[2].OnArrivalOperation);
    }

    [Fact]
    public void ClosedRouteCanUseTheAdjacentEndpointWithoutCuttingAcrossTheLoop()
    {
        Waypoint[] path = [Point(0, 0), Point(30, 30), Point(30, 0), Point(0, 1)];
        var route = MovementDesyncRoute.Create(path, 0, 0, 0, true, false, 0, 2).Points;
        Assert.NotNull(route);
        Assert.Equal(new[] { (0f, 0f), (0f, 1f), (0f, 2f) }, route.Select(point => (point.X, point.Y)));
    }

    [Fact]
    public void RouteWithAnIncompatibleZoneIsRejected()
    {
        var blocked = Point(20, 0);
        blocked.ZoneRestriction = ZoneRestriction.InCityOnly;
        Waypoint[] path = [Point(10, 0), blocked, Point(30, 0)];
        Assert.Null(MovementDesyncRoute.Create(path, 10, 0, 0, false, false, 31, 0).Points);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TickKeepsCombatAndLootDisabledUntilTheExactTileThenRestoresTheOriginalDirection(bool forward)
    {
        Waypoint[] path = [Point(10, 0), Point(30, 0), Point(50, 0), Point(70, 0)];
        var memory = new SimulatedPlayer { X = 70 };
        var logs = new List<string>();
        var warnings = new Queue<MovementDesyncInfo>();
        var movement = new TestMovement(memory.Create(), path, logs.Add)
        {
            DequeueMovementDesync = (out MovementDesyncInfo result) => warnings.TryDequeue(out result!)
        };
        Field("_loopForward").SetValue(movement, forward);
        warnings.Enqueue(new MovementDesyncInfo(12, 2, "warning fixture", DateTime.UtcNow));

        foreach (short x in new short[] { 70, 50, 30, 10 })
        {
            memory.X = x;
            await movement.Update(CancellationToken.None);
            Assert.Equal(BotMode.OnlyMove, movement.CurrentMode);
            Assert.True(movement.IsAutomaticLootDisabled);
        }

        memory.X = 11;
        memory.Y = 2;
        await movement.Update(CancellationToken.None);
        Assert.Equal(BotMode.OnlyMove, movement.CurrentMode);
        Assert.DoesNotContain(logs, line => line.Contains("Return succeeded"));

        memory.X = 12;
        await movement.Update(CancellationToken.None);
        Assert.Equal(BotMode.MoveAndAttackAndLoot, movement.CurrentMode);
        Assert.False(movement.IsAutomaticLootDisabled);
        Assert.False(movement.IsRecoveryInputOwnershipActive);
        Assert.Equal(forward, Field("_loopForward").GetValue(movement));
        var queue = (Queue<Waypoint>)Field("_waypoints").GetValue(movement)!;
        Assert.Equal(forward ? new[] { 10f, 30f, 50f, 70f } : new[] { 10f }, queue.Select(point => point.X));
        Assert.Contains(logs, line => line.Contains("Return succeeded at (12,2)"));
    }

    [Fact]
    public async Task MapChangeDuringTheReturnCannotBeMistakenForArrivalAtTheTargetTile()
    {
        Waypoint[] path = [Point(10, 0), Point(30, 0)];
        var memory = new SimulatedPlayer { X = 30 };
        var logs = new List<string>();
        var warnings = new Queue<MovementDesyncInfo>();
        var movement = new TestMovement(memory.Create(), path, logs.Add)
        {
            DequeueMovementDesync = (out MovementDesyncInfo result) => warnings.TryDequeue(out result!)
        };
        warnings.Enqueue(new MovementDesyncInfo(12, 2, "warning fixture", DateTime.UtcNow));
        await movement.Update(CancellationToken.None);
        memory.Map++;
        memory.X = 12;
        memory.Y = 2;
        await movement.Update(CancellationToken.None);

        Assert.True(movement.IsMovementDesyncReturnActive);
        Assert.Equal(BotMode.OnlyMove, movement.CurrentMode);
        Assert.Contains(logs, line => line.Contains("map changed during the return"));
        Assert.DoesNotContain(logs, line => line.Contains("Return succeeded"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BlockedWaypointUsesUnstuckAndFallsBackToTheChatTile(bool reachesChatTile)
    {
        Waypoint[] path = [Point(10, 0), Point(30, 0), Point(50, 0)];
        var memory = new SimulatedPlayer { X = 45, Y = 7 };
        var logs = new List<string>();
        var warnings = new Queue<MovementDesyncInfo>();
        var clock = new ManualTimeProvider();
        var movement = new TestMovement(memory.Create(), path, logs.Add)
        {
            PauseController = new BotPauseController(clock),
            DequeueMovementDesync = (out MovementDesyncInfo result) => warnings.TryDequeue(out result!)
        };
        void Warn(short x = 12) => warnings.Enqueue(new MovementDesyncInfo(x, 2, "warning fixture", DateTime.UtcNow));
        Task Tick() => movement.Update(CancellationToken.None);

        var recovery = (ReverseDiagonalRecovery)Field("_reverseDiagonalRecovery").GetValue(movement)!;
        var stageStartedAt = typeof(ReverseDiagonalRecovery).GetField("_stageStartTime", BindingFlags.Instance | BindingFlags.NonPublic)!;

        async Task ExhaustRecovery()
        {
            Assert.True(recovery.IsActive);
            for (int attempt = 0; attempt < BotConstants.ReverseDiagonal.MaxAttempts; attempt++)
            {
                Warn();
                stageStartedAt.SetValue(recovery, DateTime.Now.AddSeconds(-1));
                int presses = movement.ForwardPresses;
                await Tick();
                Assert.Equal(presses + 1, movement.ForwardPresses);
                stageStartedAt.SetValue(recovery, DateTime.Now.AddSeconds(-1));
                await Tick();
            }
            Assert.False(recovery.IsActive);
        }

        Warn();
        await Tick();
        clock.Advance(TimeSpan.FromMilliseconds(4999));
        await Tick();
        Assert.False(recovery.IsActive);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await Tick();
        await ExhaustRecovery();
        Assert.Contains(logs, line => line.Contains("Trying the requested tile directly"));

        if (reachesChatTile)
        {
            memory.X = 12;
            memory.Y = 2;
            await Tick();
            Assert.Contains(logs, line => line.Contains("Return succeeded at (12,2)"));
            Assert.False(movement.IsMovementDesyncReturnActive);
            Assert.False(movement.IsRecoveryInputOwnershipActive);
            return;
        }

        await Tick();
        clock.Advance(TimeSpan.FromSeconds(5));
        await Tick();
        await ExhaustRecovery();
        Assert.Single(logs, line => line.Contains("Return failed"));
        Assert.True(movement.HasRouteRecoveryFailed);
        int pressesAfterFailure = movement.ForwardPresses;
        for (int i = 0; i < 3; i++)
        {
            Warn();
            clock.Advance(TimeSpan.FromSeconds(15));
            await Tick();
        }
        Assert.Equal(pressesAfterFailure, movement.ForwardPresses);
        Assert.Equal(2, logs.Count(line => line.Contains("Starting unstuck")));
        Assert.Single(logs, line => line.Contains("OnlyMove return"));

        Warn(13);
        await Tick();
        Assert.True(movement.HasRouteRecoveryFailed);
        Assert.Equal(pressesAfterFailure, movement.ForwardPresses);
        Assert.Single(logs, line => line.Contains("OnlyMove return"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(36)]
    public async Task ChangingWarningsCannotExtendAStalledReturnAcrossActiveTimeout(int map)
    {
        var clock = new ManualTimeProvider();
        var pause = new BotPauseController(clock);
        var player = new SimulatedPlayer { X = 45, Y = 7, Map = map };
        var warnings = new Queue<MovementDesyncInfo>();
        var movement = new TestMovement(player.Create(), [Point(10, 0), Point(30, 0), Point(50, 0)], _ => { })
        {
            PauseController = pause,
            DequeueMovementDesync = (out MovementDesyncInfo result) => warnings.TryDequeue(out result!)
        };
        for (int second = 0; second <= 30; second++)
        {
            warnings.Enqueue(new MovementDesyncInfo((short)(12 + second % 2), 2, "warning", DateTime.UtcNow));
            await movement.Update(CancellationToken.None);
            Assert.Equal(second == 30, movement.HasRouteRecoveryFailed);
            if (second == 10)
            {
                pause.Pause();
                clock.Advance(TimeSpan.FromMinutes(1));
                pause.Resume();
            }
            clock.Advance(TimeSpan.FromSeconds(1));
        }
    }

    private static FieldInfo Field(string name) =>
        typeof(MovementSystem).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static Waypoint Point(float x, float y) =>
        new(x, y, MovementPrecision.Medium, BotMode.MoveAndAttackAndLoot);

    private sealed class TestMovement(GameMemoryService memory, IReadOnlyList<Waypoint> path, Action<string> log)
        : MovementSystem(memory, log, path[^1].X, path[^1].Y, MovementPrecision.Medium,
            customPath: path.ToList(), loopPath: true)
    {
        internal int ForwardPresses { get; private set; }
        protected override bool IsAutoBuffGameForeground() => true;
        protected override void SendSyntheticForwardKeyEvent(bool keyUp)
        {
            if (!keyUp)
                ForwardPresses++;
        }
        protected override void SendSyntheticBackwardKeyEvent(bool keyUp) { }
        protected override void SendTurnKeyEvent(bool leftA, bool keyUp) { }
        protected override void SendSkillThreeKeyEvent(bool keyUp) { }
        protected override void SendSkillFourKeyEvent(bool keyUp) { }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void Advance(TimeSpan duration) => _timestamp += duration.Ticks;
    }

    private sealed class SimulatedPlayer
    {
        private const ulong Module = 0x100000;
        private const ulong Player = 0x200000;
        internal short X;
        internal short Y;
        internal int Map = 36;

        internal GameMemoryService Create() => new(0, Read, Write, Module, 8, _ => { });

        private bool Read(uint pid, ulong address, byte[] buffer, out uint count)
        {
            byte[] value = address switch
            {
                Module + Offsets.PlayerPtr => BitConverter.GetBytes(Player),
                Player + Offsets.X => BitConverter.GetBytes(X),
                Player + Offsets.Y => BitConverter.GetBytes(Y),
                Player + Offsets.CurrentMap => BitConverter.GetBytes(Map),
                Player + Offsets.Hp => BitConverter.GetBytes((short)1000),
                Player + Offsets.IsInCity => BitConverter.GetBytes(0),
                _ => []
            };
            count = 0;
            if (value.Length != buffer.Length)
                return false;
            value.CopyTo(buffer, 0);
            count = (uint)value.Length;
            return true;
        }

        private static bool Write(uint pid, ulong address, byte[] buffer, out uint count)
        {
            count = 0;
            return false;
        }
    }
}
