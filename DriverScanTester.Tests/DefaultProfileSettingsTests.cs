using System.IO;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests
{
    public sealed class DefaultProfileSettingsTests
    {
        [Fact]
        public void SavingAndRemovingRulesUsesBothClassAndMap()
        {
            var directory = Directory.CreateTempSubdirectory();
            try
            {
                string path = Path.Combine(directory.FullName, "DefaultProfiles.json");
                var settings = new DefaultProfileSettings(path);
                var etanaKnight = new DefaultProfileRule(PlayerClass.Knight, ItemSellerService.MapEtana, "Etana Knight");
                var hershalKnight = new DefaultProfileRule(PlayerClass.Knight, ItemSellerService.MapHershal, "Hershal Knight");
                var etanaMage = new DefaultProfileRule(PlayerClass.Mage, ItemSellerService.MapEtana, "Etana Mage");
                var updated = etanaKnight with { ProfileName = "Etana Knight Updated" };

                Assert.Empty(settings.Read());
                settings.Update(etanaKnight);
                settings.Update(hershalKnight);
                settings.Update(etanaMage);
                settings.Update(updated);

                var reloaded = new DefaultProfileSettings(path).Read();
                Assert.Equal(new[] { hershalKnight, updated, etanaMage }, reloaded);

                settings.Update(updated, remove: true);
                Assert.Equal(new[] { hershalKnight, etanaMage }, new DefaultProfileSettings(path).Read());
            }
            finally
            {
                File.Delete(Path.Combine(directory.FullName, "DefaultProfiles.json"));
                directory.Delete();
            }
        }
    }
}
