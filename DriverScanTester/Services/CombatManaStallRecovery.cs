namespace DriverScanTester.Services
{
    /// <summary>Tracks a no-mana sequence across combat retries and waypoint changes.</summary>
    internal sealed class CombatManaStallRecovery
    {
        internal const int RequiredRepositions = 2;
        internal const int RequiredTargets = 2;
        private int _firstStalledTarget;

        internal int Repositions { get; private set; }
        internal int StalledTargets { get; private set; }

        internal void RecordReposition(float displacement)
        {
            if (_firstStalledTarget > 0 && displacement >= BotConstants.Combat.CombatManaStuckMoveProgressUnits &&
                Repositions < RequiredRepositions)
                Repositions++;
        }

        internal bool RecordStalledAttack(int targetId)
        {
            if (_firstStalledTarget == 0)
            {
                _firstStalledTarget = targetId;
                StalledTargets = 1;
            }
            else if (targetId != _firstStalledTarget)
            {
                StalledTargets = RequiredTargets;
            }

            return Repositions == RequiredRepositions && StalledTargets == RequiredTargets;
        }

        internal void Reset()
        {
            _firstStalledTarget = 0;
            Repositions = 0;
            StalledTargets = 0;
        }
    }
}
