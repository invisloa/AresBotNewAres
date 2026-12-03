namespace DriverScanTester.Services
{
    /// <summary>Tracks a no-mana sequence across combat retries and waypoint changes.</summary>
    internal sealed class CombatManaStallRecovery
    {
        internal const int RequiredChanges = 3;
        private int _lastStalledTarget;

        internal int Repositions { get; private set; }
        internal int TargetChanges { get; private set; }

        internal void RecordReposition(float displacement)
        {
            if (_lastStalledTarget > 0 && displacement >= BotConstants.Combat.CombatManaStuckMoveProgressUnits &&
                Repositions < RequiredChanges)
                Repositions++;
        }

        internal bool RecordStalledAttack(int targetId)
        {
            if (_lastStalledTarget > 0 && targetId != _lastStalledTarget && TargetChanges < RequiredChanges)
                TargetChanges++;
            _lastStalledTarget = targetId;
            return Repositions == RequiredChanges && TargetChanges == RequiredChanges;
        }

        internal void Reset()
        {
            _lastStalledTarget = 0;
            Repositions = 0;
            TargetChanges = 0;
        }
    }
}
