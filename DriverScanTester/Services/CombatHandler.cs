using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    /// <summary>
    /// Result returned by <see cref="CombatHandler.EvaluateCombatAction"/>.
    /// Tells the caller what input action, if any, should be performed next.
    /// </summary>
    internal enum CombatAction
    {
        /// <summary>No combat action required — proceed with normal movement.</summary>
        None,
        /// <summary>Press TAB to cycle target (non-attacking move mode).</summary>
        TabTarget,
        /// <summary>
        /// A fight just ended — the previously selected mob died (or went stuck/idle for
        /// the idle timeout). Distinct from <see cref="TabTarget"/> so MoveAndAttack
        /// SOD/SOP mode can check for a nearby mob before starting its pink loot scan.
        /// </summary>
        TabAfterKill,
        /// <summary>Press 3 to use attack skill (and stop moving).</summary>
        Attack,
        /// <summary>Waiting during combat (attack cooldown) — skip movement entirely.</summary>
        CombatWait,
        /// <summary>Potion keys were pressed — caller should delay briefly.</summary>
        PotionsUsed,
        /// <summary>
        /// The selected mob is unreachable/not dying (combat watchdog fired) — the caller
        /// must perform the STANDARD unstuck action (reverse-diagonal recovery) so the
        /// player really walks away from the stuck spot. Combat is suppressed while the
        /// unstuck routine is active so TAB/attack cannot interrupt it.
        /// </summary>
        Unstuck,
        /// <summary>
        /// The attack animation plays but neither mana is consumed NOR real position progress
        /// is made for the mana-stuck timeout — the attack is NOT connecting
        /// (phantom/unreachable target, mob HP never drops). The caller must physically
        /// reposition: walk toward the next waypoint for a short time, then TAB and attack the
        /// (re-selected) target again.
        /// </summary>
        RepositionAndRetry,

        /// <summary>
        /// The selected target is not a confirmed monster (other player, NPC, invalid or
        /// unknown/unreadable). The caller must release the attack key, cancel any pending
        /// attack retry, invalidate the combat context and never re-press 3 for this target.
        /// </summary>
        TargetRejected
    }

    /// <summary>
    /// Encapsulates all combat-related logic extracted from MovementSystem.
    /// Evaluates game state and returns <see cref="CombatAction"/> instructions.
    /// </summary>
    internal class CombatHandler
    {
        // ── Knight Animation Constants ──
        private const int KnightAttackedMin = BotConstants.Combat.KnightAttackedMin;
        private const int KnightAttackedMax = BotConstants.Combat.KnightAttackedMax;

        // ── Timings ──
        private const double IDLE_TIMEOUT_SECONDS = BotConstants.Combat.IdleTimeoutSeconds;
        private const double MOVE_MODE_TAB_INTERVAL_SECONDS = BotConstants.Combat.MoveModeTabIntervalSeconds;
        private const double COMBAT_STUCK_TIMEOUT_MS = BotConstants.Combat.CombatStuckTimeoutMs;
        private const float COMBAT_STUCK_POS_EPSILON = BotConstants.Combat.CombatStuckPosEpsilon;
        private const double COMBAT_MANA_STUCK_TIMEOUT_MS = BotConstants.Combat.CombatManaStuckTimeoutMs;
        private const double COMBAT_NO_ANIMATION_TIMEOUT_MS = BotConstants.Combat.CombatNoAnimationTimeoutMs;
        private const float COMBAT_MANA_STUCK_MOVE_PROGRESS = BotConstants.Combat.CombatManaStuckMoveProgressUnits;

        /// <summary>
        /// After an attack-not-connecting stall the selected target is skipped for this long.
        /// TAB can cycle straight back to the same unreachable mob; without a short avoidance
        /// window the bot would immediately attack it again and burn another stall timeout.
        /// </summary>
        private const double AVOID_TARGET_SECONDS = 5.0;
        private static readonly TimeSpan StalledTargetIgnoreDuration = TimeSpan.FromMinutes(1);
        private readonly ConcurrentDictionary<int, DateTimeOffset> _stalledTargetIgnoreUntil = new();
        private readonly TimeProvider _clock;

        /// <summary>Minimum spacing between avoidance TAB presses so the key is never spammed.</summary>
        private const double AVOID_TARGET_TAB_INTERVAL_MS = 1000.0;

        // ── State ──
        private bool _wasAttacking;
        internal event Action<float, float>? AttackEpisodeStarted;
        internal event Action? AttackEpisodeEnded;
        /// <summary>
        /// Monster id of the current attack episode. Used to recognize a DIRECT target
        /// replacement (A → B without an empty-target interval), which starts a fresh
        /// DoT opening for B. Staying on A never restarts it.
        /// </summary>
        private int _currentTargetId;
        private DateTime _lastNonIdleActionTime = DateTime.MinValue;
        private DateTime _lastMoveModeTabTime = DateTime.MinValue;
        private DateTime _combatIdleStartTime = DateTime.MinValue;

        // ── Combat stuck detection (mana + position based) ──
        // A real attack consumes mana (skill 3), and standing still is the normal combat
        // posture — so a static position alone proves nothing. But position AND mana both
        // stale for the timeout means the player is NOT actually fighting (unreachable
        // mob / attack not connecting, while the animation may still play). That triggers
        // the standard unstuck action.
        // NOTE: mana regenerates over time and potions raise it — only a DECREASE proves
        // the skill actually consumed mana (attack connecting). Increases are ignored.
        /// <summary>Last time mana DROPPED (was consumed) while a mob was selected (MinValue = not yet sampled).</summary>
        private DateTime _lastManaChangeAt = DateTime.MinValue;
        /// <summary>Previous mana sample (for consumption detection — decreases only).</summary>
        private int _lastManaValue = int.MinValue;
        private bool _manaConsumedOnCurrentTarget;
        /// <summary>Last time the player position changed while a mob was selected.</summary>
        private DateTime _lastCombatPosChangeAt = DateTime.MinValue;
        /// <summary>Previous position sample (for change detection).</summary>
        private (float X, float Y)? _lastCombatPos = null;
        /// <summary>
        /// Position of the last confirmed movement progress during the current attack episode
        /// (the movement-progress anchor). Only a displacement of at least
        /// <see cref="COMBAT_MANA_STUCK_MOVE_PROGRESS"/> units from this anchor counts as progress;
        /// small per-tick steps and oscillation never accumulate.
        /// </summary>
        private (float X, float Y)? _movementProgressAnchor = null;
        /// <summary>
        /// Last time real movement progress (>= <see cref="COMBAT_MANA_STUCK_MOVE_PROGRESS"/> units
        /// from the anchor) was observed. Tracked separately from <see cref="_lastManaChangeAt"/>,
        /// which must keep representing mana consumption only.
        /// </summary>
        private DateTime _lastMovementProgressAt = DateTime.MinValue;
        private bool _externallySuspended;
        private DateTime _externalSuspensionStartedAt = DateTime.MinValue;

        // ── Attack input feedback (fast "attack did nothing" detection) ──
        // The key press is performed by MovementSystem; it reports the exact moment skill 3
        // was pressed so a game-rejected attack (no animation at all, no mana) can be told
        // apart from a slow but legitimate first swing.
        private DateTime _attackInputAt = DateTime.MinValue;
        private bool _attackAnimationObserved;
        private bool _attackManaObserved;

        internal bool AttackManaObserved => _attackInputAt != DateTime.MinValue && _attackManaObserved;
        internal int VerifiedAttackManaSpendCount { get; private set; }
        internal bool ManaConsumedOnCurrentTarget => _manaConsumedOnCurrentTarget;
        internal int StalledTargetWithoutMana { get; private set; }

        // ── Recently unreachable target avoidance ──
        private int _avoidTargetId;
        private DateTime _avoidTargetUntil = DateTime.MinValue;
        private bool _avoidTargetLogged;

        /// <summary>Last target id for which a player-target diagnostic screenshot was saved.</summary>
        private int _playerScreenshotTargetId = int.MinValue;

        /// <summary>
        /// Minimum ms of continuous idle action (0/25/1) while a target is still selected
        /// before declaring the mob dead and TABbing. Prevents false triggers from brief
        /// animation pauses like hit-recovery or action transitions.
        /// </summary>
        private const double COMBAT_IDLE_TIMEOUT_MS = 1000.0;

        // ── Logging ──
        private readonly Action<string> _log;

        public CombatHandler(Action<string> log, TimeProvider? clock = null)
        {
            _log = log;
            _clock = clock ?? TimeProvider.System;
        }

        private DateTime _nextSpeedPotionCheck;

        internal bool ShouldCheckSpeedPotions(DateTime now)
        {
            if (_externallySuspended || now < _nextSpeedPotionCheck)
                return false;

            _nextSpeedPotionCheck = now.AddSeconds(BotConstants.SpeedPotion.CheckIntervalSeconds);
            return true;
        }

        /// <summary>
        /// Evaluates the current combat situation and returns the action MovementSystem should take.
        /// This method is synchronous — no async or I/O operations.
        /// </summary>
        /// <param name="memoryService">Game memory service for reading state.</param>
        /// <param name="currentMode">The bot mode of the current waypoint.</param>
        /// <param name="isUnstuckActive">Whether the unstuck routine is currently active.</param>
        /// <param name="currX">Current player X (used by the mana+position stuck detection).</param>
        /// <param name="currY">Current player Y (used by the mana+position stuck detection).</param>
        /// <param name="targetSafety">
        /// Central target classifier/authorizer. When supplied, every attack decision uses it;
        /// only a confirmed monster may be attacked. Null keeps the legacy caller decision (the
        /// physical key press is still gated by MovementSystem.HoldSkillThree).
        /// </param>
        /// <returns>A <see cref="CombatAction"/> describing what input to perform next.</returns>
        public CombatAction EvaluateCombatAction(
            GameMemoryService memoryService,
            BotMode currentMode,
            bool isUnstuckActive,
            float currX,
            float currY,
            CombatTargetSafety? targetSafety = null) =>
            EvaluateCombatAction(memoryService, currentMode, isUnstuckActive, currX, currY,
                targetSafety == null ? null : () => targetSafety.Validate());

        internal CombatAction EvaluateCombatAction(
            GameMemoryService memoryService,
            BotMode currentMode,
            bool isUnstuckActive,
            float currX,
            float currY,
            Func<CombatTargetValidation>? validateTarget)
        {
            StalledTargetWithoutMana = 0;
            if (_externallySuspended)
                return CombatAction.None;

            if (currentMode != BotMode.MoveAndAttack && currentMode != BotMode.MoveAndAttackAndLoot)
            {
                return CombatAction.None;
            }

            if (isUnstuckActive)
            {
                return CombatAction.None;
            }

            int anim1 = memoryService.GetAnimation1();
            int targetId = memoryService.GetSelectedTargetId();
            byte currentAction = memoryService.GetCurrentAction();

            if (anim1 > KnightAttackedMin && anim1 < KnightAttackedMax)
            {
                _log($"[Combat] Player is being attacked (Anim: {anim1})");
            }

            if (targetId > 0)
            {
                // ── Central target validation: only a confirmed monster may be attacked ──
                // The legacy id boundary alone is NOT proof of a monster (a real player was
                // selected with TargetId=718 on 2026-10-29). The independent other-player
                // marker scan is mandatory, and an unreadable/stale answer means "unknown",
                // which never authorizes an attack.
                if (validateTarget != null)
                {
                    CombatTargetValidation validation = validateTarget();
                    if (validation.IsAutoBuffCastSelection)
                    {
                        // The client can leave the buff recipient selected until TAB finds
                        // a monster. Clear attack progress and let ordinary movement continue.
                        ClearAttackEpisode();
                        return EvaluateTargetCycle();
                    }
                    if (!validation.AttackAllowed)
                    {
                        if (validation.Kind == TargetEntityKind.OtherPlayer &&
                            validation.PlayerMarker == null &&
                            _playerScreenshotTargetId != targetId)
                        {
                            // Preserve the existing player-target diagnostic for the
                            // player-id-domain case (the marker-based case is captured by
                            // the presence scanner itself).
                            _playerScreenshotTargetId = targetId;
                            CapturePlayerScreenshot();
                        }

                        ClearAttackEpisode();
                        return CombatAction.TargetRejected;
                    }
                }
                else if (GameMemoryService.IsPlayerTargetId(targetId))
                {
                    // Legacy caller without the central safety service.
                    CapturePlayerScreenshot();
                    _log($"[Combat] Target ID {targetId} is a player character — skipping attack. TAB.");
                    EndAttackEpisode();
                    _currentTargetId = 0;
                    _combatIdleStartTime = DateTime.MinValue;
                    return CombatAction.TabTarget;
                }

                // ── Recently unreachable target avoidance ──
                // A previous attack against this exact target did not connect. TAB can cycle
                // straight back to it (common when only one mob is nearby), which used to
                // restart the full stall window. Skip it once and cycle the target instead so
                // another mob or normal route movement gets control immediately.
                if (IsAvoidingTarget(targetId))
                {
                    if ((DateTime.Now - _lastMoveModeTabTime).TotalMilliseconds >= AVOID_TARGET_TAB_INTERVAL_MS)
                    {
                        _lastMoveModeTabTime = DateTime.Now;
                        ClearAttackEpisode();
                        if (!_avoidTargetLogged)
                        {
                            _avoidTargetLogged = true;
                            _log($"[Combat] Target {targetId} is temporarily avoided (attack did not connect) — cycling target / letting route movement continue.");
                        }

                        return CombatAction.TabTarget;
                    }

                    // Between cycle attempts, keep normal route movement alive. Returning
                    // CombatWait here would park the character next to an unreachable mob.
                    // The avoidance window expires on its own after a few seconds.
                    return CombatAction.None;
                }

                // A direct target replacement keeps the held key and starts fresh progress tracking.
                bool targetChanged = _currentTargetId > 0 && _currentTargetId != targetId;
                if (!_wasAttacking || targetChanged)
                {
                    bool needsAttack = !_wasAttacking;
                    StartAttackEpisode(targetId, currX, currY);
                    if (needsAttack)
                        return CombatAction.Attack;
                }
                _currentTargetId = targetId;

                // ── Unified idle/stuck detection ──
                // If a mob is still selected, require continuous idle action (0/25/1)
                // for the idle timeout before declaring it dead. Brief animation pauses
                // from hit-recovery, action transitions, etc. are ignored.
                if (memoryService.IsMobSelected())
                {
                    const double idleTimeoutMs = COMBAT_IDLE_TIMEOUT_MS;

                    bool isIdle = StuckDetector.IsActionIdleOrStuck(currentAction) || currentAction == 0;
                    if (isIdle)
                    {
                        if (_combatIdleStartTime == DateTime.MinValue)
                        {
                            _combatIdleStartTime = DateTime.Now;
                            _log($"[Combat] Action idle — waiting {idleTimeoutMs:F0}ms before declaring stuck.");
                            return CombatAction.CombatWait;
                        }

                        double idleMs = (DateTime.Now - _combatIdleStartTime).TotalMilliseconds;
                        if (idleMs >= idleTimeoutMs)
                        {
                            // A held attack with no mana cost and a still-selected mob is
                            // a failed attempt. Check the latest sample before treating it as a kill.
                            if (_attackInputAt != DateTime.MinValue && !_manaConsumedOnCurrentTarget)
                            {
                                DateTime now = DateTime.Now;
                                bool canCompareMana = memoryService.TryGetMana(out short idleMana) && _lastManaValue != int.MinValue;
                                if (canCompareMana)
                                    ObserveMana(idleMana, now, currentAction);
                                if (!_manaConsumedOnCurrentTarget)
                                {
                                    _combatIdleStartTime = DateTime.MinValue;
                                    return RepositionAndAvoidCurrentTarget(currX, currY, now, canCompareMana);
                                }
                            }

                            _log($"[Combat] Action stuck for {idleMs:F0}ms. Mob dead or stuck. TAB.");
                            EndAttackEpisode();
                            _currentTargetId = 0;
                            _combatIdleStartTime = DateTime.MinValue;
                            return CombatAction.TabAfterKill;
                        }

                        // Still waiting for idle timeout
                        return CombatAction.CombatWait;
                    }
                }

                // Any non-idle action, or no mob selected, resets the idle timer
                _combatIdleStartTime = DateTime.MinValue;

                short? sampledMana = memoryService.TryGetMana(out short mana) ? mana : null;
                CombatAction progressAction = CheckAttackProgress(sampledMana, (currX, currY), currentAction, DateTime.Now);
                if (progressAction != CombatAction.None)
                    return progressAction;

                // ── Update non-idle timestamp for running/attacking actions ──
                if (currentAction == 27 || currentAction == 3 || currentAction == 28 || currentAction == 39)
                {
                    _lastNonIdleActionTime = DateTime.Now;
                }

                // Skill 3 is held by MovementSystem — skip movement, keep waiting in combat
                return CombatAction.CombatWait;
            }

            return EvaluateTargetCycle();
        }

        private CombatAction CheckAttackProgress(short? sampledMana, (float X, float Y)? position, byte currentAction,
            DateTime now)
        {
            // Track whether the held skill produced any attack animation. A completely idle
            // action byte after the key press is strong evidence that the game rejected
            // the attack (unreachable target / stale selection), not that the swing is
            // merely slow.
            bool noAttackAnimation = currentAction == 0 ||
                                     currentAction == 100 ||
                                     StuckDetector.IsActionIdleOrStuck(currentAction);
            if (!noAttackAnimation)
            {
                _attackAnimationObserved = true;
            }

            // ── Attack-not-connecting detection: no mana AND no movement progress ──
            // Reposition when neither mana consumption nor movement shows progress.
            // The first mana decrease doubles the stall window for this target.
            //
            // Movement progress is a second, independent source of legitimate activity: a
            // selected target that still has to be reached (running for more than the
            // timeout) consumes no mana at all, which used to look like a failed attack.
            //
            // IMPORTANT: only a mana DECREASE counts as attack progress. Natural
            // mana regeneration / mana potions raise the value; treating those as
            // progress used to reset the stall timer forever (a slow +1 MP regen
            // every few seconds) so the phantom-attack hang never triggered a
            // reposition or unstuck.
            bool canCompareMana = sampledMana.HasValue && _lastManaValue != int.MinValue;
            if (sampledMana is short mana)
                ObserveMana(mana, now, currentAction);

            if (position is not { } current)
                return CombatAction.None;

            var (currX, currY) = current;
            // Movement progress is tracked independently and never touches
            // _lastManaChangeAt (that timestamp must keep meaning "mana consumed").
            UpdateMovementProgress(currX, currY, now);

            // ── Fast "the attack input did nothing" detection ──
            // Use the shorter window if this target has yet to consume mana and
            // the last key press produced no attack animation.
            // React after a short animation-start window instead of waiting for the
            // full mana-stall timeout. The movement-progress guard keeps a legitimate
            // pursuit (still running toward the mob) from being interrupted.
            if (!_manaConsumedOnCurrentTarget &&
                !_attackAnimationObserved &&
                _attackInputAt != DateTime.MinValue &&
                (now - _attackInputAt).TotalMilliseconds >= COMBAT_NO_ANIMATION_TIMEOUT_MS &&
                _lastMovementProgressAt < _attackInputAt)
            {
                double waitedMs = (now - _attackInputAt).TotalMilliseconds;
                _log($"[Combat] Attack input produced no animation for {waitedMs:F0}ms and no mana " +
                     $"was consumed — the game rejected the attack. player=({currX:F1},{currY:F1}), " +
                     $"target={_currentTargetId}, action={currentAction}, lastMana={_lastManaValue}. " +
                     $"Repositioning / cycling the unreachable target.");
                return RepositionAndAvoidCurrentTarget(currX, currY, now, canCompareMana);
            }

            // Only fire when mana was actually sampled at least once (otherwise the
            // unreadable-mana case falls through to the position-based check below).
            // The stall window is anchored on the MOST RECENT of the two progress signals.
            if (_lastManaValue != int.MinValue)
            {
                DateTime lastProgressAt = _lastManaChangeAt > _lastMovementProgressAt
                    ? _lastManaChangeAt
                    : _lastMovementProgressAt;
                double manaStallTimeoutMs = _manaConsumedOnCurrentTarget
                    ? 2 * COMBAT_MANA_STUCK_TIMEOUT_MS
                    : COMBAT_MANA_STUCK_TIMEOUT_MS;

                if (lastProgressAt != DateTime.MinValue &&
                    (now - lastProgressAt).TotalMilliseconds >= manaStallTimeoutMs)
                {
                    double sinceManaMs = _lastManaChangeAt == DateTime.MinValue
                        ? -1
                        : (now - _lastManaChangeAt).TotalMilliseconds;
                    double sinceMovementMs = _lastMovementProgressAt == DateTime.MinValue
                        ? -1
                        : (now - _lastMovementProgressAt).TotalMilliseconds;
                    float anchorDisplacement = _movementProgressAnchor.HasValue
                        ? GeometryUtils.Distance(currX, currY, _movementProgressAnchor.Value.X, _movementProgressAnchor.Value.Y)
                        : 0f;
                    string anchorText = _movementProgressAnchor.HasValue
                        ? $"({_movementProgressAnchor.Value.X:F1},{_movementProgressAnchor.Value.Y:F1})"
                        : "none";

                    _log($"[Combat] Attack not connecting for {(now - lastProgressAt).TotalMilliseconds:F0}ms — " +
                         $"sinceLastManaConsumption={sinceManaMs:F0}ms, sinceMovementProgress={sinceMovementMs:F0}ms, " +
                         $"player=({currX:F1},{currY:F1}), progressAnchor={anchorText}, anchorDisplacement={anchorDisplacement:F2}, " +
                         $"requiredMovement={COMBAT_MANA_STUCK_MOVE_PROGRESS:F1}, lastMana={_lastManaValue}. " +
                         $"Reason: neither a sampled mana decrease nor >= {COMBAT_MANA_STUCK_MOVE_PROGRESS:F1} units of position progress for {manaStallTimeoutMs:F0}ms. Target HP is not measured; repositioning toward next waypoint.");
                    return RepositionAndAvoidCurrentTarget(currX, currY, now, canCompareMana);
                }
            }

            // ── Combat stuck detection fallback: mana + position unchanged ──
            // Only reachable when the mana read is unavailable (otherwise the mana+movement
            // check above fires first). Position AND mana both unchanged for the longer
            // timeout means the player is NOT actually fighting (unreachable mob / attack
            // not connecting, while the animation may still play). Trigger the STANDARD
            // unstuck action so the player really walks away from the stuck spot.
            if (_lastCombatPos is not { } lastPosition ||
                GeometryUtils.Distance(currX, currY, lastPosition.X, lastPosition.Y) > COMBAT_STUCK_POS_EPSILON)
            {
                _lastCombatPosChangeAt = now;
            }
            _lastCombatPos = (currX, currY);

            if (_lastManaChangeAt != DateTime.MinValue &&
                _lastCombatPosChangeAt != DateTime.MinValue &&
                (now - _lastManaChangeAt).TotalMilliseconds >= COMBAT_STUCK_TIMEOUT_MS &&
                (now - _lastCombatPosChangeAt).TotalMilliseconds >= COMBAT_STUCK_TIMEOUT_MS)
            {
                _log($"[Combat] Position and mana unchanged for {COMBAT_STUCK_TIMEOUT_MS:F0}ms while a mob is selected — attack not consuming mana, player is stuck. Starting standard unstuck.");
                MarkCurrentTargetUnreachable();
                return CombatAction.Unstuck;
            }

            return CombatAction.None;
        }

        private CombatAction EvaluateTargetCycle()
        {
            bool killedSinceLastEvaluation = _wasAttacking;
            ClearAttackEpisode();

            // Handle a lost combat target immediately so that the post-kill close check
            // and loot do not have to wait for the ordinary target-cycle interval.
            if (!killedSinceLastEvaluation &&
                (DateTime.Now - _lastMoveModeTabTime).TotalSeconds < MOVE_MODE_TAB_INTERVAL_SECONDS)
                return CombatAction.None;

            _lastMoveModeTabTime = DateTime.Now;
            return killedSinceLastEvaluation ? CombatAction.TabAfterKill : CombatAction.TabTarget;
        }

        /// <summary>
        [DllImport("user32.dll", SetLastError = true)]
        private static extern nint FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetClientRect(nint hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ClientToScreen(nint hWnd, ref POINT lpPoint);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        /// <summary>
        /// Finds the game window and captures its client area as a PNG file
        /// in Screenshots/PlayerSelected/ with the current date/time.
        /// </summary>
        private void CapturePlayerScreenshot()
        {
            try
            {
                nint hwnd = FindWindow(null, "Legend of Ares");
                if (hwnd == nint.Zero) hwnd = FindWindow(null, "Ares");
                if (hwnd == nint.Zero) hwnd = FindWindow(null, "Nostalgia");
                if (hwnd == nint.Zero) hwnd = FindWindow(null, "Epic Of Ares Client");

                int captureX = 0, captureY = 0, captureW = BotConstants.Loot.BitmapWidth, captureH = BotConstants.Loot.BitmapHeight;

                if (hwnd != nint.Zero)
                {
                    if (GetClientRect(hwnd, out RECT clientRect))
                    {
                        POINT topLeft = new POINT { X = 0, Y = 0 };
                        if (ClientToScreen(hwnd, ref topLeft))
                        {
                            captureX = topLeft.X;
                            captureY = topLeft.Y;
                            captureW = clientRect.Right - clientRect.Left;
                            captureH = clientRect.Bottom - clientRect.Top;
                        }
                    }
                }

                using (Bitmap bitmap = new Bitmap(captureW, captureH))
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.CopyFromScreen(captureX, captureY, 0, 0, bitmap.Size);

                    string screenshotsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "Screenshots", "PlayerSelected");
                    Directory.CreateDirectory(screenshotsDir);

                    string fileName = $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.png";
                    string filePath = Path.Combine(screenshotsDir, fileName);

                    bitmap.Save(filePath, ImageFormat.Png);
                    _log($"[Combat] Player screenshot saved: {filePath}");
                }
            }
            catch (Exception ex)
            {
                _log($"[Combat] Failed to save player screenshot: {ex.Message}");
            }
        }

        /// <summary>
        /// Pauses watchdog/targeting evaluation while MovementSystem owns a temporary grouping
        /// walk. Internal combat state is preserved; elapsed suspension time is removed from its
        /// timers on resume so the deliberate no-attack interval cannot fabricate a mana-stuck.
        /// </summary>
        public void SuspendForExternalMovement()
        {
            if (_externallySuspended)
                return;
            _externallySuspended = true;
            _externalSuspensionStartedAt = DateTime.Now;
        }

        public void ResumeAfterExternalMovement()
        {
            if (!_externallySuspended)
                return;

            TimeSpan suspension = DateTime.Now - _externalSuspensionStartedAt;
            ShiftTimestamp(ref _lastNonIdleActionTime, suspension);
            ShiftTimestamp(ref _lastMoveModeTabTime, suspension);
            ShiftTimestamp(ref _nextSpeedPotionCheck, suspension);
            ShiftTimestamp(ref _combatIdleStartTime, suspension);
            ShiftTimestamp(ref _lastManaChangeAt, suspension);
            ShiftTimestamp(ref _lastCombatPosChangeAt, suspension);
            ShiftTimestamp(ref _lastMovementProgressAt, suspension);
            ShiftTimestamp(ref _attackInputAt, suspension);
            ShiftTimestamp(ref _avoidTargetUntil, suspension);
            _externalSuspensionStartedAt = DateTime.MinValue;
            _externallySuspended = false;
        }

        private static void ShiftTimestamp(ref DateTime timestamp, TimeSpan shift)
        {
            if (timestamp != DateTime.MinValue)
                timestamp = timestamp.Add(shift);
        }

        /// <summary>Records a TAB pressed by MovementSystem outside normal combat evaluation.</summary>
        public void NotifyTargetCyclePressed()
        {
            _lastMoveModeTabTime = DateTime.Now;
        }

        /// <summary>
        /// Called by MovementSystem immediately AFTER skill 3 is physically held. Starts the
        /// fast "attack produced no animation" watchdog. It is intentionally not called for the
        /// one-second retry press: a retry must not postpone the first press's reaction window.
        /// </summary>
        public void NotifyAttackInputPressed(short? manaBeforePress = null) =>
            StartAttackInputWatch(manaBeforePress, DateTime.Now);

        private void StartAttackInputWatch(short? manaBeforePress, DateTime now)
        {
            _attackInputAt = now;
            _attackAnimationObserved = false;
            _attackManaObserved = false;
            _lastManaValue = manaBeforePress.HasValue ? manaBeforePress.Value : int.MinValue;
            _lastManaChangeAt = _attackInputAt;
        }

        internal void ObserveMana(short mana, byte action = 0) => ObserveMana(mana, DateTime.Now, action);

        private void ObserveMana(short mana, DateTime now, byte action)
        {
            if (_lastManaValue != int.MinValue && mana < _lastManaValue)
            {
                _lastManaChangeAt = now;
                _manaConsumedOnCurrentTarget = true;
                if (_attackInputAt != DateTime.MinValue)
                {
                    _attackManaObserved = true;
                    if (IsSkillAttackAction(action))
                        VerifiedAttackManaSpendCount++;
                }
            }
            _lastManaValue = mana;
        }

        internal static bool IsSkillAttackAction(byte action)
        {
            // The live ranged combat trace reports 137 through the mana-consuming swing.
            const byte rangedAttackAction = 137;
            // Both Spearman skill animations are observed during mana-consuming swings.
            const byte spearmanSkillAttackAction = 90;
            const byte alternateSpearmanSkillAttackAction = 91;
            int baseAction = action >= 100 ? action - 100 : action;
            return action is rangedAttackAction or spearmanSkillAttackAction or alternateSpearmanSkillAttackAction ||
                   baseAction is BotConstants.ActionValues.Attacking or BotConstants.ActionValues.AttackingNoWeapon;
        }

        /// <summary>
        /// Clears the short unreachable-target avoidance. Used only after a VERIFIED physical
        /// reposition: the target may be reachable from the new position, so it must be allowed
        /// to receive a normal attack again.
        /// </summary>
        public void ClearTargetAvoidance()
        {
            _avoidTargetId = 0;
            _avoidTargetUntil = DateTime.MinValue;
            _avoidTargetLogged = false;
        }

        /// <summary>
        /// Consumes the current attack episode. Keeps the target-avoidance window intact so the
        /// just-stalled monster is not immediately re-attacked when TAB cycles back to it.
        /// </summary>
        private void ClearAttackEpisode()
        {
            EndAttackEpisode();
            _currentTargetId = 0;
            _combatIdleStartTime = DateTime.MinValue;
            ResetAttackProgress();
        }

        private void EndAttackEpisode()
        {
            if (!_wasAttacking)
                return;
            _wasAttacking = false;
            AttackEpisodeEnded?.Invoke();
        }

        internal void ResetAttackProgress()
        {
            _lastManaValue = int.MinValue;
            _manaConsumedOnCurrentTarget = false;
            _lastCombatPos = null;
            _lastManaChangeAt = DateTime.MinValue;
            _lastCombatPosChangeAt = DateTime.MinValue;
            _movementProgressAnchor = null;
            _lastMovementProgressAt = DateTime.MinValue;
            _attackInputAt = DateTime.MinValue;
            _attackAnimationObserved = false;
            _attackManaObserved = false;
        }

        /// <summary>
        /// Marks the current monster as temporarily avoided after a failed attack episode and
        /// consumes the stall signal. Rearming both progress clocks prevents the same expired
        /// stall from returning <see cref="CombatAction.RepositionAndRetry"/> on every 100 ms
        /// tick while the recovery is still being handled.
        /// </summary>
        private CombatAction RepositionAndAvoidCurrentTarget(float currX, float currY, DateTime now, bool canCompareMana)
        {
            if (canCompareMana && !_manaConsumedOnCurrentTarget)
                StalledTargetWithoutMana = _currentTargetId;
            MarkCurrentTargetUnreachable();

            _lastManaChangeAt = now;
            _lastMovementProgressAt = now;
            _movementProgressAnchor = (currX, currY);
            return CombatAction.RepositionAndRetry;
        }

        internal bool IsAvoidingTarget(int targetId) =>
            IsIgnoringStalledTarget(targetId) || (targetId == _avoidTargetId && DateTime.Now < _avoidTargetUntil);

        internal bool IsIgnoringStalledTarget(int targetId) =>
            _stalledTargetIgnoreUntil.TryGetValue(targetId, out var until) && _clock.GetUtcNow() < until;

        internal void IgnoreStalledTarget(int targetId)
        {
            DateTimeOffset now = _clock.GetUtcNow();
            foreach (var target in _stalledTargetIgnoreUntil)
            {
                if (target.Value <= now)
                    _stalledTargetIgnoreUntil.TryRemove(target);
            }
            _stalledTargetIgnoreUntil[targetId] = now + StalledTargetIgnoreDuration;
        }

        internal void ClearStalledTargetIgnores() => _stalledTargetIgnoreUntil.Clear();

        internal void AvoidTarget(int targetId)
        {
            _avoidTargetId = targetId;
            _avoidTargetUntil = DateTime.Now.AddSeconds(AVOID_TARGET_SECONDS);
            _avoidTargetLogged = false;
        }

        private void MarkCurrentTargetUnreachable()
        {
            if (_currentTargetId > 0)
                AvoidTarget(_currentTargetId);

            _attackInputAt = DateTime.MinValue;
            _attackAnimationObserved = false;
        }

        /// <summary>
        /// Resets all combat tracking state (called when waypoints advance or unstuck ends).
        /// The short unreachable-target avoidance window is deliberately preserved: it must
        /// outlive a combat reset, otherwise the next Evaluate would attack the same phantom
        /// target again.
        /// </summary>
        public void ResetState()
        {
            ClearAttackEpisode();
        }

        /// <summary>
        /// Starts a new attack episode for <paramref name="targetId"/> and baselines every
        /// watchdog. Used for a genuinely new encounter (first target or a direct monster
        /// replacement) so stale mana/position progress from the previous monster cannot
        /// authorize or suppress an action against the new one.
        /// </summary>
        internal void StartAttackEpisode(int targetId, float currX, float currY)
        {
            _wasAttacking = true;
            _currentTargetId = targetId;
            AttackEpisodeStarted?.Invoke(currX, currY);
            _lastNonIdleActionTime = DateTime.Now;
            _combatIdleStartTime = DateTime.MinValue;

            // Start the mana+position stuck-detection baseline at attack start:
            // if NEITHER changes for the timeout, the attack is not connecting.
            _lastManaChangeAt = DateTime.Now;
            _lastCombatPosChangeAt = DateTime.Now;
            _lastManaValue = int.MinValue;
            _manaConsumedOnCurrentTarget = false;
            _lastCombatPos = (currX, currY);
            // Independent movement-progress baseline: chasing a mob can legitimately
            // take longer than the mana-stall timeout without consuming any mana.
            _movementProgressAnchor = (currX, currY);
            _lastMovementProgressAt = DateTime.Now;
            // A new episode starts before MovementSystem actually presses the key; the
            // press timestamp is reported by NotifyAttackInputPressed afterwards.
            _attackInputAt = DateTime.MinValue;
            _attackAnimationObserved = false;
        }

        /// <summary>
        /// Records movement progress for the mana-stall window: the current position becomes the
        /// new anchor only when the Euclidean displacement from the previous anchor reaches
        /// <see cref="COMBAT_MANA_STUCK_MOVE_PROGRESS"/> units. Sub-threshold steps and oscillation
        /// are ignored, so only real travel toward (or around) the selected mob refreshes the
        /// progress timestamp — a character that merely jitters in place still stalls.
        /// </summary>
        private void UpdateMovementProgress(float currX, float currY, DateTime now)
        {
            if (!_movementProgressAnchor.HasValue)
            {
                _movementProgressAnchor = (currX, currY);
                _lastMovementProgressAt = now;
                return;
            }

            float displacement = GeometryUtils.Distance(
                currX, currY, _movementProgressAnchor.Value.X, _movementProgressAnchor.Value.Y);
            if (displacement < COMBAT_MANA_STUCK_MOVE_PROGRESS)
                return;

            _movementProgressAnchor = (currX, currY);
            _lastMovementProgressAt = now;
        }
    }
}
