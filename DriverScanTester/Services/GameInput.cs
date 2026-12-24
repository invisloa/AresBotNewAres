using System.Runtime.InteropServices;
using System.Threading;

namespace DriverScanTester.Services
{
    /// <summary>
    /// Static helper for low-level keyboard input via user32.dll.
    /// Contains key constants and the PressKey helper used across the bot.
    /// </summary>
    internal static class GameInput
    {
        internal static readonly GameInputTarget Target = new();

        [DllImport("user32.dll", EntryPoint = "keybd_event")]
        private static extern void SendKey(byte bVk, byte bScan, uint dwFlags, int dwExtraInfo);

        internal static void keybd_event(byte bVk, byte bScan, uint dwFlags, int dwExtraInfo)
        {
            if ((dwFlags & KEYEVENTF_KEYUP) != 0 || Target.CanSend())
                SendKey(bVk, bScan, dwFlags, dwExtraInfo);
        }

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int virtualKey);

        [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
        private static extern uint MapVirtualKey(uint code, uint mapType);

        internal const int KEYEVENTF_KEYUP = BotConstants.Keyboard.KeyEventKeyUp;

        internal static string FormatVirtualKey(int key) => key switch
        {
            >= 0x30 and <= 0x39 => ((char)key).ToString(),
            >= 0x70 and <= 0x7B => $"F{key - 0x70 + 1}",
            _ => $"0x{key:X}"
        };

        internal static bool PressVirtualKey(int key)
        {
            const uint vkToScanCode = 0;
            if (!BotProfileLoader.IsAutoBuffKeySupported(key))
                return false;

            uint scan = MapVirtualKey((uint)key, vkToScanCode);
            if (scan is 0 or > byte.MaxValue)
                return false;

            PressKey((byte)key, (byte)scan);
            return true;
        }

        // Virtual-key and scan codes
        internal const byte VK_W = BotConstants.Keyboard.VkW;
        internal const byte SCAN_W = BotConstants.Keyboard.ScanW;
        internal const byte VK_1 = BotConstants.HealMana.Vk1;
        internal const byte SCAN_1 = BotConstants.HealMana.ScanCode1;
        internal const byte VK_2 = BotConstants.HealMana.Vk2;
        internal const byte SCAN_2 = BotConstants.HealMana.ScanCode2;
        internal const byte VK_TAB = BotConstants.Keyboard.VkTab;
        internal const byte SCAN_TAB = BotConstants.Keyboard.ScanTab;
        internal const byte VK_3 = BotConstants.Keyboard.Vk3;
        internal const byte SCAN_3 = BotConstants.Keyboard.Scan3;
        internal const byte VK_4 = BotConstants.Keyboard.Vk4;
        internal const byte SCAN_4 = BotConstants.Keyboard.Scan4;
        internal const byte VK_7 = BotConstants.Keyboard.Vk7;
        internal const byte SCAN_7 = BotConstants.Keyboard.Scan7;
        internal const byte VK_8 = BotConstants.Keyboard.Vk8;
        internal const byte SCAN_8 = BotConstants.Keyboard.Scan8;
        internal const byte VK_6 = BotConstants.Keyboard.Vk6;
        internal const byte SCAN_6 = BotConstants.Keyboard.Scan6;
        internal const byte RedPotionKey = VK_6;
        internal const byte RedPotionScan = SCAN_6;
        internal const byte WhitePotionKey = VK_7;
        internal const byte WhitePotionScan = SCAN_7;
        internal const byte VK_A = BotConstants.Keyboard.VkA;
        internal const byte SCAN_A = BotConstants.Keyboard.ScanA;
        internal const byte VK_D = BotConstants.Keyboard.VkD;
        internal const byte SCAN_D = BotConstants.Keyboard.ScanD;
        internal const byte VK_S = BotConstants.Keyboard.VkS;
        internal const byte SCAN_S = BotConstants.Keyboard.ScanS;
        internal const byte VK_ESCAPE = BotConstants.Keyboard.VkEscape;
        internal const byte SCAN_ESCAPE = BotConstants.Keyboard.ScanEscape;
        internal const byte VK_SPACE = BotConstants.Keyboard.VkSpace;
        internal const byte SCAN_SPACE = BotConstants.Keyboard.ScanSpace;
        internal const byte VK_ENTER = BotConstants.Keyboard.VkEnter;
        internal const byte SCAN_ENTER = BotConstants.Keyboard.ScanEnter;

        /// <summary>
        /// Presses and releases a key after the requested hold duration.
        /// </summary>
        internal static void PressKey(byte vk, byte scan, int holdMs = BotConstants.Keyboard.PressKeyGapMs)
        {
            keybd_event(vk, scan, 0, 0);
            Thread.Sleep(holdMs);
            keybd_event(vk, scan, (uint)KEYEVENTF_KEYUP, 0);
        }

        internal static bool TryPressKey(byte vk, byte scan, Func<bool> canSend)
        {
            if (!TrySendKeyDown(vk, scan, canSend))
                return false;

            try
            {
                Thread.Sleep(BotConstants.Keyboard.PressKeyGapMs);
            }
            finally
            {
                SendKey(vk, scan, KEYEVENTF_KEYUP, 0);
            }
            return true;
        }

        private static bool TrySendKeyDown(byte vk, byte scan, Func<bool> canSend)
        {
            if (!canSend() || Target.IsShutdown)
                return false;

            SendKey(vk, scan, 0, 0);
            return true;
        }

        /// <summary>
        /// Types a plain-text string by pressing each character's virtual-key code.
        /// Supports letters, digits, space and a few common punctuation characters;
        /// unsupported characters are skipped and logged through the provided callback.
        /// </summary>
        internal static void TypeText(string text, Action<string>? log = null)
            => TryTypeText(text, null, log);

        internal static bool TryTypeText(string text, Func<bool>? canTypeCharacter, Action<string>? log = null)
        {
            Func<bool> canSend = canTypeCharacter ?? Target.CanSend;
            bool capsLockOn = (GetKeyState(0x14) & 1) != 0;
            foreach (char c in text)
            {
                byte vk = CharToVk(c);
                if (vk == 0)
                {
                    log?.Invoke($"[TypeText] Skipping unsupported character '{c}'.");
                    continue;
                }

                bool isAsciiLetter = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                bool wantsUppercase = c >= 'A' && c <= 'Z';
                bool holdShift = isAsciiLetter && (wantsUppercase ^ capsLockOn);
                if (holdShift && !TrySendKeyDown(0x10, 0x2A, canSend))
                    return false;

                try
                {
                    if (!TryPressKey(vk, 0, canSend))
                        return false;
                }
                finally
                {
                    if (holdShift)
                        SendKey(0x10, 0x2A, KEYEVENTF_KEYUP, 0);
                }

                Thread.Sleep(BotConstants.Keyboard.PressKeyGapMs);
            }

            return true;
        }

        /// <summary>
        /// Maps supported plain-text characters to their virtual-key codes.
        /// </summary>
        private static byte CharToVk(char c)
        {
            if (c >= 'a' && c <= 'z') return (byte)(VK_A + (c - 'a'));
            if (c >= 'A' && c <= 'Z') return (byte)c;
            if (c >= '0' && c <= '9') return (byte)c;
            switch (c)
            {
                case ' ': return VK_SPACE;
                case '.': return 0xBE; // VK_OEM_PERIOD
                case ',': return 0xBC; // VK_OEM_COMMA
                case '-': return 0xBD; // VK_OEM_MINUS
                case '_': return 0xBD; // VK_OEM_MINUS (underscore uses shift; sent unshifted as '-')
                case '/': return 0xBF; // VK_OEM_2
                case '!': return 0x31; // VK_1 (sent unshifted; actual '!' needs shift)
                case '?': return 0xBF; // VK_OEM_2 (sent unshifted; actual '?' needs shift)
                default: return 0;
            }
        }
    }
}
