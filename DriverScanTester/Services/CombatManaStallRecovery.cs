namespace DriverScanTester.Services
{
    /// <summary>Tracks a no-mana sequence across combat retries and waypoint changes.</summary>
    internal sealed class CombatManaStallRecovery
    {
        internal const int RequiredRepositions = 2;
        internal const int RequiredTargets = 2;
        private int _firstStalledTarget;
        private int _lastStalledTarget;

        internal int Repositions { get; private set; }
        internal int StalledTargets { get; private set; }
        internal int ConsecutiveStallsOnTarget { get; private set; }
        internal bool BacktrackCompleted { get; private set; }

        internal void RecordReposition(float displacement)
        {
            if (_firstStalledTarget > 0 && displacement >= BotConstants.Combat.CombatManaStuckMoveProgressUnits &&
                Repositions < RequiredRepositions)
                Repositions++;
        }

        internal bool RecordStalledAttack(int targetId)
        {
            if (targetId != _lastStalledTarget)
                ConsecutiveStallsOnTarget = 0;
            _lastStalledTarget = targetId;
            ConsecutiveStallsOnTarget++;

            if (_firstStalledTarget == 0)
            {
                _firstStalledTarget = targetId;
                StalledTargets = 1;
            }
            else if (targetId != _firstStalledTarget)
            {
                StalledTargets = RequiredTargets;
            }

            return StalledTargets == RequiredTargets;
        }

        internal void ResetConsecutiveStalls() => ConsecutiveStallsOnTarget = 0;

        internal void CompleteBacktrack()
        {
            ResetObservations();
            BacktrackCompleted = true;
        }

        internal void ResetObservations()
        {
            _firstStalledTarget = 0;
            _lastStalledTarget = 0;
            ResetConsecutiveStalls();
            Repositions = 0;
            StalledTargets = 0;
        }

        internal void Reset()
        {
            ResetObservations();
            BacktrackCompleted = false;
        }
    }
}
