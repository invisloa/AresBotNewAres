using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests;

public sealed class ExpCombatContextTrackerTests
{
    [Fact]
    public void FallingHpWhileTabFindsNothingReturnsAlongTheActualTrail()
    {
        var tracker = new ExpCombatContextTracker();
        var anchor = Player(195, 547);
        tracker.ConfirmCombat(anchor, At(0));
        tracker.TrackPosition(Player(187, 549), At(1));
        tracker.TrackPosition(Player(181, 555), At(2));
        var turn = Player(177, 562);
        tracker.TrackPosition(turn, At(3));

        Assert.Equal(0, tracker.ObserveSearch(turn, At(3), 1230, 2160));
        tracker.RecordTabAttempt(At(3));
        Assert.Equal(0, tracker.ObserveSearch(Player(174, 569), At(4), 1286, 2160));
        tracker.RecordTabAttempt(At(4));
        Assert.Equal(0, tracker.ObserveSearch(Player(172, 575), At(5), 1286, 2160));
        Assert.Equal(47, tracker.ObserveSearch(Player(171, 581), At(6), 1239, 2160));

        Assert.Equal(new[] { turn, Player(181, 555), Player(187, 549), anchor }, tracker.BuildReturnTrail());
    }

    [Fact]
    public void StableHpOrOneTabAttemptDoesNotTriggerAReturn()
    {
        var tracker = new ExpCombatContextTracker();
        Assert.Equal(0, tracker.ObserveSearch(Player(0, 0), At(0), 1800, 2160));
        tracker.RecordTabAttempt(At(0));
        Assert.Equal(0, tracker.ObserveSearch(Player(8, 0), At(1), 1700, 2160));
        tracker.ResetSearch();

        Assert.Equal(0, tracker.ObserveSearch(Player(8, 0), At(1), 1700, 2160));
        for (int i = 2; i < 10; i++)
        {
            tracker.RecordTabAttempt(At(i - 1));
            Assert.Equal(0, tracker.ObserveSearch(Player((short)(i * 8), 0), At(i), 1700, 2160));
        }
    }

    [Fact]
    public void AGapOrUnreadableHpDiscardsTheOldDamageEvidence()
    {
        var tracker = new ExpCombatContextTracker();
        tracker.ObserveSearch(Player(0, 0), At(0), 1800, 2160);
        tracker.RecordTabAttempt(At(0));
        tracker.RecordTabAttempt(At(0));
        Assert.Equal(0, tracker.ObserveSearch(Player(20, 0), At(3), 1700, 2160));
        tracker.RecordTabAttempt(At(3));
        tracker.RecordTabAttempt(At(3));
        Assert.Equal(0, tracker.ObserveSearch(Player(26, 0), At(4), null, 2160));
        Assert.Equal(0, tracker.ObserveSearch(Player(32, 0), At(5), 1500, 2160));
    }

    [Fact]
    public void GradualDamageOutsideTheWindowDoesNotTriggerAReturn()
    {
        var tracker = new ExpCombatContextTracker();
        tracker.ObserveSearch(Player(0, 0), At(0), 1800, 2160);

        for (short second = 1; second <= 10; second++)
        {
            tracker.RecordTabAttempt(At(second - 1));
            Assert.Equal(0, tracker.ObserveSearch(Player(second, 0), At(second), 1800 - second * 7, 2160));
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ExpiredMovementOrTabsCannotCombineWithFreshDamage(bool keepMoving, bool keepPressingTab)
    {
        var tracker = new ExpCombatContextTracker();
        tracker.ObserveSearch(Player(0, 0), At(0), 1800, 2160);
        tracker.RecordTabAttempt(At(0));
        tracker.ObserveSearch(Player(4, 0), At(1), 1800, 2160);
        tracker.RecordTabAttempt(At(1));
        tracker.ObserveSearch(Player(8, 0), At(2), 1800, 2160);

        for (short second = 3; second <= 10; second++)
        {
            if (keepPressingTab)
                tracker.RecordTabAttempt(At(second - 1));
            short x = keepMoving ? (short)(second * 4) : (short)8;
            int hp = second == 10 ? 1700 : 1800;
            Assert.Equal(0, tracker.ObserveSearch(Player(x, 0), At(second), hp, 2160));
        }
    }

    [Fact]
    public void TwoPressesBeforeTheSameSelectionSampleCountAsOnlyOneFailedAttempt()
    {
        var tracker = new ExpCombatContextTracker();
        tracker.ObserveSearch(Player(0, 0), At(0), 1800, 2160);
        tracker.RecordTabAttempt(At(0));
        tracker.RecordTabAttempt(At(0));

        Assert.Equal(0, tracker.ObserveSearch(Player(6, 0), At(1), 1700, 2160));
        tracker.RecordTabAttempt(At(1));
        Assert.Equal(100, tracker.ObserveSearch(Player(10, 0), At(2), 1700, 2160));
    }

    [Fact]
    public void ManaDropDuringRunningOrIdleCannotConfirmExpCombat()
    {
        var combat = new CombatHandler(_ => { });
        combat.NotifyAttackInputPressed(500);
        combat.ObserveMana(480, 127);
        combat.ObserveMana(460, 125);
        Assert.Equal(0, combat.VerifiedAttackManaSpendCount);
        Assert.True(combat.AttackManaObserved);

        combat.ObserveMana(440, 137);
        Assert.Equal(1, combat.VerifiedAttackManaSpendCount);
        combat.ObserveMana(420, 139);
        Assert.Equal(2, combat.VerifiedAttackManaSpendCount);
        combat.ObserveMana(400, 90);
        Assert.Equal(3, combat.VerifiedAttackManaSpendCount);
    }

    [Fact]
    public void EmptySearchSurvivesBriefStopsAndMissingHp()
    {
        var tracker = new ExpCombatContextTracker();
        tracker.ObserveSearch(Player(0, 0), At(0), null, 0);
        for (short second = 1; second <= 75; second++)
        {
            if (second is 50 or 51)
                continue;
            tracker.ObserveSearch(Player((short)(second * 7), 0), At(second), null, 0);
            tracker.RecordTabAttempt(At(second));
        }

        Assert.Equal(At(75), tracker.EmptySearchWithProgress);
        tracker.ObserveSearch(Player(570, 0), At(81), null, 0);
        Assert.Equal(TimeSpan.Zero, tracker.EmptySearchWithProgress);
    }

    [Fact]
    public void EmptySearchTimerRestartsWhenTheWaypointModeChanges()
    {
        var tracker = new ExpCombatContextTracker();
        for (short second = 0; second <= 10; second++)
        {
            tracker.ObserveSearch(Player((short)(second * 7), 0), At(second), null, 0,
                trackEmptySearch: second != 7);
            tracker.RecordTabAttempt(At(second));
        }

        Assert.Equal(At(2), tracker.EmptySearchWithProgress);
    }

    [Fact]
    public void LongReturnGetsAProportionalBudgetWithAnUpperBound()
    {
        var origin = Player(0, 0);
        Assert.Equal(At(45), MovementSystem.ExpContextReturnBudget(origin, new[] { Player(10, 0) }));
        Assert.Equal(At(135), MovementSystem.ExpContextReturnBudget(origin, new[] { Player(300, 0), Player(300, 300) }));
        Assert.Equal(At(150), MovementSystem.ExpContextReturnBudget(origin, new[] { Player(1_000, 0) }));
    }

    [Theory]
    [InlineData(0, 4, false, 2)]
    [InlineData(4, 0, false, 3)]
    [InlineData(4, 0, true, 2)]
    [InlineData(0, 4, true, 1)]
    [InlineData(2, 4, false, 2)]
    public void ResumingAfterReturnKeepsArrivalOperationsInOrder(int current, int candidate, bool backward, int expected)
    {
        var path = new Waypoint[5];
        path[2] = new Waypoint { OnArrivalOperation = "Wait" };

        Assert.Equal(expected, MovementSystem.ConstrainExpContextResumeIndex(path, current, candidate, backward));
    }

    [Fact]
    public void ResumingBeforeAStandaloneOperationKeepsItsApproachWaypoint()
    {
        var path = new Waypoint[5];
        path[2] = new Waypoint { IsOperationStep = true, OnArrivalOperation = "Wait" };

        Assert.Equal(1, MovementSystem.ConstrainExpContextResumeIndex(path, 0, 4, backward: false));
        Assert.Equal(3, MovementSystem.ConstrainExpContextResumeIndex(path, 4, 0, backward: true));
    }

    [Theory]
    [InlineData(46, 1, 7, 1)]
    [InlineData(45, 2, 7, 1)]
    [InlineData(45, 1, 60, 1)]
    [InlineData(45, 1, 7, 121)]
    public void PreviousAnchorCannotLeadThroughATransition(int map, int playerBase, short x, int elapsed)
    {
        var tracker = new ExpCombatContextTracker();
        tracker.ConfirmCombat(Player(0, 0), At(0));

        tracker.TrackPosition(Player(x, 0, map, (ulong)playerBase), At(elapsed));

        Assert.Null(tracker.Anchor);
        Assert.Empty(tracker.BuildReturnTrail());
    }

    private static TimeSpan At(int seconds) => TimeSpan.FromSeconds(seconds);

    private static PlayerStateSnapshot Player(short x, short y, int map = 45, ulong playerBase = 1)
        => new(true, playerBase, true, map, true, x, y, DateTime.UnixEpoch);
}
