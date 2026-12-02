using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using DriverScanTester.Services;

namespace DriverScanTester.Views
{
    public partial class LootScanCameraSettingsWindow : Window
    {
        private readonly LootScanCameraSettings _settings = LootScanCameraSettings.Shared;

        public LootScanCameraSettingsWindow()
        {
            InitializeComponent();
            DefaultDistanceText.Text = $"Maps without an override use {BotConstants.Camera.LootScanDistance}.";
            FilePathText.Text = _settings.FilePath;

            try
            {
                OverridesGrid.ItemsSource = _settings.Read();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                StatusText.Text = $"Could not load camera distances. {ex.Message}";
            }
        }

        private void SelectOverride(object sender, SelectionChangedEventArgs e)
        {
            RemoveButton.IsEnabled = OverridesGrid.SelectedItem is KeyValuePair<int, short>;
            if (OverridesGrid.SelectedItem is KeyValuePair<int, short> entry)
            {
                MapIdBox.Text = entry.Key.ToString();
                DistanceBox.Text = entry.Value.ToString();
            }
        }

        private void SaveOverride(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(MapIdBox.Text, out int mapId) || mapId <= 0)
            {
                StatusText.Text = "Enter a positive whole number for the map ID.";
                MapIdBox.Focus();
                return;
            }

            if (!short.TryParse(DistanceBox.Text, out short distance) || distance <= 0)
            {
                StatusText.Text = "Enter a camera distance between 1 and 32767.";
                DistanceBox.Focus();
                return;
            }

            SaveChange(mapId, distance);
        }

        private void RemoveOverride(object sender, RoutedEventArgs e)
        {
            if (OverridesGrid.SelectedItem is KeyValuePair<int, short> entry)
                SaveChange(entry.Key, null);
        }

        private void SaveChange(int mapId, short? distance)
        {
            try
            {
                OverridesGrid.ItemsSource = _settings.Update(mapId, distance);
                StatusText.Text = distance.HasValue
                    ? $"Saved camera distance {distance} for map {mapId}."
                    : $"Map {mapId} now uses {BotConstants.Camera.LootScanDistance}.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                StatusText.Text = $"Could not save camera distances. {ex.Message}";
            }
        }
    }
}
