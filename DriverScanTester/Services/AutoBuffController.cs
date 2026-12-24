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
        private int _castSelectionId;
        private int _castSelectionMap;
        private bool _playerWasInGame;
        private DateTime? _playerMissingSince;
        private bool _wasInCity;
        private DateTime _stopForBuffsAfter;
        private DateTime _lastCastKeyAt;
        private bool _lastCastKeyWasForLearning;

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

        internal bool HasEnabledKey(PlayerClass playerClass, int key) =>
            _classes.TryGetValue(playerClass, out var state) && state.Buffs.Any(buff => buff.Enabled && buff.Key == key);

        internal bool HasPendingRebuffVerification(PlayerClass playerClass) =>
            GetBuffs(playerClass).Any(buff => buff.RebuffVerificationPending);

        internal bool ShouldDeferForCity(bool inCity, DateTime now)
        {
            if (inCity)
            {
                _wasInCity = true;
                return true;
            }

            if (_wasInCity)
            {
                _wasInCity = false;
                int delayMs = Random.Shared.Next(BotConstants.AutoBuff.CityExitMinDelayMs,
                    BotConstants.AutoBuff.CityExitMaxDelayMs + 1);
                // Include the pause between stopping movement and pressing the first key.
                _stopForBuffsAfter = now.AddMilliseconds(delayMs - BotConstants.AutoBuff.StopMovementSettleMs);
            }

            return now < _stopForBuffsAfter;
        }

        internal bool ObservePlayerSession(ulong? playerAddress, DateTime now)
        {
            if (playerAddress != 0)
            {
                _playerMissingSince = null;
                _playerWasInGame |= playerAddress.HasValue;
                return false;
            }

            if (!_playerWasInGame)
                return false;

            // A readable null player pointer for several seconds also covers a manual
            // logout in the same process. Failed reads do not count as a logout.
            _playerMissingSince ??= now;
            if (now - _playerMissingSince.Value < BotConstants.AutoBuff.LogoutConfirmation)
                return false;

            _playerWasInGame = false;
            _wasInCity = false;
            _stopForBuffsAfter = DateTime.MinValue;
            _playerMissingSince = null;
            _castSelectionId = 0;
            _lastCastKeyAt = DateTime.MinValue;
            _lastCastKeyWasForLearning = false;
            foreach (var state in _classes.Values)
            {
                state.FullSlotsReported = false;
                foreach (var buff in state.Buffs)
                {
                    buff.Value = null;
                    buff.LearningAttempted = false;
                    buff.MissingReported = false;
                    buff.RebuffFailures = 0;
                    buff.RebuffVerificationPending = false;
                    buff.RetryAfter = DateTime.MinValue;
                }
            }
            _log("[AutoBuff] Player logged out; cleared learned buff values.");
            return true;
        }

        internal void OnRepotCompleted()
        {
            foreach (var state in _classes.Values)
            {
                foreach (var buff in state.Buffs)
                {
                    if (!buff.LearningAttempted || buff.Value.HasValue)
                        continue;

                    buff.LearningAttempted = false;
                    _log($"[AutoBuff] Repot complete. Will try learning {buff.Description} outside the city.");
                }
            }
        }

        internal void RememberCastSelection(int map, int targetId)
        {
            _castSelectionMap = map;
            _castSelectionId = targetId;
        }

        internal bool IsCastSelection(int map, int targetId)
        {
            if (targetId != _castSelectionId || map != _castSelectionMap)
                _castSelectionId = 0;
            return _castSelectionId > 0;
        }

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
                return !buff.LearningAttempted;

            if (buff.RebuffVerificationPending)
            {
                if (!TryConfirmRebuff(buff, snapshot))
                    FailCast(buff, $"expected value {expected} not present", now);
                return false;
            }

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

        internal DateTime GetNextCastAt(bool learning) =>
            _lastCastKeyAt != DateTime.MinValue && (learning || _lastCastKeyWasForLearning)
                ? _lastCastKeyAt.AddMilliseconds(BotConstants.AutoBuff.LearningCastCooldownMs)
                : DateTime.MinValue;

        internal void RecordCastKeyPress(DateTime at, bool learning)
        {
            _lastCastKeyAt = at;
            _lastCastKeyWasForLearning = learning;
        }

        internal void RecordCast(BuffState buff, Snapshot before)
        {
            if (buff.Value.HasValue)
            {
                _log($"[AutoBuff] Rebuffing {buff.Description} value={buff.Value}.");
                return;
            }

            buff.LearningAttempted = true;
            _log($"[AutoBuff] Learning {buff.Description}. Before=[{string.Join(",", before.Slots)}]");
        }

        internal void Learn(PlayerClass playerClass, BuffState buff, Snapshot before, Snapshot after)
        {
            _log($"[AutoBuff] Checked {buff.Description} after cast. After=[{string.Join(",", after.Slots)}]");
            short[] added = after.Values.Except(before.Values).ToArray();
            if (added.Length == 0)
            {
                FailLearning(buff, "no new value detected after retry (buff may already be active)");
                return;
            }
            if (added.Length > 1)
            {
                FailLearning(buff, $"multiple new values detected [{string.Join(",", added)}]");
                return;
            }
            if (GetBuffs(playerClass).Any(other => other != buff && other.Value == added[0]))
            {
                FailLearning(buff, $"value {added[0]} is already assigned to another buff");
                return;
            }

            buff.Value = added[0];
            _log($"[AutoBuff] Learned {buff.Description} value={buff.Value} for this bot session.");
        }

        internal bool TryConfirmRebuff(BuffState buff, Snapshot? after)
        {
            short expected = buff.Value!.Value;
            if (after?.Values.Contains(expected) != true)
            {
                buff.RebuffVerificationPending = true;
                return false;
            }

            buff.RebuffVerificationPending = false;
            buff.RebuffFailures = 0;
            buff.MissingReported = false;
            _log($"[AutoBuff] Rebuff successful: {buff.Description} value={expected}.");
            return true;
        }

        internal void FailCast(BuffState buff, string reason, DateTime now)
        {
            if (!buff.Value.HasValue)
            {
                FailLearning(buff, reason);
                return;
            }

            buff.RebuffVerificationPending = false;
            buff.RebuffFailures++;
            buff.RetryAfter = now + BotConstants.AutoBuff.RetryDelay;
            string retry = buff.RebuffFailures < 2
                ? "Retry in 30 seconds."
                : "Renewal suspended until the buff reappears or the workflow restarts.";
            _log($"[AutoBuff] Rebuff failed for {buff.Description}: {reason}. {retry}");
        }

        private void FailLearning(BuffState buff, string reason)
        {
            _log($"[AutoBuff] Learning failed for {buff.Description}: {reason}. Will retry after the next completed repot.");
        }

        internal sealed class Snapshot
        {
            internal short[] Slots { get; }
            internal HashSet<short> Values { get; }
            internal bool HasFreeSlot { get; }

            private Snapshot(GameMemoryService.SpeedPotionSnapshot snapshot)
            {
                Slots = snapshot.Slots.Select(slot => slot.SpellValue).ToArray();
                Values = Slots.Where(value => value != 0).ToHashSet();
                HasFreeSlot = snapshot.HasFreeSlot;
            }

            internal static Snapshot? Read(GameMemoryService memory) =>
                memory.ReadSpeedPotionSnapshot() is { } snapshot ? new Snapshot(snapshot) : null;
        }

        internal sealed class BuffState(Guid id, string name, bool enabled, int key)
        {
            internal Guid Id { get; } = id;
            internal bool Enabled { get; } = enabled;
            internal int Key { get; } = key;
            internal short? Value { get; set; }
            internal string Description { get; } = $"'{name}' key={GameInput.FormatVirtualKey(key)}";
            internal bool LearningAttempted { get; set; }
            internal bool MissingReported { get; set; }
            internal int RebuffFailures { get; set; }
            internal bool RebuffVerificationPending { get; set; }
            internal DateTime RetryAfter { get; set; }
        }

        private sealed class ClassState(BuffState[] buffs)
        {
            internal BuffState[] Buffs { get; } = buffs;
            internal bool FullSlotsReported { get; set; }
        }
    }
}
