using DriverScanTester.ViewModels;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;

namespace DriverScanTester
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _viewModel;

        public MainWindow()
        {
            InitializeComponent();
            _viewModel = new MainViewModel();
            this.DataContext = _viewModel;
            ContentRendered += async (_, _) => await _viewModel.AttachRunningGameAsync();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            if (e.Cancel) return;
            Services.GameInput.Target.Shutdown();
            _viewModel.CancelAutomaticGameOperationForShutdown();
            // Bounded diagnostic cleanup even when the application itself terminates.
            // The service logs if it could not finish rather than claiming success.
            try { _viewModel.StopMovementDiagnosticForApplicationExit(); }
            catch { }
            _viewModel.StopAllActions("application shutdown");
        }
        private void LogBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            // Keep the newest entry visible, but only autoscroll when the user is
            // already at (or near) the bottom so reading older lines is not yanked away.
            var tb = (System.Windows.Controls.TextBox)sender;
            const double bottomTolerance = 20.0;
            bool nearBottom = tb.VerticalOffset + tb.ViewportHeight >= tb.ExtentHeight - bottomTolerance;
            if (nearBottom)
            {
                tb.CaretIndex = tb.Text.Length;
                tb.ScrollToEnd();
            }
        }

    }
}
