using System.Linq;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests
{
    public sealed class PotionPurchaseOrderTests
    {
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
