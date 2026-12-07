using System;
using System.Collections.Generic;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    internal enum DotOpeningPhase
    {
        WaitingForTarget,
        Sweeping,
        NormalCombat
    }

    internal sealed class DotOpeningController(Action<string> log)
    {
        private readonly HashSet<int> _dottedTargets = new();
        private readonly Dictionary<int, int> _skippedTargets = new();
        private DateTime? _holdStartedAt;
        private TimeSpan _remaining;
        private short? _lastMana;

        public DotOpeningPhase Phase { get; private set; }
        public bool IsOpeningActive => Phase == DotOpeningPhase.Sweeping;
        public bool HasEncounter => Phase != DotOpeningPhase.WaitingForTarget;
        public bool HasStartedNormalCombat { get; private set; }
        public int ActiveTargetId { get; private set; }
        public PlayerClass ActiveClass { get; private set; }
        public bool CastConfirmed { get; private set; }
        internal bool HasManaComparison { get; private set; }
        public int DottedTargetCount => _dottedTargets.Count;

        public bool IsDotted(int targetId) => _dottedTargets.Contains(targetId);
        public bool WasSkipped(int targetId) => _skippedTargets.ContainsKey(targetId);

        public void BeginEncounter(int targetId, PlayerClass playerClass, int durationMs)
        {
            if (!HasEncounter)
                log("[DoT] Encounter started.");

            ActiveClass = playerClass;
            Phase = DotOpeningPhase.Sweeping;
            _skippedTargets.Clear();
            log(HasStartedNormalCombat
                ? "[DoT] Applying DoT to a new target. Route movement suspended."
                : "[DoT] Multi-target sweep started. Route movement suspended.");
            SelectTarget(targetId, durationMs);
        }

        public void SelectTarget(int targetId, int durationMs)
        {
            ActiveTargetId = targetId;
            _remaining = TimeSpan.FromMilliseconds(durationMs);
            _holdStartedAt = null;
            _lastMana = null;
            CastConfirmed = false;
            if (targetId > 0)
                log($"[DoT] Selected target: 0x{targetId:X8}.");
        }

        public void StartHold(DateTime now, short? manaBeforeKeyDown)
        {
            _lastMana = manaBeforeKeyDown;
            HasManaComparison = false;
            _holdStartedAt = CastConfirmed ? now : null;
        }

        public void ObserveMana(DateTime now, short? sampledMana, bool canConfirmCast)
        {
            if (CastConfirmed || sampledMana is not short mana)
                return;

            HasManaComparison |= _lastMana.HasValue;
            if (canConfirmCast && _lastMana is short previous && mana < previous)
            {
                CastConfirmed = true;
                _holdStartedAt = now;
                log($"[DoT] Target 0x{ActiveTargetId:X8} consumed mana. Holding skill 4 for {_remaining.TotalMilliseconds:F0} ms.");
            }

            _lastMana = mana;
        }

        public bool IsSequenceComplete(DateTime now) => CastConfirmed &&
            (_remaining <= TimeSpan.Zero || (_holdStartedAt is DateTime startedAt && now - startedAt >= _remaining));

        public void RegisterTarget()
        {
            _dottedTargets.Add(ActiveTargetId);
            log($"[DoT] Target 0x{ActiveTargetId:X8} registered. Total dotted targets: {_dottedTargets.Count}.");
        }

        public bool TrySkipTarget(int targetId, string reason)
        {
            // A skipped selection can be between the last new cast and a dotted mob.
            // End an all-skipped cycle only after revisiting a skip without a new cast.
            if (_skippedTargets.TryGetValue(targetId, out int dottedCount))
            {
                if (dottedCount == _dottedTargets.Count)
                    return false;
            }
            else
            {
                log($"[DoT] Skipping target 0x{targetId:X8}: {reason}.");
            }

            _skippedTargets[targetId] = _dottedTargets.Count;
            return true;
        }

        public void Suspend(DateTime? lastVerifiedAt)
        {
            if (_holdStartedAt is DateTime startedAt && lastVerifiedAt is DateTime verifiedAt && verifiedAt > startedAt)
                _remaining -= verifiedAt - startedAt;
            _holdStartedAt = null;
            _lastMana = null;
        }

        public void ResumeNormalCombat(int targetId)
        {
            Phase = DotOpeningPhase.NormalCombat;
            SelectTarget(0, 0);
            _skippedTargets.Clear();
            if (!HasStartedNormalCombat)
                log($"[DoT] Previously dotted target 0x{targetId:X8} selected. Sweep completed with {_dottedTargets.Count} dotted targets.");
            log($"[DoT] Normal combat resumed on target 0x{targetId:X8}.");
        }

        public void NotifyNormalAttackStarted()
        {
            if (HasEncounter)
                HasStartedNormalCombat = true;
        }

        public void InterruptSweep(string reason)
        {
            Phase = DotOpeningPhase.NormalCombat;
            SelectTarget(0, 0);
            _skippedTargets.Clear();
            log($"[DoT] Sweep interrupted ({reason}). Movement enabled.");
        }

        public void Cancel(string reason, bool logCancellation = true)
        {
            if (!HasEncounter)
                return;

            Phase = DotOpeningPhase.WaitingForTarget;
            HasStartedNormalCombat = false;
            ActiveClass = PlayerClass.Unknown;
            _dottedTargets.Clear();
            _skippedTargets.Clear();
            SelectTarget(0, 0);
            if (logCancellation)
                log($"[DoT] Encounter reset: {reason}.");
        }
    }
}
