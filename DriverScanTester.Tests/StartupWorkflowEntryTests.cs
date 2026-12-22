using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests
{
    /// <summary>
    /// Focused regression tests for the coordinator side of the map-based startup detection:
    /// startup location validation (including the confirmed stale-COT-coordinate failure),
    /// the flow/route initialization, the one-shot route-entry exception, and the guarantee
    /// that the detection runs only for an explicit <see cref="BotWorkflowCoordinator.StartAsync"/>.
    /// </summary>
    public sealed class StartupWorkflowEntryTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        private static readonly MethodInfo ResolveStartupLocationMethod = typeof(BotWorkflowCoordinator)
            .GetMethod("ResolveStartupLocationAsync", PrivateInstance)
            ?? throw new InvalidOperationException("ResolveStartupLocationAsync not found.");

        private static readonly MethodInfo ApplyStartupSelectionMethod = typeof(BotWorkflowCoordinator)
            .GetMethod("ApplyStartupSelectionAsync", PrivateInstance)
            ?? throw new InvalidOperationException("ApplyStartupSelectionAsync not found.");

        private static readonly MethodInfo ExecuteFlowStepMethod = typeof(BotWorkflowCoordinator)
            .GetMethod("ExecuteFlowStepAsync", PrivateInstance)
            ?? throw new InvalidOperationException("ExecuteFlowStepAsync not found.");

        private static readonly MethodInfo ExecuteExpLoopStepMethod = typeof(BotWorkflowCoordinator)
            .GetMethod("ExecuteExpLoopStepAsync", PrivateInstance)
            ?? throw new InvalidOperationException("ExecuteExpLoopStepAsync not found.");

        private static readonly MethodInfo EnsureRouteEntryValidatedMethod = typeof(BotWorkflowCoordinator)
            .GetMethod("EnsureRouteEntryValidatedAsync", PrivateInstance)
            ?? throw new InvalidOperationException("EnsureRouteEntryValidatedAsync not found.");

        private static readonly MethodInfo RedirectToRepotStepMethod = typeof(BotWorkflowCoordinator)
            .GetMethod("RedirectToRepotStep", PrivateInstance)
            ?? throw new InvalidOperationException("RedirectToRepotStep not found.");

        private static readonly MethodInfo TeleportToCityMethod = typeof(BotWorkflowCoordinator)
            .GetMethod("TeleportToCity", PrivateInstance)
            ?? throw new InvalidOperationException("TeleportToCity not found.");

        private static readonly MethodInfo WaitIfPausedMethod = typeof(BotWorkflowCoordinator)
            .GetMethod("WaitIfPausedAsync", PrivateInstance)
            ?? throw new InvalidOperationException("WaitIfPausedAsync not found.");

        private static readonly FieldInfo FlowIndexField = typeof(BotWorkflowCoordinator)
            .GetField("_flowIndex", PrivateInstance)
            ?? throw new InvalidOperationException("_flowIndex not found.");

        private static readonly FieldInfo RepotPathIndexField = typeof(BotWorkflowCoordinator)
            .GetField("_repotPathIndex", PrivateInstance)
            ?? throw new InvalidOperationException("_repotPathIndex not found.");

        private static readonly FieldInfo StepRouteIndexField = typeof(BotWorkflowCoordinator)
            .GetField("_stepRouteIndex", PrivateInstance)
            ?? throw new InvalidOperationException("_stepRouteIndex not found.");

        private static readonly FieldInfo StartupRouteEntryField = typeof(BotWorkflowCoordinator)
            .GetField("_startupRouteEntry", PrivateInstance)
            ?? throw new InvalidOperationException("_startupRouteEntry not found.");

        private static string SaveDirectory => Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "SavedPaths"));

        // ─────────────────────────── fixtures ───────────────────────────

        /// <summary>
        /// Shipped MainCOT shape: Etana repot (35) → Etana travel (35) → COT entry operation
        /// (no starting map) → COT ExpLoop (36) with the entrance start check enabled.
        /// </summary>
        private static BotProfile CotProfile(string expPathFile) => new()
        {
            Name = "StartupWorkflowCOT",
            EnableStartPositionCheck = true,
            StartPositionX = 214,
            StartPositionY = 213,
            ProtectionMapNumber = 35,
            StartPositionTolerance = 5,
            FlowSteps = new List<BotFlowStep>
            {
                new()
                {
                    Type = BotFlowStepType.Repot,
                    StartMapNumber = 35,
                    RepotPaths = new List<BotRouteStep>
                    {
                        new() { PathFile = "startup-unused-repot.json", StartMapNumber = 35 }
                    }
                },
                new()
                {
                    Type = BotFlowStepType.Path,
                    StartMapNumber = 35,
                    Routes = new List<BotRouteStep>
                    {
                        new() { PathFile = "startup-unused-travel.json", StartMapNumber = 35 }
                    }
                },
                new()
                {
                    Type = BotFlowStepType.Operation,
                    OperationName = "Enter_COT"
                },
                new()
                {
                    Type = BotFlowStepType.ExpLoop,
                    StartMapNumber = 36,
                    Routes = new List<BotRouteStep>
                    {
                        new()
                        {
                            PathFile = expPathFile,
                            StartMapNumber = 36,
                            StartCheckEnabled = true,
                            StartPositionX = 128,
                            StartPositionY = 145,
                            ProtectionMapNumber = 36,
                            StartPositionTolerance = 5
                        }
                    }
                }
            }
        };

        private static BotProfile EtanaProfile() => new()
        {
            Name = "StartupWorkflowEtana",
            EnableStartPositionCheck = true,
            StartPositionX = 214,
            StartPositionY = 213,
            ProtectionMapNumber = 35,
            StartPositionTolerance = 5,
            FlowSteps = new List<BotFlowStep>
            {
                new()
                {
                    Type = BotFlowStepType.Repot,
                    StartMapNumber = 35,
                    RepotPaths = new List<BotRouteStep>
                    {
                        new() { PathFile = "startup-unused-repot.json", StartMapNumber = 35 }
                    }
                },
                new()
                {
                    Type = BotFlowStepType.ExpLoop,
                    StartMapNumber = 36,
                    Routes = new List<BotRouteStep>
                    {
                        new()
                        {
                            PathFile = "startup-unused-exp.json",
                            StartMapNumber = 36,
                            StartCheckEnabled = true,
                            StartPositionX = 128,
                            StartPositionY = 145,
                            ProtectionMapNumber = 36
                        }
                    }
                }
            }
        };

        private static PositionSyncOptions FastOptions() => new()
        {
            MapConfirmationTimeoutMs = 600,
            MapStableReadCount = 2,
            PollMs = 5,
            SettleTimeoutMs = 200,
            WRefreshSettleTimeoutMs = 200,
            WRefreshPollMs = 5,
            MaxWRefreshAttempts = 2,
            WRefreshRetryDelayMs = 5,
            MaxTransitionRestarts = 3,
            NudgeKeyDownMs = 1
        };

        private sealed class Rig
        {
            public List<string> Log { get; init; } = new();
            public FakeMemory Memory { get; init; } = new();
            public BotWorkflowCoordinator Coordinator { get; set; } = null!;
            public PathRunnerService PathRunner { get; set; } = null!;
            public GameMemoryService MemoryService { get; set; } = null!;
            public int TownTeleports;
            public int Nudges;
        }

        /// <summary>
        /// Builds the real coordinator stack on top of the simulated player memory. The
        /// position synchronization uses the production service with fast test options and a
        /// deterministic "mini-W" that moves the simulated player.
        /// </summary>
        private static Rig CreateRig(
            BotProfile profile,
            FakeMemory memory,
            Action<FakeMemory, Rig>? onNudge = null,
            bool recoverRuntimeFailures = false,
            Func<short>? getAttachedHpThreshold = null)
        {
            var rig = new Rig { Memory = memory };
            // The workflow logs from several tasks; keep the shared log list consistent so
            // assertions can read it while a route is still running.
            Action<string> log = line =>
            {
                lock (rig.Log)
                    rig.Log.Add(line);
            };
            GameMemoryService memoryService = memory.CreateMemory(log);
            var pathLoader = new SavedPathLoader(log);
            var pathRunner = new PathRunnerService(
                memoryService,
                log,
                enableWaypointSpecialRecoveries: false,
                steeringMode: MovementSteeringMode.DirectCamera);
            var positionSync = new PositionSyncService(
                memoryService,
                log,
                () => { },
                _ =>
                {
                    rig.Nudges++;
                    onNudge?.Invoke(memory, rig);
                    return Task.CompletedTask;
                },
                FastOptions());
            var itemSeller = new ItemSellerService(memoryService, log);
            var operationContext = new OperationContext(
                memoryService,
                pathRunner,
                itemSeller,
                profile,
                log,
                () => { },
                positionSync);
            var operationRunner = new OperationRunnerService(operationContext, log);
            var coordinator = new BotWorkflowCoordinator(
                memoryService,
                new RepotSystem(memoryService, log),
                new RepotDetectorService(log),
                pathLoader,
                pathRunner,
                operationRunner,
                profile,
                log,
                () => { },
                positionSync,
                getAttachedHpThreshold)
            {
                RecoverRuntimeFailures = recoverRuntimeFailures,
                TownTeleportOverride = _ =>
                {
                    rig.TownTeleports++;
                    return Task.FromResult(true);
                }
            };

            rig.Coordinator = coordinator;
            rig.PathRunner = pathRunner;
            rig.MemoryService = memoryService;
            return rig;
        }

        // ─────────────────────── startup location validation ───────────────────────

        [Fact]
        public async Task StalePostPortalCoordinatesAreRefreshedBeforeTheStartupDecision()
        {
            // The confirmed COT failure: the map read already says 36 while X/Y still belong
            // to Etana. The startup resolution must not accept those coordinates.
            var memory = new FakeMemory { Map = 36, X = 335, Y = 146, InCity = false };
            var rig = CreateRig(CotProfile("startup-unused-exp.json"), memory, (m, _) =>
            {
                // The game publishes the real COT spawn once the player moves.
                m.X = 128;
                m.Y = 145;
            });

            PlayerStateSnapshot? resolved = await ResolveStartupLocationAsync(rig.Coordinator);

            Assert.NotNull(resolved);
            Assert.Equal(36, resolved!.Value.Map);
            Assert.Equal(128, resolved.Value.X);
            Assert.Equal(145, resolved.Value.Y);
            Assert.Equal(1, rig.Nudges);
            Assert.Equal(0, rig.TownTeleports);
        }

        [Fact]
        public async Task StartupRouteStartCameraIsWrittenBeforeTheRefreshW()
        {
            const int startCameraBits = BotConstants.CameraAngleBits.East_90Deg;
            const string routeFile = "startup-startcam-regression.json";
            string saveDir = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "SavedPaths"));
            Directory.CreateDirectory(saveDir);
            string routePath = Path.Combine(saveDir, routeFile);
            File.WriteAllText(routePath,
                "{\"Name\":\"StartupStartCam\",\"Points\":[{\"X\":100,\"Y\":100,\"StartCameraAngleBits\":" +
                startCameraBits + "}]}");

            try
            {
                var profile = new BotProfile
                {
                    Name = "StartupStartCam",
                    EnableStartPositionCheck = true,
                    StartPositionX = 214,
                    StartPositionY = 213,
                    ProtectionMapNumber = 35,
                    StartPositionTolerance = 5,
                    FlowSteps = new List<BotFlowStep>
                    {
                        new()
                        {
                            Type = BotFlowStepType.Repot,
                            StartMapNumber = 35,
                            RepotPaths = new List<BotRouteStep>
                            {
                                new() { PathFile = routeFile, StartMapNumber = 35 }
                            }
                        }
                    }
                };

                // The stale position is not at the profile baseline, so the startup requires
                // the bounded mini-W refresh to prove it live.
                var memory = new FakeMemory { Map = 35, X = 300, Y = 213 };
                int? cameraWhenRefreshWWasSent = null;
                var rig = CreateRig(profile, memory, (m, _) =>
                {
                    cameraWhenRefreshWWasSent = m.LastWrittenCameraAngleBits;
                    m.X = 214;
                    m.Y = 212;
                });

                PlayerStateSnapshot? resolved = await ResolveStartupLocationAsync(rig.Coordinator);

                Assert.NotNull(resolved);
                Assert.Equal(1, rig.Nudges);
                Assert.Equal(startCameraBits, cameraWhenRefreshWWasSent);
                Assert.Contains(rig.Log, line => line.Contains("[StartCam] Startup") &&
                                                 line.Contains("BEFORE the position-refresh W"));
            }
            finally
            {
                File.Delete(routePath);
            }
        }

        [Fact]
        public async Task TownTeleportAppliesTheRepotStartCameraBeforeTheMandatoryWRefresh()
        {
            // Reported incident: the mandatory post-teleport W refresh was pressed at the
            // exp route's 172° yaw, then the repot path set 89° only afterwards. The repot
            // start camera must be in memory before that refresh W.
            const int startCameraBits = BotConstants.CameraAngleBits.North_0Deg;
            const string routeFile = "town-teleport-startcam-regression.json";
            Directory.CreateDirectory(SaveDirectory);
            string routePath = Path.Combine(SaveDirectory, routeFile);
            File.WriteAllText(routePath,
                "{\"Name\":\"TownTeleportStartCam\",\"Points\":[{\"X\":222,\"Y\":213,\"StartCameraAngleBits\":" +
                startCameraBits + "}]}");

            try
            {
                var profile = new BotProfile
                {
                    Name = "TownTeleportStartCam",
                    EnableStartPositionCheck = true,
                    StartPositionX = 214,
                    StartPositionY = 213,
                    ProtectionMapNumber = 35,
                    StartPositionTolerance = 5,
                    FlowSteps = new List<BotFlowStep>
                    {
                        new()
                        {
                            Type = BotFlowStepType.Repot,
                            StartMapNumber = 35,
                            RepotPaths = new List<BotRouteStep>
                            {
                                new() { PathFile = routeFile, StartMapNumber = 35 }
                            }
                        }
                    }
                };

                var memory = new FakeMemory
                {
                    Map = 36,
                    X = 38,
                    Y = 43,
                    CameraAngleBits = BotConstants.CameraAngleBits.East_90Deg
                };
                int? cameraWhenRefreshWWasSent = null;
                var rig = CreateRig(profile, memory, (m, _) =>
                {
                    cameraWhenRefreshWWasSent = m.LastWrittenCameraAngleBits;
                    m.Map = 35;
                    m.X = 214;
                    m.Y = 211;
                });

                rig.Coordinator.TownTeleportOverride = _ =>
                {
                    memory.Map = 35;
                    memory.X = 38;
                    memory.Y = 213;
                    return Task.FromResult(true);
                };

                bool ready = await TeleportToCityAsync(rig.Coordinator);

                Assert.True(ready);
                Assert.Equal(1, rig.Nudges);
                Assert.Equal(startCameraBits, cameraWhenRefreshWWasSent);
                Assert.Contains(rig.Log, line =>
                    line.Contains("[StartCam] TeleportToCity") &&
                    line.Contains(routeFile) &&
                    line.Contains("BEFORE the position-refresh W"));
            }
            finally
            {
                File.Delete(routePath);
            }
        }

        [Fact]
        public async Task StaleCoordinatesThatNeverRefreshAbortStartupWithoutTeleport()
        {
            var memory = new FakeMemory { Map = 36, X = 335, Y = 146, InCity = false };
            // The mini-W never changes the published position: the coordinates stay suspect.
            var rig = CreateRig(CotProfile("startup-unused-exp.json"), memory);

            PlayerStateSnapshot? resolved = await ResolveStartupLocationAsync(rig.Coordinator);

            Assert.Null(resolved);
            Assert.Equal(0, rig.TownTeleports);
            Assert.Contains(rig.Log, line => line.Contains("[Startup] Position NOT validated"));
            Assert.Contains(rig.Log, line => line.Contains("no waypoint will be selected from this position"));
        }

        [Theory]
        [InlineData("no-pointer")]
        [InlineData("no-map")]
        [InlineData("zero-map")]
        [InlineData("no-position")]
        public async Task AnUntrustworthyLocationPreventsTheStartupDecision(string failure)
        {
            var memory = new FakeMemory { Map = 36, X = 128, Y = 145, InCity = false };
            switch (failure)
            {
                case "no-pointer": memory.FailPointer = true; break;
                case "no-map": memory.FailMap = true; break;
                case "zero-map": memory.Map = 0; break;
                case "no-position": memory.FailPosition = true; break;
            }

            var rig = CreateRig(CotProfile("startup-unused-exp.json"), memory, (m, _) => { m.X = 129; });

            PlayerStateSnapshot? resolved = await ResolveStartupLocationAsync(rig.Coordinator);

            Assert.Null(resolved);
            Assert.Equal(0, rig.TownTeleports);
            Assert.Contains(rig.Log, line => line.Contains("[Startup] Player location is not readable"));
        }

        // ─────────────────────── flow / route initialization ───────────────────────

        [Fact]
        public async Task StartingOnCotSelectsTheExpLoopAndDoesNotUseTheEtanaStartPosition()
        {
            var memory = new FakeMemory { Map = 36, X = 100, Y = 100, InCity = false };
            var rig = CreateRig(CotProfile("startup-unused-exp.json"), memory, (m, _) => { m.X = 101; });

            string outcome = await ApplyStartupSelectionAsync(rig.Coordinator);

            Assert.Equal("Selected", outcome);
            Assert.Equal(3, GetFlowIndex(rig.Coordinator));
            Assert.Equal(0, GetStepRouteIndex(rig.Coordinator, rig.Coordinator.ActiveProfile.FlowSteps[3]));
            Assert.NotNull(StartupRouteEntryField.GetValue(rig.Coordinator));
            Assert.Contains("start map 36", rig.Coordinator.StartupSelectionText);
            Assert.Contains(rig.Log, line => line.Contains("[Startup] Selected"));
            Assert.Contains(rig.Log, line => line.Contains("Earlier flow steps are not executed on this start"));
            Assert.Equal(0, rig.TownTeleports);
            Assert.Contains(rig.Log, line => line.Contains("[Startup] Position validated"));
        }

        [Fact]
        public async Task StartingOnEtanaSelectsTheRepotActionWithoutMoving()
        {
            var memory = new FakeMemory { Map = 35, X = 214, Y = 213, InCity = true };
            var rig = CreateRig(EtanaProfile(), memory);

            string outcome = await ApplyStartupSelectionAsync(rig.Coordinator);

            Assert.Equal("Selected", outcome);
            Assert.Equal(0, GetFlowIndex(rig.Coordinator));
            Assert.Equal(0, GetRepotPathIndex(rig.Coordinator));
            // The Repot step uses its own in-city validation instead of the one-shot route entry.
            Assert.Null(StartupRouteEntryField.GetValue(rig.Coordinator));
            Assert.Contains("start map 35", rig.Coordinator.StartupSelectionText);
            // The player already stands on the profile's declared start position.
            Assert.Equal(0, rig.Nudges);
            Assert.Equal(0, rig.TownTeleports);
        }

        [Fact]
        public async Task StartingOnAnUnsupportedMapSelectsRepotEvenWhenItIsNotTheFirstStep()
        {
            var memory = new FakeMemory { Map = 77, X = 10, Y = 10, InCity = false };
            var profile = CotProfile("startup-unused-exp.json");
            profile.FlowSteps.Insert(0, new BotFlowStep { Type = BotFlowStepType.Operation });
            var rig = CreateRig(profile, memory, (m, _) => { m.X = 11; });

            string outcome = await ApplyStartupSelectionAsync(rig.Coordinator);

            Assert.Equal("Selected", outcome);
            Assert.Equal(1, GetFlowIndex(rig.Coordinator));
            Assert.Null(StartupRouteEntryField.GetValue(rig.Coordinator));
            Assert.Contains("Repot recovery", rig.Coordinator.StartupSelectionText);
            Assert.Contains(rig.Log, line => line.Contains("Observed map 77") && line.Contains("town teleport"));
        }

        [Fact]
        public async Task AProfileWithoutStartingMapsFailsClearlyInsteadOfStartingAtStepOne()
        {
            var profile = new BotProfile
            {
                Name = "StartupWorkflowNoStartMaps",
                FlowSteps = new List<BotFlowStep>
                {
                    new() { Type = BotFlowStepType.Operation, OperationName = "Enter_COT" },
                    new() { Type = BotFlowStepType.ExpLoop, PathFile = "startup-unused-exp.json" }
                }
            };
            var memory = new FakeMemory { Map = 36, X = 100, Y = 100 };
            var rig = CreateRig(profile, memory);

            string outcome = await ApplyStartupSelectionAsync(rig.Coordinator);

            Assert.Equal("Failed", outcome);
            Assert.Equal(0, GetFlowIndex(rig.Coordinator));
            Assert.Null(StartupRouteEntryField.GetValue(rig.Coordinator));
            Assert.Equal(string.Empty, rig.Coordinator.StartupSelectionText);
            Assert.Contains(rig.Log, line => line.Contains("No flow step or route declares a starting map"));
            Assert.Contains(rig.Log, line => line.Contains("no configured Repot route"));
        }

        // ─────────────────────── route entry gates / resumption ───────────────────────

        [Theory]
        [InlineData(BotMode.MoveAndAttackAndLoot, false, false, true)]
        [InlineData(BotMode.MoveAndAttackAndLoot, false, true, true)]
        [InlineData(BotMode.OnlyMove, false, false, false)]
        [InlineData(BotMode.MoveAndAttackAndLoot, true, false, false)]
        public async Task TravelStartsPotionDumpOnACollectingWaypointAndFinishesAfterLootStops(
            BotMode mode, bool disableLoot, bool stopLootDuringDump, bool expectDump)
        {
            var profile = new BotProfile { MaxWeightRatio = 0.93f, MinHpPotions = 2, MinManaPotions = 2 };
            var memory = new FakeMemory
            {
                Map = 36, Weight = 1872, MaxWeight = 1960,
                HpPotions = 6, ManaPotions = 5, RedPotions = 3, WhitePotions = 3
            };
            var rig = CreateRig(profile, memory);
            var movement = new MovementSystem(rig.MemoryService, rig.Log.Add, 67, 205, initialMode: mode)
            {
                DisableAllLootOverride = disableLoot
            };
            var dump = new LootPriorityWeightDumpTests.RecordingWeightDumpService(
                rig.MemoryService, rig.Log.Add, () => DateTime.UtcNow, (_, _) => Task.CompletedTask, key =>
                {
                    switch (key)
                    {
                        case "Red": memory.RedPotions--; break;
                        case "White": memory.WhitePotions--; break;
                        case "Mana": memory.ManaPotions--; break;
                        case "Hp": memory.HpPotions--; break;
                    }
                    memory.Weight -= 15;
                    if (stopLootDuringDump)
                        movement.DisableAllLootOverride = true;
                }, () => memory.Weight >= memory.MaxWeight * profile.MaxWeightRatio ? memory.Weight : 0);
            typeof(BotWorkflowCoordinator).GetField("_weightDumpService", PrivateInstance)!.SetValue(rig.Coordinator, dump);
            using var stop = new CancellationTokenSource();
            var monitor = rig.Coordinator.MonitorWaypointWeightAsync(movement, stop.Token);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => monitor);

            Assert.Equal(expectDump ? new[] { "White", "Red", "White", "Red" }
                : Array.Empty<string>(), dump.Presses);
            Assert.Equal(expectDump ? 1812 : 1872, memory.Weight);
        }

        [Theory]
        [InlineData("mana")]
        [InlineData("death")]
        [InlineData("stop")]
        [InlineData("map")]
        public async Task DeferredWeightDumpKeepsExpRunningAndTheNextRepotCheckRetries(string ending)
        {
            string pathFile = CreateCsvPathFile(collectLoot: true);
            using var workflow = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var death = new CancellationTokenSource();
            try
            {
                var profile = CotProfile(pathFile);
                profile.LootPriority = true;
                profile.MinHpPotions = 2;
                profile.MinManaPotions = 2;
                var memory = new FakeMemory
                {
                    Map = 36, Weight = 200, MaxWeight = 200,
                    HpPotions = 5, ManaPotions = 5, RedPotions = 3, WhitePotions = 3
                };
                var rig = CreateRig(profile, memory, (m, _) => m.X++);
                Assert.Equal("Selected", await ApplyStartupSelectionAsync(rig.Coordinator));
                var coordinator = rig.Coordinator;
                DateTime now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var dump = new LootPriorityWeightDumpTests.RecordingWeightDumpService(
                    rig.MemoryService, rig.Log.Add, () => now, (_, _) => Task.CompletedTask, key =>
                    {
                        switch (key)
                        {
                            case "Red": memory.RedPotions--; break;
                            case "White": memory.WhitePotions--; break;
                            case "Mana": memory.ManaPotions--; break;
                            case "Hp": memory.HpPotions--; break;
                        }
                        memory.Weight = 100;
                    }, () => memory.Weight >= memory.MaxWeight * profile.MaxWeightRatio ? memory.Weight : 0);
                typeof(BotWorkflowCoordinator).GetField("_weightDumpService", PrivateInstance)!.SetValue(coordinator, dump);
                typeof(BotWorkflowCoordinator).GetField("_deathCts", PrivateInstance)!.SetValue(coordinator, death);
                typeof(BotWorkflowCoordinator).GetField("_isRunning", PrivateInstance)!.SetValue(coordinator, true);
                CancellationToken pathToken = default;
                var pathResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                coordinator.ExpPathOverride = token =>
                {
                    pathToken = token;
                    token.Register(() => pathResult.TrySetCanceled(token));
                    return pathResult.Task;
                };
                coordinator.ExpRepotUtcNow = () => now;

                int polls = 0;
                Assert.True(rig.MemoryService.TryReserveAutoBuffInput(out _));
                coordinator.ExpPollDelayOverride = token =>
                {
                    now = now.AddMilliseconds(BotConstants.Delays.ExpLoopRepotCheckIntervalMs);
                    switch (++polls)
                    {
                        case 1:
                            break;
                        case 2:
                            Assert.Contains(rig.Log, line => line.StartsWith("[WeightDump] Deferred"));
                            Assert.DoesNotContain(rig.Log, line => line.Contains("Repot condition detected"));
                            Assert.Empty(dump.Presses);
                            Assert.False(pathToken.IsCancellationRequested);
                            Assert.Equal(0, rig.TownTeleports);
                            rig.MemoryService.ReleaseAutoBuffInput();
                            break;
                        case 3:
                            Assert.Equal("White", Assert.Single(dump.Presses));
                            Assert.Contains(rig.Log, line => line.Contains("Weight limit relieved"));
                            Assert.False(pathToken.IsCancellationRequested);
                            Assert.Equal(0, rig.TownTeleports);
                            Assert.True(rig.MemoryService.TryReserveAutoBuffInput(out _));
                            if (ending == "mana")
                            {
                                memory.ManaPotions = 2;
                                memory.Weight = 200;
                            }
                            else if (ending == "death")
                                coordinator.NotifyPlayerDeathDetected();
                            else if (ending == "map")
                            {
                                memory.Map = 37;
                                memory.X++;
                                typeof(PathRunnerService).GetProperty(nameof(PathRunnerService.LastStopReason))!
                                    .SetValue(rig.PathRunner, PathRunStopReason.MapTransition);
                                pathResult.SetResult(false);
                            }
                            else
                                workflow.Cancel();
                            break;
                        default:
                            throw new InvalidOperationException("EXP failed to process the expected ending.");
                    }
                    token.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                };

                var task = (Task<bool>)ExecuteExpLoopStepMethod.Invoke(
                    coordinator, [profile.FlowSteps[3], workflow.Token])!;
                Assert.Equal(ending == "mana", await task);
                Assert.Equal(3, polls);
                Assert.True(pathToken.IsCancellationRequested);
                Assert.Equal(0, rig.TownTeleports);
                Assert.Single(rig.Log, line => line.StartsWith("[WeightDump] Deferred"));
                if (ending == "mana")
                    Assert.Contains(rig.Log, line => line.Contains("Low mana potions"));
                if (ending == "death")
                    Assert.Contains(rig.Log, line => line.Contains("Confirmed death") && line.Contains("EXP work stopped"));
                if (ending == "map")
                    Assert.Contains(rig.Log, line => line.Contains("Confirmed unexpected map change") &&
                        line.Contains("terminating the obsolete EXP route"));
            }
            finally
            {
                File.Delete(Path.Combine(SaveDirectory, pathFile));
            }
        }

        [Fact]
        public async Task CotStartupEntryBypassesTheEntranceCoordinatesAndReusesRouteResync()
        {
            string pathFile = CreateCsvPathFile();
            try
            {
                var memory = new FakeMemory { Map = 36, X = 100, Y = 100, InCity = false };
                var profile = CotProfile(pathFile);
                var rig = CreateRig(profile, memory, (m, _) =>
                {
                    // A normal mini-W step: the player moves one tile, never to the entrance.
                    m.X = (short)(m.X + 1);
                });

                string outcome = await ApplyStartupSelectionAsync(rig.Coordinator);
                Assert.Equal("Selected", outcome);

                BotFlowStep expStep = profile.FlowSteps[3];
                using var cts = new CancellationTokenSource();
                var task = (Task<bool>?)ExecuteExpLoopStepMethod.Invoke(
                    rig.Coordinator,
                    new object[] { expStep, cts.Token });
                Assert.NotNull(task);

                // Wait until the existing MovementSystem initial resync has selected a waypoint,
                // then stop the hunting loop again (it would otherwise loop forever).
                await WaitForLogAsync(rig.Log, "[RouteResync] bestSegment=", TimeSpan.FromSeconds(15));
                cts.Cancel();
                await task!;

                Assert.Contains(rig.Log, line => line.Contains("[Startup] ExpLoop route") && line.Contains("entry validated on map 36"));
                Assert.DoesNotContain(rig.Log, line => line.Contains("has the start check enabled"));
                Assert.Equal(0, rig.TownTeleports);
                Assert.Null(StartupRouteEntryField.GetValue(rig.Coordinator));
                Assert.Contains(rig.Log, line => line.Contains("[Startup] The one-shot startup route entry"));
                Assert.Contains(rig.Log, line => line.Contains("is consumed"));

                // The player started in the middle of the route: the existing nearest-segment
                // resync must pick a forward waypoint instead of restarting at index 0/1.
                string resyncLine;
                lock (rig.Log)
                    resyncLine = rig.Log.First(line => line.Contains("[RouteResync]") && line.Contains("nextIndex="));
                int nextIndex = ParseNextIndex(resyncLine);
                Assert.True(nextIndex > 1, $"Expected a middle-of-route resume, but got nextIndex={nextIndex}: {resyncLine}");

                // Normal route protection must be back for every later entry.
                var route = expStep.Routes[0];
                bool normalEntryValidated = await EnsureRouteEntryValidatedAsync(rig.Coordinator, route);
                Assert.False(normalEntryValidated);
                Assert.Contains(rig.Log, line => line.Contains("Route entry position NOT validated"));
            }
            finally
            {
                try { File.Delete(Path.Combine(SaveDirectory, pathFile)); } catch { }
            }
        }

        [Fact]
        public async Task RouteRotationContinuesFromTheInitiallySelectedAlternativeRoute()
        {
            var profile = new BotProfile
            {
                Name = "StartupWorkflowRouteRotation",
                EnableStartPositionCheck = true,
                StartPositionX = 214,
                StartPositionY = 213,
                ProtectionMapNumber = 35,
                StartPositionTolerance = 5,
                FlowSteps = new List<BotFlowStep>
                {
                    new()
                    {
                        Type = BotFlowStepType.Repot,
                        StartMapNumber = 35,
                        RepotPaths = new List<BotRouteStep>
                        {
                            new() { PathFile = "startup-unused-repot.json", StartMapNumber = 35 }
                        }
                    },
                    new()
                    {
                        Type = BotFlowStepType.ExpLoop,
                        StartMapNumber = 36,
                        Routes = new List<BotRouteStep>
                        {
                            // The first route belongs to another map, so the SECOND route is the
                            // first match and must become the rotation start.
                            new() { PathFile = "startup-unused-exp-a.json", StartMapNumber = 35 },
                            new() { PathFile = "startup-unused-exp-b.json", StartMapNumber = 36 },
                            new() { PathFile = "startup-unused-exp-c.json", StartMapNumber = 36 }
                        }
                    }
                }
            };

            var memory = new FakeMemory { Map = 36, X = 100, Y = 100, InCity = false };
            var rig = CreateRig(profile, memory, (m, _) => { m.X = (short)(m.X + 1); });

            Assert.Equal("Selected", await ApplyStartupSelectionAsync(rig.Coordinator));

            BotFlowStep expStep = profile.FlowSteps[1];
            Assert.Equal(1, GetFlowIndex(rig.Coordinator));
            Assert.Equal(1, GetStepRouteIndex(rig.Coordinator, expStep));
            Assert.NotNull(StartupRouteEntryField.GetValue(rig.Coordinator));

            // The existing rotation must continue from the selected route (2nd -> 3rd -> 1st).
            var pool = BotStartupActionSelector.GetRoutePool(expStep);
            Assert.NotNull(pool);
            InvokeAdvanceRoute(rig.Coordinator, expStep, pool!);
            Assert.Equal(2, GetStepRouteIndex(rig.Coordinator, expStep));
            InvokeAdvanceRoute(rig.Coordinator, expStep, pool!);
            Assert.Equal(0, GetStepRouteIndex(rig.Coordinator, expStep));
            Assert.Equal(1, CountStartupSelections(rig.Log));
        }

        // ─────────────────────── one-shot lifecycle ───────────────────────

        [Fact]
        public async Task RuntimeTransitionsPauseAndForeignStepsNeverRerunTheStartupDetection()
        {
            string pathFile = CreateCsvPathFile();
            try
            {
                var memory = new FakeMemory { Map = 36, X = 100, Y = 100, InCity = false };
                var profile = CotProfile(pathFile);
                var rig = CreateRig(profile, memory, (m, _) => { m.X = (short)(m.X + 1); });

                Assert.Equal("Selected", await ApplyStartupSelectionAsync(rig.Coordinator));
                int startupSelections = CountStartupSelections(rig.Log);
                Assert.Equal(1, startupSelections);

                // A runtime redirect (automatic repot / recovery) only moves the flow position.
                Assert.True((bool)(RedirectToRepotStepMethod.Invoke(rig.Coordinator, new object[] { "test redirect" }) ?? false));
                Assert.Equal(0, GetFlowIndex(rig.Coordinator));
                Assert.Equal(startupSelections, CountStartupSelections(rig.Log));

                // Pause/resume keeps the same action and route index and never re-detects.
                var pause = new BotPauseController();
                rig.Coordinator.PauseController = pause;
                pause.Pause();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var pausedTask = (Task?)WaitIfPausedMethod.Invoke(rig.Coordinator, new object[] { cts.Token });
                Assert.NotNull(pausedTask);
                await Task.Delay(100);
                Assert.Equal(0, GetFlowIndex(rig.Coordinator));
                pause.Resume();
                await pausedTask!;
                Assert.Equal(startupSelections, CountStartupSelections(rig.Log));

                // Executing a DIFFERENT step discards the one-shot startup entry instead of
                // letting it bypass protection for an unrelated action.
                BotFlowStep repotStep = profile.FlowSteps[0];
                Assert.NotNull(StartupRouteEntryField.GetValue(rig.Coordinator));
                var executeForeignTask = (Task<bool>?)ExecuteFlowStepMethod.Invoke(
                    rig.Coordinator,
                    new object[] { repotStep, CancellationToken.None });
                // The Repot step cannot run here (no camera session / not in city), but the
                // startup entry must already be gone and the detection must not have rerun.
                if (executeForeignTask != null)
                {
                    try { await executeForeignTask; } catch (Exception) { }
                }

                Assert.Null(StartupRouteEntryField.GetValue(rig.Coordinator));
                Assert.Contains(rig.Log, line => line.Contains("was discarded because the workflow position moved to a different step"));
                Assert.Equal(startupSelections, CountStartupSelections(rig.Log));
            }
            finally
            {
                try { File.Delete(Path.Combine(SaveDirectory, pathFile)); } catch { }
            }
        }

        [Fact]
        public async Task RepeatedStartDuringAnActiveRunKeepsTheExistingRuntime()
        {
            string pathFile = CreateCsvPathFile();
            try
            {
                var memory = new FakeMemory { Map = 36, X = 100, Y = 100, InCity = false };
                var profile = new BotProfile
                {
                    Name = "StartupWorkflowRepeatedStart",
                    EnableStartPositionCheck = true,
                    StartPositionX = 214,
                    StartPositionY = 213,
                    ProtectionMapNumber = 35,
                    StartPositionTolerance = 5,
                    FlowSteps = new List<BotFlowStep>
                    {
                        new()
                        {
                            Type = BotFlowStepType.ExpLoop,
                            StartMapNumber = 36,
                            Routes = new List<BotRouteStep>
                            {
                                new() { PathFile = pathFile, StartMapNumber = 36, ProtectionMapNumber = 36 }
                            }
                        }
                    }
                };
                var rig = CreateRig(profile, memory, (m, _) => { m.X = (short)(m.X + 1); });

                Task runTask = rig.Coordinator.StartAsync();
                await WaitForLogAsync(rig.Log, "[ExpLoop] Loading hunting path", TimeSpan.FromSeconds(15));
                Assert.True(rig.Coordinator.IsRunning);

                // A second explicit start while the runtime is active must not replace it.
                await rig.Coordinator.StartAsync();
                Assert.Contains(rig.Log, line => line.Contains("Already running"));
                Assert.Equal(1, CountStartupSelections(rig.Log));

                rig.Coordinator.Stop();
                await WaitForTaskAsync(runTask, TimeSpan.FromSeconds(15));
                Assert.False(rig.Coordinator.IsRunning);
                Assert.Equal(1, CountStartupSelections(rig.Log));
            }
            finally
            {
                try { File.Delete(Path.Combine(SaveDirectory, pathFile)); } catch { }
            }
        }

        [Theory]
        [InlineData(36, 335, 146)]
        [InlineData(37, -1, 117)]
        public async Task UnconfirmedPositionWithoutARepotStepReportsLocationFailure(short map, short x, short y)
        {
            // The stale post-portal coordinates never refresh, so the startup resolution must
            // fail and the workflow must never enter the loop, navigate or teleport.
            var memory = new FakeMemory { Map = map, X = x, Y = y, InCity = false };
            var profile = CotProfile("startup-unused-exp.json");
            profile.FlowSteps.RemoveAt(0);
            var rig = CreateRig(profile, memory,
                recoverRuntimeFailures: true, getAttachedHpThreshold: static () => 1297);

            var vm = MainViewModelTestHarness.CreateAttached();
            var client = new AresProcessIdentity(123, DateTime.UnixEpoch, AresProcessDetector.CurrentSessionId);
            MainViewModelTestHarness.SetField(vm, "_workflowCoordinator", rig.Coordinator);
            MainViewModelTestHarness.SetField(vm, "_attachedGameClient", client);
            Task workflow = rig.Coordinator.StartAsync();
            MainViewModelTestHarness.SetField(vm, "_workflowTask", workflow);
            var observer = (Task)MainViewModelTestHarness.InvokePrivate(
                vm, "ObserveWorkflowFailureAsync", rig.Coordinator, workflow, client)!;
            await WaitForTaskAsync(observer, TimeSpan.FromSeconds(20));

            Assert.Contains(rig.Log, line => line.Contains("Auto-drink enabled: HP < 1297"));
            Assert.False(rig.Coordinator.IsRunning);
            Assert.Equal(BotPhase.Failed, rig.Coordinator.CurrentPhase);
            Assert.Equal(BotWorkflowCoordinator.StartupEntryOutcome.LocationUnconfirmed,
                rig.Coordinator.StartupEntryFailure);
            Assert.Equal(0, MainViewModelTestHarness.GetField<int>(vm, "_gameFailureStopHandled"));
            Assert.Equal(string.Empty, rig.Coordinator.StartupSelectionText);
            Assert.Null(StartupRouteEntryField.GetValue(rig.Coordinator));
            Assert.Equal(0, rig.TownTeleports);
            Assert.Contains(rig.Log, line => line.Contains("[Startup] The bot will not start"));
            Assert.DoesNotContain(rig.Log, line => line.Contains("[Startup] Selected"));
            Assert.DoesNotContain(rig.Log, line => line.Contains("[PathRunner] Started path"));
            Assert.DoesNotContain(rig.Log, line => line.Contains("[ExpLoop] Loading hunting path"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WorkflowExitsTheFailedLoop(bool recoverRuntimeFailures)
        {
            var rig = CreateRig(EtanaProfile(), new FakeMemory(), recoverRuntimeFailures: recoverRuntimeFailures);
            MainViewModelTestHarness.SetField(rig.Coordinator, "_currentPhase", BotPhase.Failed);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var run = (Task)MainViewModelTestHarness.InvokePrivate(
                rig.Coordinator, "RunWorkflowLoop", timeout.Token)!;

            await run.WaitAsync(timeout.Token);

            Assert.Equal(BotPhase.Failed, rig.Coordinator.CurrentPhase);
            Assert.DoesNotContain(rig.Log, line => line.Contains("Manual restart required"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExpLoopStopsWhenMovementEndsOrPollingFaults(bool pollingFaults)
        {
            string pathFile = CreateCsvPathFile();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                var profile = CotProfile(pathFile);
                var rig = CreateRig(profile, new FakeMemory { Map = 36 }, (memory, _) => memory.X++);
                Assert.Equal("Selected", await ApplyStartupSelectionAsync(rig.Coordinator));

                Task<bool>? path = null;
                rig.Coordinator.ExpPathOverride = token => path = pollingFaults
                    ? WaitForPathCancellationAsync(token)
                    : Task.FromResult(false);
                rig.Coordinator.ExpPollDelayOverride = _ =>
                    throw new InvalidOperationException("EXP poll failed.");

                var step = (Task<bool>)ExecuteExpLoopStepMethod.Invoke(
                    rig.Coordinator, [profile.FlowSteps[3], timeout.Token])!;
                if (pollingFaults)
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(async () => await step.WaitAsync(timeout.Token));
                    Assert.True(path?.IsCanceled);
                }
                else
                {
                    Assert.False(await step.WaitAsync(timeout.Token));
                    Assert.Equal(BotPhase.Repot, rig.Coordinator.CurrentPhase);
                    Assert.Contains(rig.Log, line => line.Contains("Hunting ended unexpectedly"));
                }
            }
            finally
            {
                File.Delete(Path.Combine(SaveDirectory, pathFile));
            }

            static async Task<bool> WaitForPathCancellationAsync(CancellationToken token)
            {
                await Task.Delay(Timeout.Infinite, token);
                return false;
            }
        }

        [Fact]
        public async Task ProfileRecoveryEscalatesWhenStartProtectionCannotReturnToTown()
        {
            var rig = CreateRig(EtanaProfile(), new FakeMemory { Map = 36 },
                (memory, _) => memory.X++, recoverRuntimeFailures: true);
            rig.Coordinator.StartProtectionRecoveryRetryDelayMs = 1;
            rig.Coordinator.TownTeleportOverride = _ =>
            {
                rig.TownTeleports++;
                return Task.FromResult(false);
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var start = DestinationValidationContext.ForStartPosition(36, 128, 145, "test route");
            var livePosition = new PositionSyncResult(
                PositionSyncResultKind.DestinationMismatch, rig.MemoryService.GetPlayerStateSnapshot(), 0, "live");

            var recovery = (Task)MainViewModelTestHarness.InvokePrivate(
                rig.Coordinator, "RecoverRouteStartAsync", "wrong route start", start, livePosition, timeout.Token)!;
            await recovery.WaitAsync(timeout.Token);

            Assert.Equal(BotPhase.Failed, rig.Coordinator.CurrentPhase);
            Assert.Equal(BotConstants.Delays.StartProtectionRecoveryMaxAttempts,
                rig.Log.Count(line => line.Contains("Starting recovery attempt")));
            Assert.True(rig.TownTeleports > 0);
        }

        [Fact]
        public async Task AutomaticRepotAfterExpRotatesNormallyAndDoesNotRerunStartupDetection()
        {
            string repotPathFile = CreateArrivalPathFile();
            try
            {
                var memory = new FakeMemory { Map = 36, X = 100, Y = 100, InCity = false };
                var profile = CotProfile("startup-unused-exp.json");
                // Two repot routes: the first is selected/consumed here, the next repot must
                // use the existing rotation.
                profile.DryRunRepot = true;
                profile.FlowSteps[0].RepotPaths = new List<BotRouteStep>
                {
                    new() { PathFile = repotPathFile, StartMapNumber = 35 },
                    new() { PathFile = repotPathFile, StartMapNumber = 35 }
                };
                var rig = CreateRig(profile, memory, (m, _) => { m.X = (short)(m.X + 1); });

                Assert.Equal("Selected", await ApplyStartupSelectionAsync(rig.Coordinator));
                int startupSelections = CountStartupSelections(rig.Log);

                // The EXP loop asked for a repot: the existing normal transition applies.
                Assert.True((bool)(RedirectToRepotStepMethod.Invoke(
                    rig.Coordinator,
                    new object[] { "ExpLoop repot condition" }) ?? false));
                Assert.Equal(0, GetFlowIndex(rig.Coordinator));

                // The repot path ends where the player already stands, so the existing route
                // runner completes it immediately (DryRunRepot skips the shop sequence).
                memory.Map = 35;
                memory.InCity = true;
                memory.AutoWalk = true;
                memory.WalkTargetX = 100;
                memory.WalkTargetY = 101;
                var repotTask = (Task<bool>?)ExecuteFlowStepMethod.Invoke(
                    rig.Coordinator,
                    new object[] { profile.FlowSteps[0], CancellationToken.None });
                Assert.NotNull(repotTask);
                bool advanced = await repotTask!;

                if (!advanced)
                {
                    string tail;
                    lock (rig.Log)
                        tail = string.Join(Environment.NewLine, rig.Log.TakeLast(45));
                    Assert.Fail("The repot step must complete through the normal route runner." + Environment.NewLine + tail);
                }
                Assert.Equal(1, GetRepotPathIndex(rig.Coordinator));
                Assert.Equal(startupSelections, CountStartupSelections(rig.Log));
                Assert.Contains(rig.Log, line => line.Contains("[Repot] Repot completed") || line.Contains("DryRunRepot=true"));
            }
            finally
            {
                try { File.Delete(Path.Combine(SaveDirectory, repotPathFile)); } catch { }
            }
        }

        [Fact]
        public async Task PositionBasedRepotRotatesAlternativesEvenWhenTownStartsAlternate()
        {
            string[] paths = [CreateArrivalPathFile(465, 513), CreateArrivalPathFile(465, 513), CreateArrivalPathFile(589, 558)];
            try
            {
                var profile = CotProfile("startup-unused-exp.json");
                profile.DryRunRepot = true;
                var step = profile.FlowSteps[0];
                step.StartMapNumber = 35;
                step.SelectRepotRouteByStartPosition = true;
                step.RepotPaths =
                [
                    new() { PathFile = paths[0], StartPositionX = 465, StartPositionY = 513 },
                    new() { PathFile = paths[1], StartPositionX = 465, StartPositionY = 513 },
                    new() { PathFile = paths[2], StartPositionX = 589, StartPositionY = 558 }
                ];
                var memory = new FakeMemory { Map = 35, X = 589, Y = 558, InCity = true };
                var rig = CreateRig(profile, memory);

                Assert.Equal("Selected", await ApplyStartupSelectionAsync(rig.Coordinator));
                Assert.Contains("route 3", rig.Coordinator.StartupSelectionText);

                foreach (int expectedIndex in new[] { 2, 0, 2, 1, 2, 0 })
                {
                    var expectedRoute = step.RepotPaths[expectedIndex];
                    memory.X = (short)expectedRoute.StartPositionX;
                    memory.Y = (short)expectedRoute.StartPositionY;
                    var task = (Task<bool>)ExecuteFlowStepMethod.Invoke(rig.Coordinator, [step, CancellationToken.None])!;
                    Assert.True(await task);
                    Assert.Contains(expectedRoute.PathFile, rig.Log.Last(line => line.Contains("Walking to repot point")));
                }

                Assert.Equal(0, rig.TownTeleports);
            }
            finally
            {
                foreach (string path in paths)
                    File.Delete(Path.Combine(SaveDirectory, path));
            }
        }

        [Fact]
        public async Task PositionBasedRepotUsesTheRefreshedTownStartAfterTeleport()
        {
            string arrivalPath = CreateArrivalPathFile(589, 558);
            try
            {
                var profile = CotProfile("startup-unused-exp.json");
                profile.DryRunRepot = true;
                profile.ProtectionMapNumber = 35;
                profile.EnableStartPositionCheck = true;
                profile.StartPositionX = 465;
                profile.StartPositionY = 513;
                var step = profile.FlowSteps[0];
                step.SelectRepotRouteByStartPosition = true;
                step.RepotPaths =
                [
                    new() { PathFile = "wrong-start.json", StartMapNumber = 35, StartPositionX = 465, StartPositionY = 513 },
                    new() { PathFile = arrivalPath, StartMapNumber = 35, StartPositionX = 589, StartPositionY = 558 }
                ];
                var memory = new FakeMemory { Map = 36 };
                var rig = CreateRig(profile, memory, (m, _) => { m.X = 589; m.Y = 558; });
                rig.Coordinator.TownTeleportOverride = _ =>
                {
                    memory.InCity = true;
                    memory.Map = 35;
                    memory.X = 465;
                    memory.Y = 513;
                    return Task.FromResult(true);
                };

                var task = (Task<bool>)ExecuteFlowStepMethod.Invoke(rig.Coordinator, [step, CancellationToken.None])!;
                Assert.True(await task);
                Assert.Equal(1, rig.Nudges);
                Assert.Contains(arrivalPath, rig.Log.Last(line => line.Contains("Walking to repot point")));
            }
            finally
            {
                File.Delete(Path.Combine(SaveDirectory, arrivalPath));
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task LostPositionTeleportsAndRunsRepotFromTheArrivalRoute(bool atStartup)
        {
            string arrivalPath = CreateArrivalPathFile(592, 558);
            try
            {
                var profile = CotProfile("startup-unused-exp.json");
                profile.DryRunRepot = true;
                var step = profile.FlowSteps[0];
                step.StartMapNumber = 17;
                step.SelectRepotRouteByStartPosition = true;
                step.RepotPaths =
                [
                    new() { PathFile = "other-location.json", StartPositionX = 464, StartPositionY = 511 },
                    new() { PathFile = arrivalPath, StartPositionX = 592, StartPositionY = 558 }
                ];
                var memory = new FakeMemory { Map = 17, X = 534, Y = 534, InCity = true };
                var rig = CreateRig(profile, memory, (m, _) => m.X++);
                rig.Coordinator.TownTeleportOverride = _ =>
                {
                    rig.TownTeleports++;
                    memory.X = 592;
                    memory.Y = 558;
                    return Task.FromResult(true);
                };

                Task<bool> RunRepot() => (Task<bool>)ExecuteFlowStepMethod.Invoke(rig.Coordinator, [step, CancellationToken.None])!;
                if (atStartup)
                    Assert.Equal("Selected", await ApplyStartupSelectionAsync(rig.Coordinator));
                else
                    Assert.False(await RunRepot());

                Assert.DoesNotContain(rig.Log, line => line.Contains("Walking to repot point"));
                Assert.True(await RunRepot());
                Assert.Equal(1, rig.TownTeleports);
                Assert.False(rig.Coordinator.RepotStartUnconfirmed);
                Assert.Contains(arrivalPath, Assert.Single(rig.Log.Where(line => line.Contains("Walking to repot point"))));
                Assert.Contains(rig.Log, line => line.Contains("DryRunRepot=true"));
            }
            finally
            {
                File.Delete(Path.Combine(SaveDirectory, arrivalPath));
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RepeatedFailureWaitsInTownBeforeReplayingARoute(bool stopDuringWait)
        {
            string[] paths = [CreateArrivalPathFile(), CreateArrivalPathFile()];
            try
            {
                var repot = new BotFlowStep
                {
                    Type = BotFlowStepType.Repot, StartMapNumber = 35, SelectRepotRouteByStartPosition = true,
                    RepotPaths = paths.Select(path => new BotRouteStep
                    {
                        PathFile = path, StartPositionX = 100, StartPositionY = 100
                    }).ToList()
                };
                var profile = new BotProfile
                {
                    DryRunRepot = true,
                    FlowSteps = [repot, new() { Type = BotFlowStepType.ExpLoop, PathFile = paths[0], StartMapNumber = 35 }]
                };
                var memory = new FakeMemory { InCity = true };
                var rig = CreateRig(profile, memory);
                rig.Coordinator.InCityStuckResetDelayMs = stopDuringWait ? 600_000 : 100;
                rig.Coordinator.TownTeleportOverride = _ =>
                {
                    rig.TownTeleports++;
                    memory.InCity = true;
                    return Task.FromResult(true);
                };
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                int expAttempts = 0;
                rig.Coordinator.ExpPathOverride = _ =>
                {
                    memory.InCity = false;
                    if (++expAttempts == 3)
                        stop.Cancel();
                    return Task.FromResult(false);
                };

                Task workflow = (Task)MainViewModelTestHarness.InvokePrivate(rig.Coordinator, "RunWorkflowLoop", stop.Token)!;
                try
                {
                    await WaitForLogAsync(rig.Log, "Repeated step failure.", TimeSpan.FromSeconds(12));
                    if (stopDuringWait)
                        stop.Cancel();
                }
                catch
                {
                    stop.Cancel();
                    throw;
                }
                finally
                {
                    try { await workflow; }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }

                Assert.Equal(2, rig.TownTeleports);
                Assert.Equal(stopDuringWait ? 2 : 3, expAttempts);
                string[] walks = rig.Log.Where(line => line.Contains("Walking to repot point")).ToArray();
                Assert.Equal(expAttempts, walks.Length);
                Assert.Contains(paths[0], walks[0]);
                Assert.Contains(paths[1], walks[1]);
                if (!stopDuringWait)
                    Assert.Contains(paths[0], walks[2]);
                Assert.Single(rig.Log.Where(line => line.Contains("Repeated step failure.")));
            }
            finally
            {
                foreach (string path in paths)
                    File.Delete(Path.Combine(SaveDirectory, path));
            }
        }

        [Theory]
        [InlineData(46)]
        [InlineData(-1)]
        public async Task PositionBasedRepotRefreshesStaleTownXBeforeStartupSelection(short staleX)
        {
            var profile = CotProfile("startup-unused-exp.json");
            var step = profile.FlowSteps[0];
            step.StartMapNumber = 17;
            step.SelectRepotRouteByStartPosition = true;
            step.RepotPaths =
            [
                new() { PathFile = "hershal-1.json", StartPositionX = 464, StartPositionY = 511 },
                new() { PathFile = "hershal-2.json", StartPositionX = 592, StartPositionY = 558 }
            ];
            var memory = new FakeMemory { Map = 17, X = staleX, Y = 511, InCity = true };
            var rig = CreateRig(profile, memory, (m, _) => m.X = 464);

            Assert.Equal("Selected", await ApplyStartupSelectionAsync(rig.Coordinator));
            Assert.Contains("route 1", rig.Coordinator.StartupSelectionText);
            Assert.Equal(1, rig.Nudges);
            Assert.False(rig.Coordinator.RepotStartUnconfirmed);
            Assert.Equal(0, rig.TownTeleports);
        }

        [Theory]
        [InlineData(536, true)]
        [InlineData(539, false)]
        public async Task StartupAtRepotShopRequiresBeingWithinWalkingDistance(short x, bool shouldResume)
        {
            string path = CreateArrivalPathFile(536, 533);
            try
            {
                var profile = CotProfile("startup-unused-exp.json");
                profile.DryRunRepot = true;
                var step = profile.FlowSteps[0];
                step.StartMapNumber = 17;
                step.SelectRepotRouteByStartPosition = true;
                step.RepotPaths = [new() { PathFile = path, StartPositionX = 464, StartPositionY = 511 }];
                var memory = new FakeMemory { Map = 17, X = x, Y = 537, InCity = true };
                var rig = CreateRig(profile, memory);

                Assert.Equal("Selected", await ApplyStartupSelectionAsync(rig.Coordinator));
                if (!shouldResume)
                {
                    Assert.Contains("Repot recovery", rig.Coordinator.StartupSelectionText);
                    Assert.DoesNotContain(rig.Log, line => line.Contains("Resuming Repot at the shop"));
                    return;
                }

                var task = (Task<bool>)ExecuteFlowStepMethod.Invoke(rig.Coordinator, [step, CancellationToken.None])!;
                Assert.True(await task);
                Assert.Equal(0, rig.TownTeleports);
                Assert.Contains(rig.Log, line => line.Contains("skipping repot path"));
                Assert.DoesNotContain(rig.Log, line => line.Contains("Walking to repot point"));
            }
            finally
            {
                File.Delete(Path.Combine(SaveDirectory, path));
            }
        }

        [Fact]
        public async Task StopThenExplicitStartRunsTheStartupDetectionAgainWithTheNewPosition()
        {
            string pathFile = CreateCsvPathFile();
            string repotPathFile = CreateArrivalPathFile();
            try
            {
                var memory = new FakeMemory { Map = 36, X = 100, Y = 100, InCity = false };
                var profile = CotProfile(pathFile);
                profile.DryRunRepot = true;
                profile.FlowSteps[0].RepotPaths = new List<BotRouteStep>
                {
                    new() { PathFile = repotPathFile, StartMapNumber = 35 }
                };
                var rig = CreateRig(profile, memory, (m, _) => { m.X = (short)(m.X + 1); });

                Task firstRun = rig.Coordinator.StartAsync();
                await WaitForLogCountAsync(rig.Log, "[Startup] Selected", 1, TimeSpan.FromSeconds(20));
                rig.Coordinator.Stop();
                await WaitForTaskAsync(firstRun, TimeSpan.FromSeconds(20));
                Assert.False(rig.Coordinator.IsRunning);
                Assert.Contains("start map 36", rig.Coordinator.StartupSelectionText);

                // The player moved to Etana while the bot was stopped; a new explicit start
                // must run the detection again against the newly observed position.
                memory.Map = 35;
                memory.X = 214;
                memory.Y = 213;
                memory.InCity = true;

                Task secondRun = rig.Coordinator.StartAsync();
                await WaitForLogCountAsync(rig.Log, "[Startup] Selected", 2, TimeSpan.FromSeconds(20));
                rig.Coordinator.Stop();
                await WaitForTaskAsync(secondRun, TimeSpan.FromSeconds(20));

                Assert.Equal(2, CountStartupSelections(rig.Log));
                Assert.Contains("start map 35", rig.Coordinator.StartupSelectionText);
                Assert.Equal(0, GetFlowIndex(rig.Coordinator));
            }
            finally
            {
                try { File.Delete(Path.Combine(SaveDirectory, pathFile)); } catch { }
                try { File.Delete(Path.Combine(SaveDirectory, repotPathFile)); } catch { }
            }
        }

        [Fact]
        public async Task StopDuringStartupAbortsWithoutNavigationOrTeleport()
        {
            var memory = new FakeMemory { Map = 36, X = 335, Y = 146, InCity = false };
            var rig = CreateRig(CotProfile("startup-unused-exp.json"), memory);

            // The user stops the bot while the startup location is being validated.
            Task run = rig.Coordinator.StartAsync();
            rig.Coordinator.Stop();

            await WaitForTaskAsync(run, TimeSpan.FromSeconds(15));

            Assert.False(rig.Coordinator.IsRunning);
            Assert.Equal(string.Empty, rig.Coordinator.StartupSelectionText);
            Assert.Null(StartupRouteEntryField.GetValue(rig.Coordinator));
            Assert.Equal(0, rig.TownTeleports);
            Assert.DoesNotContain(rig.Log, line => line.Contains("[ExpLoop] Loading hunting path"));
            Assert.DoesNotContain(rig.Log, line => line.Contains("[PathRunner] Started path"));
        }

        // ─────────────────────── helpers ───────────────────────

        private static async Task<PlayerStateSnapshot?> ResolveStartupLocationAsync(BotWorkflowCoordinator coordinator)
        {
            object? raw = ResolveStartupLocationMethod.Invoke(coordinator, new object[] { CancellationToken.None });
            Assert.NotNull(raw);
            var task = (Task)raw!;
            await task;
            object? result = task.GetType().GetProperty("Result")?.GetValue(task);
            return (PlayerStateSnapshot?)result;
        }

        private static async Task<string> ApplyStartupSelectionAsync(BotWorkflowCoordinator coordinator)
        {
            object? raw = ApplyStartupSelectionMethod.Invoke(coordinator, new object[] { CancellationToken.None });
            Assert.NotNull(raw);
            var task = (Task)raw!;
            await task;
            object? result = task.GetType().GetProperty("Result")?.GetValue(task);
            return result?.ToString() ?? "null";
        }

        private static async Task<bool> EnsureRouteEntryValidatedAsync(
            BotWorkflowCoordinator coordinator,
            BotRouteStep route)
        {
            var task = (Task<bool>?)EnsureRouteEntryValidatedMethod.Invoke(
                coordinator,
                new object[] { route, "ExpLoop", CancellationToken.None });
            Assert.NotNull(task);
            return await task!;
        }

        private static async Task<bool> TeleportToCityAsync(BotWorkflowCoordinator coordinator)
        {
            var task = (Task<bool>?)TeleportToCityMethod.Invoke(
                coordinator,
                new object[] { CancellationToken.None });
            Assert.NotNull(task);
            return await task!;
        }

        private static void InvokeAdvanceRoute(
            BotWorkflowCoordinator coordinator,
            BotFlowStep step,
            List<BotRouteStep> pool)
        {
            MethodInfo method = typeof(BotWorkflowCoordinator).GetMethod("AdvanceRoute", PrivateInstance)
                ?? throw new InvalidOperationException("AdvanceRoute not found.");
            method.Invoke(coordinator, new object[] { step, pool });
        }

        private static int GetFlowIndex(BotWorkflowCoordinator coordinator)
            => (int)(FlowIndexField.GetValue(coordinator) ?? -1);

        private static int GetRepotPathIndex(BotWorkflowCoordinator coordinator)
            => (int)(RepotPathIndexField.GetValue(coordinator) ?? -1);

        private static int GetStepRouteIndex(BotWorkflowCoordinator coordinator, BotFlowStep step)
        {
            var map = (Dictionary<BotFlowStep, int>?)StepRouteIndexField.GetValue(coordinator);
            return map != null && map.TryGetValue(step, out int index) ? index : 0;
        }

        private static int CountStartupSelections(List<string> log)
        {
            lock (log)
                return log.Count(line => line.Contains("[Startup] Selected"));
        }

        private static int ParseNextIndex(string resyncLine)
        {
            int marker = resyncLine.IndexOf("nextIndex=", StringComparison.Ordinal);
            Assert.True(marker >= 0, $"No nextIndex in: {resyncLine}");
            string tail = resyncLine.Substring(marker + "nextIndex=".Length);
            int end = 0;
            while (end < tail.Length && char.IsDigit(tail[end]))
                end++;
            Assert.True(end > 0, $"No digits after nextIndex= in: {resyncLine}");
            return int.Parse(tail.Substring(0, end));
        }

        private static async Task WaitForLogAsync(List<string> log, string fragment, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                lock (log)
                {
                    if (log.Any(line => line.Contains(fragment)))
                        return;
                }
                await Task.Delay(25);
            }

            string snapshot;
            lock (log)
                snapshot = string.Join(Environment.NewLine, log.TakeLast(40));
            throw new Xunit.Sdk.XunitException(
                $"Timed out waiting for log '{fragment}'. Last lines:{Environment.NewLine}{snapshot}");
        }

        private static async Task WaitForTaskAsync(Task task, TimeSpan timeout)
        {
            Task completed = await Task.WhenAny(task, Task.Delay(timeout));
            Assert.Same(task, completed);
            await task;
        }

        /// <summary>
        /// Creates a 2-point path that already ends on the simulated player position (100,100),
        /// so the existing route runner completes it without any simulated walking.
        /// </summary>
        private static string CreateArrivalPathFile(int x = 100, int y = 100)
        {
            Directory.CreateDirectory(SaveDirectory);
            string fileName = $"StartupEntryArrival_{Guid.NewGuid():N}.json";
            File.WriteAllText(
                Path.Combine(SaveDirectory, fileName),
                "{\"Name\":\"startup-entry-arrival\",\"Points\":[" +
                $"{{\"X\":{x},\"Y\":{y},\"Precision\":2,\"Mode\":0,\"ZoneRestriction\":1}}," +
                $"{{\"X\":{x},\"Y\":{y + 1},\"Precision\":2,\"Mode\":0,\"ZoneRestriction\":1}}]}}");
            return fileName;
        }

        private static async Task WaitForLogCountAsync(
            List<string> log,
            string fragment,
            int expectedCount,
            TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                int count;
                lock (log)
                    count = log.Count(line => line.Contains(fragment));
                if (count >= expectedCount)
                    return;
                await Task.Delay(25);
            }

            string snapshot;
            lock (log)
                snapshot = string.Join(Environment.NewLine, log.TakeLast(40));
            throw new Xunit.Sdk.XunitException(
                $"Timed out waiting for {expectedCount}x '{fragment}'. Last lines:{Environment.NewLine}{snapshot}");
        }

        /// <summary>
        /// Creates a 6-point hunting path in the test SavedPaths so the initial route resync
        /// can pick a waypoint in the MIDDLE of the route for a player at (100,100).
        /// </summary>
        private static string CreateCsvPathFile(bool collectLoot = false)
        {
            Directory.CreateDirectory(SaveDirectory);
            string fileName = $"StartupEntryRoute_{Guid.NewGuid():N}.json";
            string route = "{\"Name\":\"startup-entry-route\",\"LoopRoute\":true,\"Points\":[" +
                "{\"X\":40,\"Y\":40,\"Precision\":2,\"Mode\":0}," +
                "{\"X\":60,\"Y\":60,\"Precision\":2,\"Mode\":0}," +
                "{\"X\":80,\"Y\":80,\"Precision\":2,\"Mode\":0}," +
                "{\"X\":100,\"Y\":100,\"Precision\":2,\"Mode\":0}," +
                "{\"X\":120,\"Y\":120,\"Precision\":2,\"Mode\":0}," +
                "{\"X\":140,\"Y\":140,\"Precision\":2,\"Mode\":0}]}";
            if (collectLoot)
                route = route.Replace("\"Mode\":0", "\"Mode\":2");
            File.WriteAllText(Path.Combine(SaveDirectory, fileName), route);
            return fileName;
        }

        /// <summary>Minimal player-memory simulation (player pointer + map + X/Y + city flag).</summary>
        private sealed class FakeMemory
        {
            public const ulong ModuleBase = 0x100000;
            public const ulong PlayerBase = 0x200000;
            public const ulong CameraBase = 0x300000;

            public int Map = 35;
            public short X = 100;
            public short Y = 100;
            public bool InCity;
            public short VerticalLock = BotConstants.Camera.StationaryVerticalLock;
            public int CameraAngleBits = BotConstants.CameraAngleBits.North_0Deg;
            public int? LastWrittenCameraAngleBits;
            public bool FailPointer;
            public bool FailMap;
            public bool FailPosition;
            public short HpPotions;
            public short ManaPotions;
            public short RedPotions;
            public short WhitePotions;
            public short Weight;
            public short MaxWeight;

            /// <summary>
            /// When enabled, every position read advances the simulated player one tile towards
            /// (WalkTargetX, WalkTargetY) — a deterministic stand-in for the game's own movement,
            /// so non-loop routes can reach their final waypoint in tests.
            /// </summary>
            public bool AutoWalk;
            public short WalkTargetX = 100;
            public short WalkTargetY = 101;

            private short ReadX()
            {
                AdvanceWalk();
                return X;
            }

            private short ReadY()
            {
                AdvanceWalk();
                return Y;
            }

            private void AdvanceWalk()
            {
                if (!AutoWalk)
                    return;
                if (X != WalkTargetX)
                    X = (short)(X + Math.Sign(WalkTargetX - X));
                if (Y != WalkTargetY)
                    Y = (short)(Y + Math.Sign(WalkTargetY - Y));
            }

            public GameMemoryService CreateMemory(Action<string> log)
                => new(0, Read, Write, ModuleBase, 8, log);

            private bool Read(uint pid, ulong address, byte[] buffer, out uint bytesRead)
            {
                bytesRead = 0;

                if (address == ModuleBase + BotConstants.MemoryOffsets.PlayerPtr)
                {
                    if (FailPointer)
                        return false;
                    return Copy(buffer, BitConverter.GetBytes(PlayerBase), out bytesRead);
                }

                if (address == ModuleBase + BotConstants.MemoryOffsets.CameraPtr)
                    return Copy(buffer, BitConverter.GetBytes(CameraBase), out bytesRead);

                if (address == CameraBase + BotConstants.MemoryOffsets.CameraVerticalLockOffset)
                    return Copy(buffer, BitConverter.GetBytes(VerticalLock), out bytesRead);

                if (address == CameraBase + BotConstants.MemoryOffsets.CameraAngle)
                    return Copy(buffer, BitConverter.GetBytes(CameraAngleBits), out bytesRead);

                if (address >= PlayerBase && address < PlayerBase + 0x2000)
                {
                    ulong offset = address - PlayerBase;
                    return offset switch
                    {
                        BotConstants.MemoryOffsets.CurrentMap when !FailMap =>
                            Copy(buffer, BitConverter.GetBytes(Map), out bytesRead),
                        BotConstants.MemoryOffsets.X when !FailPosition =>
                            Copy(buffer, BitConverter.GetBytes(ReadX()), out bytesRead),
                        BotConstants.MemoryOffsets.Y when !FailPosition =>
                            Copy(buffer, BitConverter.GetBytes(ReadY()), out bytesRead),
                        BotConstants.MemoryOffsets.IsInCity =>
                            Copy(buffer, BitConverter.GetBytes(InCity ? 1 : 0), out bytesRead),
                        BotConstants.MemoryOffsets.InventorySlotHPCount =>
                            Copy(buffer, BitConverter.GetBytes(HpPotions), out bytesRead),
                        BotConstants.MemoryOffsets.ManaPotionsCount =>
                            Copy(buffer, BitConverter.GetBytes(ManaPotions), out bytesRead),
                        BotConstants.MemoryOffsets.RedPotionsCount =>
                            Copy(buffer, BitConverter.GetBytes(RedPotions), out bytesRead),
                        BotConstants.MemoryOffsets.WhitePotionsCount =>
                            Copy(buffer, BitConverter.GetBytes(WhitePotions), out bytesRead),
                        BotConstants.MemoryOffsets.CurrentWeight =>
                            Copy(buffer, BitConverter.GetBytes(Weight), out bytesRead),
                        BotConstants.MemoryOffsets.MaxWeight =>
                            Copy(buffer, BitConverter.GetBytes(MaxWeight), out bytesRead),
                        _ => false
                    };
                }

                return false;
            }

            private bool Write(uint pid, ulong address, byte[] buffer, out uint bytesWritten)
            {
                bytesWritten = 0;
                if (address == CameraBase + BotConstants.MemoryOffsets.CameraVerticalLockOffset && buffer.Length >= 2)
                {
                    VerticalLock = BitConverter.ToInt16(buffer, 0);
                    bytesWritten = 2;
                    return true;
                }

                if (address == CameraBase + BotConstants.MemoryOffsets.CameraAngle && buffer.Length == 4)
                {
                    CameraAngleBits = BitConverter.ToInt32(buffer, 0);
                    LastWrittenCameraAngleBits = CameraAngleBits;
                    bytesWritten = 4;
                    return true;
                }
                return false;
            }

            private static bool Copy(byte[] destination, byte[] value, out uint bytesRead)
            {
                bytesRead = 0;
                if (value.Length < destination.Length)
                    return false;

                Buffer.BlockCopy(value, 0, destination, 0, destination.Length);
                bytesRead = (uint)destination.Length;
                return true;
            }
        }
    }
}
