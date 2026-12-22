using System;
using System.IO;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;
using Snapshot = DriverScanTester.Services.GameMemoryService.InventorySnapshot;

namespace DriverScanTester.Tests
{
    public sealed class InventorySellProgressTests
    {
        [Theory]
        [InlineData(0, 0, true)]
        [InlineData(1, 1, true)]
        [InlineData(2, 2, true)]
        [InlineData(3, 3, true)]
        [InlineData(4, 3, false)]
        public async Task StorageDepositRetriesOnlyTheRemainingSlots(int itemCount, int expectedPasses, bool expectedSuccess)
        {
            var pending = new List<int>(Enumerable.Range(6, itemCount));
            var transfers = new List<int[]>();
            bool success = await ItemSellerService.RunStorageDepositPassesAsync(
                () => pending.ToArray(),
                (slots, _) =>
                {
                    transfers.Add(slots.ToArray());
                    pending.RemoveAt(0);
                    return Task.FromResult(true);
                },
                CancellationToken.None);

            Assert.Equal(expectedPasses, transfers.Count);
            Assert.Equal(expectedSuccess, success);
            if (expectedPasses == 2)
                Assert.Equal(transfers[0].Skip(1), transfers[1]);
        }

        [Fact]
        public async Task StorageDepositFailsWhenTheVerificationReadIsUnavailable()
        {
            int reads = 0;
            bool success = await ItemSellerService.RunStorageDepositPassesAsync(
                () => ++reads == 1 ? new[] { 36 } : null,
                (_, _) => Task.FromResult(true),
                CancellationToken.None);

            Assert.False(success);
            Assert.Equal(2, reads);
        }

        [Theory]
        [InlineData(5, true, RepotInventoryResult.NoItemsOutsideFirstRow)]
        [InlineData(6, true, RepotInventoryResult.ItemsOutsideFirstRowFound)]
        [InlineData(6, false, RepotInventoryResult.ItemsOutsideFirstRowFound)]
        [InlineData(36, true, RepotInventoryResult.NoItemsOutsideFirstRow)]
        [InlineData(41, false, RepotInventoryResult.NoItemsOutsideFirstRow)]
        [InlineData(42, true, RepotInventoryResult.ItemsOutsideFirstRowFound)]
        [InlineData(42, false, RepotInventoryResult.ItemsOutsideFirstRowFound)]
        [InlineData(71, true, RepotInventoryResult.ItemsOutsideFirstRowFound)]
        public void DepositScanUsesBothTabsAndReturnsTheCurrentInventoryResult(
            int slot, bool highValue, RepotInventoryResult expected)
        {
            const ulong playerBase = 0x100000;
            const ulong inventoryBase = playerBase + BotConstants.MemoryOffsets.SlotFirstSell;
            const int slotSize = BotConstants.GameMagicValues.InventorySlotSize;
            var inventory = new byte[BotConstants.GameMagicValues.TotalInventorySlots * slotSize];
            int slotOffset = slot * slotSize;
            inventory[slotOffset] = 1;
            inventory[slotOffset + 6] = 1;
            if (highValue)
            {
                inventory[slotOffset + 2] = 21;
                inventory[slotOffset + 4] = 19;
            }

            bool partialInventoryRead = false;
            bool Read(uint pid, ulong address, byte[] buffer, out uint bytesRead)
            {
                bytesRead = 0;
                if (address == BotConstants.MemoryOffsets.PlayerPtr)
                    BitConverter.GetBytes(playerBase).CopyTo(buffer, 0);
                else if (address != inventoryBase || buffer.Length != inventory.Length)
                    return false;
                else
                    Array.Copy(inventory, (int)(address - inventoryBase), buffer, 0, buffer.Length);

                bytesRead = (uint)(partialInventoryRead && address == inventoryBase
                    ? buffer.Length - 1
                    : buffer.Length);
                return true;
            }

            static bool Write(uint pid, ulong address, byte[] buffer, out uint bytesWritten)
            {
                bytesWritten = 0;
                return false;
            }

            var memory = new GameMemoryService(0, Read, Write, 0, 8, _ => { });
            var seller = new ItemSellerService(memory, _ => { });
            Assert.Equal(expected, seller.ScanInventoryForDeposit());
            Assert.True(seller.TryReadDepositSlots(out var allExceptFirstRow));
            if (slot is >= 6 and < 36 or >= 42)
                Assert.Equal(slot, Assert.Single(allExceptFirstRow));
            else
                Assert.Empty(allExceptFirstRow);

            Array.Clear(inventory);
            Assert.Equal(RepotInventoryResult.NoItemsOutsideFirstRow, seller.ScanInventoryForDeposit());

            const int newItemSlot = 42;
            inventory[newItemSlot * slotSize] = 1;
            inventory[newItemSlot * slotSize + 6] = 1;
            Assert.Equal(RepotInventoryResult.ItemsOutsideFirstRowFound, seller.ScanInventoryForDeposit());

            partialInventoryRead = true;
            Assert.Equal(RepotInventoryResult.NotScanned, seller.ScanInventoryForDeposit());
        }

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
