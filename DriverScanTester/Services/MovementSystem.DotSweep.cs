using System;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    public partial class MovementSystem
    {
        private const short DotSweepCameraDistance = 17030;
        private static readonly TimeSpan DotTabSettle = TimeSpan.FromMilliseconds(BotConstants.Delays.CombatRetargetTabMs);
        private static readonly TimeSpan DotTabSameTargetSettle = DotTabSettle + DotTabSettle;
        private static readonly TimeSpan DotTargetSampleInterval = TimeSpan.FromMilliseconds(BotConstants.Delays.PreTabWaitMs);
        private static readonly TimeSpan DotMovementSettle = TimeSpan.FromMilliseconds(200);

        private readonly object _dotSweepCameraOwner = new();
        private LootSystem? _dotSweepLootOwner;
        private bool _dotSweepCameraHeld;
        private bool _dotSweepCameraConfigured;
        private int _dotSweepCameraFailures;
        private ulong _dotEncounterPlayerAddress;
        private int _dotSweepTabFrom;
        private DateTime? _dotSweepTabAt;
        private int? _dotPendingTabFor;
        private int? _dotRetriedUnchangedTabFor;
        private int? _dotSelectionSample;
        private DateTime _dotSelectionSampleAt;
        private DateTime _dotReadRetryAt;
        private DateTime _dotLastAttackProgressAt;
        private DateTime? _dotAttackVerifiedAt;
        private int? _dotHeldSkillKey;
        private (float X, float Y)? _dotLastPosition;
        private DateTime? _dotTargetUnverifiedSince;
        private DateTime? _dotPositionSettlingSince;
        private bool _dotWasRunning;
        private bool _dotTargetHadAnimation;
        private DateTime? _dotWaitingForPreviousAttackSince;
        private bool _dotSweepSawKill;
        private int _dotLastNormalTarget;

        internal static bool IsDotOpeningCombatMode(BotMode mode) =>
            mode is BotMode.MoveAndAttack or BotMode.MoveAndAttackAndLoot;

        private bool TryGetDotSettings(BotMode mode, out PlayerClass playerClass, out DotOpeningSettings? settings)
        {
            playerClass = PlayerClass.Unknown;
            settings = null;
            if (!_hasEnabledDotOpeningConfiguration || !IsDotOpeningCombatMode(mode) ||
                !IsDotOpeningCombatMode(CurrentMode))
                return false;

            playerClass = _memoryService.GetPlayerClass();
            return _dotOpeningByClass!.TryGetValue(playerClass, out settings) &&
                BotProfile.IsDotOpeningClass(playerClass) && settings is { Enabled: true, IsValid: true };
        }

        private async ValueTask<bool> TryTickDotOpeningAsync(BotMode mode, float x, float y, CancellationToken token)
        {
            if (!TryTickDotOpening(mode, x, y, token, out int stalledTargetId))
                return false;

            // Key-up can change the selection. Only recover for the monster whose attack stalled.
            if (stalledTargetId > 0 && !token.IsCancellationRequested && Volatile.Read(ref _stopRequested) == 0 &&
                IsGameClientForegroundForRecovery() && ValidateDotTarget(stalledTargetId).AttackAllowed &&
                _memoryService.TryGetSelectedTargetId(out int currentTargetId) && currentTargetId == stalledTargetId)
            {
                if (TryStartFailedAttackTravel(stalledTargetId, token, _dotOpeningController.HasManaComparison))
                    return true;

                _log($"[DoT] The opening skill stalled on 0x{stalledTargetId:X8} without a verified cast or movement progress. Starting combat recovery.");
                RefreshLootBarrier();
                await RunCombatRecoveryAsync(CombatAction.RepositionAndRetry, x, y, token);
            }
            return true;
        }

        private bool TryTickDotOpening(BotMode mode, float x, float y, CancellationToken token, out int stalledTargetId)
        {
            stalledTargetId = 0;
            lock (_inputLock)
            {
                bool sweeping = _dotOpeningController.IsOpeningActive;
                if (!sweeping && !_dotOpeningController.HasEncounter && !_hasEnabledDotOpeningConfiguration)
                    return false;

                if (token.IsCancellationRequested || Volatile.Read(ref _stopRequested) != 0 ||
                    _gameUnresponsiveDetected || _isCityStuckFatal)
                {
                    CancelDotOpening("combat stopped");
                    return sweeping;
                }

                if (!IsDotOpeningCombatMode(mode) && IsDotOpeningCombatMode(CurrentMode))
                {
                    BlockDotOpeningForRecovery("combat control yielded to the waypoint");
                    return false;
                }

                if (!TryGetDotSettings(mode, out PlayerClass playerClass, out DotOpeningSettings? settings))
                {
                    if (_dotOpeningController.HasEncounter && playerClass == PlayerClass.Unknown && IsDotOpeningCombatMode(mode) &&
                        IsDotOpeningCombatMode(CurrentMode) && _hasEnabledDotOpeningConfiguration)
                    {
                        PauseDotSweepInput();
                        ReleaseSkillThree();
                        return true;
                    }
                    CancelDotOpening("class, mode or DoT configuration changed");
                    return false;
                }

                if (_memoryService.GetHealManaValues().value1 is <= 0)
                {
                    CancelDotOpening("player died");
                    return true;
                }

                if (!_memoryService.TryGetPlayerAddress(out ulong playerAddress))
                {
                    PauseDotSweepInput();
                    if (_dotOpeningController.HasEncounter)
                        ReleaseSkillThree();
                    return _dotOpeningController.HasEncounter;
                }

                if (_dotOpeningController.HasEncounter &&
                    (_dotOpeningController.ActiveClass != playerClass || playerAddress != _dotEncounterPlayerAddress))
                {
                    CancelDotOpening("player session changed");
                    sweeping = false;
                }

                if (_isUnstuckRoutineActive || _reverseDiagonalRecovery.IsActive || IsWaypointSpecialRecoveryActive ||
                    _combatGateReturnActive || _attackSuppressedForCurrentWaypoint || _combatGateTargetReleasePending)
                {
                    BlockDotOpeningForRecovery("recovery owns combat input");
                    return false;
                }

                if (MobGroupingPausePredicate?.Invoke() == true || !IsGameClientForegroundForRecovery())
                {
                    PauseDotSweepInput();
                    return sweeping;
                }

                DateTime now = DotOpeningNowProvider();
                if (sweeping && now < _dotReadRetryAt)
                    return true;
                bool readable = _memoryService.TryGetSelectedTargetId(out int targetId);
                if (!sweeping)
                {
                    // Let the normal combat handler keep its kill/loot context through a brief
                    // selection gap. Only its settled retarget search confirms exhaustion.
                    if (!readable || targetId <= 0)
                    {
                        if (!HasUnresolvedDotCombat && !_isSkillThreeHeld)
                            return false;
                        if (_isMovingForward && !_isSkillThreeHeld)
                        {
                            _dotSelectionSample = null;
                            return false;
                        }
                        ReleaseSkillThree();
                        if (!readable)
                        {
                            _dotSelectionSample = null;
                            return true;
                        }
                        if (!ObserveDotSelection(0, now, DotTabSettle))
                            return true;
                        if (!_isMovingForward && _dotLastNormalTarget == 0 &&
                            _combatRetargetCameraStage == CombatRetargetCameraStage.None &&
                            !_combatRetargetFailed && !_lootBarrier.IsBlockingNavigation)
                        {
                            StartCombatRetargetSearch();
                            return true;
                        }
                        _dotLastNormalTarget = 0;
                        return false;
                    }

                    _dotSelectionSample = null;
                    if (_dotOpeningController.IsDotted(targetId))
                    {
                        if (_dotLastNormalTarget != targetId)
                            _log($"[DoT] Selected target 0x{targetId:X8} already dotted. Using normal attacks.");
                        _dotLastNormalTarget = targetId;
                        return false;
                    }
                    if (_combatHandler.IsAvoidingTarget(targetId) || !ValidateDotTarget(targetId).AttackAllowed)
                        return false;

                    bool wasMoving = _isMovingForward;
                    _dotOpeningController.BeginEncounter(targetId, playerClass, settings!.AttackDurationMs);
                    _dotEncounterPlayerAddress = playerAddress;
                    _dotLastNormalTarget = 0;
                    _combatHandler.ResetState();
                    CancelMobGrouping("DoT sweep owns movement");
                    _resumeCombatSkillAfterGrouping = false;
                    _manaRegenActive = false;
                    ClearManaRegenCastOpportunity("DoT sweep started", log: false);
                    StopMoving();
                    SendSyntheticBackwardKeyEvent(keyUp: true);
                    ReleaseCombatKeys();
                    ResetDotMovementProgress();
                    if (wasMoving)
                    {
                        now = DotOpeningNowProvider();
                        _dotPositionSettlingSince = now;
                        _log("[DoT] Waiting for the position to settle after releasing movement keys.");
                    }
                }

                bool positionChanged = _dotLastPosition is { } lastPosition && lastPosition != (x, y);
                if (_dotPositionSettlingSince.HasValue && (positionChanged || _dotLastPosition == null))
                    _dotPositionSettlingSince = now;
                _dotLastPosition = (x, y);

                _lastCombatSeenAt = DateTime.UtcNow;
                if (!readable)
                {
                    _dotSelectionSample = null;
                    ReleaseDotSkill();
                    _dotReadRetryAt = now + DotTabSettle;
                    return true;
                }

                // Release the previous target's input before inspecting the new selection.
                // The client can change the selection again when it receives the key-up.
                if (_dotHeldSkillKey.HasValue && targetId != _dotOpeningController.ActiveTargetId)
                {
                    ReleaseDotSkill();
                    if (!_memoryService.TryGetSelectedTargetId(out int targetAfterRelease) || targetAfterRelease != targetId)
                        return true;
                }

                if (!EnsureDotSweepCamera())
                {
                    ReleaseDotSkill();
                    if (_dotSweepCameraFailures >= CombatRetargetCameraMaximumAttempts)
                        EndDotSweepForRecovery("camera verification failed");
                    return true;
                }

                TickDotSweepSelection(targetId, settings!, mode, x, y, positionChanged, now, token,
                    out stalledTargetId);
                return true;
            }
        }

        private bool HasUnresolvedDotCombat => _dotOpeningController.HasEncounter && _routeResyncPendingAfterCombat;

        private void TickDotSweepSelection(int targetId, DotOpeningSettings settings, BotMode mode, float x, float y,
            bool positionChanged, DateTime now, CancellationToken token, out int stalledTargetId)
        {
            stalledTargetId = 0;
            if (token.IsCancellationRequested || Volatile.Read(ref _stopRequested) != 0)
                return;

            var encounter = _dotOpeningController;
            if (_dotPendingTabFor == targetId)
            {
                CycleDotTarget(targetId);
                return;
            }
            _dotPendingTabFor = null;

            if (_dotSweepTabAt is DateTime pressedAt)
            {
                // A new ID needs two matching post-input samples. The previous ID and
                // empty selections get the full settling window before they count.
                if (now - pressedAt < DotTabSettle ||
                    !ObserveDotSelection(Math.Max(0, targetId), now, DotTargetSampleInterval) ||
                    ((targetId <= 0 || targetId == _dotSweepTabFrom) && now - pressedAt < DotTabSameTargetSettle))
                    return;

                _dotSweepTabAt = null;
                _dotSelectionSample = null;
                if (targetId > 0 && targetId == _dotSweepTabFrom && encounter.IsDotted(targetId))
                {
                    if (_dotRetriedUnchangedTabFor != targetId)
                    {
                        _dotRetriedUnchangedTabFor = targetId;
                        _log($"[DoT] Tab left dotted target 0x{targetId:X8} selected. Retrying once.");
                        CycleDotTarget(targetId);
                        return;
                    }
                }
                else
                {
                    _dotRetriedUnchangedTabFor = null;
                }

                if (targetId <= 0)
                {
                    bool lootDue = _dotSweepSawKill;
                    CancelDotOpening("no available targets after Tab acquisition");
                    if (lootDue)
                    {
                        ArmMandatoryLootBarrierCore(LootBarrierReason.PostKill, freshPostKill: true);
                        if (mode == BotMode.MoveAndAttack && !IsAutomaticLootSuppressed && LootSystemRef?.PinkLootOnlyMode == true)
                            LootSystemRef.RequestPinkScan();
                    }
                    return;
                }
            }

            if (targetId <= 0)
            {
                ReleaseDotSkill();
                if (encounter.ActiveTargetId > 0)
                {
                    if (!ObserveDotSelection(0, now, DotTabSettle))
                        return;
                    _dotSweepSawKill |= encounter.CastConfirmed;
                    SelectDotTarget(0, 0);
                }
                CycleDotTarget(targetId);
                return;
            }

            _dotSelectionSample = null;
            CombatTargetValidation validation = ValidateDotTarget(targetId);
            if (!_memoryService.TryGetSelectedTargetId(out int verifiedTarget) || verifiedTarget != targetId)
            {
                ReleaseDotSkill();
                return;
            }

            if (validation.TargetId != targetId || validation.Kind == TargetEntityKind.Unknown && !validation.IsAutoBuffCastSelection)
            {
                ReleaseDotSkill();
                _dotTargetUnverifiedSince ??= now;
                if ((now - _dotTargetUnverifiedSince.Value).TotalMilliseconds < BotConstants.Combat.CombatManaStuckTimeoutMs)
                    return;
            }
            else
            {
                _dotTargetUnverifiedSince = null;
            }

            if (!validation.AttackAllowed || _combatHandler.IsAvoidingTarget(targetId))
            {
                ReleaseDotSkill();
                if (validation.Kind == TargetEntityKind.OtherPlayer)
                    ReportRejectedCombatPlayer(validation);
                if (encounter.IsOpeningActive)
                    SkipOrCycleDotTarget(targetId, validation.AttackAllowed ? "recently unreachable" : validation.Kind.ToString());
                return;
            }

            // A confirmed cast is remembered immediately, but its current hold still needs to finish.
            if (targetId != encounter.ActiveTargetId && encounter.IsDotted(targetId))
            {
                if (token.IsCancellationRequested || Volatile.Read(ref _stopRequested) != 0)
                    return;
                ResumeNormalCombatAfterDot(targetId, x, y);
                return;
            }

            if (encounter.WasSkipped(targetId))
            {
                SkipOrCycleDotTarget(targetId, "target cycle returned to a skipped selection");
                return;
            }

            if (encounter.ActiveTargetId != targetId)
                SelectDotTarget(targetId, settings.AttackDurationMs);

            if (!_memoryService.TryGetCurrentAction(out byte action))
            {
                ReleaseDotSkill();
                return;
            }
            // A new running action before key-down can still be the tail of route movement.
            byte baseAction = action >= 100 ? (byte)(action - 100) : action;
            bool running = baseAction is BotConstants.ActionValues.RunningWeapon or BotConstants.ActionValues.RunningNoWeapon;
            bool attacking = CombatHandler.IsSkillAttackAction(action);
            if (running && !_dotWasRunning && !_dotHeldSkillKey.HasValue)
                _dotPositionSettlingSince = now;
            _dotWasRunning = running;
            if (_dotPositionSettlingSince is DateTime settlingSince && now - settlingSince < DotMovementSettle)
                return;

            short? mana = _memoryService.TryGetMana(out short sampledMana) ? sampledMana : null;
            if (!_memoryService.TryGetSelectedTargetId(out verifiedTarget) || verifiedTarget != targetId)
            {
                ReleaseDotSkill();
                return;
            }
            if (token.IsCancellationRequested || Volatile.Read(ref _stopRequested) != 0)
                return;

            if (!_dotHeldSkillKey.HasValue)
            {
                // Tab can settle while the previous target's animation and mana spend are still pending.
                if (attacking)
                {
                    if (!_dotWaitingForPreviousAttackSince.HasValue)
                    {
                        _dotWaitingForPreviousAttackSince = now;
                        _log($"[DoT] Waiting to cast on 0x{targetId:X8} while attack action {action} is still playing.");
                    }
                    if ((now - _dotWaitingForPreviousAttackSince.Value).TotalMilliseconds >= BotConstants.Combat.CombatManaStuckTimeoutMs)
                        stalledTargetId = targetId;
                    return;
                }

                _dotWaitingForPreviousAttackSince = null;
                int skillKey = settings.SkillKey;
                _log($"[Key] {skillKey} down (DoT target 0x{targetId:X8}, action {action}, mana {mana?.ToString() ?? "unreadable"})");
                ObserveFailedAttackTarget(targetId);
                _dotHeldSkillKey = skillKey;
                _dotPositionSettlingSince = null;
                _dotLastAttackProgressAt = DotOpeningNowProvider();
                _dotAttackVerifiedAt = _dotLastAttackProgressAt;
                encounter.StartHold(_dotLastAttackProgressAt, mana);
                try { SendDotSkillKeyEvent(skillKey, keyUp: false); }
                catch { ReleaseDotSkill(); throw; }
                MarkRouteResumeAfterCombat("DoT attack");
                if (!_memoryService.TryGetSelectedTargetId(out verifiedTarget) || verifiedTarget != targetId)
                    ReleaseDotSkill();
                return;
            }

            now = DotOpeningNowProvider();
            _dotAttackVerifiedAt = now;
            bool castAlreadyConfirmed = encounter.CastConfirmed;
            encounter.ObserveMana(now, mana, action, canConfirmCast: attacking);
            if (!castAlreadyConfirmed && encounter.CastConfirmed)
            {
                ResetFailedAttackHistory();
                RecordExpContextCombat(targetId);
            }
            if (encounter.IsSequenceComplete(now))
            {
                ReleaseDotSkill();
                if (!token.IsCancellationRequested && Volatile.Read(ref _stopRequested) == 0 &&
                    _memoryService.TryGetSelectedTargetId(out verifiedTarget) && verifiedTarget == targetId)
                    CycleDotTarget(targetId);
                return;
            }

            // The opening skill can make the client walk to the selected mob before it consumes mana.
            // Keep the hold and give the cast a full timeout after the last displacement.
            if (positionChanged)
                _dotLastAttackProgressAt = now;
            _dotTargetHadAnimation |= action is not (0 or 100) && !StuckDetector.IsActionIdleOrStuck(action);
            double timeoutMs = _dotTargetHadAnimation
                ? BotConstants.Combat.CombatManaStuckTimeoutMs : BotConstants.Combat.CombatNoAnimationTimeoutMs;
            if (!encounter.CastConfirmed && (now - _dotLastAttackProgressAt).TotalMilliseconds >= timeoutMs)
            {
                ReleaseDotSkill();
                stalledTargetId = targetId;
            }
        }

        private void ResumeNormalCombatAfterDot(int targetId, float x, float y)
        {
            ReleaseDotSkill();
            _dotOpeningController.ResumeNormalCombat(targetId);
            ClearDotSweepSelectionState();
            ResetDotMovementProgress();
            _dotLastNormalTarget = targetId;
            try
            {
                _combatHandler.StartAttackEpisode(targetId, x, y);
                HoldSkillThreeForTarget(targetId);
            }
            finally
            {
                ReleaseDotSweepOwnership();
            }
        }

        private CombatTargetValidation ValidateDotTarget(int targetId)
        {
            CombatTargetValidation validation = ValidateCurrentTarget();
            return validation.TargetId == targetId ? validation : default;
        }

        private void SelectDotTarget(int targetId, int durationMs)
        {
            ReleaseDotSkill();
            _dotOpeningController.SelectTarget(targetId, durationMs);
            _dotTargetHadAnimation = false;
            _dotWaitingForPreviousAttackSince = null;
            _dotTargetUnverifiedSince = null;
        }

        private void SkipOrCycleDotTarget(int targetId, string reason)
        {
            ReleaseDotSkill();
            if (!_dotOpeningController.TrySkipTarget(targetId, reason))
            {
                _combatHandler.AvoidTarget(targetId);
                EndDotSweepForRecovery("no eligible targets in the Tab cycle");
                return;
            }

            CycleDotTarget(targetId);
        }

        private void CycleDotTarget(int targetId)
        {
            _dotPendingTabFor = targetId;
            if (!_memoryService.TryGetSelectedTargetId(out int currentId) || (currentId != targetId && (currentId > 0 || targetId > 0)) ||
                Volatile.Read(ref _stopRequested) != 0 ||
                !TryPressTargetCycleKey(DotSweepCameraDistance, out _, out _, out _))
                return;

            _dotPendingTabFor = null;
            _dotSweepTabFrom = targetId;
            _dotSweepTabAt = DotOpeningNowProvider();
            _dotSelectionSample = null;
            SelectDotTarget(0, 0);
            _log("[DoT] Cycling target using Tab.");
        }

        private bool ObserveDotSelection(int targetId, DateTime now, TimeSpan interval)
        {
            if (_dotSelectionSample != targetId)
            {
                _dotSelectionSample = targetId;
                _dotSelectionSampleAt = now;
                return false;
            }
            return now - _dotSelectionSampleAt >= interval;
        }

        private bool EnsureDotSweepCamera()
        {
            LootSystem? loot = LootSystemRef;
            if (_dotSweepLootOwner != null && _dotSweepLootOwner != loot)
                ReleaseDotSweepOwnership();
            if (loot != null && !loot.TryReserveInputForDotSweep(_dotSweepCameraOwner))
            {
                ReleaseDotSweepOwnership();
                return false;
            }
            _dotSweepLootOwner = loot;

            if (!_dotSweepCameraHeld && _wKeyCameraController != null)
            {
                _dotSweepCameraHeld = _wKeyCameraController.TryAcquireExternalCameraOwner(_dotSweepCameraOwner);
                if (!_dotSweepCameraHeld)
                {
                    ReleaseDotSweepOwnership();
                    return false;
                }
            }

            short topDown = _wKeyCameraController?.StationaryVerticalLock ?? BotConstants.Camera.StationaryVerticalLock;
            bool distanceReady = _memoryService.TryGetCameraDistance(out short distance) && distance == DotSweepCameraDistance;
            bool verticalReady = _memoryService.TryGetCameraVerticalLock(out short vertical) && vertical == topDown;
            if ((!distanceReady && !_memoryService.TrySetCameraDistance(DotSweepCameraDistance)) ||
                (!verticalReady && !_memoryService.TrySetCameraVerticalLock(topDown)))
            {
                _dotSweepCameraFailures++;
                return false;
            }

            _dotSweepCameraFailures = 0;
            if (!_dotSweepCameraConfigured)
                _log($"[DoT] Camera configured: Distance={DotSweepCameraDistance}, TopDown=True.");
            _dotSweepCameraConfigured = true;
            return true;
        }

        internal void PauseDotSweepInput()
        {
            lock (_inputLock)
            {
                ReleaseDotSkill();
                ReleaseDotSweepOwnership();
                _dotSelectionSample = null;
                if (_dotOpeningController.IsOpeningActive)
                {
                    _dotWaitingForPreviousAttackSince = null;
                    _dotLastPosition = null;
                    _dotPositionSettlingSince = DotOpeningNowProvider();
                    _dotWasRunning = false;
                }
            }
        }

        private void ReleaseDotSweepOwnership()
        {
            try
            {
                if (_dotSweepCameraHeld)
                    _wKeyCameraController!.ReleaseExternalCameraOwner(_dotSweepCameraOwner, restoreStationary: false);
            }
            finally
            {
                _dotSweepCameraHeld = false;
                _dotSweepLootOwner?.ReleaseInputForDotSweep(_dotSweepCameraOwner);
                _dotSweepLootOwner = null;
                _dotSweepCameraConfigured = false;
            }
        }

        private void ResetDotMovementProgress()
        {
            ResetActionStuckTracking();
            ResetNavigationProgressTracking();
            _connectionWatchdog.Reset();
            _lastMoveProgressPos = null;
            _lastMoveProgressTime = DateTime.MinValue;
            _finalGoalLastProgressTime = DateTime.Now;
        }

        private void EndDotSweepForRecovery(string reason)
        {
            int targetId = _dotOpeningController.ActiveTargetId;
            ReleaseDotSkill();
            ReleaseDotSweepOwnership();
            _dotOpeningController.InterruptSweep(reason);
            ClearDotSweepSelectionState();
            if (targetId > 0)
                _combatHandler.AvoidTarget(targetId);
            ResetDotMovementProgress();
        }

        private void ClearDotSweepSelectionState()
        {
            _dotSweepTabAt = null;
            _dotPendingTabFor = null;
            _dotRetriedUnchangedTabFor = null;
            _dotSelectionSample = null;
            _dotTargetUnverifiedSince = null;
            _dotWaitingForPreviousAttackSince = null;
            _dotLastPosition = null;
            _dotPositionSettlingSince = null;
            _dotWasRunning = false;
            _dotTargetHadAnimation = false;
            _dotReadRetryAt = DateTime.MinValue;
            _dotSweepCameraFailures = 0;
        }

        internal void CancelDotOpening(string reason, bool log = true)
        {
            lock (_inputLock)
            {
                if (_dotOpeningController.IsOpeningActive)
                    ResetDotMovementProgress();
                try
                {
                    if (_dotOpeningController.HasEncounter)
                    {
                        ReleaseSkillThree();
                        _combatHandler.ResetState();
                    }
                }
                finally
                {
                    ReleaseDotSkill();
                    ReleaseDotSweepOwnership();
                    _dotOpeningController.Cancel(reason, log);
                    ClearDotSweepSelectionState();
                    _dotLastNormalTarget = 0;
                    _dotSweepSawKill = false;
                }
            }
        }

        internal void BlockDotOpeningForRecovery(string reason)
        {
            lock (_inputLock)
            {
                if (_dotOpeningController.IsOpeningActive)
                    EndDotSweepForRecovery(reason);
            }
        }

        private void ReleaseDotSkill()
        {
            lock (_inputLock)
            {
                if (_dotHeldSkillKey is not int skillKey)
                    return;

                _dotHeldSkillKey = null;
                _dotOpeningController.Suspend(_dotAttackVerifiedAt);
                _dotAttackVerifiedAt = null;
                try
                {
                    _log($"[Key] {skillKey} up (DoT sweep)");
                    SendDotSkillKeyEvent(skillKey, keyUp: true);
                }
                catch (Exception ex)
                {
                    _log($"[DoT] Skill {skillKey} cleanup key-up failed: {ex.Message}");
                }
            }
        }

        private void SendDotSkillKeyEvent(int skillKey, bool keyUp)
        {
            if (skillKey == 3)
                SendSkillThreeKeyEvent(keyUp);
            else
                SendSkillFourKeyEvent(keyUp);
        }
    }
}
