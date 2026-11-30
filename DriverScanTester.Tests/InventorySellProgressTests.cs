using System;
using System.IO;
using DriverScanTester.Services;
using Xunit;
using Snapshot = DriverScanTester.Services.GameMemoryService.InventorySnapshot;

namespace DriverScanTester.Tests
{
    public sealed class InventorySellProgressTests
    {
        private static Snapshot FullInventory => new([2304, 9330, 9330], [1, 10, 1]);
        private static Snapshot RemainingInventory => new([0, 9330, 9330], [0, 10, 1]);

        [Fact]
        public void LearnsRemainingTypeAfterFiveFailedPassesFollowingAConfirmedSale()
        {
            var progress = new InventorySellProgress();
            Assert.True(progress.RecordPass(FullInventory, RemainingInventory, new[] { 0, 1, 2 }, 3));

            for (int pass = 1; pass <= InventorySellProgress.PassLimit; pass++)
            {
                Assert.False(progress.RecordPass(RemainingInventory, RemainingInventory, new[] { 1, 2 }, 2));
                if (pass < InventorySellProgress.PassLimit)
                    Assert.Empty(progress.GetStalledTypes(new[] { 1, 2 }));
            }

            Assert.Equal(new[] { 9330 }, progress.GetStalledTypes(new[] { 1, 2 }));
        }

        [Theory]
        [InlineData("no earlier sale")]
        [InlineData("no confirmation")]
        [InlineData("incomplete snapshot")]
        [InlineData("changed stack")]
        public void RequiresConfirmedProgressAndFiveUnchangedPasses(string failure)
        {
            var progress = new InventorySellProgress();
            if (failure != "no earlier sale")
                progress.RecordPass(FullInventory, RemainingInventory, new[] { 0, 1, 2 }, 3);

            for (int pass = 1; pass <= InventorySellProgress.PassLimit; pass++)
            {
                Snapshot? after = RemainingInventory;
                int[] confirmedSlots = [1, 2];
                if (pass == 3)
                {
                    if (failure == "no confirmation")
                        confirmedSlots = [1];
                    if (failure == "incomplete snapshot")
                        after = null;
                    if (failure == "changed stack")
                        after = new Snapshot([0, 9330, 9330], [0, 9, 1]);
                }

                progress.RecordPass(RemainingInventory, after, confirmedSlots, 2);
            }

            Assert.Empty(progress.GetStalledTypes(new[] { 1, 2 }));
        }

        [Fact]
        public void LearnedTypesAreMergedAndRestoredFromDisk()
        {
            string path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, "[9324]");
                var list = new SellIgnoreList(path);
                list.Add(new[] { 9330, 9330 }, _ => { });
                var reloaded = new SellIgnoreList(path);
                Assert.True(reloaded.Contains(9324));
                Assert.True(reloaded.Contains(9330));
                Assert.False(reloaded.Contains(2304));
                Assert.Equal("[9324,9330]", File.ReadAllText(path));
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
