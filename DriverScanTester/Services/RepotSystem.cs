using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Utils;

namespace DriverScanTester.Services
{
    internal sealed class ShopCloseTimeoutException(int attempts)
        : TimeoutException($"Shop still open after {attempts} Escape attempts.") { }

    public class RepotSystem
    {
        private readonly GameMemoryService _memoryService;
        private readonly Action<string> _log;
        private readonly ItemSellerService _itemSeller;

        public RepotSystem(
            GameMemoryService memoryService,
            Action<string> log,
            WKeyCameraController? wKeyCameraController = null)
        {
            _memoryService = memoryService;
            _log = log;
            _itemSeller = new ItemSellerService(memoryService, log, wKeyCameraController);
        }

        // --- Potion buy targets (can be overridden per-profile) ---
        /// <summary>Target count for HP potions (buy up to this many). Default = BotConstants.Repot.HpBuyTarget.</summary>
        public int HpBuyTarget { get; set; } = BotConstants.Repot.HpBuyTarget;
        /// <summary>Target count for Mana potions (buy up to this many). Default = BotConstants.Repot.ManaBuyTarget.</summary>
        public int ManaBuyTarget { get; set; } = BotConstants.Repot.ManaBuyTarget;
        /// <summary>Target count for Red potions (buy up to this many). Default = BotConstants.Repot.RedBuyTarget.</summary>
        public int RedBuyTarget { get; set; } = BotConstants.Repot.RedBuyTarget;
        /// <summary>Target count for White potions (buy up to this many). Default = BotConstants.Repot.WhiteBuyTarget.</summary>
        public int WhiteBuyTarget { get; set; } = BotConstants.Repot.WhiteBuyTarget;

        #region State Checks

        public bool IsShopOpen()
        {
            return _memoryService.IsShopOpen();
        }

        public int GetManaPotionCount()
        {
            return _memoryService.GetManaPotionCount();
        }

        public int GetRedPotionCount()
        {
            return _memoryService.GetRedPotionCount();
        }

        public int GetWhitePotionCount()
        {
            return _memoryService.GetWhitePotionCount();
        }

        public int GetHpPotionCount()
        {
            return _memoryService.GetHpPotionCount();
        }

        public int GetSorPotionCount()
        {
            return _memoryService.GetSorPotionCount();
        }

        public int GetInventoryItemType(int slotIndex)
        {
            return _memoryService.GetInventoryItemType(slotIndex);
        }

        public bool IsSellConfirmWindowOpen()
        {
            return _memoryService.IsSellConfirmWindowOpen();
        }

        #endregion

        #region Shop Operations

        // Window-relative position for clicking the shop NPC.
        // With window at (541,91), shop click should be at (685,550).
        // Relative to window: (685-541, 550-91) = (144, 459).
        // Calibrated to give screen (590,565) at window (445,105).
        // NOTE: kept as a fallback only — the primary open path is the
        // seller mouseover scan (see OpenShop), which locates the NPC by
        // sweeping the view until the mouse points at it.
        private const int ShopRelX = 145;
        private const int ShopRelY = 460;
        private const int PotionQuantityDialogDelayMs = 1000;
        private const int RecoveryPollMs = 100;
        private const int RecoveryConfirmationMs = 3000;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        public void OpenShop()
        {
            _log("Opening Shop Window...");
            Thread.Sleep(BotConstants.Delays.OpenShopInitialMs);

            // Primary path: zoom the camera to the known sell view, then scan the
            // game window from the center outward until the mouse hovers the seller
            // NPC (S_IsSellerPointed), right-click it, click the Shop option and
            // verify the shop window actually opened.
            if (_itemSeller.OpenSellerDialog())
            {
                _log("Shop Window Opened.");
                return;
            }

            // Fallback: single fixed-position click (window-relative calibration).
            (int clickX, int clickY) = GetShopClickPosition();
            _log($"Shop click absolute: ({clickX}, {clickY})");
            EnsureGameWindowFocused();
            MouseOperations.MoveAndLeftClickAbsolute(clickX, clickY, 200);

            // Wait for shop to open?
            int retries = 0;
            while (!IsShopOpen() && retries < BotConstants.Repot.OpenShopRetries)
            {
                Thread.Sleep(BotConstants.Delays.OpenShopRetryMs);
                retries++;
            }
            if (IsShopOpen()) _log("Shop Window Opened.");
            else _log("Failed to open Shop Window.");
        }

        public async Task BuyPotionsAsync(
            CancellationToken token,
            Func<int, CancellationToken, Task>? delayAsync = null)
        {
            delayAsync ??= Task.Delay;
            _log("Buying Potions...");
            // City-specific buy positions: Kharon, Etana and Hershal each have their
            // own shop layout; everything else falls back to the Hershal positions.
            var positions = GetPotionBuyPositions();

            foreach (var (slot, target) in GetPotionBuyOrder(HpBuyTarget, ManaBuyTarget, RedBuyTarget, WhiteBuyTarget))
            {
                if (slot >= positions.Length)
                    continue;

                token.ThrowIfCancellationRequested();
                EnsureShopOpenForClick($"potion buy click for slot {slot}");
                await delayAsync(BotConstants.Delays.BuyPotionIntervalMs, token);
                token.ThrowIfCancellationRequested();

                var position = positions[slot];
                if (target == BotConstants.Repot.MaxPotionBuyTarget)
                {
                    EnsureShopOpenForClick($"potion buy click for slot {slot}");
                    ClickCalibrated(position.X, position.Y, 150);
                    await BuyPotionQuantityAsync(null, delayAsync, token);
                    continue;
                }

                if (slot == 2)
                {
                    await BuyWhitePotionsWithRetryAsync(
                        target,
                        GetWhitePotionCount,
                        (quantity, attempt, purchaseToken) =>
                        {
                            if (quantity < 5)
                                return BuySinglesAsync(position, target, GetWhitePotionCount, delayAsync, purchaseToken);

                            purchaseToken.ThrowIfCancellationRequested();
                            EnsureShopOpenForClick("white potion buy click");
                            ClickCalibrated(position.X, position.Y, 150);
                            return BuyPotionQuantityAsync(
                                quantity, delayAsync, purchaseToken,
                                quantityDialogDelayMs: attempt * PotionQuantityDialogDelayMs,
                                getRemainingQuantity: () => target - GetWhitePotionCount());
                        },
                        delayAsync,
                        _log,
                        token);
                    continue;
                }

                Func<int> readCount = slot switch
                {
                    3 => GetHpPotionCount,
                    0 => GetManaPotionCount,
                    1 => GetRedPotionCount,
                    _ => GetSorPotionCount
                };
                int currentCount = readCount();
                int quantity = target - currentCount;
                if (slot == 4)
                    _log($"[Repot] Scroll of Return stock {currentCount}/{target}, buying {Math.Max(0, quantity)}.");
                if (quantity <= 0)
                    continue;

                if (quantity < 5)
                    await BuySinglesAsync(position, target, readCount, delayAsync, token);
                else if (slot is 0 or 3)
                    await BuyHpOrManaStockAsync(position, target, readCount, delayAsync, token);
                else
                {
                    EnsureShopOpenForClick($"potion buy click for slot {slot}");
                    ClickCalibrated(position.X, position.Y, 150);
                    await BuyPotionQuantityAsync(quantity, delayAsync, token);
                }
                if (slot == 4)
                    _log($"[Repot] Scroll of Return stock after purchase {GetSorPotionCount()}/{target}.");
            }
        }

        private (int X, int Y)[] GetPotionBuyPositions() => _memoryService.GetCurrentMap() switch
        {
            ItemSellerService.MapKharon => RepotMousePositions.mousePositionsForKharonBuying,
            ItemSellerService.MapEtana => RepotMousePositions.mousePositionsForEtanBuying,
            ItemSellerService.MapHershal => RepotMousePositions.mousePositionsForHershalBuying,
            _ => RepotMousePositions.mousePositionsForHershalBuying[..4]
        };

        private async Task BuySinglesAsync(
            (int X, int Y) position, int target, Func<int> readCount,
            Func<int, CancellationToken, Task> delayAsync, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            EnsureShopOpenForClick("single item purchase");
            MoveCalibrated(position.X, position.Y);
            await delayAsync(RecoveryPollMs, token);
            int stock = readCount();
            while (stock < target)
            {
                token.ThrowIfCancellationRequested();
                EnsureShopOpenForClick("single item right click");
                MoveCalibrated(position.X, position.Y);
                MouseOperations.RightClick();
                await delayAsync(RecoveryPollMs, token);

                int updatedStock = await WaitForPurchaseAsync(stock + 1, readCount, delayAsync, token);
                if (updatedStock <= stock)
                {
                    _log($"[Repot] {readCount.Method.Name}: purchase not confirmed at stock {updatedStock}/{target}.");
                    return;
                }
                stock = updatedStock;
            }
        }

        internal static (int Slot, int Target)[] GetPotionBuyOrder(int hp, int mana, int red, int white)
        {
            (int Slot, int Target)[] purchases =
            [
                (3, hp), (0, mana), (1, red), (2, white), (4, BotConstants.Repot.SorBuyTarget)
            ];
            return purchases.OrderBy(purchase => purchase.Target == BotConstants.Repot.MaxPotionBuyTarget).ToArray();
        }

        internal static bool IsPotionTargetMissing(int count, int target) =>
            target != BotConstants.Repot.MaxPotionBuyTarget && count < target;

        internal static async Task BuyWhitePotionsWithRetryAsync(
            int target,
            Func<int> readCount,
            Func<int, int, CancellationToken, Task> purchaseAsync,
            Func<int, CancellationToken, Task> delayAsync,
            Action<string> log,
            CancellationToken token)
        {
            const int maxAttempts = BotConstants.Repot.WhitePotionPurchaseAttempts;
            const int pollMs = BotConstants.Repot.WhitePotionPurchasePollMs;
            const int confirmationMs = BotConstants.Repot.WhitePotionPurchaseConfirmationMs;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                int before = readCount();
                if (before >= target)
                    return;

                int quantity = target - before;
                log($"[Repot] White potion purchase {attempt}/{maxAttempts}, stock {before}/{target}, requesting {quantity}.");
                await purchaseAsync(quantity, attempt, token);

                int after = readCount();
                // Observe delayed updates before resubmitting. A partial update
                // reduces the quantity requested by the next attempt.
                for (int waitedMs = 0; after < target && waitedMs < confirmationMs; waitedMs += pollMs)
                {
                    await delayAsync(pollMs, token);
                    token.ThrowIfCancellationRequested();
                    after = readCount();
                }

                log($"[Repot] White potion stock after purchase {attempt}/{maxAttempts} is {after}/{target} (was {before}).");
                if (after >= target)
                    return;
            }
        }

        /// <summary>
        /// Confirms an exact quantity or uses the shop's Max controls when the amount is null.
        /// </summary>
        private async Task BuyPotionQuantityAsync(
            int? amountToBuy,
            Func<int, CancellationToken, Task> delayAsync,
            CancellationToken token,
            int quantityDialogDelayMs = PotionQuantityDialogDelayMs,
            Func<int>? getRemainingQuantity = null)
        {
            if (amountToBuy is <= 0)
                return;

            _log(amountToBuy.HasValue
                ? $"Buying {amountToBuy} potions (profile target minus current count)."
                : "Buying the shop maximum for this potion.");

            // GATE: moving + clicking the quantity field only makes sense while the shop
            // window is open.
            EnsureShopOpenForClick("quantity field move/click");

            // Let the quantity field settle with the pointer over it, as in the
            // original shop sequence. Reposition after the wait in case it moved.
            MoveCalibrated(1295, 530);
            await delayAsync(quantityDialogDelayMs, token);
            token.ThrowIfCancellationRequested();
            EnsureShopOpenForClick("quantity field click");
            MoveCalibrated(1295, 530);
            MouseOperations.LeftClick(); // Down/Up with delay
            await delayAsync(BotConstants.Delays.PostBuyClickMs, token);
            token.ThrowIfCancellationRequested();

            int digits = 0;
            if (amountToBuy is int exactAmount)
            {
                EnsureShopOpenForClick("quantity typing");
                digits = Math.Min(exactAmount, 999);
                foreach (char c in digits.ToString())
                {
                    token.ThrowIfCancellationRequested();
                    EnsureShopOpenForClick("quantity digit");
                    PressKey((byte)(0x30 + (c - '0'))); // VK_0..VK_9
                }
            }
            else
            {
                // Calibrated controls from the original Max purchase flow.
                MoveCalibrated(1300, 550);
                EnsureShopOpenForClick("maximum quantity selector");
                MouseOperations.LeftClick();
                await delayAsync(BotConstants.Delays.PostBuyClickMs, token);
                token.ThrowIfCancellationRequested();

                await delayAsync(BotConstants.Delays.PostBuyClickMs, token);
                token.ThrowIfCancellationRequested();
                EnsureShopOpenForClick("maximum quantity selection");
                MoveCalibrated(560, 520);
                MouseOperations.LeftClick();
            }

            await delayAsync(BotConstants.Delays.PotionQuantityKeyMs + BotConstants.Delays.PreBuyOkMs, token);
            token.ThrowIfCancellationRequested();

            // GATE: the OK button click is an absolute click — never send it blind.
            EnsureShopOpenForClick("buy OK button click");
            MoveCalibrated(560, 570);
            EnsureShopOpenForClick("buy OK button click");

            // The preceding purchase may settle while the retry dialog is being
            // filled. Discard an amount that would now exceed the target.
            if (getRemainingQuantity != null && getRemainingQuantity() < digits)
            {
                _log("[Repot] Potion stock increased before confirmation. Dismissing the stale quantity.");
                GameInput.PressKey(GameInput.VK_ESCAPE, GameInput.SCAN_ESCAPE);
                return;
            }

            MouseOperations.LeftClick();
            await delayAsync(BotConstants.Delays.PostBuyOkMs, token);
        }

        /// <summary>
        /// GATE for every repot click: the shop window must still be open at the moment
        /// the click is sent. A missed click (e.g. on a potion tab) closes the shop; the
        /// remaining predefined absolute clicks would then hit the game world, where a
        /// left-click means "walk there" — that is how the bot ended up in strange,
        /// extreme places instead of buying potions.
        ///
        /// Throws <see cref="ShopWindowClosedException"/> so the repot aborts BEFORE the
        /// click is sent. The workflow coordinator then waits about a minute and restarts
        /// the whole repot step from the top (teleport to city → walk → shop → buy).
        /// </summary>
        private void EnsureShopOpenForClick(string operation)
        {
            if (IsShopOpen())
            {
                EnsureGameWindowFocused();
                return;
            }

            _log($"Repot: Shop window is CLOSED before '{operation}' — aborting the repot sequence without sending the click.");
            throw new ShopWindowClosedException(
                $"Shop window closed before '{operation}' during the repot sequence.");
        }

        /// <summary>
        /// Closes any shop / sell-confirm window the aborted repot sequence left open by
        /// pressing Escape (keyboard only — never a mouse click, which could move the
        /// character). Safe to call when nothing is open.
        /// </summary>
        public void CloseShopWindowIfOpen()
        {
            if (!IsShopOpen() && !IsSellConfirmWindowOpen())
            {
                _log("Repot: No shop window left open — nothing to close.");
                return;
            }

            _log("Repot: Closing the shop window left open by the aborted repot sequence (Escape).");
            GameInput.PressKey(GameInput.VK_ESCAPE, GameInput.SCAN_ESCAPE);
        }

        /// <summary>
        /// Reference window origin at which the shop coordinates were calibrated.
        /// All calibrated shop positions are ABSOLUTE screen coords measured with the
        /// game window at (445,105) — same convention as Test Sell All.
        /// </summary>
        private const int RefWindowX = 445;
        private const int RefWindowY = 105;

        /// <summary>
        /// Converts a calibrated absolute screen position (measured at reference window
        /// 445,105) to the current game-window position and moves the cursor there
        /// WITHOUT clicking (no window offset applied — same as the working Test Sell All flow).
        /// </summary>
        private void MoveCalibrated(int calibratedX, int calibratedY)
        {
            var (screenX, screenY) = CalibratedToScreen(calibratedX, calibratedY);
            MouseOperations.SetCursorPositionAbsolute(screenX, screenY);
        }

        /// <summary>
        /// Converts a calibrated absolute screen position (measured at reference window
        /// 445,105) to the current game-window position and left-clicks it absolutely
        /// (no window offset applied — same as the working Test Sell All flow).
        /// </summary>
        private void ClickCalibrated(int calibratedX, int calibratedY, int delay = 200)
        {
            // GATE: every calibrated click is an absolute click; verify the shop window
            // is still open directly before sending it.
            EnsureShopOpenForClick($"calibrated click ({calibratedX},{calibratedY})");

            var (screenX, screenY) = CalibratedToScreen(calibratedX, calibratedY);
            MouseOperations.MoveAndLeftClickAbsolute(screenX, screenY, delay);
        }

        /// <summary>
        /// Converts a calibrated absolute screen position (measured at reference window
        /// 445,105) into current screen coordinates using the live game-window rect.
        /// Falls back to the calibrated position when the window cannot be found.
        /// </summary>
        private (int X, int Y) CalibratedToScreen(int calibratedX, int calibratedY)
        {
            nint hwnd = FindWindowByProcess();
            if (hwnd != nint.Zero && GetWindowRect(hwnd, out RECT rect))
            {
                int screenX = rect.Left + (calibratedX - RefWindowX);
                int screenY = rect.Top + (calibratedY - RefWindowY);
                _log($"[ShopPos] Calibrated ({calibratedX},{calibratedY}) → screen ({screenX},{screenY}) [window ({rect.Left},{rect.Top})]");
                return (screenX, screenY);
            }

            _log("[ShopPos] Could not get window rect — using calibrated position as-is.");
            return (calibratedX, calibratedY);
        }

        /// <summary>
        /// Runs the inventory sale while the shop window is open.
        /// </summary>
        public void SellItems()
        {
            _log("Selling Items using ItemSellerService (ported from old bot)...");

            if (!_itemSeller.IsCloseToShop())
            {
                _log("Not close to shop. Sell skipped.");
                return;
            }

            // Open shop first if not already open
            if (!IsShopOpen())
            {
                OpenShop();
            }

            if (IsShopOpen())
                _itemSeller.SellItemsByMouseMove();
            else
                _log("Cannot sell — shop window is not open.");
        }

        /// <summary>
        /// Calculates the shop NPC click position relative to the actual game window.
        /// Uses window-relative offsets (ShopRelX, ShopRelY) added to the window origin.
        /// </summary>
        private (int X, int Y) GetShopClickPosition()
        {
            nint hwnd = FindWindowByProcess();
            if (hwnd != nint.Zero && GetWindowRect(hwnd, out RECT rect))
            {
                int clickX = ShopRelX + rect.Left;
                int clickY = ShopRelY + rect.Top;
                _log($"[ShopPos] Window=({rect.Left},{rect.Top}), click=({clickX},{clickY}) [relative ({ShopRelX},{ShopRelY})]");
                return (clickX, clickY);
            }

            _log("[ShopPos] Could not get window rect, using relative position as fallback");
            return (ShopRelX, ShopRelY);
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern nint FindWindow(string lpClassName, string lpWindowName);

        private static nint FindWindowByProcess()
        {
            nint hwnd = FindWindow(null, "Legend of Ares");
            if (hwnd == nint.Zero) hwnd = FindWindow(null, "Nostalgia");
            if (hwnd == nint.Zero) hwnd = FindWindow(null, "Epic Of Ares Client");
            return hwnd;
        }

        public virtual async Task<RepotInventoryResult> RepotAsync(
            CancellationToken token,
            Func<int, CancellationToken, Task>? delayAsync = null)
        {
            delayAsync ??= Task.Delay;
            _log("Starting Repot Sequence...");

            // Give the character a moment to settle at the repot waypoint before
            // any mouse input (2s per user requirement).
            await delayAsync(BotConstants.Delays.RepotArrivalWaitMs, token);
            token.ThrowIfCancellationRequested();

            // 1. Open Shop: zoom the camera to the known sell view, then scan the
            //    view until the mouse points at the seller NPC (S_IsSellerPointed),
            //    right-click it and click the Shop option.
            OpenShop();
            token.ThrowIfCancellationRequested();

            if (!IsShopOpen())
            {
                // Fail loudly instead of silently continuing to the next path —
                // a failed repot must not look like a successful one.
                throw new InvalidOperationException(
                    "Shop window did not open at the repot point (seller NPC not found or click missed).");
            }

            // 2. Sell Items (using new ItemSellerService)
            SellItems();

            // 3. Buy Potions — only while the shop window is still open. The sell step
            //    may have closed it (missed tab/slot click); buying then would click
            //    predefined positions on the game world and walk the character away.
            token.ThrowIfCancellationRequested();
            EnsureShopOpenForClick("start of the potion buy step");
            await BuyPotionsAsync(token, delayAsync);

            await RestorePlayerAndReplacePotionsAsync(delayAsync, token);

            return _itemSeller.ScanInventoryForDeposit();
        }

        private async Task RestorePlayerAndReplacePotionsAsync(
            Func<int, CancellationToken, Task> delayAsync, CancellationToken token)
        {
            await CloseShopForRecoveryAsync(delayAsync, token);
            int hpStock = GetRecoveryStockTarget(ReadRecoveryPotionCount(true), HpBuyTarget);
            int manaStock = GetRecoveryStockTarget(ReadRecoveryPotionCount(false), ManaBuyTarget);
            var positions = GetPotionBuyPositions();
            int previousDeficit = int.MaxValue;

            // Repeat if restoring a stat takes more potions than can be used while
            // keeping its inventory slot reserved.
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var (currentHp, maxCurrentHp, currentMana, maxCurrentMana) = ReadRecoveryStats();
                int deficit = Math.Max(0, maxCurrentHp - currentHp) + Math.Max(0, maxCurrentMana - currentMana);
                if (deficit > 0 && deficit >= previousDeficit)
                    throw new InvalidOperationException("HP and mana did not make progress across repot restocks.");
                if ((currentHp < maxCurrentHp && ReadRecoveryPotionCount(true) > BotConstants.Repot.PotionSlotReserve) ||
                    (currentMana < maxCurrentMana && ReadRecoveryPotionCount(false) > BotConstants.Repot.PotionSlotReserve))
                    previousDeficit = deficit;

                bool hpFull = await DrinkUntilFullAsync(true, delayAsync, token);
                bool manaFull = await DrinkUntilFullAsync(false, delayAsync, token);

                // A short initial purchase may leave too few usable potions to
                // recover. In that case, finish stocking up to the profile limit.
                if (!hpFull && HpBuyTarget != BotConstants.Repot.MaxPotionBuyTarget)
                    hpStock = HpBuyTarget;
                if (!manaFull && ManaBuyTarget != BotConstants.Repot.MaxPotionBuyTarget)
                    manaStock = ManaBuyTarget;

                bool replaceHp = ReadRecoveryPotionCount(true) < hpStock;
                bool replaceMana = ReadRecoveryPotionCount(false) < manaStock;
                if (!replaceHp && !replaceMana)
                {
                    if (!hpFull || !manaFull)
                        throw new InvalidOperationException("Repot restoration ran out of usable HP or mana potions. Check potion stock and profile limits.");

                    var (hp, maxHp, mana, maxMana) = ReadRecoveryStats();
                    if (hp >= maxHp && mana >= maxMana)
                    {
                        _log($"[Repot] HP {hp}/{maxHp} and mana {mana}/{maxMana} are full. Potion replacement is complete.");
                        return;
                    }

                    throw new InvalidOperationException("HP or mana dropped before repot restoration could be verified.");
                }

                token.ThrowIfCancellationRequested();
                OpenShop();
                if (replaceHp)
                    await ReplacePotionsAsync(positions[3], hpStock, true, delayAsync, token);
                if (replaceMana)
                    await ReplacePotionsAsync(positions[0], manaStock, false, delayAsync, token);
                await CloseShopForRecoveryAsync(delayAsync, token);
            }
        }

        private Task CloseShopForRecoveryAsync(
            Func<int, CancellationToken, Task> delayAsync, CancellationToken token)
            => CloseWithEscapeAsync(
                () => IsShopOpen() || IsSellConfirmWindowOpen(),
                () =>
                {
                    EnsureGameWindowFocused();
                    GameInput.PressKey(GameInput.VK_ESCAPE, GameInput.SCAN_ESCAPE);
                }, delayAsync, _log, token);

        internal static async Task CloseWithEscapeAsync(
            Func<bool> isOpen, Action pressEscape, Func<int, CancellationToken, Task> delayAsync,
            Action<string> log, CancellationToken token)
        {
            const int maxAttempts = 5;
            for (int attempt = 1; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (!isOpen()) return;
                if (attempt > maxAttempts)
                    throw new ShopCloseTimeoutException(maxAttempts);

                log($"[Repot] Closing shop with Escape ({attempt}/{maxAttempts}).");
                pressEscape();
                await delayAsync(BotConstants.Delays.BuyPotionIntervalMs, token);
            }
        }

        private async Task<bool> DrinkUntilFullAsync(
            bool restoreHp, Func<int, CancellationToken, Task> delayAsync, CancellationToken token)
        {
            string stat = restoreHp ? "HP" : "mana";
            int startingValue = -1;
            int previousValue = -1;
            int pressesWithoutProgress = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var (hp, maxHp, mana, maxMana) = ReadRecoveryStats();
                int current = restoreHp ? hp : mana;
                if (current >= (restoreHp ? maxHp : maxMana))
                    return true;

                if (startingValue < 0)
                    startingValue = current;
                if (current > previousValue)
                    pressesWithoutProgress = 0;
                if (pressesWithoutProgress >= 3)
                    throw new InvalidOperationException($"Repot potions did not restore {stat}. Check the potion hotkey.");

                int count = ReadRecoveryPotionCount(restoreHp);
                if (count <= BotConstants.Repot.PotionSlotReserve)
                {
                    if (pressesWithoutProgress > 0 && current <= startingValue)
                        throw new InvalidOperationException($"Repot potions did not restore {stat} before reaching the potion reserve.");
                    return false;
                }

                if (IsShopOpen() || IsSellConfirmWindowOpen())
                    throw new InvalidOperationException("The shop reopened during repot restoration.");
                EnsureGameWindowFocused();
                previousValue = current;
                pressesWithoutProgress++;
                GameInput.PressKey(
                    restoreHp ? GameInput.VK_1 : GameInput.VK_2,
                    restoreHp ? GameInput.SCAN_1 : GameInput.SCAN_2,
                    BotConstants.Delays.HealManaKeyPressMs);
                await delayAsync(BotConstants.Delays.BuyPotionIntervalMs, token);
                // A stat update can arrive before the potion count. Wait for the
                // inventory to settle before deciding whether another key is safe.
                for (int waitedMs = 0; waitedMs < RecoveryConfirmationMs &&
                    ReadRecoveryPotionCount(restoreHp) >= count; waitedMs += RecoveryPollMs)
                {
                    await delayAsync(RecoveryPollMs, token);
                }
            }
        }

        private (int Hp, int MaxHp, int Mana, int MaxMana) ReadRecoveryStats()
        {
            if (_memoryService.ReadRepotVitals() is not { } vitals ||
                vitals.Hp <= 0 || vitals.Mana < 0 || vitals.MaxHp <= 0 || vitals.MaxMana <= 0)
                throw new InvalidOperationException("Could not verify a living player's current and maximum HP and mana during repot.");

            return (vitals.Hp, vitals.MaxHp, vitals.Mana, vitals.MaxMana);
        }

        private static int GetRecoveryStockTarget(int stock, int buyTarget) =>
            buyTarget == BotConstants.Repot.MaxPotionBuyTarget ? stock : Math.Min(stock, buyTarget);

        private int ReadRecoveryPotionCount(bool hp) =>
            _memoryService.ReadRecoveryPotionCount(hp) ??
            throw new InvalidOperationException($"Could not verify {(hp ? "HP" : "mana")} potion stock during repot.");

        private void EnsureGameWindowFocused()
        {
            if (!_itemSeller.IsGameWindowForeground())
                throw new BotStopRequestedException("The game window lost focus during repot.");
        }

        private async Task ReplacePotionsAsync(
            (int X, int Y) position, int target, bool hp,
            Func<int, CancellationToken, Task> delayAsync, CancellationToken token)
        {
            int ReadCount() => ReadRecoveryPotionCount(hp);
            int stock = ReadCount();
            while (stock < target)
            {
                token.ThrowIfCancellationRequested();
                int quantity = Math.Min(target - stock, 999);
                int expectedStock = stock + (quantity < 5 ? 1 : quantity);
                EnsureShopOpenForClick("recovery potion replacement");
                if (quantity < 5)
                {
                    MoveCalibrated(position.X, position.Y);
                    EnsureShopOpenForClick("recovery potion right click");
                    MouseOperations.RightClick();
                }
                else
                {
                    ClickCalibrated(position.X, position.Y, 150);
                    await BuyPotionQuantityAsync(quantity, delayAsync, token);
                }

                stock = await WaitForPurchaseAsync(expectedStock, ReadCount, delayAsync, token);
                if (stock < expectedStock)
                    throw new InvalidOperationException($"Could not confirm the {(hp ? "HP" : "mana")} potion replacement. Stock {stock}, expected {expectedStock}.");
            }
        }

        private async Task BuyHpOrManaStockAsync(
            (int X, int Y) position, int target, Func<int> readCount,
            Func<int, CancellationToken, Task> delayAsync, CancellationToken token)
        {
            const int maxAttempts = 2;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                int before = readCount();
                int remaining = target - before;
                if (remaining <= 0)
                    return;
                if (remaining < 5)
                {
                    await BuySinglesAsync(position, target, readCount, delayAsync, token);
                    return;
                }

                int quantity = Math.Min(remaining, 999);
                EnsureShopOpenForClick("HP or mana bulk purchase");
                ClickCalibrated(position.X, position.Y, 150);
                await BuyPotionQuantityAsync(quantity, delayAsync, token,
                    getRemainingQuantity: () => target - readCount());
                int after = await WaitForPurchaseAsync(before + quantity, readCount, delayAsync, token);
                _log($"[Repot] {readCount.Method.Name}: stock {before} -> {after}/{target} (purchase {attempt}/{maxAttempts}).");
                if (after >= target)
                    return;
            }
        }

        private async Task<int> WaitForPurchaseAsync(
            int expectedStock, Func<int> readCount, Func<int, CancellationToken, Task> delayAsync,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            int stock = readCount();
            for (int waitedMs = 0; stock < expectedStock && waitedMs < RecoveryConfirmationMs; waitedMs += RecoveryPollMs)
            {
                await delayAsync(RecoveryPollMs, token);
                token.ThrowIfCancellationRequested();
                EnsureShopOpenForClick("purchase confirmation");
                stock = readCount();
            }
            return stock;
        }

        #endregion

        #region Keyboard Helpers

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, int dwExtraInfo);

        private const int KEYEVENTF_KEYUP = 0x0002;

        private void PressKey(byte vk)
        {
            keybd_event(vk, 0, 0, 0);
            Thread.Sleep(50);
            keybd_event(vk, 0, (uint)KEYEVENTF_KEYUP, 0);
            Thread.Sleep(200);
        }

        #endregion
    }
}
