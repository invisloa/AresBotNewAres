using System;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace DriverScanTester.Utils
{
    /// <summary>Observes one keyboard key, including while another process has the foreground.</summary>
    internal sealed class RawInputHotKey : IDisposable
    {
        private const int WmInput = 0x00FF;
        private const uint RidInput = 0x10000003;
        private const uint RidevRemove = 0x00000001;
        private const uint RidevInputSink = 0x00000100;
        private const uint RimTypeKeyboard = 1;
        private const ushort RiKeyBreak = 1;
        private static readonly uint DeviceSize = (uint)Marshal.SizeOf<RawInputDevice>();
        private static readonly uint HeaderSize = (uint)Marshal.SizeOf<RawInputHeader>();
        private static readonly uint KeyboardPacketSize = HeaderSize + (uint)Marshal.SizeOf<RawKeyboard>();
        private static readonly uint BufferSize = (uint)Marshal.SizeOf<RawInput>();

        private readonly HwndSource _source;
        private readonly int _virtualKey;
        private bool _keyDown;

        public RawInputHotKey(HwndSource source, Key key)
        {
            _source = source;
            _virtualKey = KeyInterop.VirtualKeyFromKey(key);
            IsRegistered = RegisterKeyboard(RidevInputSink, source.Handle);
            if (IsRegistered)
                _source.AddHook(OnWindowMessage);
        }

        public bool IsRegistered { get; private set; }
        public event Action? Pressed;

        public void Dispose()
        {
            if (!IsRegistered)
                return;

            IsRegistered = false;
            RegisterKeyboard(RidevRemove, nint.Zero);
            _source.RemoveHook(OnWindowMessage);
        }

        private static bool RegisterKeyboard(uint flags, nint target)
        {
            var keyboard = new RawInputDevice { UsagePage = 1, Usage = 6, Flags = flags, Target = target };
            return RegisterRawInputDevices(in keyboard, 1, DeviceSize);
        }

        private nint OnWindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message == WmInput)
            {
                uint size = BufferSize;
                uint read = GetRawInputData(lParam, RidInput, out RawInput input, ref size, HeaderSize);
                if (read != uint.MaxValue && read >= KeyboardPacketSize && input.Header.Type == RimTypeKeyboard)
                    ObserveKey(input.Data.Keyboard.VirtualKey, input.Data.Keyboard.Flags);
            }

            // Leave WM_INPUT available for default window processing and system cleanup.
            return nint.Zero;
        }

        private void ObserveKey(ushort virtualKey, ushort flags)
        {
            if (virtualKey != _virtualKey)
                return;

            bool down = (flags & RiKeyBreak) == 0;
            if (down == _keyDown)
                return;

            _keyDown = down;
            if (down)
                Pressed?.Invoke();
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterRawInputDevices(in RawInputDevice devices, uint count, uint size);

        [DllImport("user32.dll")]
        private static extern uint GetRawInputData(nint handle, uint command, out RawInput input, ref uint size, uint headerSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInputDevice
        {
            public ushort UsagePage;
            public ushort Usage;
            public uint Flags;
            public nint Target;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInputHeader
        {
            public uint Type;
            public uint Size;
            public nint Device;
            public nint WParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawKeyboard
        {
            public ushort MakeCode;
            public ushort Flags;
            public ushort Reserved;
            public ushort VirtualKey;
            public uint Message;
            public uint ExtraInformation;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInput
        {
            public RawInputHeader Header;
            public RawInputData Data;
        }

        // The native RAWINPUT union reserves space for the larger RAWMOUSE member.
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct RawInputData
        {
            [FieldOffset(0)] public RawKeyboard Keyboard;
        }
    }
}
