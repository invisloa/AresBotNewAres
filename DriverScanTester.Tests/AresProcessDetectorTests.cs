using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests
{
    public sealed class AresProcessDetectorTests
    {
        private const int GamePid = 15508;
        private static readonly DateTime StartTime = DateTime.UnixEpoch.AddDays(1);

        [Fact]
        public async Task ExitedPidInEnumerationDoesNotBlockNormalClientStartup()
        {
            var detector = new AresProcessDetector(
                () => new[] { GamePid },
                _ => (true, "Ares", StartTime, AresProcessDetector.CurrentSessionId));
            var launcher = new AresLauncherWindowService(detector);
            Assert.True(launcher.TryCaptureGameProcessIds(out var pids, out _));
            Assert.Empty(pids);

            int launches = 0;
            var startup = NewStartup(detector, () => launches++);
            LoginCharacter chosen = LoginCharacter.Archer;

            GameClientStartupResult result = await startup.StartAsync(chosen, CancellationToken.None);

            Assert.Equal(GameClientStartupStatus.Started, result.Status);
            Assert.Equal(1, launches);
            Assert.False(startup.IsRunning);
        }

        [Fact]
        public async Task LiveAresProcessBlocksDuplicateLaunchAndCanBeResolved()
        {
            var detector = new AresProcessDetector(
                () => new[] { GamePid },
                _ => (false, "ARES", StartTime, AresProcessDetector.CurrentSessionId));
            var startup = NewStartup(detector, () => throw new InvalidOperationException("Unexpected launch."));
            bool preflightPassed = false;

            GameClientStartupResult result = await startup.StartAsync(
                LoginCharacter.Knight, CancellationToken.None, () => preflightPassed = true);

            Assert.Equal(GameClientStartupStatus.AlreadyRunning, result.Status);
            Assert.Equal(new AresProcessIdentity(GamePid, StartTime, AresProcessDetector.CurrentSessionId), result.Client);
            Assert.False(preflightPassed);
        }

        [Fact]
        public async Task EnumerationFailureBlocksStartupUntilTheNextVerifiedCheck()
        {
            bool enumerationAccessible = false;
            var detector = new AresProcessDetector(
                () => enumerationAccessible ? Array.Empty<int>() : throw new Win32Exception(5),
                _ => throw new InvalidOperationException("No PID to validate."));
            int launches = 0;
            var startup = NewStartup(detector, () => launches++);

            var blocked = await startup.StartAsync(LoginCharacter.Knight, CancellationToken.None);
            Assert.Equal(GameClientStartupStatus.PreflightBlocked, blocked.Status);
            Assert.Contains("Could not enumerate", blocked.Message);
            Assert.Equal(0, launches);
            Assert.False(startup.IsRunning);

            enumerationAccessible = true;
            var started = await startup.StartAsync(LoginCharacter.Knight, CancellationToken.None);
            Assert.Equal(GameClientStartupStatus.Started, started.Status);
            Assert.Equal(1, launches);
        }

        [Fact]
        public async Task UnknownLivenessBlocksStartupEvenWhenAnotherEnumeratedPidIsConfirmedExited()
        {
            var detector = new AresProcessDetector(
                () => new[] { GamePid, GamePid + 1 },
                pid => pid == GamePid
                    ? throw new Win32Exception(5)
                    : (true, "Ares", StartTime, AresProcessDetector.CurrentSessionId));
            var startup = NewStartup(detector, () => throw new InvalidOperationException("Unexpected launch."));

            bool verified = detector.TryCapture(out var clients, out var reason);
            Assert.False(verified);
            Assert.Empty(clients);
            Assert.Contains($"PID={GamePid}", reason);
            var blocked = await startup.StartAsync(LoginCharacter.Knight, CancellationToken.None);
            Assert.Equal(GameClientStartupStatus.PreflightBlocked, blocked.Status);
        }

        [Fact]
        public void ProcessDisappearingBetweenEnumerationAndValidationIsAbsent()
        {
            // The real process lookup sees no such PID after enumeration.
            var detector = new AresProcessDetector(
                () => new[] { int.MaxValue },
                pid =>
                {
                    bool known = AresProcessDetector.Instance.TryGetClient(pid, out var client, out string error);
                    Assert.True(known, error);
                    Assert.Null(client);
                    return (true, string.Empty, default, 0);
                });

            Assert.True(detector.TryCapture(out var clients, out _));
            Assert.Empty(clients);
        }

        [Fact]
        public void UnrelatedProcessReusingEnumeratedPidIsAbsent()
        {
            var detector = new AresProcessDetector(
                () => new[] { GamePid },
                _ => (false, "explorer", StartTime, AresProcessDetector.CurrentSessionId));

            Assert.True(detector.TryCapture(out var clients, out _));
            Assert.Empty(clients);
            Assert.True(detector.TryGetClient(GamePid, out var current, out _));
            Assert.Null(current);
        }

        [Fact]
        public void CanQueryLauncherProvenanceWithARealWindowsProcessHandle()
        {
            int currentPid = Environment.ProcessId;
            var detector = new AresProcessDetector(
                () => new[] { currentPid },
                _ => (false, "Ares", StartTime, AresProcessDetector.CurrentSessionId));
            var simulatedClient = new AresProcessIdentity(currentPid, StartTime, AresProcessDetector.CurrentSessionId);
            var unrelatedLauncher = new AresLaunchRequest(int.MaxValue, DateTime.UnixEpoch);

            Assert.True(detector.TryMatchLaunch(simulatedClient, unrelatedLauncher, out bool matches, out string reason), reason);
            Assert.False(matches);
        }

        [Fact]
        public async Task ClientInAnotherWindowsSessionBlocksLaunchWithoutBeingSelectedForAttach()
        {
            var detector = new AresProcessDetector(
                () => new[] { GamePid },
                _ => (false, "Ares", StartTime, AresProcessDetector.CurrentSessionId + 1));
            var startup = NewStartup(detector, () => throw new InvalidOperationException("Unexpected launch."));

            var result = await startup.StartAsync(LoginCharacter.Knight, CancellationToken.None);

            Assert.Equal(GameClientStartupStatus.AlreadyRunning, result.Status);
            Assert.Null(result.Client);
        }

        private static GameClientStartupService NewStartup(AresProcessDetector detector, Action launch) =>
            new(_ => { }, detector, (_, _) =>
            {
                launch();
                return Task.FromResult(new GameClientStartupResult(GameClientStartupStatus.Started, GamePid, "started"));
            });
    }
}
