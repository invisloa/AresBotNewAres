using System.Linq;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests
{
    public sealed class PotionPurchaseOrderTests
    {
        [Fact]
        public void KharonShopHasAPositionForTheScrollOfReturnPurchase()
        {
            var scrollPurchase = Assert.Single(RepotSystem.GetPotionBuyOrder(999, 155, 5, 5),
                purchase => purchase.Slot == 4);

            Assert.Equal(10, scrollPurchase.Target);
            Assert.Equal((994, 492), RepotMousePositions.mousePositionsForKharonBuying[scrollPurchase.Slot]);
        }

        [Fact]
        public void HershalScrollIsTwoShopRowsBelowRed()
        {
            var positions = RepotMousePositions.mousePositionsForHershalBuying;
            var red = positions[1];
            int rowHeight = red.Y - positions[2].Y;
            var scroll = Assert.Single(RepotSystem.GetPotionBuyOrder(100, 33, 3, 3),
                purchase => purchase.Slot == 4);

            Assert.Equal((red.X, red.Y + 2 * rowHeight), positions[scroll.Slot]);
        }

        [Fact]
        public void ExactPurchasesIncludingScrollsComeBeforeMaxPurchases()
        {
            var purchases = RepotSystem.GetPotionBuyOrder(hp: 999, mana: 99, red: 3, white: 999);
            Assert.Equal(new[] { 0, 1, 4, 3, 2 }, purchases.Select(purchase => purchase.Slot));
            Assert.Equal(new[] { 99, 3, BotConstants.Repot.SorBuyTarget, 999, 999 },
                purchases.Select(purchase => purchase.Target));
        }

        [Theory]
        [InlineData(223, 999, false)]
        [InlineData(0, 999, false)]
        [InlineData(8, 99, true)]
        [InlineData(99, 99, false)]
        [InlineData(1000, 1001, true)]
        public void OnlyExactTargetsRequireAMinimumCount(int stock, int target, bool missing)
        {
            Assert.Equal(missing, RepotSystem.IsPotionTargetMissing(stock, target));
        }
    }
}
