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
        internal const int AnimationStartTimeoutMs = 3000;

        private DateTime? _keyDownAt;
        private DateTime? _animationStartedAt;
        private TimeSpan _remaining;
        private bool _canObserveNewAnimation;

        public DotOpeningPhase Phase { get; private set; }
        public int ActiveTargetId { get; private set; }
        public PlayerClass ActiveClass { get; private set; } = PlayerClass.Unknown;
        public bool IsOpeningActive => Phase == DotOpeningPhase.OpeningWithSkill4;
        public bool IsMainAttackActive => Phase == DotOpeningPhase.MainAttackWithSkill3;
        public bool OwnsAttackSequence => Phase != DotOpeningPhase.Inactive;

        public void BeginEncounter(int targetId, PlayerClass playerClass, int durationMs)
        {
            int previousTargetId = ActiveTargetId;
            Phase = DotOpeningPhase.OpeningWithSkill4;
            ActiveTargetId = targetId;
            ActiveClass = playerClass;
            _remaining = TimeSpan.FromMilliseconds(durationMs);
            _keyDownAt = null;
            _animationStartedAt = null;

            if (previousTargetId > 0 && previousTargetId != targetId)
                log($"[DoT] Target changed {previousTargetId} -> {targetId}, new opening");
            else
                log($"[DoT] New target={targetId}, starting opening sequence");
        }

        public void StartHold(DateTime now, bool? attackingBeforeKeyDown)
        {
            _keyDownAt = now;
            _canObserveNewAnimation = attackingBeforeKeyDown == false;
        }

        public void ObserveAnimation(DateTime now, bool attacking)
        {
            if (_keyDownAt == null || _animationStartedAt != null)
                return;

            if (!attacking)
                _canObserveNewAnimation = true;
            else if (_canObserveNewAnimation)
            {
                _animationStartedAt = now;
                log($"[DoT] Target={ActiveTargetId}, attack animation detected; holding skill 4 for {_remaining.TotalMilliseconds:F0} ms");
            }
        }

        public bool AnimationStartTimedOut(DateTime now) =>
            _animationStartedAt == null && _keyDownAt is DateTime pressedAt &&
            now - pressedAt >= TimeSpan.FromMilliseconds(AnimationStartTimeoutMs);

        public bool CanSwitchToMainAttack(DateTime now) =>
            _remaining <= TimeSpan.Zero ||
            (_animationStartedAt is DateTime startedAt && now - startedAt >= _remaining);

        public void CompleteOpening()
        {
            Phase = DotOpeningPhase.MainAttackWithSkill3;
            log($"[DoT] Target={ActiveTargetId}, opening complete; switching to skill 3");
        }

        public void Suspend(DateTime now)
        {
            if (_animationStartedAt is DateTime startedAt)
                _remaining -= now - startedAt;
            _keyDownAt = null;
            _animationStartedAt = null;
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
            _keyDownAt = null;
            _animationStartedAt = null;
        }
    }
}
