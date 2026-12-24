using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests;

public sealed partial class ExpBreadcrumbIntegrationTests
{
    private Action<float>? _walkStep;
    private Waypoint Next => ((Queue<Waypoint>)Field("_waypoints").GetValue(_movement)!).Peek();
    private object? Invoke(string method, params object[] args) =>
        typeof(MovementSystem).GetMethod(method, Private)!.Invoke(_movement, args);

    private Task<bool> Dispatch(CancellationToken token = default) =>
        (Task<bool>)Invoke("DispatchPendingExpReturnAsync", token)!;

    [Fact]
    public async Task TravelCombatBeforeFirstArrivalRetracesStartAndRestoresSkippedTarget()
    {
        _movement.LoopPath = _movement.ExpHuntLoopMode = false;
        Sample(90);
        Field("_expContextSampleUsable").SetValue(_movement, false);
        Invoke("BeginTravelStartTrail", 90f, 100f);
        Assert.Null(Trail);
        Sample(90);
        Invoke("BeginTravelStartTrail", 90f, 100f);
        Sample(94);
        Combat(5000);
        Sample(94, 104);
        Combat(0);
        Invoke("RebuildWaypointQueueFromIndex", 1, Next, false);
        Combat(5001);
        Combat(0);
        Invoke("RebuildWaypointQueueFromIndex", 2, Next, false);
        Assert.Equal(140f, Next.X);
        Assert.Null(Field("_lastReachedWaypoint").GetValue(_movement));
        await TriggerLimit(false);
        var bearings = new List<float>();
        _walkStep = bearing =>
        {
            bearings.Add(MathF.Round(bearing));
            if (bearings.Count == 1) _y = 100;
            else _x = 90;
        };
        Assert.True(await Dispatch());
        Assert.Equal(new[] { 180f, 270f }, bearings);
        Assert.Equal(100f, Next.X);
        Assert.False(_movement.IsNavigationFailureEscalationRequested);
        Assert.Null(Trail);
        Assert.Null(Field("_lastReachedWaypoint").GetValue(_movement));
        Sample(90);
        Invoke("BeginTravelStartTrail", 90f, 100f);
        Assert.Null(Trail);
    }

    private async Task RecordCorner()
    {
        await Reach(100);
        Sample(104);
        Combat(5000);
        Sample(104, 104);
        Combat(5001);
        Combat(0);
    }

    private async Task TriggerLimit(bool timeout)
    {
        Field("_consecutiveStuckAttempts").SetValue(_movement, 2);
        if (timeout)
        {
            Invoke("EnsureNavigationProgressWaypoint", Next, (float)_x, (float)_y);
            Field("_isMovingForward").SetValue(_movement, true);
            Field("_lastNavigationProgressTime").SetValue(_movement, DateTime.UtcNow.AddSeconds(-20));
            Assert.True(await (Task<bool>)Invoke("UpdateNavigationProgress", Next, (float)_x, (float)_y,
                CancellationToken.None)!);
        }
        else
            Invoke("StartReverseDiagonalRecovery", (float)_x, (float)_y, Next, CancellationToken.None, true);
    }

    private void AssertReleased()
    {
        Assert.False(_movement.Walking);
        Assert.False(_movement.IsWaypointSpecialRecoveryActive);
        Assert.Null(Field("_pendingExpReturn").GetValue(_movement));
        Assert.Equal(120f, Next.X);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task BothLimitsReturnAroundCornerThenResumeCombatAndAdvance(bool timeout, bool huntLoop)
    {
        _movement.LoopPath = _movement.ExpHuntLoopMode = huntLoop;
        await RecordCorner();
        await TriggerLimit(timeout);
        Assert.NotNull(Field("_pendingExpReturn").GetValue(_movement));
        Assert.False(_movement.IsNavigationFailureEscalationRequested);
        var bearings = new List<float>();
        _walkStep = bearing =>
        {
            bearings.Add(bearing);
            if (bearings.Count == 1) _y = 100;
            else _x = 100;
        };
        Assert.True(await Dispatch());
        Assert.Equal(new[] { 180f, 270f }, bearings.Select(b => MathF.Round(b)));
        AssertReleased();
        Assert.False(_movement.IsRecoveryInputOwnershipActive);
        Assert.False(_movement.IsNavigationFailureEscalationRequested);
        Assert.Null(Trail);
        Assert.Equal(0, Field("_consecutiveStuckAttempts").GetValue(_movement));
        Assert.Equal(CombatAction.Attack, Combat(5002));
        await Reach(120);
        Assert.Equal(140f, Next.X);
        Assert.Equal(0, Trail!.AttackCount);
    }

    [Fact]
    public async Task CameraDriftDuringReturnIsCorrectedWithoutRestartingW()
    {
        await Reach(100);
        Sample(105);
        Combat(5000);
        Combat(0);
        await TriggerLimit(false);
        var headings = new List<float>();
        _walkStep = heading =>
        {
            headings.Add(MathF.Round(heading));
            if (headings.Count == 1)
            {
                _x = 104;
                _angle = BitConverter.SingleToInt32Bits(GeometryUtils.ConvertBearingToRadians(90));
            }
            else _x = 100;
        };
        Assert.True(await Dispatch());
        Assert.Equal(new[] { 270f, 270f }, headings);
        Assert.Single(_log, s => s.Contains("Camera yaw changed between recovery updates"));
        Assert.Equal(1, _movement.Presses);
        AssertReleased();
    }

    [Fact]
    public async Task DeferredReturnPreservesTrailAndCannotBeRepeatedOnSameLeg()
    {
        await RecordCorner();
        await TriggerLimit(false);
        var trail = Trail;
        _movement.Foreground = false;
        Assert.True(await Dispatch());
        Assert.Same(trail, Trail);
        Assert.Equal(0, _movement.Presses);
        _movement.Foreground = true;
        _walkStep = _ => { if (_y != 100) _y = 100; else _x = 100; };
        Assert.True(await Dispatch());
        AssertReleased();
        Combat(5010);
        await TriggerLimit(false);
        Assert.True(_movement.IsNavigationFailureEscalationRequested);
        Assert.False(await Dispatch());
        Assert.Single(_log, s => s.Contains("[ExpReturn] Starting"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task StalledCombatCanReturnUnderSameDeferredPostKillRequest(
        bool loseTargetDuringReturn, bool failedTargetRelease)
    {
        using var camera = new WKeyCameraController(_memory, _log.Add);
        using var loot = new LootSystem(_memory, _log.Add);
        Waypoint Point(float x) => new(x, 100, MovementPrecision.Exact, BotMode.MoveAndAttackAndLoot);
        _movement = new SimulatedMovement(_memory, _log.Add, [Point(100), Point(120), Point(140)], camera)
        {
            ExpHuntLoopMode = true, RouteLabel = "test-exp", InternalRepotEnabled = false, LootSystemRef = loot
        };
        await RecordCorner();
        _target = 5001;
        Invoke("ArmMandatoryLootBarrier", LootBarrierReason.PostKill);
        long requestId = _movement.LootBarrier.RequestId;
        typeof(LootSystem).GetMethod("ServiceMandatoryLootRequest", Private)!.Invoke(loot, [true]);
        Invoke("RefreshLootBarrier");
        if (failedTargetRelease)
        {
            Invoke("QueuePostKillTargetRelease", _target, requestId);
            Invoke("FailPostKillTargetRelease", _target, CancellationToken.None);
            Assert.Equal(0, Field("_consecutiveStuckAttempts").GetValue(_movement));
        }
        else
        {
            Assert.True((bool)Invoke("TryBeginCombatRecoveryMovement", "combat unstuck")!);
            await TriggerLimit(false);
        }

        Assert.False(loot.IsCombatRecoveryMovementActiveFor(requestId));
        Assert.Equal(0, _movement.Presses);
        _movement.OnPress = () =>
        {
            Assert.True(loot.IsCombatRecoveryMovementActiveFor(requestId));
            if (loseTargetDuringReturn)
                _target = 0;
        };
        _walkStep = _ => { if (_y != 100) _y = 100; else _x = 100; };

        Assert.True(await Dispatch());

        Assert.Equal(1, _movement.Presses);
        AssertReleased();
        Assert.False(_movement.IsRecoveryInputOwnershipActive);
        Assert.False(loot.IsCombatRecoveryMovementActiveFor(requestId));
        Assert.True(loot.TryGetMandatoryLootRequestStatus(requestId, out var status));
        Assert.Equal(LootRequestState.Deferred, status.State);
        Assert.False(_movement.IsNavigationFailureEscalationRequested);
        Assert.Equal(loseTargetDuringReturn ? 0 : 5001, Field("_postKillTargetReleaseId").GetValue(_movement));
    }

    [Theory]
    [InlineData("map")]
    [InlineData("stop")]
    [InlineData("camera")]
    [InlineData("repot")]
    public async Task InterruptedReturnDoesNotRequestAnotherRepot(string reason)
    {
        await RecordCorner();
        await TriggerLimit(false);
        _walkStep = _ =>
        {
            switch (reason)
            {
                case "map": _map++; break;
                case "stop": _movement.Stop(); break;
                case "camera": _cameraAvailable = false; _y = 100; break;
                case "repot": Field("_waypointRepotRequested").SetValue(_movement, true); break;
            }
        };
        Assert.True(await Dispatch());
        AssertReleased();
        Assert.False(_movement.IsNavigationFailureEscalationRequested);
        Assert.False(_movement.IsReportAndGoBackRequested);
        Assert.False(await Dispatch());
    }

    [Fact]
    public async Task CancelDuringDiagonalReleasesForwardAndKeepsDestination()
    {
        await RecordCorner();
        await TriggerLimit(true);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _movement.OnPress = () => { if (_movement.Presses == 2) cancel.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Dispatch(cancel.Token));
        Assert.Equal(2, _movement.Presses);
        AssertReleased();
        Assert.False(_movement.IsRecoveryInputOwnershipActive);
        Assert.False(_movement.IsNavigationFailureEscalationRequested);
    }

    [Fact]
    public async Task BlockedCornerTriesBothDiagonalsThenEscalatesExactlyOnce()
    {
        await RecordCorner();
        await TriggerLimit(false);
        Assert.True(await Dispatch());
        AssertReleased();
        Assert.True(_movement.IsNavigationFailureEscalationRequested);
        Assert.False(await Dispatch());
        Assert.Equal(2, _log.Count(s => s.Contains("[ExpReturn] Local unstuck")));
        Assert.Single(_log, s => s.Contains("[NavigationFailure] Escalating"));
    }

    [Fact]
    public async Task ReturnResumesWhenOnlyTheSecondDiagonalClearsTheCorner()
    {
        await RecordCorner();
        await TriggerLimit(false);
        bool clearedCorner = false;
        _walkStep = heading =>
        {
            switch (MathF.Round(heading))
            {
                case 45: clearedCorner = true; break;
                case 180 when clearedCorner: _y = 100; break;
                case 270 when clearedCorner: _x = 100; break;
            }
        };

        Assert.True(await Dispatch());

        Assert.True(clearedCorner);
        AssertReleased();
        Assert.False(_movement.IsNavigationFailureEscalationRequested);
        Assert.Contains(_log, s => s.Contains("[ExpReturn] Arrived"));
    }

    [Fact]
    public async Task InternalLowPotionsInterruptWithoutNavigationEscalation()
    {
        await RecordCorner();
        _movement.InternalRepotEnabled = true;
        await TriggerLimit(false);
        Assert.True(await Dispatch());
        AssertReleased();
        Assert.Contains(_log, s => s.Contains("Low potions"));
        Assert.False(_movement.IsReportAndGoBackRequested);
        Assert.False(_movement.IsNavigationFailureEscalationRequested);
    }

    [Theory]
    [InlineData("no base")]
    [InlineData("no combat")]
    [InlineData("city")]
    public async Task NoUsableTrailUsesOriginalEscalation(string reason)
    {
        if (reason != "no base") await Reach(100);
        Sample(104);
        if (reason != "no combat") Combat(5000);
        if (reason == "city") Field("_expTrailInCity").SetValue(_movement, true);
        await TriggerLimit(false);
        Assert.True(_movement.IsNavigationFailureEscalationRequested);
        Assert.False(await Dispatch());
        Assert.Equal(0, _movement.Presses);
    }
}
