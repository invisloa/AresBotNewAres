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
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothLimitsReturnAroundCornerThenResumeCombatAndAdvance(bool timeout)
    {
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
    public async Task BlockedCornerDoesOneDiagonalAndEscalatesExactlyOnce()
    {
        await RecordCorner();
        await TriggerLimit(false);
        Assert.True(await Dispatch());
        AssertReleased();
        Assert.True(_movement.IsNavigationFailureEscalationRequested);
        Assert.False(await Dispatch());
        Assert.Single(_log, s => s.Contains("[ExpReturn] Local unstuck"));
        Assert.Single(_log, s => s.Contains("[NavigationFailure] Escalating"));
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
