using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Services;
using DriverScanTester.ViewModels;
using Xunit;

namespace DriverScanTester.Tests
{
    /// <summary>
    /// Ordering and retry coverage for the automatic crash recovery:
    /// kill the old client if needed → wait for internet → start/login the client
    /// → wait 5 s → attach → wait for the map
    /// → teleport to town → wait for the town map → start the main profile.
    /// </summary>
    public sealed class GameCrashRecoveryTests
    {
        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

        [Theory]
        [InlineData(-1, -1, -1, true, false)]
        [InlineData(0, 0, 0, true, false)]
        [InlineData(5, -1, -1, true, true)]
        [InlineData(5, 120, 200, false, false)]
        [InlineData(5, 120, 200, true, true)]
        public void WorldReadyRequiresAnInGameMapAndAllowsCoordinatesPendingRefresh(
            int map, short x, short y, bool attackReadable, bool expected)
        {
            var snapshot = new PlayerStateSnapshot(true, 0x1000, true, map, true, x, y, DateTime.UtcNow);
            Assert.Equal(expected, MainViewModel.IsGameWorldReady(snapshot, attackReadable));
        }

        private sealed class Rig
        {
            public readonly ConcurrentQueue<string> Events = new();
            public readonly Dictionary<int, AresProcessIdentity> RunningProcesses = new();
            public readonly HashSet<int> StaleEntries = new();
            public readonly Dictionary<int, int> ParentProcesses = new();
            public readonly AresLaunchRequest LauncherRequest = new(111, DateTime.UnixEpoch);
            public int InternetChecks;
            public int InternetFailuresBeforeSuccess;
            public int StartupRequests;
            public int Launches;
            public int MapChecks;
            public int ProfileStarts;
            public bool HandlesOpen;
            public Func<string?>? GetDriverOpenError;
            public Func<bool>? Teleport;
            public int ProcessChecks;
            public Func<int[]>? Enumerate;
            public Func<AresProcessIdentity, bool>? Kill;
            public Action<int>? BeforePreflight;
            public Func<int, GameClientStartupResult>? Launch;
            public Func<AresProcessIdentity, CancellationToken, Task<GameAttachmentOutcome>>? Attach;
            public Func<int, int, bool>? MapReady;
            public Func<ProfileStartupOutcome>? StartProfile;
            public Action<string>? OnLog;
            public LoginCharacter? StartupLoginCharacter;
            public BotProfile? TeleportProfile;
            public BotProfile? StartedProfile;

            public AresProcessIdentity AddProcess(int id, int generation = 1, int? session = null)
            {
                var client = new AresProcessIdentity(id, DateTime.UnixEpoch.AddSeconds(generation),
                    session ?? AresProcessDetector.CurrentSessionId);
                RunningProcesses[id] = client;
                return client;
            }

            public GameClientStartupResult StartedClient(int launch)
            {
                AresProcessIdentity client = AddProcess(455 + launch);
                return new GameClientStartupResult(GameClientStartupStatus.Started, client.Id, "started", client);
            }

            public GameCrashRecoveryService CreateService()
            {
                var detector = new AresProcessDetector(
                    () =>
                    {
                        ProcessChecks++;
                        return Enumerate?.Invoke() ?? RunningProcesses.Keys.Union(StaleEntries).ToArray();
                    },
                    pid => RunningProcesses.TryGetValue(pid, out AresProcessIdentity? client)
                        ? (false, "Ares", client.StartedAtUtc, client.SessionId)
                        : (true, "Ares", default, 0),
                    pid => ParentProcesses.GetValueOrDefault(pid));

                var startup = new GameClientStartupService(Log, detector, (loginCharacter, _) =>
                {
                    Assert.False(HandlesOpen);
                    StartupLoginCharacter = loginCharacter;
                    Events.Enqueue("launch");
                    ++Launches;
                    return Task.FromResult(Launch?.Invoke(Launches) ?? StartedClient(Launches));
                });

                return new GameCrashRecoveryService(
                    log: Log,
                    getDriverOpenError: () => GetDriverOpenError?.Invoke(),
                    hasInternetConnectionAsync: _ =>
                    {
                        Events.Enqueue($"internet:{++InternetChecks}");
                        return Task.FromResult(InternetChecks > InternetFailuresBeforeSuccess);
                    },
                    startGameClientAsync: (loginCharacter, token, onStarting) =>
                    {
                        ++StartupRequests;
                        BeforePreflight?.Invoke(StartupRequests);
                        return startup.StartAsync(loginCharacter, token, onStarting);
                    },
                    attachToGameAsync: async (client, token) =>
                    {
                        Events.Enqueue($"attach:{client.Id}");
                        HandlesOpen = true;
                        if (Attach == null)
                            return GameAttachmentOutcome.Attached;

                        GameAttachmentOutcome outcome = await Attach(client, token);
                        if (outcome == GameAttachmentOutcome.DriverUnavailable)
                            HandlesOpen = false;
                        return outcome;
                    },
                    waitForMapLoadedAsync: (timeout, _) =>
                    {
                        Events.Enqueue("map");
                        ++MapChecks;
                        return Task.FromResult(MapReady?.Invoke(MapChecks, timeout) ?? true);
                    },
                    teleportToCityAsync: (profile, _) =>
                    {
                        TeleportProfile = profile;
                        Events.Enqueue("teleport");
                        return Task.FromResult(Teleport?.Invoke() ?? true);
                    },
                    startMainProfileAsync: (profile, _) =>
                    {
                        StartedProfile = profile;
                        Events.Enqueue("start-profile");
                        ++ProfileStarts;
                        return Task.FromResult(StartProfile?.Invoke() ?? ProfileStartupOutcome.Started);
                    },
                    releaseAttachmentAsync: _ =>
                    {
                        Events.Enqueue("release");
                        HandlesOpen = false;
                        return Task.FromResult(true);
                    },
                    processes: detector,
                    terminateClient: (AresProcessIdentity client, out string reason) =>
                    {
                        reason = "test kill rejection";
                        Assert.False(HandlesOpen);
                        Events.Enqueue($"kill:{client.Id}");
                        return Kill?.Invoke(client) ?? RunningProcesses.Remove(client.Id);
                    },
                    terminateLauncher: (AresLaunchRequest request, out string reason) =>
                    {
                        reason = string.Empty;
                        Events.Enqueue($"kill-launcher:{request.LauncherPid}");
                        return true;
                    })
                {
                    InternetRetryDelayMs = 1,
                    ProcessStopTimeoutMs = 150,
                    ProcessPollIntervalMs = 2,
                    StartupRetryDelayMs = 3,
                    AttachRetryDelayMs = 1,
                    CycleRetryDelayMs = 2,
                    PostCharacterSelectionDelayMs = 1,
                    MapLoadTimeoutMs = 50,
                    PostTeleportMapLoadTimeoutMs = 60
                };
            }

            public void Log(string line)
            {
                Events.Enqueue(line);
                OnLog?.Invoke(line);
            }

            public string[] Actions => Events.Where(e => !e.StartsWith("[", StringComparison.Ordinal)).ToArray();
        }

        private static BotProfile Profile(string name = "MainCOT") => new() { Name = name };

        private static async Task<GameCrashRecoveryOutcome> RecoverAsync(
            GameCrashRecoveryService service, AresProcessIdentity? oldClient = null,
            LoginCharacter loginCharacter = LoginCharacter.Knight, GameRecoveryRetryPolicy? retryPolicy = null)
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            return await service.RecoverAsync((uint)(oldClient?.Id ?? 0), oldClient, Profile(), loginCharacter, timeout.Token, retryPolicy);
        }

        private static async Task<GameCrashRecoveryOutcome> StartAsync(GameCrashRecoveryService service, BotProfile profile)
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            return await service.StartAutomaticallyAsync(profile, LoginCharacter.Mage, timeout.Token);
        }

        [Fact]
        public void RecoveryUsesTheActiveProfileWithoutLoadingTheDefaultProfile()
        {
            var vm = new MainViewModel();
            BotProfile activeProfile = Profile("4KharonWolvesRight");

            var resolved = MainViewModelTestHarness.InvokePrivate(vm, "ResolveCrashRecoveryProfile", activeProfile);

            Assert.Same(activeProfile, resolved);
            Assert.Null(MainViewModelTestHarness.GetFieldOrNull<BotProfileLoader>(vm, "_profileLoader"));
        }

        [Fact]
        public async Task RecoveryReleasesHandlesKillsOldClientWaitsForInternetAndStartsMainCotInOrder()
        {
            var rig = new Rig { HandlesOpen = true, InternetFailuresBeforeSuccess = 3 };
            AresProcessIdentity oldClient = rig.AddProcess(123);

            GameCrashRecoveryOutcome outcome = await RecoverAsync(rig.CreateService(), oldClient, LoginCharacter.Mage);

            Assert.Equal(GameCrashRecoveryOutcome.Completed, outcome);
            Assert.Equal(LoginCharacter.Mage, rig.StartupLoginCharacter);
            Assert.Equal("MainCOT", rig.TeleportProfile?.Name);
            Assert.Equal("MainCOT", rig.StartedProfile?.Name);
            Assert.Equal(new[]
            {
                "release", "kill:123", "internet:1", "internet:2", "internet:3", "internet:4",
                "launch", "attach:456", "map", "teleport", "map", "start-profile"
            }, rig.Actions);
        }

        [Fact]
        public async Task RecoveryIgnoresExitedClientStillListedAfterTermination()
        {
            var rig = new Rig();
            var oldClient = rig.AddProcess(15508);
            int checksAfterExit = 0;
            rig.Kill = client =>
            {
                rig.StaleEntries.Add(client.Id);
                return rig.RunningProcesses.Remove(client.Id);
            };
            rig.Enumerate = () =>
            {
                if (rig.StaleEntries.Contains(15508))
                    checksAfterExit++;
                return rig.RunningProcesses.Keys.Union(rig.StaleEntries).ToArray();
            };
            rig.BeforePreflight = _ => Assert.True(checksAfterExit >= 2);

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(rig.CreateService(), oldClient));
            Assert.Equal(1, rig.Events.Count(e => e == "kill:15508"));
            Assert.Contains(rig.Events, e => e.Contains("Old client PID=15508 has exited"));
            Assert.Contains(rig.Events, e => e.Contains("Ignoring inactive Ares process entry. PID=15508"));
            Assert.Equal(1, rig.Launches);
        }

        [Fact]
        public async Task RecoveryRetriesWhenTheOldClientCannotBeKilled()
        {
            var rig = new Rig();
            var oldClient = rig.AddProcess(123);
            bool secondCycle = false;
            rig.OnLog = line =>
            {
                if (line.Contains("Recovery cycle 2 started"))
                {
                    Assert.Equal(0, rig.Launches);
                    secondCycle = true;
                }
            };
            rig.Kill = client => secondCycle && rig.RunningProcesses.Remove(client.Id);

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(rig.CreateService(), oldClient));
            Assert.Contains(rig.Events, e => e.Contains("Remaining Ares PIDs in this session: [123]"));
            Assert.Equal(1, rig.Launches);
        }

        [Fact]
        public async Task RecoveryRetriesWhenAresReappearsBeforeStartupWithoutConsumingAnAttempt()
        {
            var rig = new Rig();
            var oldClient = rig.AddProcess(123);
            rig.BeforePreflight = request =>
            {
                if (request == 1)
                    rig.RunningProcesses.Add(oldClient.Id, oldClient);
            };

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(rig.CreateService(), oldClient));
            Assert.Equal(2, rig.StartupRequests);
            Assert.Equal(1, rig.Launches);
            Assert.Equal(2, rig.Events.Count(e => e == "kill:123"));
            Assert.Contains(rig.Events, e => e.Contains("Startup attempt not consumed"));
            Assert.Contains(rig.Events, e => e.Contains("attempt 1/3, cycle 1"));
        }

        [Fact]
        public async Task RepeatedPreflightConflictsAreDelayedAndEventuallyRestartTheCycle()
        {
            var rig = new Rig();
            var oldClient = rig.AddProcess(123);
            GameCrashRecoveryService service = rig.CreateService();
            service.StartupRetryDelayMs = 40;
            service.ProcessStopTimeoutMs = 100;
            var preflightTimes = new List<long>();
            var clock = Stopwatch.StartNew();
            bool secondCycle = false;
            rig.OnLog = line => secondCycle |= line.Contains("Recovery cycle 2 started");
            rig.BeforePreflight = _ =>
            {
                if (!secondCycle)
                {
                    preflightTimes.Add(clock.ElapsedMilliseconds);
                    rig.RunningProcesses.Add(oldClient.Id, oldClient);
                }
            };

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(service, oldClient));
            Assert.True(preflightTimes.Count >= 2);
            Assert.All(preflightTimes.Zip(preflightTimes.Skip(1)), times => Assert.True(times.Second - times.First >= 30));
            Assert.Equal(1, rig.Launches);
            Assert.Contains(rig.Events, e => e.Contains("attempt 1/3, cycle 2"));
        }

        [Fact]
        public async Task UnknownProcessStateDelaysRecoveryUntilChecksSucceed()
        {
            var rig = new Rig();
            rig.Enumerate = () => rig.ProcessChecks is 1 or 3
                ? throw new UnauthorizedAccessException("access denied")
                : Array.Empty<int>();
            rig.BeforePreflight = _ => Assert.True(rig.ProcessChecks >= 5);

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(rig.CreateService()));
            Assert.Contains(rig.Events, e => e.Contains("Ares process state is unknown"));
        }

        [Fact]
        public async Task ActualStartupFailureCleansPartialClientAndSecondAttemptSucceeds()
        {
            var rig = new Rig();
            rig.Launch = launch =>
            {
                if (launch != 1)
                    return rig.StartedClient(launch);
                var partial = rig.AddProcess(321);
                return new GameClientStartupResult(GameClientStartupStatus.Failed, partial.Id, "login failed", partial);
            };

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(rig.CreateService()));
            Assert.Equal(new[]
            {
                "release", "internet:1", "launch", "kill:321", "launch",
                "attach:457", "map", "teleport", "map", "start-profile"
            }, rig.Actions);
            Assert.Contains(rig.Events, e => e.Contains("Startup attempt 1/3 failed. login failed"));
        }

        [Fact]
        public async Task AutomaticStartReplacesEachClientAfterRepeatedLoginFocusFailures()
        {
            var rig = new Rig();
            rig.Launch = launch =>
            {
                if (launch == 6)
                    return rig.StartedClient(launch);

                var client = rig.AddProcess(455 + launch);
                return new GameClientStartupResult(
                    GameClientStartupStatus.Failed, client.Id, "Ares lost focus before sending login input.", client);
            };

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await StartAsync(rig.CreateService(), Profile()));
            Assert.Equal(new[]
            {
                "launch", "kill:456", "launch", "kill:457", "launch", "kill:458",
                "launch", "kill:459", "launch", "kill:460", "launch", "attach:461", "start-profile"
            }, rig.Actions.Where(action => action == "launch" || action == "start-profile" ||
                                           action.StartsWith("kill:") || action.StartsWith("attach:")));
        }

        [Fact]
        public async Task LaunchFailureWithUnresolvedChildTerminatesTheLauncherAndClient()
        {
            var rig = new Rig();
            rig.Launch = launch =>
            {
                if (launch != 1)
                    return rig.StartedClient(launch);
                rig.AddProcess(321);
                rig.ParentProcesses[321] = rig.LauncherRequest.LauncherPid;
                return new GameClientStartupResult(
                    GameClientStartupStatus.Failed, 0, "enumeration during startup failed", LaunchRequest: rig.LauncherRequest);
            };

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(rig.CreateService()));
            Assert.Contains("kill-launcher:111", rig.Events);
            Assert.Contains("kill:321", rig.Events);
            Assert.Equal(2, rig.Launches);
        }

        [Fact]
        public async Task AllThreeFailedStartupAttemptsLeadToAnotherRecoveryCycle()
        {
            var rig = new Rig();
            rig.Launch = launch => launch <= 3
                ? new GameClientStartupResult(GameClientStartupStatus.Failed, 0, "launcher unavailable")
                : rig.StartedClient(launch);

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(rig.CreateService()));
            Assert.Equal(4, rig.Launches);
            Assert.Equal(2, rig.InternetChecks);
            Assert.Contains(rig.Events, e => e.Contains("All 3 startup attempts failed in cycle 1"));
            Assert.Contains(rig.Events, e => e.Contains("attempt 1/3, cycle 2"));
            Assert.Equal(1, rig.ProfileStarts);
        }

        [Fact]
        public async Task RecoveryBackoffPersistsAcrossLoginsUntilProgressOrAttemptLimit()
        {
            var rig = new Rig();
            var delays = new List<TimeSpan>();
            var retryPolicy = new GameRecoveryRetryPolicy((delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

            for (int attempt = 1; attempt <= 10; attempt++)
            {
                Assert.Equal(GameCrashRecoveryOutcome.Completed,
                    await RecoverAsync(rig.CreateService(), retryPolicy: retryPolicy));
                Assert.Equal(attempt, rig.Launches);
                Assert.Equal(Math.Max(0, attempt - 3), delays.Count);
            }

            Assert.Equal(new[] { 5, 10, 15, 20, 25, 30, 35 }.Select(minutes => TimeSpan.FromMinutes(minutes)), delays);
            AresProcessIdentity lastClient = Assert.Single(rig.RunningProcesses.Values);
            Assert.Equal(GameCrashRecoveryOutcome.RetryLimitReached,
                await RecoverAsync(rig.CreateService(), lastClient, retryPolicy: retryPolicy));
            Assert.Equal(10, rig.Launches);
            Assert.Equal(lastClient, Assert.Single(rig.RunningProcesses.Values));

            retryPolicy.Reset();
            Assert.Equal(GameCrashRecoveryOutcome.Completed,
                await RecoverAsync(rig.CreateService(), lastClient, retryPolicy: retryPolicy));
            Assert.Equal(11, rig.Launches);
            Assert.Equal(7, delays.Count);
        }

        [Fact]
        public async Task CancellingRecoveryBackoffPreventsAnotherClientRelaunch()
        {
            var rig = new Rig();
            var waiting = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
            var retryPolicy = new GameRecoveryRetryPolicy((delay, token) =>
            {
                waiting.SetResult(delay);
                return Task.Delay(Timeout.Infinite, token);
            });

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                Assert.Equal(GameCrashRecoveryOutcome.Completed,
                    await RecoverAsync(rig.CreateService(), retryPolicy: retryPolicy));
            }

            AresProcessIdentity lastClient = Assert.Single(rig.RunningProcesses.Values);
            using var cts = new CancellationTokenSource(TestTimeout);
            Task<GameCrashRecoveryOutcome> recovery = rig.CreateService().RecoverAsync(
                (uint)lastClient.Id, lastClient, Profile(), LoginCharacter.Knight, cts.Token, retryPolicy);

            Assert.Equal(TimeSpan.FromMinutes(5), await waiting.Task.WaitAsync(TestTimeout));
            Assert.False(recovery.IsCompleted);
            cts.Cancel();
            Assert.Equal(GameCrashRecoveryOutcome.Cancelled, await recovery.WaitAsync(TestTimeout));
            Assert.Equal(3, rig.Launches);
            Assert.Equal(lastClient, Assert.Single(rig.RunningProcesses.Values));
        }

        [Theory]
        [InlineData(50)]
        [InlineData(60)]
        public async Task WorldReadinessTimeoutReleasesHandlesAndRestartsInAnotherCycle(int failedTimeoutMs)
        {
            var rig = new Rig();
            bool secondCycle = false;
            rig.OnLog = line => secondCycle |= line.Contains("Recovery cycle 2 started");
            rig.MapReady = (_, timeout) => secondCycle || timeout != failedTimeoutMs;

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(rig.CreateService()));
            Assert.Equal(2, rig.Launches);
            Assert.Equal(1, rig.ProfileStarts);
            Assert.Equal("release", rig.Actions[Array.IndexOf(rig.Actions, "kill:456") - 1]);
            Assert.Contains(rig.Events, e => e.Contains(failedTimeoutMs == 50
                ? "The game world did not become readable"
                : "post-teleport readiness check timed out"));
        }

        [Fact]
        public async Task AttachFailureInRecoveryReleasesHandlesBeforeKillingAndLaterSucceeds()
        {
            var rig = new Rig();
            rig.Attach = (client, _) => Task.FromResult(client.Id == 456
                ? GameAttachmentOutcome.RetryableFailure
                : GameAttachmentOutcome.Attached);

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(rig.CreateService()));
            Assert.Equal(BotConstants.Connection.StartupAttachAttempts, rig.Events.Count(e => e == "attach:456"));
            Assert.Equal("release", rig.Actions[Array.IndexOf(rig.Actions, "kill:456") - 1]);
            Assert.Equal(2, rig.Launches);
            Assert.Equal(1, rig.ProfileStarts);
        }

        [Fact]
        public async Task UnavailableDriverStopsRecoveryAndLeavesReplacementClientOpen()
        {
            var rig = new Rig { Attach = (_, _) => Task.FromResult(GameAttachmentOutcome.DriverUnavailable) };
            var oldClient = rig.AddProcess(123);

            Assert.Equal(GameCrashRecoveryOutcome.DriverUnavailable, await RecoverAsync(rig.CreateService(), oldClient));

            Assert.Equal(1, rig.Launches);
            Assert.Equal(456, Assert.Single(rig.RunningProcesses).Key);
            Assert.Equal(new[] { "kill:123" }, rig.Events.Where(e => e.StartsWith("kill", StringComparison.Ordinal)));
            Assert.Single(rig.Events, e => e == "attach:456");
            Assert.Equal(0, rig.MapChecks);
            Assert.Equal(0, rig.ProfileStarts);
        }

        [Fact]
        public async Task UnavailableDriverBlocksRecoveryBeforeClosingTheExistingClient()
        {
            var rig = new Rig { GetDriverOpenError = () => "Driver device unavailable.", HandlesOpen = true };
            var oldClient = rig.AddProcess(123);

            Assert.Equal(GameCrashRecoveryOutcome.DriverUnavailable, await RecoverAsync(rig.CreateService(), oldClient));

            Assert.Equal(oldClient, Assert.Single(rig.RunningProcesses).Value);
            Assert.Equal(new[] { "release" }, rig.Actions);
            Assert.Equal(0, rig.StartupRequests);
        }

        [Fact]
        public async Task RecoveryChecksDriverAgainAfterWaitingForInternetBeforeOpeningLauncher()
        {
            var rig = new Rig();
            rig.GetDriverOpenError = () => rig.InternetChecks > 0 ? "Driver device unavailable." : null;

            Assert.Equal(GameCrashRecoveryOutcome.DriverUnavailable, await RecoverAsync(rig.CreateService()));

            Assert.Equal(1, rig.InternetChecks);
            Assert.Equal(0, rig.StartupRequests);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RecoverableWorkflowStartupFailureTriggersCleanupAndAnotherCycle(bool automaticStartup)
        {
            var rig = new Rig();
            rig.StartProfile = () => rig.ProfileStarts > 1
                ? ProfileStartupOutcome.Started
                : ProfileStartupOutcome.RetryableFailure;

            var service = rig.CreateService();
            var outcome = automaticStartup
                ? await StartAsync(service, Profile())
                : await RecoverAsync(service);

            Assert.Equal(GameCrashRecoveryOutcome.Completed, outcome);
            Assert.Equal(2, rig.Launches);
            Assert.Equal(2, rig.ProfileStarts);
            Assert.Contains("kill:456", rig.Events);
            Assert.Contains("attach:457", rig.Events);
        }

        [Fact]
        public async Task RejectedRecoveryProfileLeavesReplacementClientOpenAndAttached()
        {
            var rig = new Rig { StartProfile = () => ProfileStartupOutcome.Rejected };
            var oldClient = rig.AddProcess(123);

            Assert.Equal(GameCrashRecoveryOutcome.ProfileStartupRejected, await RecoverAsync(rig.CreateService(), oldClient));

            Assert.Equal(new[] { "kill:123" }, rig.Events.Where(e => e.StartsWith("kill:")));
            Assert.Equal(1, rig.Launches);
            Assert.Equal(1, rig.ProfileStarts);
            Assert.True(rig.HandlesOpen);
            Assert.Contains(456, rig.RunningProcesses.Keys);
        }

        [Fact]
        public async Task TeleportFailureReleasesAndReplacesTheClientBeforeStartingTheProfile()
        {
            var rig = new Rig();
            rig.Teleport = () => rig.Launches > 1;

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(rig.CreateService()));
            Assert.Equal(new[]
            {
                "release", "internet:1", "launch", "attach:456", "map", "teleport",
                "release", "kill:456", "release", "internet:2", "launch", "attach:457",
                "map", "teleport", "map", "start-profile"
            }, rig.Actions);
            Assert.Equal(1, rig.ProfileStarts);
            Assert.Contains(rig.Events, e => e.Contains("could not be verified"));
        }

        [Fact]
        public async Task ReadinessCancellationWithAnActiveOperationTokenRestartsTheClient()
        {
            var rig = new Rig();
            rig.MapReady = (_, _) => rig.Launches == 1
                ? throw new OperationCanceledException("Readiness check timed out")
                : true;

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await StartAsync(rig.CreateService(), Profile()));
            Assert.Equal(2, rig.Launches);
            Assert.Contains("kill:456", rig.Events);
            Assert.Equal(1, rig.ProfileStarts);
        }

        [Fact]
        public async Task InternetWaitIsCancellable()
        {
            var rig = new Rig { InternetFailuresBeforeSuccess = int.MaxValue };
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.OnLog = line =>
            {
                if (line.Contains("No internet connection"))
                    waiting.TrySetResult();
            };
            using var cts = new CancellationTokenSource(TestTimeout);
            var service = rig.CreateService();
            service.InternetRetryDelayMs = 300_000;

            Task<GameCrashRecoveryOutcome> recovery = service.RecoverAsync(0, null, Profile(), LoginCharacter.Knight, cts.Token);
            await waiting.Task.WaitAsync(TestTimeout);
            cts.Cancel();

            Assert.Equal(GameCrashRecoveryOutcome.Cancelled, await recovery.WaitAsync(TestTimeout));
            Assert.Equal(0, rig.Launches);
            Assert.Equal(0, rig.ProfileStarts);
        }

        [Fact]
        public void EmpSpearUsesItsOwnLoginAccount()
        {
            Assert.Equal("EmpSpear", LoginCharacter.EmpSpear.ToDisplayName());
            Assert.Equal("pojebany", GameClientStartupService.ResolveLoginUsername(LoginCharacter.EmpSpear));
        }

        [Theory]
        [InlineData(LoginCharacter.EmpSpear, 603, 421)]
        [InlineData(LoginCharacter.Archer, 179, 437)]
        [InlineData(LoginCharacter.Mage, 179, 437)]
        [InlineData(LoginCharacter.Knight, 179, 437)]
        [InlineData(LoginCharacter.MageAlli, 179, 437)]
        public void CharacterSelectionUsesTheAccountSlot(LoginCharacter character, int x, int y)
        {
            Assert.Equal((x, y), GameClientStartupService.CharacterSelectionPoint(character));
        }

        [Theory]
        [InlineData(LoginCharacter.Knight)]
        [InlineData(LoginCharacter.Archer)]
        [InlineData(LoginCharacter.Mage)]
        [InlineData(LoginCharacter.MageAlli)]
        [InlineData(LoginCharacter.EmpSpear)]
        public async Task RecoveryPassesTheSelectedLoginCharacterToTheStartup(LoginCharacter loginCharacter)
        {
            var rig = new Rig();

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(rig.CreateService(), loginCharacter: loginCharacter));
            Assert.Equal(loginCharacter, rig.StartupLoginCharacter);
        }

        [Fact]
        public async Task UsableExistingClientStartsSelectedProfileWithoutLaunchOrTermination()
        {
            var rig = new Rig();
            rig.AddProcess(123);
            BotProfile selected = Profile("Selected");

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await StartAsync(rig.CreateService(), selected));
            Assert.Same(selected, rig.StartedProfile);
            Assert.Equal(new[] { "attach:123", "map", "start-profile" }, rig.Actions);
        }

        [Fact]
        public async Task AutomaticDefaultIsResolvedAfterWorldReadiness()
        {
            var rig = new Rig();
            rig.AddProcess(123);
            BotProfile etana = Profile("Etana");
            using var timeout = new CancellationTokenSource(TestTimeout);

            var outcome = await rig.CreateService().StartAutomaticallyAsync(
                null, LoginCharacter.Mage, timeout.Token, resolveProfile: () =>
                {
                    if (rig.MapChecks == 0)
                        return null;

                    rig.Events.Enqueue("resolve-profile");
                    return etana;
                });

            Assert.Equal(GameCrashRecoveryOutcome.Completed, outcome);
            Assert.Same(etana, rig.StartedProfile);
            Assert.Equal(new[] { "attach:123", "map", "resolve-profile", "start-profile" }, rig.Actions);
        }

        [Fact]
        public async Task UnavailableDriverShowsOneStartupErrorWithoutOpeningLauncher()
        {
            var rig = new Rig { GetDriverOpenError = () => "Driver device unavailable." };
            int errorsShown = 0;
            var vm = new MainViewModel(rig.CreateService, () => errorsShown++);

            Assert.False(await vm.StartAutomaticGameAsync(Profile(), LoginCharacter.Mage, CancellationToken.None)
                .WaitAsync(TestTimeout));

            Assert.Equal(1, errorsShown);
            Assert.False(vm.IsGameRecoveryActive);
            Assert.Equal(0, rig.StartupRequests);
            Assert.Empty(rig.Actions);
            Assert.Single(rig.Events, e => e.Contains("stopped before opening the launcher"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task UnavailableDriverStopsAutomaticStartupAndKeepsClientOpen(bool reuseExistingClient)
        {
            var rig = new Rig { Attach = (_, _) => Task.FromResult(GameAttachmentOutcome.DriverUnavailable) };
            if (reuseExistingClient)
                rig.AddProcess(123);

            Assert.Equal(GameCrashRecoveryOutcome.DriverUnavailable, await StartAsync(rig.CreateService(), Profile()));

            int clientPid = reuseExistingClient ? 123 : 456;
            Assert.Equal(reuseExistingClient ? 0 : 1, rig.Launches);
            Assert.Equal(clientPid, Assert.Single(rig.RunningProcesses).Key);
            Assert.Single(rig.Events, e => e == $"attach:{clientPid}");
            Assert.DoesNotContain(rig.Events, e => e.StartsWith("kill", StringComparison.Ordinal));
            Assert.Contains(rig.Events, e => e.Contains($"Leaving Ares open (PID={clientPid})"));
            Assert.Equal(0, rig.MapChecks);
            Assert.Equal(0, rig.ProfileStarts);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RejectedAutomaticProfileLeavesExistingClientOpenAndAttached(bool retryPreflight)
        {
            var rig = new Rig { StartProfile = () => ProfileStartupOutcome.Rejected };
            rig.AddProcess(123);
            if (retryPreflight)
            {
                rig.Enumerate = () => rig.ProcessChecks == 1
                    ? throw new UnauthorizedAccessException("access denied")
                    : rig.RunningProcesses.Keys.ToArray();
            }

            Assert.Equal(GameCrashRecoveryOutcome.ProfileStartupRejected, await StartAsync(rig.CreateService(), Profile("Selected")));

            Assert.Equal(new[] { "attach:123", "map", "start-profile" }, rig.Actions);
            Assert.True(rig.HandlesOpen);
            Assert.Contains(123, rig.RunningProcesses.Keys);
        }

        [Fact]
        public async Task ExistingClientCanBeReusedAfterTemporaryPreflightFailure()
        {
            var rig = new Rig();
            rig.AddProcess(123);
            rig.Enumerate = () => rig.ProcessChecks == 1
                ? throw new UnauthorizedAccessException("access denied")
                : rig.RunningProcesses.Keys.ToArray();

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await StartAsync(rig.CreateService(), Profile()));
            Assert.Equal(new[] { "attach:123", "map", "start-profile" }, rig.Actions);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task UnusableExistingClientIsReplacedAndPreservesSelectedProfile(bool attachSucceeds)
        {
            var rig = new Rig();
            rig.AddProcess(123);
            rig.Attach = (client, _) => Task.FromResult(client.Id != 123 || attachSucceeds
                ? GameAttachmentOutcome.Attached
                : GameAttachmentOutcome.RetryableFailure);
            rig.MapReady = (_, _) => rig.Launches > 0;
            BotProfile selected = Profile("Selected");

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await StartAsync(rig.CreateService(), selected));
            Assert.Equal(attachSucceeds ? 1 : BotConstants.Connection.StartupAttachAttempts,
                rig.Events.Count(e => e == "attach:123"));
            Assert.Contains("kill:123", rig.Events);
            Assert.Equal(1, rig.Launches);
            Assert.Equal(LoginCharacter.Mage, rig.StartupLoginCharacter);
            Assert.Same(selected, rig.TeleportProfile);
            Assert.Same(selected, rig.StartedProfile);
            Assert.Equal(1, rig.ProfileStarts);
        }

        [Fact]
        public async Task NewlyLaunchedClientAndMultipleReplacementsCanFailAttachmentBeforeOneSucceeds()
        {
            var rig = new Rig();
            rig.Attach = (client, _) => client.Id < 459
                ? throw new InvalidOperationException(client.Id == 456 ? "OpenProcess failed: 87" : "OpenProcess failed: 5")
                : Task.FromResult(GameAttachmentOutcome.Attached);

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await StartAsync(rig.CreateService(), Profile("Selected")));
            Assert.Equal(new[] { "kill:456", "kill:457", "kill:458" }, rig.Events.Where(e => e.StartsWith("kill:")));
            Assert.Contains(rig.Events, e => e.Contains("OpenProcess failed: 87"));
            Assert.Contains(rig.Events, e => e.Contains("OpenProcess failed: 5"));
            Assert.Equal(4, rig.Launches);
            Assert.Equal("Selected", rig.StartedProfile?.Name);
            Assert.Equal(1, rig.ProfileStarts);
        }

        [Fact]
        public async Task ProcessDisappearingDuringAttachIsNotKilledAndIsReplaced()
        {
            var rig = new Rig();
            rig.AddProcess(123);
            rig.Attach = (client, _) =>
            {
                if (client.Id != 123)
                    return Task.FromResult(GameAttachmentOutcome.Attached);
                rig.RunningProcesses.Remove(client.Id);
                throw new InvalidOperationException("OpenProcess failed: 87");
            };

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await StartAsync(rig.CreateService(), Profile()));
            Assert.Equal(1, rig.Events.Count(e => e == "attach:123"));
            Assert.DoesNotContain("kill:123", rig.Events);
            Assert.Contains(rig.Events, e => e.Contains("OpenProcess failed: 87"));
            Assert.Equal(1, rig.Launches);
        }

        [Fact]
        public async Task FreshLocalAresIdentityIsTerminatedEvenWhenItsPidWasReused()
        {
            var rig = new Rig();
            var oldClient = rig.AddProcess(123);
            rig.AddProcess(123, generation: 2);
            AresProcessIdentity? terminated = null;
            rig.Kill = client =>
            {
                terminated = client;
                return rig.RunningProcesses.Remove(client.Id);
            };

            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(rig.CreateService(), oldClient));
            Assert.Equal(2, (terminated!.StartedAtUtc - DateTime.UnixEpoch).TotalSeconds);
            Assert.Equal(1, rig.Launches);
        }

        [Fact]
        public async Task FailedLaunchTerminatesAllLocalClientsWithoutRequiringLauncherParentage()
        {
            var rig = new Rig();
            rig.Launch = launch =>
            {
                if (launch > 1)
                    return rig.StartedClient(launch);
                rig.AddProcess(123);
                rig.AddProcess(124);
                rig.ParentProcesses[123] = 999;
                return new GameClientStartupResult(
                    GameClientStartupStatus.Failed, 0, "launch failed", LaunchRequest: rig.LauncherRequest);
            };
            Assert.Equal(GameCrashRecoveryOutcome.Completed, await RecoverAsync(rig.CreateService()));
            Assert.Contains("kill:123", rig.Events);
            Assert.Contains("kill:124", rig.Events);
            Assert.Equal(2, rig.Launches);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task StopAllCancelsStartupAndCycleRetryDelays(bool cycleDelay)
        {
            var rig = new Rig();
            rig.Launch = _ => new GameClientStartupResult(GameClientStartupStatus.Failed, 0, "launcher unavailable");
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.OnLog = line =>
            {
                string signal = cycleDelay ? "Recovery remains active" : "before retrying startup";
                if (line.Contains(signal))
                    waiting.TrySetResult();
            };
            var service = rig.CreateService();
            if (cycleDelay)
                service.CycleRetryDelayMs = 30_000;
            else
                service.StartupRetryDelayMs = 5_000;
            var vm = new MainViewModel(() => service);

            Task<bool> operation = vm.StartAutomaticGameAsync(Profile(), LoginCharacter.Mage, CancellationToken.None);
            await waiting.Task.WaitAsync(TestTimeout);
            Assert.True(vm.IsGameRecoveryActive);
            vm.StopAllActions("manual stop");

            Assert.False(await operation.WaitAsync(TestTimeout));
            Assert.False(vm.IsGameRecoveryActive);
            Assert.Equal(cycleDelay ? 4 : 2, rig.Launches);
            Assert.Equal(0, rig.ProfileStarts);
        }

        [Fact]
        public async Task StopAllDuringAttachPreventsRecoveryAndWorkflowExecution()
        {
            var rig = new Rig();
            rig.AddProcess(123);
            var attaching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Attach = async (_, token) =>
            {
                attaching.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return GameAttachmentOutcome.Attached;
            };
            var vm = new MainViewModel(rig.CreateService);

            Task<bool> operation = vm.StartAutomaticGameAsync(Profile(), LoginCharacter.Mage, CancellationToken.None);
            await attaching.Task.WaitAsync(TestTimeout);
            vm.StopAllActions("manual stop");

            Assert.False(await operation.WaitAsync(TestTimeout));
            Assert.Equal(0, rig.Launches);
            Assert.Equal(0, rig.ProfileStarts);
            Assert.DoesNotContain("kill:123", rig.Events);
        }

        [Fact]
        public async Task ShutdownCancelsRecoveryAndPreventsNewAutomaticOperations()
        {
            var rig = new Rig();
            rig.Launch = _ => new GameClientStartupResult(GameClientStartupStatus.Failed, 0, "launcher unavailable");
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.OnLog = line =>
            {
                if (line.Contains("before retrying startup"))
                    waiting.TrySetResult();
            };
            var service = rig.CreateService();
            service.StartupRetryDelayMs = 5_000;
            var vm = new MainViewModel(() => service);

            Task<bool> operation = vm.StartAutomaticGameAsync(Profile(), LoginCharacter.Mage, CancellationToken.None);
            await waiting.Task.WaitAsync(TestTimeout);
            vm.CancelAutomaticGameOperationForShutdown();

            Assert.False(await operation.WaitAsync(TestTimeout));
            Assert.False(await vm.StartAutomaticGameAsync(Profile(), LoginCharacter.Mage, CancellationToken.None));
            Assert.Equal(2, rig.Launches);
            Assert.Equal(0, rig.ProfileStarts);
        }

        [Fact]
        public async Task StartupAndRepeatedWatchdogsCannotLaunchConcurrentRecoveryOperations()
        {
            var rig = new Rig();
            rig.Launch = launch => launch == 1
                ? new GameClientStartupResult(GameClientStartupStatus.Failed, 0, "launcher unavailable")
                : rig.StartedClient(launch);
            var attaching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Attach = async (_, token) =>
            {
                attaching.TrySetResult();
                await resume.Task.WaitAsync(token);
                return GameAttachmentOutcome.Attached;
            };
            int serviceCreations = 0;
            var vm = new MainViewModel(() =>
            {
                Interlocked.Increment(ref serviceCreations);
                return rig.CreateService();
            });
            using var cts = new CancellationTokenSource(TestTimeout);

            Task<bool> operation = vm.StartAutomaticGameAsync(Profile("Selected"), LoginCharacter.Mage, cts.Token);
            await attaching.Task.WaitAsync(TestTimeout);
            Assert.True(vm.IsGameRecoveryActive);
            Assert.False(await vm.StartAutomaticGameAsync(Profile(), LoginCharacter.Knight, cts.Token));
            MainViewModelTestHarness.InvokePrivate(vm, "HandleGameConnectionFailure", "watchdog 1", false);
            MainViewModelTestHarness.InvokePrivate(vm, "HandleGameConnectionFailure", "watchdog 2", false);
            resume.TrySetResult();

            Assert.True(await operation.WaitAsync(TestTimeout));
            Assert.False(vm.IsGameRecoveryActive);
            Assert.Equal(1, serviceCreations);
            Assert.Equal(2, rig.Launches);
            Assert.Equal(1, rig.ProfileStarts);
            Assert.Equal("Selected", rig.StartedProfile?.Name);
        }

        [Fact]
        public void InvalidDiagnosticAttachDoesNotStartAutomaticRecovery()
        {
            var vm = new MainViewModel(
                () => throw new InvalidOperationException("Recovery should not be constructed by diagnostic attach."));
            vm.PidText = "0"; // An explicit invalid PID bypasses discovery of a live test-machine client.

            vm.AttachCommand.Execute(null);

            Assert.False(vm.IsAttached);
            Assert.False(vm.IsGameRecoveryActive);
        }

        [Fact]
        public async Task MissingProfileIsTerminalWithoutLaunching()
        {
            var rig = new Rig();

            GameCrashRecoveryOutcome outcome = await rig.CreateService().RecoverAsync(
                0, null, null, LoginCharacter.Knight, CancellationToken.None);

            Assert.Equal(GameCrashRecoveryOutcome.ConfigurationError, outcome);
            Assert.Equal(0, rig.Launches);
        }
    }
}
