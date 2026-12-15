using System.Numerics;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests;

public sealed class ExpBreadcrumbTrailTests
{
    private static readonly ExpRouteLeg Leg = new("exp", 35, new(-1, 0), new(20, 20));
    private static ExpBreadcrumbTrail Start() => new(Leg, Vector2.Zero, maxObservationStep: 5);

    [Theory]
    [InlineData(49, false)]
    [InlineData(51, true)]
    public void TurnThresholdControlsWhetherVertexIsPreserved(int degrees, bool expected)
    {
        var trail = Start();
        trail.Observe(Vector2.Zero, TrailEvent.AttackStarted);
        var vertex = new Vector2(3, 0);
        trail.Observe(vertex);
        float angle = degrees * MathF.PI / 180;
        trail.Observe(vertex + new Vector2(MathF.Cos(angle), MathF.Sin(angle)));
        Assert.Equal(expected, trail.SnapshotForReturn(Leg).Contains(vertex));
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void NearbyTurnsDoNotCreateExtraSamples(int spacing, bool expected)
    {
        var trail = Start();
        trail.Observe(Vector2.Zero, TrailEvent.AttackStarted);
        trail.Observe(new(3, 0));
        trail.Observe(new(3, spacing));
        trail.Observe(new(4, spacing));
        var snapshot = trail.SnapshotForReturn(Leg);
        Assert.Contains(new Vector2(3, 0), snapshot);
        Assert.Equal(expected, snapshot.Contains(new Vector2(3, spacing)));
    }

    [Fact]
    public void ReturnPreservesCornerBetweenSamplesAndActualArrival()
    {
        var trail = Start();
        trail.Observe(new(2, 0), TrailEvent.AttackStarted);
        trail.Observe(new(5, 0));
        trail.Observe(new(5, 1));
        trail.Observe(new(5, 2), TrailEvent.AttackStarted);
        trail.Observe(new(5, 3), TrailEvent.CombatEnded);
        trail.Observe(new(5, 4));

        var snapshot = trail.SnapshotForReturn(Leg);
        trail.Observe(new(5, 6));
        trail.Invalidate();
        Assert.Equal(new Vector2[] { new(5, 4), new(5, 3), new(5, 2), new(5, 0),
            new(2, 0), Vector2.Zero }, snapshot);
        Assert.Empty(trail.SnapshotForReturn(Leg));
    }

    [Fact]
    public void RepeatedAttacksAndJitterDoNotDuplicatePositions()
    {
        var trail = Start();
        trail.Observe(Vector2.Zero, TrailEvent.AttackStarted);
        trail.Observe(new(0.01f, 0), TrailEvent.AttackStarted);
        trail.Observe(Vector2.Zero, TrailEvent.CombatEnded);
        Assert.Equal(2, trail.AttackCount);
        Assert.Equal(1, trail.Count);
        Assert.Empty(trail.SnapshotForReturn(Leg));
        trail.Observe(new(1, 0));
        trail.Observe(new(2, 0));
        Assert.Equal(1, trail.Count);
        trail.Observe(new(3, 0));
        trail.Observe(new(5, 0));
        Assert.Equal(1, trail.Count);
        trail.Observe(new(6, 0));
        Assert.Equal(2, trail.Count);
        Assert.Equal(2, trail.SnapshotForReturn(Leg).Count);
    }

    [Fact]
    public void ReturnRequiresCombatAndMatchingLeg()
    {
        var trail = Start();
        trail.Observe(new(3, 0));
        Assert.Empty(trail.SnapshotForReturn(Leg));
        trail.Observe(new(3, 0), TrailEvent.AttackStarted);
        Assert.Empty(trail.SnapshotForReturn(Leg with { RouteId = "other" }));
        Assert.Empty(trail.SnapshotForReturn(Leg with { MapId = 36 }));
        Assert.Empty(trail.SnapshotForReturn(Leg with { Target = Vector2.One }));
        Assert.Empty(trail.SnapshotForReturn(Leg with { Base = Vector2.One }));
        Assert.Equal(2, trail.SnapshotForReturn(Leg).Count);
    }

    [Fact]
    public void InvalidReadsAreIgnoredAndDiscontinuityCannotBeRepairedByLaterSamples()
    {
        var trail = Start();
        trail.Observe(new(float.NaN, 0), TrailEvent.AttackStarted);
        trail.Observe(new(0, float.PositiveInfinity));
        Assert.Equal(0, trail.AttackCount);
        trail.Observe(new(3, 0), TrailEvent.AttackStarted);
        Assert.NotEmpty(trail.SnapshotForReturn(Leg));
        trail.Observe(new(9, 0));
        trail.Observe(new(4, 0));
        Assert.False(trail.IsContinuous);
        Assert.Empty(trail.SnapshotForReturn(Leg));
    }

    [Fact]
    public void CompactionKeepsBaseCornerAndReversalWithinCapacity()
    {
        var trail = Start();
        trail.Observe(Vector2.Zero, TrailEvent.AttackStarted);
        for (int i = 1; i <= 300; i++)
            trail.Observe(new(3 * i, 0));
        trail.Observe(new(897, 0));
        for (int i = 1; i <= 300; i++)
            trail.Observe(new(897, 3 * i));

        var snapshot = trail.SnapshotForReturn(Leg);
        Assert.Equal(200, snapshot.Count);
        Assert.Equal(new Vector2(897, 900), snapshot[0]);
        Assert.Contains(new Vector2(897, 0), snapshot);
        Assert.Contains(new Vector2(900, 0), snapshot);
        Assert.Equal(Vector2.Zero, snapshot[^1]);
    }

    [Fact]
    public void TooManyCornersRejectsTrailInsteadOfCuttingThroughObstacles()
    {
        var trail = Start();
        trail.Observe(Vector2.Zero, TrailEvent.AttackStarted);
        for (int i = 1; i <= 201; i++)
            trail.Observe(new(3 * i, 3 * (i % 2)));
        Assert.False(trail.IsContinuous);
        Assert.Equal(200, trail.Count);
        Assert.Empty(trail.SnapshotForReturn(Leg));
    }
}
