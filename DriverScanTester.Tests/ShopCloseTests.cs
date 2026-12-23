using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests;

public class ShopCloseTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task EscapeStopsAtClosureOrFiveAttempts(int closesAfter)
    {
        int presses = 0, waits = 0;
        var result = RepotSystem.CloseWithEscapeAsync(
            () => waits < closesAfter, () => presses++,
            (_, _) => { waits++; return Task.CompletedTask; },
            _ => { }, CancellationToken.None);

        if (closesAfter > 5)
            await Assert.ThrowsAsync<ShopCloseTimeoutException>(() => result);
        else
            await result;
        Assert.Equal(System.Math.Min(5, closesAfter), presses);
        Assert.Equal(presses, waits);
    }
}
