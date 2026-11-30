using System;
using System.Collections.Generic;
using System.Linq;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    /// <summary>Owns calibration and retry state for the lifetime of one profile workflow.</summary>
    public sealed class AutoBuffController
    {
        private readonly Action<string> _log;
        private readonly Dictionary<PlayerClass, ClassState> _classes = new();

        internal static AutoBuffController? Create(BotProfile profile, Action<string> log)
        {
            if (profile.SavedProfilePath == null || profile.AutoBuffByClass == null)
                return null;

            var controller = new AutoBuffController(profile, log);
            return controller._classes.Count != 0 ? controller : null;
        }

        private AutoBuffController(BotProfile profile, Action<string> log)
        {
            _log = log;

            foreach (var (playerClass, settings) in profile.AutoBuffByClass)
            {
                if (!BotProfile.IsRepotClass(playerClass) || settings?.Enabled != true || settings.Buffs == null)
                    continue;

                var active = settings.Buffs.Where(buff => buff?.Enabled == true).ToArray();
                if (active.Length == 0)
                    continue;
                string? keyError = BotProfileLoader.GetAutoBuffKeyErrors(profile, playerClass, settings, activeOnly: true).FirstOrDefault();
                if (keyError != null)
                {
                    _log($"[AutoBuff] Invalid configuration for {playerClass}: {keyError}");
                    continue;
                }
                if (settings.Buffs.Any(buff => buff == null || buff.Id == Guid.Empty) ||
                    settings.Buffs.Select(buff => buff.Id).Distinct().Count() != settings.Buffs.Count)
                {
                    _log($"[AutoBuff] Invalid configuration for {playerClass}: each buff must have a unique, non-empty ID.");
                    continue;
                }

                var buffs = settings.Buffs.Select(buff => new BuffState(
                    buff.Id, buff.Name, buff.Enabled, buff.VirtualKey)).ToArray();
                _classes.Add(playerClass, new ClassState(buffs));
                _log($"[AutoBuff] Profile={profile.Name} Class={playerClass} Configured={active.Length}");
            }
        }

        internal IReadOnlyList<BuffState> GetBuffs(PlayerClass playerClass) => _classes[playerClass].Buffs;

        internal bool IsConfigured(PlayerClass playerClass) => _classes.ContainsKey(playerClass);

        internal BuffState[] Plan(PlayerClass playerClass, Snapshot snapshot, DateTime now)
        {
            var state = _classes[playerClass];
            var pending = new List<BuffState>();
            foreach (var buff in state.Buffs)
            {
                if (buff.Enabled && NeedsCast(buff, snapshot, now))
                    pending.Add(buff);
            }

            if (snapshot.HasFreeSlot)
                state.FullSlotsReported = false;
            if (pending.Count == 0 || !HasFreeSlot(playerClass, snapshot))
                return Array.Empty<BuffState>();

            return pending.ToArray();
        }

        internal bool NeedsCast(BuffState buff, Snapshot snapshot, DateTime now)
        {
            if (buff.Value is not short expected)
                return !buff.LearningAttempted && now >= buff.RetryAfter &&
                       !(buff.LearningWaitForExpiration?.IsSubsetOf(snapshot.Values) ?? false);

            if (snapshot.Values.Contains(expected))
            {
                if (buff.RebuffFailures != 0)
                    _log($"[AutoBuff] Buff active again: {buff.Description} value={expected}.");
                buff.RebuffFailures = 0;
                buff.MissingReported = false;
                return false;
            }

            if (!buff.MissingReported)
            {
                _log($"[AutoBuff] Buff expired: {buff.Description} value={expected}.");
                buff.MissingReported = true;
            }

            return buff.RebuffFailures < 2 && (buff.RebuffFailures == 0 || now >= buff.RetryAfter);
        }

        internal bool HasFreeSlot(PlayerClass playerClass, Snapshot snapshot)
        {
            var state = _classes[playerClass];
            if (snapshot.HasFreeSlot)
            {
                state.FullSlotsReported = false;
                return true;
            }

            if (!state.FullSlotsReported)
            {
                _log($"[AutoBuff] Activation skipped for {playerClass}: no free buff slot.");
                state.FullSlotsReported = true;
            }
            return false;
        }

        internal void RecordCast(BuffState buff, Snapshot before)
        {
            if (buff.Value.HasValue)
            {
                _log($"[AutoBuff] Rebuffing {buff.Description} value={buff.Value}.");
                return;
            }

            buff.LearningAttempted = true;
            buff.LearningWaitForExpiration = null;
            _log($"[AutoBuff] Learning {buff.Description}. Before=[{string.Join(",", before.Slots)}]");
        }

        internal bool TryGetCandidate(PlayerClass playerClass, BuffState buff, Snapshot before, Snapshot after,
            DateTime now, out short value)
        {
            value = 0;
            short[] added = after.Values.Except(before.Values).ToArray();
            if (added.Length == 0)
            {
                const string reason = "no new value detected";
                if (after.Values.Count == 0)
                    return FailLearning(buff, reason);

                // A cast can refresh an already active buff without changing its slot value.
                // Wait for an existing value to disappear before risking another refresh.
                buff.LearningWaitForExpiration = after.Values;
                DeferLearning(buff, reason, now, "Waiting for an active buff to expire before trying again.");
                return false;
            }
            if (added.Length > 1)
                return FailLearning(buff, $"multiple new values detected [{string.Join(",", added)}]");
            if (GetBuffs(playerClass).Any(other => other != buff && other.Value == added[0]))
                return FailLearning(buff, $"value {added[0]} is already assigned to another buff");

            value = added[0];
            return true;
        }

        internal void ConfirmLearning(BuffState buff, short value, Snapshot confirmation)
        {
            if (!confirmation.Values.Contains(value))
            {
                FailLearning(buff, $"value {value} disappeared before confirmation");
                return;
            }

            buff.Value = value;
            _log($"[AutoBuff] Learned {buff.Description} value={value}. Learned for this run.");
        }

        internal void VerifyRebuff(BuffState buff, Snapshot after, DateTime now)
        {
            short expected = buff.Value!.Value;
            if (!after.Values.Contains(expected))
            {
                FailCast(buff, $"expected value {expected} not present", now);
                return;
            }

            buff.RebuffFailures = 0;
            buff.MissingReported = false;
            _log($"[AutoBuff] Rebuff successful: {buff.Description} value={expected}.");
        }

        internal void FailCast(BuffState buff, string reason, DateTime now)
        {
            if (!buff.Value.HasValue)
            {
                DeferLearning(buff, reason, now, "Will retry in 30 seconds when casting is safe.");
                return;
            }

            buff.RebuffFailures++;
            buff.RetryAfter = now + BotConstants.AutoBuff.RetryDelay;
            string retry = buff.RebuffFailures < 2
                ? "Retry in 30 seconds."
                : "Renewal suspended until the buff reappears or the workflow restarts.";
            _log($"[AutoBuff] Rebuff failed for {buff.Description}: {reason}. {retry}");
        }

        private void DeferLearning(BuffState buff, string reason, DateTime now, string retry)
        {
            buff.LearningAttempted = false;
            buff.RetryAfter = now + BotConstants.AutoBuff.RetryDelay;
            _log($"[AutoBuff] Learning failed for {buff.Description}: {reason}. {retry}");
        }

        private bool FailLearning(BuffState buff, string reason)
        {
            _log($"[AutoBuff] Learning failed for {buff.Description}: {reason}. No further learning attempts in this workflow.");
            return false;
        }

        internal sealed class Snapshot
        {
            internal short[] Slots { get; }
            internal HashSet<short> Values { get; }
            internal bool HasFreeSlot { get; }

            private Snapshot(short[] slots)
            {
                Slots = slots;
                Values = slots.Where(value => value != 0).ToHashSet();
                HasFreeSlot = slots.Contains((short)0);
            }

            internal static Snapshot? Read(GameMemoryService memory) =>
                memory.TryGetBuffSlotValues(out var slots) ? new Snapshot(slots) : null;
        }

        internal sealed class BuffState(Guid id, string name, bool enabled, int key)
        {
            internal Guid Id { get; } = id;
            internal bool Enabled { get; } = enabled;
            internal int Key { get; } = key;
            internal short? Value { get; set; }
            internal string Description { get; } = $"'{name}' key={GameInput.FormatVirtualKey(key)}";
            internal bool LearningAttempted { get; set; }
            internal HashSet<short>? LearningWaitForExpiration { get; set; }
            internal bool MissingReported { get; set; }
            internal int RebuffFailures { get; set; }
            internal DateTime RetryAfter { get; set; }
        }

        private sealed class ClassState(BuffState[] buffs)
        {
            internal BuffState[] Buffs { get; } = buffs;
            internal bool FullSlotsReported { get; set; }
        }
    }
}
