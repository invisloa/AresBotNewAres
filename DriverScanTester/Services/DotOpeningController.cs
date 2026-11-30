using System;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    internal enum DotOpeningPhase
    {
        Inactive,
        OpeningWithSkill4,
        MainAttackWithSkill3
    }

    internal sealed class DotOpeningController(Action<string> log)
    {
        internal const int CastStallTimeoutMs = 3000;

        private DateTime? _lastCastProgressAt;
        private DateTime? _timedHoldStartedAt;
        private TimeSpan _remaining;
        private bool _castConfirmed;
        private short? _lastMana;
        private (float X, float Y)? _movementAnchor;

        public DotOpeningPhase Phase { get; private set; }
        public int ActiveTargetId { get; private set; }
        public PlayerClass ActiveClass { get; private set; } = PlayerClass.Unknown;
        public bool IsOpeningActive => Phase == DotOpeningPhase.OpeningWithSkill4;
        public bool IsMainAttackActive => Phase == DotOpeningPhase.MainAttackWithSkill3;
        public bool OwnsAttackSequence => Phase != DotOpeningPhase.Inactive;
        public bool IsWaitingForManaDrop => !_castConfirmed && _lastCastProgressAt.HasValue;

        public void BeginEncounter(int targetId, PlayerClass playerClass, int durationMs)
        {
            int previousTargetId = ActiveTargetId;
            Phase = DotOpeningPhase.OpeningWithSkill4;
            ActiveTargetId = targetId;
            ActiveClass = playerClass;
            _remaining = TimeSpan.FromMilliseconds(durationMs);
            ResetHold();
            _castConfirmed = false;

            if (previousTargetId > 0 && previousTargetId != targetId)
                log($"[DoT] Target changed {previousTargetId} -> {targetId}, new opening");
            else
                log($"[DoT] New target={targetId}, starting opening sequence");
        }

        public void StartHold(DateTime now, short? manaBeforeKeyDown, (float X, float Y)? position)
        {
            _lastCastProgressAt = now;
            _lastMana = manaBeforeKeyDown;
            _movementAnchor = position;
            _timedHoldStartedAt = _castConfirmed ? now : null;
        }

        public void ObserveCastProgress(DateTime now, short? sampledMana, (float X, float Y)? position = null)
        {
            if (!IsWaitingForManaDrop)
                return;

            if (sampledMana is short mana)
            {
                if (_lastMana is short previous && mana < previous)
                {
                    _castConfirmed = true;
                    _timedHoldStartedAt = now;
                    log($"[DoT] Target={ActiveTargetId}, mana dropped {previous} -> {mana}; holding skill 4 for {_remaining.TotalMilliseconds:F0} ms");
                    return;
                }

                // Compare with the last valid sample so regeneration before the cast
                // cannot hide a subsequent drop that stays above the initial mana.
                _lastMana = mana;
            }

            if (position is not { } current)
                return;

            if (_movementAnchor is { } anchor &&
                GeometryUtils.Distance(current.X, current.Y, anchor.X, anchor.Y) >=
                BotConstants.Combat.CombatManaStuckMoveProgressUnits)
            {
                _lastCastProgressAt = now;
                _movementAnchor = current;
            }
            _movementAnchor ??= current;
        }

        public bool CastStalled(DateTime now) =>
            !_castConfirmed && _lastCastProgressAt is DateTime lastProgress &&
            now - lastProgress >= TimeSpan.FromMilliseconds(CastStallTimeoutMs);

        public bool CanSwitchToMainAttack(DateTime now) =>
            _remaining <= TimeSpan.Zero ||
            (_timedHoldStartedAt is DateTime startedAt && now - startedAt >= _remaining);

        public void CompleteOpening()
        {
            Phase = DotOpeningPhase.MainAttackWithSkill3;
            log($"[DoT] Target={ActiveTargetId}, opening complete; switching to skill 3");
        }

        public void Suspend(DateTime now)
        {
            if (_timedHoldStartedAt is DateTime startedAt)
                _remaining -= now - startedAt;
            ResetHold();
        }

        public void Cancel(string reason, bool logCancellation = true)
        {
            if (!OwnsAttackSequence)
                return;

            string label = IsOpeningActive ? "opening" : "skill 3 sequence";
            if (logCancellation)
                log($"[DoT] Target={ActiveTargetId}, {label} cancelled: {reason}");

            Phase = DotOpeningPhase.Inactive;
            ActiveTargetId = 0;
            ActiveClass = PlayerClass.Unknown;
            ResetHold();
            _castConfirmed = false;
        }

        private void ResetHold()
        {
            _lastCastProgressAt = null;
            _timedHoldStartedAt = null;
            _lastMana = null;
            _movementAnchor = null;
        }
    }
}
