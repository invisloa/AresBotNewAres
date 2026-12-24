using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using DriverScanTester.Models;
using DriverScanTester.Services;
using DriverScanTester.ViewModels;

namespace DriverScanTester.Views
{
    public partial class DefaultProfilesWindow : Window
    {
        private readonly BotViewModel _bot;
        private readonly DefaultProfileSettings _settings = DefaultProfileSettings.Shared;

        public DefaultProfilesWindow(BotViewModel bot)
        {
            _bot = bot;
            InitializeComponent();
            ClassBox.ItemsSource = Enum.GetValues<PlayerClass>().Where(playerClass => playerClass != PlayerClass.Unknown);
            ProfileBox.ItemsSource = bot.ListDefaultProfileChoices();
            FallbackText.Text = $"Leave the workflow profile blank to use these rules. Unmatched starts use {BotConstants.Connection.StartupDefaultProfileName}.";
            KnownMapsText.Text = $"Etana ({ItemSellerService.MapEtana}), Hershal ({ItemSellerService.MapHershal}), Kharon ({ItemSellerService.MapKharon})";

            try
            {
                RulesGrid.ItemsSource = _settings.Read();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                StatusText.Text = $"Could not load default profiles. {ex.Message}";
            }
        }

        private void SelectRule(object sender, SelectionChangedEventArgs e)
        {
            RemoveButton.IsEnabled = RulesGrid.SelectedItem is DefaultProfileRule;
            if (RulesGrid.SelectedItem is DefaultProfileRule rule)
            {
                ClassBox.SelectedItem = rule.Class;
                MapIdBox.Text = rule.MapId.ToString();
                ProfileBox.SelectedItem = rule.ProfileName;
            }
        }

        private void UseCurrentContext(object sender, RoutedEventArgs e)
        {
            var (playerClass, mapId) = _bot.ReadDefaultProfileContext();
            if (playerClass == PlayerClass.Unknown || mapId <= 0)
            {
                StatusText.Text = "Attach to a loaded character to read its class and map.";
                return;
            }

            ClassBox.SelectedItem = playerClass;
            MapIdBox.Text = mapId.ToString();
            StatusText.Text = string.Empty;
        }

        private void SaveRule(object sender, RoutedEventArgs e)
        {
            if (ClassBox.SelectedItem is not PlayerClass playerClass ||
                !int.TryParse(MapIdBox.Text, out int mapId) || mapId <= 0 ||
                ProfileBox.SelectedItem is not string profileName)
            {
                StatusText.Text = "Choose a class and profile, and enter a positive map ID.";
                return;
            }

            SaveChange(new DefaultProfileRule(playerClass, mapId, profileName), remove: false);
        }

        private void RemoveRule(object sender, RoutedEventArgs e)
        {
            if (RulesGrid.SelectedItem is DefaultProfileRule rule)
                SaveChange(rule, remove: true);
        }

        private void SaveChange(DefaultProfileRule rule, bool remove)
        {
            try
            {
                var rules = _settings.Update(rule, remove);
                RulesGrid.ItemsSource = rules;
                RulesGrid.SelectedItem = remove ? null : rule;
                StatusText.Text = remove
                    ? $"Removed the rule for {rule.Class} on map {rule.MapId}."
                    : $"Saved {rule.ProfileName} for {rule.Class} on map {rule.MapId}.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                StatusText.Text = $"Could not save default profiles. {ex.Message}";
            }
        }
    }
}
