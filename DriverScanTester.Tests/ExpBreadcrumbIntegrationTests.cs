using System.Numerics;
using System.Reflection;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;
using Offsets = DriverScanTester.BotConstants.MemoryOffsets;

namespace DriverScanTester.Tests;

public sealed partial class ExpBreadcrumbIntegrationTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const uint Player = 0x100000;
    private int _map = 17;
    private int _target;
    private short _x = 100;
    private short _y = 100;
    private readonly GameMemoryService _memory;
    private SimulatedMovement _movement;
    private const uint Camera = 0x200000;
    private int _angle;
    private short _verticalLock = BotConstants.Camera.StationaryVerticalLock;
    private bool _cameraAvailable = true;
    private readonly List<string> _log = new();

    public ExpBreadcrumbIntegrationTests()
    {
        _memory = new GameMemoryService(1, Read, Write, 0, 4, _ => { });
        Waypoint Point(float x) => new(x, 100, MovementPrecision.Exact, BotMode.MoveAndAttack);
        _movement = new SimulatedMovement(_memory, _log.Add, [Point(100), Point(120), Point(140)])
        {
            ExpHuntLoopMode = true, RouteLabel = "test-exp", InternalRepotEnabled = false
        };
    }

    private sealed class SimulatedMovement(GameMemoryService memory, Action<string> log, Waypoint[] path,
        WKeyCameraController? camera = null)
        : MovementSystem(memory, log, 140, 100, customPath: path, loopPath: true, wKeyCameraController: camera)
    {
        public bool Foreground = true;
        public bool Walking;
        public int Presses;
        public Action? OnPress;
        protected override bool IsGameClientForegroundForRecovery() => Foreground;
        protected override void CaptureStuckScreenshot() { }
        protected override void SendSyntheticBackwardKeyEvent(bool keyUp) { }
        protected override void SendTurnKeyEvent(bool leftA, bool keyUp) { }
        protected override void SendSkillThreeKeyEvent(bool keyUp) { }
        protected override void SendSkillFourKeyEvent(bool keyUp) { }
        protected override void SendSyntheticForwardKeyEvent(bool keyUp)
        {
            Walking = !keyUp;
            if (Walking)
            {
                Presses++;
                OnPress?.Invoke();
            }
        }
    }

    private bool Write(uint pid, ulong address, byte[] buffer, out uint count)
    {
        count = 0;
        if (!_cameraAvailable)
            return false;
        if (address == Camera + Offsets.CameraAngle)
            _angle = BitConverter.ToInt32(buffer);
        else if (address == Camera + Offsets.CameraVerticalLockOffset)
            _verticalLock = BitConverter.ToInt16(buffer);
        else
            return false;
        count = (uint)buffer.Length;
        return true;
    }

    private bool Read(uint pid, ulong address, byte[] buffer, out uint count)
    {
        if (address == Player + Offsets.X && _movement is { Walking: true })
            _walkStep?.Invoke(GeometryUtils.ConvertRadiansToBearingDeg(BitConverter.Int32BitsToSingle(_angle)));
        byte[]? value = address switch
        {
            Offsets.PlayerPtr => BitConverter.GetBytes(Player),
            Offsets.CameraPtr => BitConverter.GetBytes(Camera),
            Camera + Offsets.CameraAngle => BitConverter.GetBytes(_angle),
            Camera + Offsets.CameraVerticalLockOffset => BitConverter.GetBytes(_verticalLock),
            Player + Offsets.Hp => BitConverter.GetBytes((short)1000),
            Player + Offsets.IsInCity => BitConverter.GetBytes(0),
            Player + Offsets.CurrentMap => BitConverter.GetBytes(_map),
            Player + Offsets.X => BitConverter.GetBytes(_x),
            Player + Offsets.Y => BitConverter.GetBytes(_y),
            Player + Offsets.TargetSelected => BitConverter.GetBytes(_target),
            Player + Offsets.Animation1 => BitConverter.GetBytes(0),
            Player + Offsets.CurrentAction => [39],
            Player + Offsets.Mana => BitConverter.GetBytes((short)1400),
            _ => null
        };
        count = 0;
        if (value == null || value.Length != buffer.Length)
            return false;
        value.CopyTo(buffer, 0);
        count = (uint)value.Length;
        return true;
    }

    private static FieldInfo Field(string name) => typeof(MovementSystem).GetField(name, Private)!;
    private ExpBreadcrumbTrail? Trail => (ExpBreadcrumbTrail?)Field("_expTrail").GetValue(_movement);

    private void Sample(short x, short y = 100)
    {
        (_x, _y) = (x, y);
        typeof(MovementSystem).GetMethod("ReadMovementPosition", Private)!.Invoke(_movement, null);
    }

    private async Task Reach(short x)
    {
        Sample(x);
        var advance = typeof(MovementSystem).GetMethod("AdvanceReachedWaypoints", Private)!;
        Assert.True(await (Task<bool>)advance.Invoke(_movement, [(float)x, 100f, CancellationToken.None])!);
    }

    private CombatAction Combat(int id)
    {
        _target = id;
        var handler = (CombatHandler)Field("_combatHandler").GetValue(_movement)!;
        return handler.EvaluateCombatAction(_memory, BotMode.MoveAndAttack, false, _x, _y);
    }

    [Fact]
    public async Task ThreeTargetsKeepApproachAndEndPositionWithoutChangingCombatActions()
    {
        await Reach(100);
        var trail = Assert.IsType<ExpBreadcrumbTrail>(Trail);
        Assert.Equal(new ExpRouteLeg("test-exp", 17, new(100, 100), new(120, 100)), trail.Leg);
        Sample(103);
        Sample(104);
        Assert.Equal(CombatAction.Attack, Combat(5000));
        Assert.Equal(CombatAction.CombatWait, Combat(5000));
        Sample(105);
        Assert.Equal(CombatAction.CombatWait, Combat(5001));
        Sample(106);
        Assert.Equal(CombatAction.CombatWait, Combat(5002));
        Sample(107);
        Assert.Equal(CombatAction.TabAfterKill, Combat(0));
        Assert.Equal(3, trail.AttackCount);
        Assert.Equal(5, trail.Count);
        Sample(110);
        Assert.Equal(new Vector2[] { new(110, 100), new(107, 100), new(106, 100), new(105, 100),
            new(104, 100), new(100, 100) }, trail.SnapshotForReturn(trail.Leg));
        Assert.False(_movement.IsWaypointRepotRequested);
        Assert.False(_movement.IsReportAndGoBackRequested);
    }

    [Fact]
    public async Task UnstuckIsExcludedAndNextWaypointReplacesHistory()
    {
        await Reach(100);
        var trail = Assert.IsType<ExpBreadcrumbTrail>(Trail);
        Combat(5000);
        Field("_isUnstuckRoutineActive").SetValue(_movement, true);
        Sample(110, 110);
        Field("_isUnstuckRoutineActive").SetValue(_movement, false);
        Sample(104);
        Assert.Equal(new Vector2[] { new(104, 100), new(100, 100) }, trail.SnapshotForReturn(trail.Leg));
        await Reach(120);
        Assert.False(trail.IsContinuous);
        var next = Assert.IsType<ExpBreadcrumbTrail>(Trail);
        Assert.Equal(new Vector2(120, 100), next.Leg.Base);
        Assert.Equal(new Vector2(140, 100), next.Leg.Target);
        Assert.Equal(0, next.AttackCount);
    }

    [Theory]
    [InlineData("map")]
    [InlineData("route")]
    [InlineData("teleport")]
    [InlineData("stop")]
    public async Task TransitionsInvalidateRecordedHistory(string transition)
    {
        await Reach(100);
        var trail = Assert.IsType<ExpBreadcrumbTrail>(Trail);
        Sample(104);
        Combat(5000);
        Assert.NotEmpty(trail.SnapshotForReturn(trail.Leg));
        switch (transition)
        {
            case "map": _map++; Sample(105); break;
            case "route": _movement.RouteLabel = "different"; Sample(105); break;
            case "teleport": Sample(180); break;
            case "stop": _movement.Stop(); break;
        }
        Assert.Null(Trail);
        Assert.Empty(trail.SnapshotForReturn(trail.Leg));
    }

    [Fact]
    public async Task ResyncWithinSameRoutePreservesTheLastReachedBaseAndCombat()
    {
        await Reach(100);
        Sample(104);
        Combat(5000);
        var trail = Assert.IsType<ExpBreadcrumbTrail>(Trail);
        var original = trail.Leg;
        var queue = (Queue<Waypoint>)Field("_waypoints").GetValue(_movement)!;
        typeof(MovementSystem).GetMethod("RebuildWaypointQueueFromIndex", Private)!
            .Invoke(_movement, [2, queue.Peek(), false]);
        Assert.Same(trail, Trail);
        Assert.Equal(original with { Target = new Vector2(140, 100) }, trail.Leg);
        Assert.Empty(trail.SnapshotForReturn(original));
        Assert.Equal(new Vector2[] { new(104, 100), new(100, 100) }, trail.SnapshotForReturn(trail.Leg));
    }

    [Fact]
    public async Task ArrivalOperationDoesNotReusePreOperationCoordinates()
    {
        var queue = (Queue<Waypoint>)Field("_waypoints").GetValue(_movement)!;
        var path = (List<Waypoint>)Field("_initialPath").GetValue(_movement)!;
        var first = path[0];
        first.OnArrivalOperation = "EtanaRepotUnstuck";
        path[0] = first;
        queue.Clear();
        foreach (var point in path)
            queue.Enqueue(point);
        await Reach(100);
        Assert.Null(Trail);
        await Reach(120);
        Assert.Equal(new Vector2(120, 100), Trail!.Leg.Base);
    }

    [Fact]
    public async Task TravelOnlyRecordsLegsWithCombatEnabled()
    {
        _movement.ExpHuntLoopMode = false;
        _movement.LoopPath = false;
        var path = (List<Waypoint>)Field("_initialPath").GetValue(_movement)!;
        path[1] = path[1] with { Mode = BotMode.OnlyMove };
        path[2] = path[2] with { Mode = BotMode.MoveAndAttackAndLoot };
        var queue = (Queue<Waypoint>)Field("_waypoints").GetValue(_movement)!;
        queue.Clear();
        foreach (var point in path)
            queue.Enqueue(point);

        await Reach(100);
        Assert.Null(Trail);
        await Reach(120);
        Sample(124);
        Combat(5000);
        Assert.Equal(new Vector2(120, 100), Trail!.Leg.Base);
        Assert.Equal(1, Trail.AttackCount);
    }

    [Fact]
    public async Task NonExpLoopDoesNotRecordCombat()
    {
        _movement.ExpHuntLoopMode = false;
        await Reach(100);
        Sample(104);
        Assert.Equal(CombatAction.Attack, Combat(5000));
        Assert.Null(Trail);
    }
}
