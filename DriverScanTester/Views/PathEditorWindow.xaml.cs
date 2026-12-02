using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using DriverScanTester.Utils;
using DriverScanTester.ViewModels;

namespace DriverScanTester.Views
{
    public partial class PathEditorWindow : Window
    {
        private RawInputHotKey? _capturePositionHotKey;

        public PathEditorWindow()
        {
            InitializeComponent();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            if (HwndSource.FromHwnd(new WindowInteropHelper(this).Handle) is HwndSource source)
            {
                _capturePositionHotKey = new RawInputHotKey(source, Key.Home);
                _capturePositionHotKey.Pressed += CapturePosition;
            }

            if (_capturePositionHotKey?.IsRegistered != true && DataContext is PathEditorViewModel editor)
                editor.StatusText = "Home shortcut unavailable. Use the Capture Position button.";
        }

        protected override void OnClosed(EventArgs e)
        {
            _capturePositionHotKey?.Dispose();
            base.OnClosed(e);
        }

        private void CapturePosition()
        {
            if (DataContext is not PathEditorViewModel editor)
                return;

            nint foreground = GetForegroundWindow();
            if (foreground != nint.Zero && GetWindowThreadProcessId(foreground, out uint pid) != 0 &&
                (pid == (uint)Environment.ProcessId || pid == editor.AttachedGameProcessId) &&
                editor.CapturePositionCommand.CanExecute(null))
                editor.CapturePositionCommand.Execute(null);
        }

        [DllImport("user32.dll")]
        private static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    }
}
