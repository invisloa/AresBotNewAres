using System;
using System.Runtime.InteropServices;
using System.Threading;
using DriverScanTester.Services;

namespace DriverScanTester.Utils
{
    public static class MouseOperations
    {
        [Flags]
        public enum MouseEventFlags
        {
            LeftDown = 0x00000002,
            LeftUp = 0x00000004,
            MiddleDown = 0x00000020,
            MiddleUp = 0x00000040,
            Move = 0x00000001,
            Absolute = 0x00008000,
            RightDown = 0x00000008,
            RightUp = 0x00000010
        }

        [DllImport("user32.dll", EntryPoint = "SetCursorPos", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetCursorPosNative(int x, int y);

        private static bool SetCursorPos(int x, int y)
            => GameInput.Target.CanSend() && SetCursorPosNative(x, y);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern void mouse_event(int dwFlags, int dx, int dy, int dwData, int dwExtraInfo);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        // ── Debug logging ──
        /// <summary>
        /// Optional callback for logging every mouse action. Set before bot operations.
        /// </summary>
        public static Action<string>? Log { get; set; }

        // ── Window-offset support ──
        private static int _windowOffsetX;
        private static int _windowOffsetY;

        public static void SetWindowOffset(int offsetX, int offsetY)
        {
            _windowOffsetX = offsetX;
            _windowOffsetY = offsetY;
        }

        public static void ResetWindowOffset()
        {
            _windowOffsetX = 0;
            _windowOffsetY = 0;
        }

        public static void SetCursorPosition(int x, int y)
        {
            int screenX = x + _windowOffsetX;
            int screenY = y + _windowOffsetY;
            Log?.Invoke($"[Mouse] Move -> ({screenX}, {screenY})  (hardcoded ({x},{y}) + offset ({_windowOffsetX},{_windowOffsetY}))");
            SetCursorPos(screenX, screenY);
        }

        public static void MouseEvent(MouseEventFlags value)
        {
            const MouseEventFlags releases = MouseEventFlags.LeftUp | MouseEventFlags.RightUp | MouseEventFlags.MiddleUp;
            if ((value & ~releases) == 0 || GameInput.Target.CanSend())
                mouse_event((int)value, 0, 0, 0, 0);
        }

        public static void LeftClick()
        {
            Log?.Invoke($"[Mouse] LeftClick");
            MouseEvent(MouseEventFlags.LeftDown);
            Thread.Sleep(50);
            MouseEvent(MouseEventFlags.LeftUp);
        }

        public static void RightClick()
        {
            Log?.Invoke($"[Mouse] RightClick");
            MouseEvent(MouseEventFlags.RightDown);
            Thread.Sleep(50);
            MouseEvent(MouseEventFlags.RightUp);
        }

        public static void MoveAndLeftClick(int x, int y, int delay = 100)
        {
            Log?.Invoke($"[Mouse] MoveAndLeftClick -> hardcoded ({x},{y}) + offset ({_windowOffsetX},{_windowOffsetY}) = screen ({x+_windowOffsetX},{y+_windowOffsetY})");
            SetCursorPosition(x, y);
            Thread.Sleep(delay);
            LeftClick();
            Thread.Sleep(delay);
        }

        /// <summary>
        /// Moves the cursor to an absolute screen position WITHOUT adding window offset.
        /// Use this for coordinates that already account for window position.
        /// </summary>
        public static void MoveAndLeftClickAbsolute(int screenX, int screenY, int delay = 100)
        {
            Log?.Invoke($"[Mouse] MoveAndLeftClickAbsolute -> screen ({screenX},{screenY}) [no offset applied]");
            SetCursorPos(screenX, screenY);
            Thread.Sleep(delay);
            LeftClick();
            Thread.Sleep(delay);
        }

        /// <summary>
        /// Moves to an absolute desktop coordinate, confirms the cursor reached it, then
        /// performs a left-button down/up pair. A failed move never clicks the old cursor
        /// position, and the button is released in a finally block after every down event.
        /// </summary>
        public static bool TryMoveAndLeftClickAbsolute(int screenX, int screenY, int delay = 100)
            => TryMoveAndLeftClickAbsolute(screenX, screenY, delay, out _);

        public static bool TryMoveAndLeftClickAbsolute(
            int screenX,
            int screenY,
            int delay,
            out string failureReason)
            => TryMoveAndLeftClickAbsolute(screenX, screenY, delay, out failureReason, null);

        internal static bool TryMoveAndLeftClickAbsolute(
            int screenX,
            int screenY,
            int delay,
            out string failureReason,
            Func<bool>? canClick,
            bool launcher = false)
        {
            failureReason = string.Empty;
            Log?.Invoke($"[Mouse] TryMoveAndLeftClickAbsolute -> screen ({screenX},{screenY}) [no offset applied]");
            // Launcher actions precede attachment and validate their own target window.
            bool CanSend() => !GameInput.Target.IsShutdown &&
                (launcher ? canClick?.Invoke() == true : GameInput.Target.CanSend() && (canClick?.Invoke() ?? true));
            if (!CanSend())
            {
                failureReason = "Input target unavailable or inactive.";
                return false;
            }
            if (!SetCursorPosNative(screenX, screenY))
            {
                failureReason = $"SetCursorPos failed (Win32Error={Marshal.GetLastWin32Error()}).";
                Log?.Invoke($"[Mouse] SetCursorPos failed for ({screenX},{screenY}); click skipped (Win32Error={Marshal.GetLastWin32Error()}).");
                return false;
            }

            Thread.Sleep(Math.Max(0, delay));
            if (!GetCursorPos(out POINT cursor))
            {
                failureReason = $"GetCursorPos failed after moving the cursor (Win32Error={Marshal.GetLastWin32Error()}).";
                Log?.Invoke($"[Mouse] Could not verify cursor position ({screenX},{screenY}); click skipped.");
                return false;
            }

            if (cursor.X != screenX || cursor.Y != screenY)
            {
                failureReason = $"Cursor reached ({cursor.X},{cursor.Y}) instead of ({screenX},{screenY}); click skipped.";
                Log?.Invoke($"[Mouse] Cursor did not reach ({screenX},{screenY}); click skipped.");
                return false;
            }

            if (!CanSend())
            {
                failureReason = "The target window lost focus, moved, or is covered at the click position.";
                return false;
            }

            mouse_event((int)MouseEventFlags.LeftDown, 0, 0, 0, 0);
            try
            {
                Thread.Sleep(50);
            }
            finally
            {
                MouseEvent(MouseEventFlags.LeftUp);
            }

            Thread.Sleep(Math.Max(0, delay));
            return true;
        }

        public static void MoveAndRightClick(int x, int y, int delay = 100)
        {
            Log?.Invoke($"[Mouse] MoveAndRightClick -> hardcoded ({x},{y}) + offset ({_windowOffsetX},{_windowOffsetY}) = screen ({x+_windowOffsetX},{y+_windowOffsetY})");
            SetCursorPosition(x, y);
            Thread.Sleep(delay);
            RightClick();
            Thread.Sleep(delay);
        }

        /// <summary>
        /// Moves the cursor to an absolute screen position WITHOUT adding window offset, then right-clicks.
        /// Use this for coordinates that already account for window position.
        /// </summary>
        public static void MoveAndRightClickAbsolute(int screenX, int screenY, int delay = 100)
        {
            Log?.Invoke($"[Mouse] MoveAndRightClickAbsolute -> screen ({screenX},{screenY}) [no offset applied]");
            SetCursorPos(screenX, screenY);
            Thread.Sleep(delay);
            RightClick();
            Thread.Sleep(delay);
        }

        public static void OpenInventoryTab1()
        {
            Log?.Invoke($"[Mouse] OpenInventoryTab1 -> hardcoded (1165,515) + offset ({_windowOffsetX},{_windowOffsetY}) = screen ({1165+_windowOffsetX},{515+_windowOffsetY})");
            SetCursorPosition(1165, 515);
            Thread.Sleep(50);
            LeftClick();
            Thread.Sleep(50);
        }

        public static void OpenInventoryTab2()
        {
            Log?.Invoke($"[Mouse] OpenInventoryTab2 -> hardcoded (1235,670) + offset ({_windowOffsetX},{_windowOffsetY}) = screen ({1235+_windowOffsetX},{670+_windowOffsetY})");
            SetCursorPosition(1235, 670);
            Thread.Sleep(50);
            LeftClick();
            Thread.Sleep(50);
        }

        /// <summary>
        /// Opens inventory tab 1 at an absolute screen position (no offset applied).
        /// </summary>
        public static void OpenInventoryTab1Absolute(int screenX, int screenY)
        {
            Log?.Invoke($"[Mouse] OpenInventoryTab1Absolute -> screen ({screenX},{screenY}) [no offset]");
            SetCursorPos(screenX, screenY);
            Thread.Sleep(50);
            LeftClick();
            Thread.Sleep(50);
        }

        /// <summary>
        /// Opens inventory tab 2 at an absolute screen position (no offset applied).
        /// </summary>
        public static void OpenInventoryTab2Absolute(int screenX, int screenY)
        {
            Log?.Invoke($"[Mouse] OpenInventoryTab2Absolute -> screen ({screenX},{screenY}) [no offset]");
            SetCursorPos(screenX, screenY);
            Thread.Sleep(50);
            LeftClick();
            Thread.Sleep(50);
        }

        /// <summary>
        /// Left click at an absolute screen position (no offset applied).
        /// </summary>
        public static void LeftClickAbsolute(int screenX, int screenY, int delay = 100)
        {
            Log?.Invoke($"[Mouse] LeftClickAbsolute -> screen ({screenX},{screenY}) [no offset]");
            SetCursorPos(screenX, screenY);
            Thread.Sleep(delay);
            LeftClick();
            Thread.Sleep(delay);
        }

        /// <summary>
        /// Moves the mouse cursor to an absolute screen position WITHOUT adding
        /// the window offset and WITHOUT clicking. Use this when the caller
        /// already has true screen coordinates (e.g. derived from
        /// GetClientRect + ClientToScreen) and just needs a move-only step.
        /// </summary>
        public static void SetCursorPositionAbsolute(int screenX, int screenY)
        {
            Log?.Invoke($"[Mouse] SetCursorPositionAbsolute -> screen ({screenX},{screenY}) [no offset, no click]");
            SetCursorPos(screenX, screenY);
        }

        /// <summary>
        /// Reads the current cursor position in absolute screen coordinates (no window
        /// offset is applied). Returns false when the native call fails; callers must
        /// then fall back to a safe neutral position instead of assuming (0,0).
        /// </summary>
        public static bool TryGetCursorPosition(out int screenX, out int screenY)
        {
            if (GetCursorPos(out POINT point))
            {
                screenX = point.X;
                screenY = point.Y;
                return true;
            }

            screenX = 0;
            screenY = 0;
            return false;
        }
    }
}
