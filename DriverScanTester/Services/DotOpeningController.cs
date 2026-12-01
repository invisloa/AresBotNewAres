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
        private DateTime? _timedHoldStartedAt;
        private TimeSpan _remaining;
        private bool _castConfirmed;
        private short? _lastMana;
        private bool _isHoldingSkillFour;

        public DotOpeningPhase Phase { get; private set; }
        public int ActiveTargetId { get; private set; }
        public PlayerClass ActiveClass { get; private set; } = PlayerClass.Unknown;
        public bool IsOpeningActive => Phase == DotOpeningPhase.OpeningWithSkill4;
        public bool IsMainAttackActive => Phase == DotOpeningPhase.MainAttackWithSkill3;
        public bool OwnsAttackSequence => Phase != DotOpeningPhase.Inactive;
        public bool IsWaitingForManaDrop => !_castConfirmed && _isHoldingSkillFour;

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

        public void StartHold(DateTime now, short? manaBeforeKeyDown)
        {
            _isHoldingSkillFour = true;
            _lastMana = manaBeforeKeyDown;
            _timedHoldStartedAt = _castConfirmed ? now : null;
        }

        public void ObserveMana(DateTime now, short? sampledMana)
        {
            if (!IsWaitingForManaDrop || sampledMana is not short mana)
                return;

            if (_lastMana is short previous && mana < previous)
            {
                _castConfirmed = true;
                _timedHoldStartedAt = now;
                log($"[DoT] Target={ActiveTargetId}, mana dropped {previous} -> {mana}; holding skill 4 for {_remaining.TotalMilliseconds:F0} ms");
                return;
            }

            // Use the previous valid sample so regeneration does not hide a later drop.
            _lastMana = mana;
        }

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
            _isHoldingSkillFour = false;
            _timedHoldStartedAt = null;
            _lastMana = null;
        }
    }
}
