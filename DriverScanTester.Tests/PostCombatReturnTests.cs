using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests;

public sealed partial class ExpBreadcrumbIntegrationTests
{
    private void ExtendRoute(int destinationIndex, bool huntLoop, int operationIndex = -1)
    {
        _movement.LoopPath = _movement.ExpHuntLoopMode = huntLoop;
        var path = (List<Waypoint>)Field("_initialPath").GetValue(_movement)!;
        var queue = (Queue<Waypoint>)Field("_waypoints").GetValue(_movement)!;
        for (int i = path.Count; i <= 45; i++)
        {
            var point = new Waypoint(i == destinationIndex ? 110 : 200 + i, 110,
                MovementPrecision.Exact, BotMode.MoveAndAttack, isOperationStep: i == operationIndex);
            path.Add(point);
            queue.Enqueue(point);
        }
    }

    private Task<bool> CheckJump() =>
        (Task<bool>)Invoke("TryReturnBeforeRouteResyncAsync", CancellationToken.None)!;

    [Theory]
    [InlineData(30, false, false)]
    [InlineData(31, false, true)]
    [InlineData(31, true, true)]
    [InlineData(43, false, true)]
    public async Task JumpFromLastReachedPointRetracesOnlyTheFight(int jump, bool huntLoop, bool shouldReturn)
    {
        ExtendRoute(jump, huntLoop);
        await Reach(100);
        Sample(105);
        Invoke("MarkRouteResumeAfterCombat", "DoT attack");
        Sample(110);
        Invoke("MarkRouteResumeAfterCombat", "Attack");
        Sample(110, 110);
        var bearings = new List<float>();
        _walkStep = heading =>
        {
            bearings.Add(MathF.Round(heading));
            if (_y == 110) _y = 100;
            else _x = 105;
        };
        Assert.Equal(shouldReturn, await CheckJump());
        Assert.Equal(shouldReturn ? new[] { 180f, 270f } : Array.Empty<float>(), bearings);
        Assert.Equal(!shouldReturn, Field("_routeResyncPendingAfterCombat").GetValue(_movement));
        Assert.Equal(120f, Next.X);
        Assert.False(_movement.Walking);
        Assert.False(_movement.IsRecoveryInputOwnershipActive);
    }

    [Fact]
    public async Task JumpBackwardsAlsoReturnsToPreFightPosition()
    {
        ExtendRoute(40, false);
        Invoke("RebuildWaypointQueueFromIndex", 40, Next, false);
        Sample(110, 110);
        Assert.True(await (Task<bool>)Invoke("AdvanceReachedWaypoints", 110f, 110f, CancellationToken.None)!);
        Sample(111, 110);
        Invoke("MarkRouteResumeAfterCombat", "Attack");
        Sample(100);
        _walkStep = _ => { _x = 111; _y = 110; };
        Assert.True(await CheckJump());
        Assert.Single(_log, s => s.Contains("WP#41 -> nearest WP#1"));
        Assert.Equal(241f, Next.X);
    }

    [Fact]
    public async Task StandaloneOperationDoesNotCountTowardsThirtyWaypoints()
    {
        ExtendRoute(31, false, operationIndex: 12);
        await Reach(100);
        Invoke("MarkRouteResumeAfterCombat", "Attack");
        Sample(110, 110);
        Assert.False(await CheckJump());
        Assert.Equal(0, _movement.Presses);
    }

    [Fact]
    public async Task MapChangeDiscardsTheOldFightPosition()
    {
        ExtendRoute(44, false);
        Sample(97);
        Invoke("MarkRouteResumeAfterCombat", "Attack");
        _map++;
        Sample(110, 110);
        Assert.False(await CheckJump());
        Assert.Equal(0, _movement.Presses);
    }

    [Fact]
    public async Task FightBeforeFirstArrivalUsesPlayerPositionAndWaitsForForeground()
    {
        ExtendRoute(44, false);
        Sample(97);
        Invoke("MarkRouteResumeAfterCombat", "Attack");
        Sample(110, 110);
        _movement.Foreground = false;
        Assert.True(await CheckJump());
        Assert.Equal(0, _movement.Presses);
        _movement.Foreground = true;
        _walkStep = _ => { _x = 97; _y = 100; };
        Assert.True(await CheckJump());
        Assert.Equal(1, _movement.Presses);
        Assert.Equal(100f, Next.X);
        Assert.Contains(_log, s => s.Contains("[PostCombatReturn] Arrived"));
    }
}
