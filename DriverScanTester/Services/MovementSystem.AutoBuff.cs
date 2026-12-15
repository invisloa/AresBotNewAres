using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    public partial class MovementSystem
    {
        internal AutoBuffController? AutoBuffController { get; init; }

        private readonly object _autoBuffCameraOwner = new();
        private volatile bool _autoBuffCastActive;
        public bool IsAutoBuffCastActive => _autoBuffCastActive;

        private DateTime _nextAutoBuffCheck = DateTime.MinValue;
        private PlayerClass _pendingAutoBuffClass = PlayerClass.Unknown;
        private int _pendingAutoBuffMap;
        private AutoBuffController.BuffState[] _pendingAutoBuffs = Array.Empty<AutoBuffController.BuffState>();
        private string? _autoBuffDeferral;
        private bool _speedPotionDeferralReported;

        protected virtual DateTime AutoBuffNow => DateTime.UtcNow;

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

        protected virtual bool IsAutoBuffGameForeground()
        {
            nint foreground = GetForegroundWindow();
            return foreground != nint.Zero &&
                   GetWindowThreadProcessId(foreground, out uint processId) != 0 &&
                   processId == _memoryService.GameSessionIdentity.ProcessId;
        }

        protected virtual bool SendAutoBuffKey(int key) => GameInput.PressVirtualKey(key);

        protected virtual Task DelayAutoBuffAsync(int milliseconds, CancellationToken token) =>
            Task.Delay(milliseconds, token);

        protected virtual void SendSpeedPotionInput(byte key, byte scan) => GameInput.PressKey(key, scan);

        internal bool PressSpeedPotion(byte key, byte scan, int? runSpeedBeforeUse = null)
        {
            bool sent;
            lock (_inputLock)
                sent = _memoryService.TryExecuteSpeedPotionInput(
                    () => SendSpeedPotionInput(key, scan), () => AutoBuffNow, runSpeedBeforeUse);

            bool blockedByAutoBuff = !sent &&
                (runSpeedBeforeUse is not int before || _memoryService.ShouldUseWhitePotion(before));
            if (blockedByAutoBuff && !_speedPotionDeferralReported)
                _log("[SpeedPot] Deferred: Automatic Buffs owns buff input.");
            _speedPotionDeferralReported = blockedByAutoBuff;
            return sent;
        }

        internal async Task<bool> TryCastAutoBuffsAsync(CancellationToken token)
        {
            var controller = AutoBuffController;
            if (controller == null)
                return false;

            token.ThrowIfCancellationRequested();
            DateTime now = AutoBuffNow;
            ulong? playerAddress = _memoryService.TryGetPlayerAddress(out ulong address) ? address : null;
            if (controller.ObservePlayerSession(playerAddress, now))
            {
                _pendingAutoBuffs = Array.Empty<AutoBuffController.BuffState>();
                _nextAutoBuffCheck = DateTime.MinValue;
            }
            if (playerAddress is not > 0)
                return false;

            if (!_memoryService.TryGetIsInCity(out bool inCity) || controller.ShouldDeferForCity(inCity, now))
            {
                if (inCity)
                {
                    _pendingAutoBuffs = Array.Empty<AutoBuffController.BuffState>();
                    _nextAutoBuffCheck = DateTime.MinValue;
                    controller.IsCastSelection(_currentMapId, 0);
                }
                return false;
            }

            if (now >= _nextAutoBuffCheck || _pendingAutoBuffMap != _currentMapId)
            {
                // Keep this batch through temporary focus, combat or loot holds. Each queued
                // cast still requires a fresh snapshot just before its own key press.
                _nextAutoBuffCheck = now + BotConstants.AutoBuff.CheckInterval;
                _pendingAutoBuffs = Array.Empty<AutoBuffController.BuffState>();
                _pendingAutoBuffClass = _memoryService.GetPlayerClass();
                _pendingAutoBuffMap = _currentMapId;
                if (controller.IsConfigured(_pendingAutoBuffClass) &&
                    AutoBuffController.Snapshot.Read(_memoryService) is { } snapshot)
                    _pendingAutoBuffs = controller.Plan(_pendingAutoBuffClass, snapshot, now);
            }

            if (_pendingAutoBuffs.Length == 0)
            {
                ReportAutoBuffDeferral(null);
                return false;
            }

            PlayerClass playerClass = _pendingAutoBuffClass;
            int map = _pendingAutoBuffMap;
            if (GetAutoBuffBlockReason(playerClass, map) != null)
            {
                ReportAutoBuffDeferral(null);
                return false;
            }

            if (!_memoryService.TryReserveAutoBuffInput(out string? owner))
            {
                ReportAutoBuffDeferral($"Activation deferred: {owner} owns buff input.");
                return false;
            }

            LootSystem? reservedLoot = null;
            bool movementStopped = false;
            bool cameraHeld = false;
            try
            {
                token.ThrowIfCancellationRequested();
                if (GetAutoBuffBlockReason(playerClass, map) != null)
                {
                    ReportAutoBuffDeferral(null);
                    return false;
                }

                bool canLearn = CanLearnAutoBuff(AutoBuffNow);
                var candidates = canLearn ? _pendingAutoBuffs : _pendingAutoBuffs.Where(buff => buff.Value.HasValue).ToArray();
                ReportAutoBuffDeferral(candidates.Length == _pendingAutoBuffs.Length
                    ? null
                    : "Learning deferred: waiting for the speed potion effect to settle.");
                if (candidates.Length == 0)
                    return false;

                LootSystem? loot = LootSystemRef;
                if (loot != null && !loot.TryReserveInputForAutoBuff())
                    return false;
                reservedLoot = loot;
                _autoBuffCastActive = true;

                StopMoving();
                movementStopped = true;
                ReleaseCombatKeys();
                if (_wKeyCameraController != null)
                {
                    cameraHeld = _wKeyCameraController.TryAcquireExternalCameraOwner(_autoBuffCameraOwner);
                    if (!cameraHeld)
                        return true;
                }

                _pendingAutoBuffs = canLearn
                    ? Array.Empty<AutoBuffController.BuffState>()
                    : _pendingAutoBuffs.Where(buff => !buff.Value.HasValue).ToArray();
                await DelayAutoBuffAsync(BotConstants.AutoBuff.StopMovementSettleMs, token);
                foreach (var buff in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    if (!await TryActivateAutoBuffAsync(controller, playerClass, map, buff, token))
                        break;
                }
                return true;
            }
            finally
            {
                try
                {
                    if (cameraHeld)
                        _wKeyCameraController!.ReleaseExternalCameraOwner(_autoBuffCameraOwner, restoreStationary: false);

                    if (movementStopped)
                    {
                        ResetActionStuckTracking();
                        ResetNavigationProgressTracking();
                        _connectionWatchdog.Reset();
                        _lastMoveProgressPos = null;
                        _lastMoveProgressTime = DateTime.MinValue;
                        _finalGoalLastProgressTime = DateTime.Now;
                    }
                }
                finally
                {
                    _autoBuffCastActive = false;
                    try
                    {
                        reservedLoot?.ReleaseInputForAutoBuff();
                    }
                    finally
                    {
                        _memoryService.ReleaseAutoBuffInput();
                    }
                }
            }
        }

        private void ReportAutoBuffDeferral(string? reason)
        {
            if (_autoBuffDeferral == reason)
                return;

            _autoBuffDeferral = reason;
            if (reason != null)
                _log($"[AutoBuff] {reason}");
        }

        private bool CanLearnAutoBuff(DateTime now) =>
            now - _memoryService.LastSpeedPotionInputAt >= BotConstants.AutoBuff.SpeedPotionSettle;

        private async Task<bool> TryActivateAutoBuffAsync(
            AutoBuffController controller, PlayerClass playerClass, int map, AutoBuffController.BuffState buff,
            CancellationToken token)
        {
            if (GetAutoBuffBlockReason(playerClass, map) != null)
                return false;

            bool learning = !buff.Value.HasValue;
            // A delayed known buff could otherwise appear in an unknown buff's learning snapshot.
            if (learning && controller.HasPendingRebuffVerification(playerClass))
                return true;

            (short Red, short White)? potionCounts;
            AutoBuffController.Snapshot before;
            DateTime lastTapAt;
            while (true)
            {
                int delay;
                lock (_inputLock)
                {
                    token.ThrowIfCancellationRequested();
                    if (GetAutoBuffBlockReason(playerClass, map) != null)
                        return false;
                    if (learning && !CanLearnAutoBuff(AutoBuffNow))
                    {
                        ReportAutoBuffDeferral("Learning deferred: waiting for the speed potion effect to settle.");
                        return true;
                    }

                    if (AutoBuffController.Snapshot.Read(_memoryService) is not { } latest)
                    {
                        _log($"[AutoBuff] Activation deferred for {buff.Description}: BEFORE buff slots unreadable.");
                        return false;
                    }
                    before = latest;
                    DateTime now = AutoBuffNow;
                    if (!controller.NeedsCast(buff, before, now))
                        return true;
                    if (!controller.HasFreeSlot(playerClass, before))
                        return false;

                    DateTime nextCastAt = controller.GetNextCastAt(learning);
                    if (now >= nextCastAt)
                    {
                        potionCounts = learning ? _memoryService.ReadSpeedPotionCounts() : null;
                        if (learning && potionCounts == null)
                        {
                            _log($"[AutoBuff] Learning deferred for {buff.Description}: speed potion counts unreadable before cast.");
                            return true;
                        }

                        lastTapAt = AutoBuffNow;
                        if (!TrySendAutoBuffKey(controller, buff.Key, learning))
                        {
                            _log($"[AutoBuff] Activation deferred for {buff.Description}: no scan code for this key.");
                            return true;
                        }
                        controller.RecordCast(buff, before);
                        break;
                    }
                    delay = (int)Math.Ceiling((nextCastAt - now).TotalMilliseconds);
                }

                await DelayAutoBuffAsync(delay, token);
            }

            try
            {
                int castTarget = 0;
                for (int tap = 1; tap < BotConstants.AutoBuff.TapCount; tap++)
                {
                    // Space key-down events by the configured interval, including the key hold.
                    int delay = (int)Math.Ceiling((lastTapAt.AddMilliseconds(BotConstants.AutoBuff.TapIntervalMs)
                        - AutoBuffNow).TotalMilliseconds);
                    if (delay > 0)
                        await DelayAutoBuffAsync(delay, token);

                    lock (_inputLock)
                    {
                        token.ThrowIfCancellationRequested();
                        string? interruption = GetAutoBuffCastInterruption(playerClass, map, potionCounts, ref castTarget);
                        if (interruption != null)
                        {
                            controller.FailCast(buff, interruption, AutoBuffNow);
                            return false;
                        }

                        lastTapAt = AutoBuffNow;
                        if (!TrySendAutoBuffKey(controller, buff.Key, learning))
                        {
                            controller.FailCast(buff, "no scan code for this key", AutoBuffNow);
                            return false;
                        }
                    }
                }

                DateTime retryAt = controller.GetNextCastAt(learning);
                DateTime learningDeadline = AutoBuffNow.AddMilliseconds(BotConstants.AutoBuff.LearningSettleMs);
                bool retriedLearning = false;
                while (true)
                {
                    int delay;
                    lock (_inputLock)
                    {
                        token.ThrowIfCancellationRequested();
                        string? interruption = GetAutoBuffCastInterruption(playerClass, map, potionCounts, ref castTarget);
                        if (interruption != null)
                        {
                            controller.FailCast(buff, interruption, AutoBuffNow);
                            return false;
                        }

                        var after = AutoBuffController.Snapshot.Read(_memoryService);
                        DateTime now = AutoBuffNow;
                        bool newValueObserved = after != null && !after.Values.IsSubsetOf(before.Values);
                        if (learning && !newValueObserved && after != null && !retriedLearning && now >= retryAt)
                        {
                            _log($"[AutoBuff] No new slot value for {buff.Description}. Retrying once.");
                            if (!TrySendAutoBuffKey(controller, buff.Key, learning))
                            {
                                controller.FailCast(buff, "no scan code for this key", AutoBuffNow);
                                return false;
                            }

                            retriedLearning = true;
                            learningDeadline = AutoBuffNow.AddMilliseconds(BotConstants.AutoBuff.LearningSettleMs);
                            continue;
                        }

                        if (!learning || newValueObserved || now >= learningDeadline)
                        {
                            if (learning)
                            {
                                if (after == null)
                                {
                                    controller.FailCast(buff, "AFTER buff slots unreadable", now);
                                    return false;
                                }
                                controller.Learn(playerClass, buff, before, after);
                            }
                            else if (!controller.TryConfirmRebuff(buff, after))
                            {
                                // The normal slot monitor will resolve delayed activation while movement resumes.
                                _nextAutoBuffCheck = now + BotConstants.AutoBuff.CheckInterval;
                            }
                            if (castTarget > 0 && _memoryService.TryGetSelectedTargetId(out int selectedTarget) && selectedTarget == castTarget)
                                controller.RememberCastSelection(map, castTarget);
                            return true;
                        }

                        DateTime nextCheck = !retriedLearning && after != null && retryAt < learningDeadline
                            ? retryAt : learningDeadline;
                        delay = (int)Math.Ceiling(Math.Min((nextCheck - now).TotalMilliseconds,
                            BotConstants.AutoBuff.InterruptionCheckMs));
                    }

                    await DelayAutoBuffAsync(delay, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                controller.FailCast(buff, "cast interrupted by cancellation", AutoBuffNow);
                throw;
            }
        }

        private bool TrySendAutoBuffKey(AutoBuffController controller, int key, bool learning)
        {
            if (!SendAutoBuffKey(key))
                return false;

            controller.RecordCastKeyPress(AutoBuffNow, learning);
            return true;
        }

        private string? GetAutoBuffCastInterruption(PlayerClass playerClass, int map,
            (short Red, short White)? potionCounts, ref int castTarget) =>
            GetAutoBuffBlockReason(playerClass, map, ref castTarget, observingCast: true)
            ?? GetAutoBuffPotionInterruption(potionCounts);

        private string? GetAutoBuffPotionInterruption((short Red, short White)? potionCounts)
        {
            if (potionCounts == null)
                return null;

            if (!CanLearnAutoBuff(AutoBuffNow))
                return "speed potion input detected during calibration";

            var current = _memoryService.ReadSpeedPotionCounts();
            if (current == null)
                return "speed potion counts unreadable during calibration";
            if (current != potionCounts)
                return "speed potion counts changed during calibration";

            return null;
        }

        private string? GetAutoBuffBlockReason(PlayerClass playerClass, int map)
        {
            int castTarget = 0;
            return GetAutoBuffBlockReason(playerClass, map, ref castTarget, observingCast: false);
        }

        private string? GetAutoBuffBlockReason(PlayerClass playerClass, int map, ref int castTarget, bool observingCast)
        {
            if (Volatile.Read(ref _stopRequested) != 0)
                return "movement stopped";
            try
            {
                if (MobGroupingPausePredicate?.Invoke() == true)
                    return "workflow paused";
            }
            catch
            {
                return "pause state unreadable";
            }

            if (IsManaRegenCastControlOwnedByRecovery() || _waypointRepotRequested)
                return "recovery or repot owns input";
            if (_manaRegenActive)
                return "mana regeneration is active";
            if (IsManaRegenCastLootOrGroupingActive() || LootSystemRef?.HasActiveMandatoryLootRequest == true)
                return "loot or mob grouping owns input";
            if (_combatRetargetCameraStage != CombatRetargetCameraStage.None || _combatRetargetAwaitingSelection ||
                _postKillCloseTargetCheckPending || _postPinkScanTargetCheckPending || IsPostKillCloseMobCheckPending)
                return "retarget search is active";
            if (_isSkillThreeHeld || _dotOpeningController.HasEncounter ||
                !_memoryService.TryGetSelectedTargetId(out int targetId))
                return "combat or DoT opening is active, or target state is unreadable";
            bool knownCastSelection = AutoBuffController?.IsCastSelection(map, targetId) == true;
            if (targetId > 0 && !knownCastSelection && targetId != castTarget)
            {
                // The client can select the recipient after the first buff key press.
                // Accept that selection during our cast. The buff slots confirm the result.
                if (!observingCast || castTarget > 0)
                    return $"target selection changed (TargetId={targetId})";
                castTarget = targetId;
            }

            if (!_memoryService.TryGetIsInCity(out bool inCity) || inCity)
                return "character is in town or town state is unreadable";
            if (_memoryService.GetHealManaValues().value1 is not > 0)
                return "character is dead or HP is unreadable";
            if (map <= 0 || _memoryService.GetMapNumber() != map)
                return "map changed or is unreadable";
            if (_memoryService.GetPlayerClass() != playerClass)
                return "character class changed or is unreadable";
            return IsAutoBuffGameForeground() ? null : "game lost foreground focus";
        }
    }
}
