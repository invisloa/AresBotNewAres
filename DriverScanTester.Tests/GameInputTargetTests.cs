using DriverScanTester.Services;
using DriverScanTester.ViewModels;
using Xunit;

namespace DriverScanTester.Tests;

public class GameInputTargetTests
{
    [Fact]
    public void GuardedStartupInputReportsWhenTheWindowCannotReceiveInput()
    {
        Assert.False(GameInput.TryPressKey(GameInput.VK_ENTER, GameInput.SCAN_ENTER, () => false));
        Assert.False(GameInput.TryTypeText("Login", () => false));
    }

    [Fact]
    public void StopAllCancelsCurrentToolsButAllowsNewRuns()
    {
        var vm = new MainViewModel();
        using var operation = vm.CreateToolsCancellation();
        using var scan = vm.CreateToolsCancellation();
        vm.StopAllActions("test stop");
        Assert.True(operation.IsCancellationRequested);
        Assert.True(scan.IsCancellationRequested);
        using var next = vm.CreateToolsCancellation();
        Assert.False(next.IsCancellationRequested);
    }

    [Fact]
    public void InputRequiresCurrentAttachedGameInForeground()
    {
        var target = new GameInputTarget();
        var pause = new BotPauseController();
        Assert.False(target.Allows(42));
        target.Attach(42, pause);
        Assert.True(target.Allows(42));
        Assert.False(target.Allows(0));
        Assert.False(target.Allows(43));
        pause.Pause();
        Assert.False(target.Allows(42));
        pause.Resume();
        Assert.True(target.Allows(42));
        target.Detach();
        Assert.False(target.Allows(42));
    }

    [Fact]
    public void LateAttachmentCannotReenableInputDuringShutdown()
    {
        var target = new GameInputTarget();
        target.Shutdown();
        target.Attach(42, new BotPauseController());
        Assert.False(target.Allows(42));
    }
}
