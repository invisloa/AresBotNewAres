using System.Collections.Generic;
using System.IO;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests
{
    // App startup in other tests can load these edits into the process-wide calibration.
    [CollectionDefinition("Mouse calibration file", DisableParallelization = true)]
    public sealed class MouseCalibrationStoreCollection { }

    /// <summary>
    /// Round-trip tests for the calibration file: confirmed values must survive an app
    /// restart, and pending cross-scan observations must only be reused for the same game
    /// session and the same active item value.
    /// </summary>
    [Collection("Mouse calibration file")]
    public sealed class MouseCalibrationStoreTests
    {
        [Fact]
        public void FailedSavedValueIsRejectedAndReplacementIsSavedOnlyAfterPickup()
        {
            const int wrongValue = 260697808;
            const int replacement = 266580520;
            const ulong moduleBase = 0x400000;
            const ulong playerBase = 0x12345000;
            var log = new List<string>();
            int previousValue = BotConstants.GameMagicValues.LootMouseOverValue;
            var memory = new GameMemoryService(7, Read, Write, moduleBase, 8, log.Add);
            using var loot = new LootSystem(memory, log.Add);
            var unchangedInventory = new LootSystem.LootCollectionDiagnostics
            {
                ItemCollected = false,
                InventoryAfterValid = true,
                InventoryAfter = new GameMemoryService.InventorySnapshot(new[] { 95, 0 }, new[] { 1, 0 })
            };

            try
            {
                BotConstants.GameMagicValues.LootMouseOverValue = wrongValue;
                Assert.True(MouseCalibrationStore.Save(111, wrongValue));
                MainViewModelTestHarness.InvokePrivate(loot, "GetOrCreateItemScanAgreement");

                Report(wrongValue, LootSystem.LootProbeResult.PickupUnconfirmed);
                Report(wrongValue, LootSystem.LootProbeResult.Cancelled);
                Report(wrongValue, LootSystem.LootProbeResult.PickupUnconfirmed);
                Assert.DoesNotContain(log, line => line.Contains("Rejected"));
                Report(wrongValue, LootSystem.LootProbeResult.PickupUnconfirmed);
                Assert.Contains(log, line => line.Contains("Rejected 260697808") &&
                    line.Contains("after 3 unconfirmed pickups"));

                MainViewModelTestHarness.InvokePrivate(
                    loot, "SelectItemMouseOverTrial", replacement, "matching hover samples", DateTime.MinValue);
                Report(replacement, LootSystem.LootProbeResult.PickupUnconfirmed);
                Assert.Equal(wrongValue, BotConstants.GameMagicValues.LootMouseOverValue);
                Assert.True(MouseCalibrationStore.Load(out _, out int saved));
                Assert.Equal(wrongValue, saved);

                Report(replacement, LootSystem.LootProbeResult.Collected);
                Assert.Equal(replacement, BotConstants.GameMagicValues.LootMouseOverValue);
                Assert.True(MouseCalibrationStore.Load(out _, out saved));
                Assert.Equal(replacement, saved);

                for (int attempt = 0; attempt < BotConstants.Loot.ItemCalibrationAfterFailedPickups; attempt++)
                    Report(replacement, LootSystem.LootProbeResult.PickupUnconfirmed);
                Assert.Contains(log, line => line.Contains("Retrying discovery") && line.Contains("266580520"));
                Assert.DoesNotContain(log, line => line.Contains("Rejected 266580520"));
            }
            finally
            {
                BotConstants.GameMagicValues.LootMouseOverValue = previousValue;
                File.Delete(MouseCalibrationStore.FilePath);
            }

            void Report(int value, LootSystem.LootProbeResult result) =>
                MainViewModelTestHarness.InvokePrivate(
                    loot, "UpdateItemMouseOverAfterPickup", value, result, unchangedInventory);

            static bool Read(uint pid, ulong address, byte[] buffer, out uint bytesRead)
            {
                byte[] data = address switch
                {
                    moduleBase + BotConstants.MemoryOffsets.PlayerPtr => BitConverter.GetBytes(playerBase),
                    playerBase + BotConstants.MemoryOffsets.CurrentWeight => BitConverter.GetBytes((short)541),
                    playerBase + BotConstants.MemoryOffsets.MaxWeight => BitConverter.GetBytes((short)1960),
                    _ => Array.Empty<byte>()
                };
                data.CopyTo(buffer, 0);
                bytesRead = (uint)data.Length;
                return bytesRead != 0;
            }

            static bool Write(uint pid, ulong address, byte[] buffer, out uint bytesWritten)
            {
                bytesWritten = 0;
                return false;
            }
        }

        [Fact]
        public void ConfirmedValuesAndItemProgressRoundTrip()
        {
            try
            {
                Assert.True(MouseCalibrationStore.Save(111, 222));
                Assert.True(MouseCalibrationStore.SaveItemScanProgress(
                    processId: 7,
                    moduleBase: 0x400000,
                    activeLootMouseOverValue: 222,
                    scanCounts: new Dictionary<int, int> { [333] = 2 }));

                Assert.True(MouseCalibrationStore.Load(out int seller, out int loot));
                Assert.Equal(111, seller);
                Assert.Equal(222, loot);

                Assert.True(MouseCalibrationStore.LoadItemScanProgress(7, 0x400000, 222, out var counts));
                Assert.Equal(2, counts[333]);

                // A different game session or a re-calibrated active value must not inherit it.
                Assert.False(MouseCalibrationStore.LoadItemScanProgress(8, 0x400000, 222, out _));
                Assert.False(MouseCalibrationStore.LoadItemScanProgress(7, 0x500000, 222, out _));
                Assert.False(MouseCalibrationStore.LoadItemScanProgress(7, 0x400000, 999, out _));

                // Saving a confirmed calibration invalidates pending observations.
                Assert.True(MouseCalibrationStore.Save(444, 555));
                Assert.False(MouseCalibrationStore.LoadItemScanProgress(7, 0x400000, 222, out _));
            }
            finally
            {
                try
                {
                    if (File.Exists(MouseCalibrationStore.FilePath))
                        File.Delete(MouseCalibrationStore.FilePath);
                }
                catch (IOException)
                {
                    // Cleanup is best-effort; a scanner briefly holding the file must not
                    // turn the persistence assertion into a flaky failure.
                }
            }
        }
    }
}
