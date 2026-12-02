using System;
using System.Windows;
using System.Windows.Input;
using DriverScanTester.Utils;
using DriverScanTester.ViewModels;

namespace DriverScanTester.Views
{
    public partial class PathEditorWindow : Window
    {
        private GlobalHotKey? _capturePositionHotKey;

        public PathEditorWindow()
        {
            InitializeComponent();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _capturePositionHotKey = new GlobalHotKey(this, (uint)KeyInterop.VirtualKeyFromKey(Key.Home), GlobalHotKey.NoRepeat);
            _capturePositionHotKey.HotKeyPressed += CapturePosition;
            if (!_capturePositionHotKey.IsRegistered && DataContext is PathEditorViewModel editor)
                editor.StatusText = "Home shortcut unavailable. Use the Capture Position button.";
        }

        protected override void OnClosed(EventArgs e)
        {
            _capturePositionHotKey?.Dispose();
            base.OnClosed(e);
        }

        private void CapturePosition()
        {
            if (DataContext is PathEditorViewModel editor && editor.CapturePositionCommand.CanExecute(null))
                editor.CapturePositionCommand.Execute(null);
        }
    }
}
