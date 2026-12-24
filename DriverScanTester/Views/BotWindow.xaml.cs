using DriverScanTester.ViewModels;
using System.Windows;
using System.Windows.Controls;

namespace DriverScanTester.Views
{
    public partial class BotWindow : Window
    {
        public BotWindow()
        {
            InitializeComponent();
        }

        private void OpenLootScanCameraSettings(object sender, RoutedEventArgs e)
        {
            new LootScanCameraSettingsWindow { Owner = this }.ShowDialog();
        }

        private void OpenDefaultProfiles(object sender, RoutedEventArgs e)
        {
            if (DataContext is BotViewModel bot)
                new DefaultProfilesWindow(bot) { Owner = this }.ShowDialog();
        }

        private void ClearWorkflowProfile(object sender, RoutedEventArgs e)
        {
            WorkflowProfileBox.SelectedIndex = -1;
            WorkflowProfileBox.Text = string.Empty;
        }

        private void BotLogBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            // Keep the newest entry visible: stick caret at the end and scroll there.
            // Only autoscroll when the user is already at (or near) the bottom so
            // reading older lines is not yanked away on every new line.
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
