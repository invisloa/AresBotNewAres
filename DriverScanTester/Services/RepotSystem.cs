using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Utils;

namespace DriverScanTester.Services
{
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
            var positions = _memoryService.GetCurrentMap() switch
            {
                ItemSellerService.MapKharon => RepotMousePositions.mousePositionsForKharonBuying,
                ItemSellerService.MapEtana => RepotMousePositions.mousePositionsForEtanBuying,
                ItemSellerService.MapHershal => RepotMousePositions.mousePositionsForHershalBuying,
                _ => RepotMousePositions.mousePositionsForHershalBuying[..4]
            };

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

        private async Task BuySinglesAsync(
            (int X, int Y) position, int target, Func<int> readCount,
            Func<int, CancellationToken, Task> delayAsync, CancellationToken token)
        {
            const int intervalMs = 100;
            token.ThrowIfCancellationRequested();
            EnsureShopOpenForClick("single item purchase");
            MoveCalibrated(position.X, position.Y);
            await delayAsync(intervalMs, token);

            int clicks = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int stock = readCount();
                if (stock >= target)
                {
                    _log($"[Repot] {readCount.Method.Name}: stock {stock}/{target} after {clicks} right clicks.");
                    return;
                }

                MoveCalibrated(position.X, position.Y);
                EnsureShopOpenForClick("single item right click");
                token.ThrowIfCancellationRequested();
                // RightClick holds the button down for 50 ms. Count that time in the interval.
                long started = Environment.TickCount64;
                MouseOperations.RightClick();
                clicks++;
                int remainingMs = (int)Math.Max(0, intervalMs - (Environment.TickCount64 - started));
                await delayAsync(remainingMs, token);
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

            // Move to the quantity input field (calibrated absolute 1295,530 at
            // reference window 445,105), wait for the dialog, then click once.
            MoveCalibrated(1295, 530);
            await delayAsync(quantityDialogDelayMs, token);
            token.ThrowIfCancellationRequested();
            EnsureShopOpenForClick("quantity field click");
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

                MoveCalibrated(560, 520);
                await delayAsync(BotConstants.Delays.PostBuyClickMs, token);
                token.ThrowIfCancellationRequested();
                EnsureShopOpenForClick("maximum quantity selection");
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
                _log("[Repot] White potion stock increased before confirmation. Dismissing the stale quantity.");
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
                return;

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
        /// New SellItems implementation that delegates to the ported ItemSellerService.
        /// This uses the full logic from the old bot: high-value detection, tab switching,
        /// storage management, and anti-bug handling.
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
            {
                _itemSeller.SellItemsByMouseMove();
            }
            else
            {
                _log("Cannot sell — shop window is not open.");
            }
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

        public virtual async Task RepotAsync(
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

            // Close Shop (Escape key)
            token.ThrowIfCancellationRequested();
            GameInput.PressKey(GameInput.VK_ESCAPE, GameInput.SCAN_ESCAPE);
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
