using System.Numerics;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests;

public sealed class ExpTrailReturnTests
{
    [Fact]
    public void RoundedSamplesUseOneHeadingWithoutSkippingTheCorner()
    {
        var path = new ExpTrailReturn([new(0, 0), new(2, 1), new(3, 1), new(5, 2), new(5, 7)]);
        foreach (var position in new Vector2[] { new(0, 0), new(1, 0), new(2, 1), new(3, 1) })
        {
            Assert.Equal(ExpReturnStep.Walk, path.Update(position, TimeSpan.Zero));
            Assert.Equal(new Vector2(5, 2), path.SteeringTarget(position));
            float heading = GeometryUtils.GetBearingToTargetDeg(0, 0, 5, 2);
            Assert.True(MovementSystem.RecoveryHeadingReaches(heading, path.Target - position));
            Assert.True(MovementSystem.RecoveryHeadingReaches(heading, path.SteeringTarget(position) - position));
        }
        Assert.Equal(ExpReturnStep.Walk, path.Update(new(5, 2), TimeSpan.FromSeconds(1)));
        Assert.Equal(new Vector2(5, 7), path.SteeringTarget(new(5, 2)));
        Assert.False(MovementSystem.RecoveryHeadingReaches(90, new(0, 5)));
        Assert.False(MovementSystem.RecoveryHeadingReaches(90, new(-2, 0)));
    }

    [Fact]
    public void SteeringCannotLookPastATurnBack()
    {
        var path = new ExpTrailReturn([new(0, 0), new(3, 0), new(2, 0), new(5, 0)]);
        path.Update(Vector2.Zero, TimeSpan.Zero);
        Assert.Equal(new Vector2(3, 0), path.SteeringTarget(Vector2.Zero));
    }

    [Fact]
    public void CornerAndOriginMustBeReachedInOrder()
    {
        var path = new ExpTrailReturn([new(5, 5), new(5, 0), Vector2.Zero]);
        Assert.Equal(ExpReturnStep.Walk, path.Update(new(5, 5), TimeSpan.Zero));
        Assert.Equal(new Vector2(5, 0), path.Target);
        Assert.Equal(ExpReturnStep.Walk, path.Update(Vector2.Zero, TimeSpan.FromSeconds(1)));
        Assert.Equal(new Vector2(5, 0), path.Target);
        Assert.Equal(ExpReturnStep.Walk, path.Update(new(5, 0), TimeSpan.FromSeconds(2)));
        Assert.Equal(ExpReturnStep.Arrived, path.Update(Vector2.Zero, TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void OnlyProgressTowardCurrentPointResetsStallTimer()
    {
        var path = new ExpTrailReturn([new(10, 0), Vector2.Zero]);
        Assert.Equal(ExpReturnStep.Walk, path.Update(new(10, 0), TimeSpan.Zero));
        Assert.Equal(ExpReturnStep.Walk, path.Update(new(8, 0), TimeSpan.FromSeconds(4)));
        Assert.Equal(ExpReturnStep.Walk, path.Update(new(7.9f, 0), TimeSpan.FromSeconds(8)));
        Assert.Equal(ExpReturnStep.Unstuck, path.Update(new(9, 0), TimeSpan.FromSeconds(9)));
        path.ResumeAfterUnstuck();
        Assert.Equal(ExpReturnStep.Walk, path.Update(new(9, 0), TimeSpan.FromSeconds(10)));
        Assert.Equal(ExpReturnStep.Unstuck, path.Update(new(9, 0), TimeSpan.FromSeconds(15)));
        path.ResumeAfterUnstuck();
        Assert.Equal(ExpReturnStep.Walk, path.Update(new(9, 0), TimeSpan.FromSeconds(16)));
        Assert.Equal(ExpReturnStep.Blocked, path.Update(new(9, 0), TimeSpan.FromSeconds(21)));
    }

    [Theory]
    [InlineData(3, 0, true)]
    [InlineData(4, 0, false)]
    [InlineData(2, 1, false)]
    [InlineData(1, 0, false)]
    public void SkipOnlyOneNearbyStraightSampleAfterUnstuck(int x, int y, bool allowed)
    {
        var path = new ExpTrailReturn([Vector2.Zero, new(2, 0), new(x, y), new(8, 0)]);
        path.Update(Vector2.Zero, TimeSpan.Zero);
        Assert.Equal(ExpReturnStep.Unstuck, path.Update(Vector2.Zero, TimeSpan.FromSeconds(5)));
        path.ResumeAfterUnstuck();
        path.Update(Vector2.Zero, TimeSpan.FromSeconds(6));
        Assert.Equal(ExpReturnStep.Unstuck, path.Update(Vector2.Zero, TimeSpan.FromSeconds(11)));
        path.ResumeAfterUnstuck();
        path.Update(Vector2.Zero, TimeSpan.FromSeconds(12));
        Assert.Equal(allowed ? ExpReturnStep.Walk : ExpReturnStep.Blocked,
            path.Update(Vector2.Zero, TimeSpan.FromSeconds(17)));
        Assert.Equal(allowed ? 2 : 1, path.Index);
    }

    [Fact]
    public void GlobalTimeoutStillAppliesAfterProgressAndUnstuck()
    {
        var path = new ExpTrailReturn([new(90, 0), Vector2.Zero]);
        for (int i = 0; i < 55; i++)
            Assert.Equal(ExpReturnStep.Walk, path.Update(new(90 - i, 0), TimeSpan.FromSeconds(i)));
        Assert.Equal(ExpReturnStep.Unstuck, path.Update(new(36, 0), TimeSpan.FromSeconds(59)));
        path.ResumeAfterUnstuck();
        Assert.Equal(ExpReturnStep.TimedOut, path.Update(new(34, 0), TimeSpan.FromSeconds(60)));
    }
}
