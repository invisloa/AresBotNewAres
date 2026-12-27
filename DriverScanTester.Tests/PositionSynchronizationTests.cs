using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests
{
    /// <summary>
    /// Regression coverage for the confirmed COT failure: map 36 was visible while
    /// X/Y still belonged to the previous location, StartProtection treated the stale
    /// coordinates as a wrong route start and teleported to town ~337 ms after entry.
    /// These tests exercise the real position synchronization state machine.
    /// </summary>
    [Collection("Movement timing")]
    public sealed class PositionSynchronizationTests
    {
        private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

        private static readonly MethodInfo StartPositionMatchesMethod = typeof(BotWorkflowCoordinator)
            .GetMethod("StartPositionMatches", PrivateStatic)
            ?? throw new InvalidOperationException("StartPositionMatches not found.");

        private static readonly MethodInfo RunRouteStartProtectionMethod = typeof(BotWorkflowCoordinator)
            .GetMethod("RunRouteStartProtectionAsync", PrivateInstance)
            ?? throw new InvalidOperationException("RunRouteStartProtectionAsync not found.");

        private static readonly MethodInfo EnsureRouteEntryValidatedMethod = typeof(BotWorkflowCoordinator)
            .GetMethod("EnsureRouteEntryValidatedAsync", PrivateInstance)
            ?? throw new InvalidOperationException("EnsureRouteEntryValidatedAsync not found.");

        private static readonly MethodInfo ExecuteRepotStepMethod = typeof(BotWorkflowCoordinator)
            .GetMethod("ExecuteRepotStepAsync", PrivateInstance)
            ?? throw new InvalidOperationException("ExecuteRepotStepAsync not found.");

        private static readonly FieldInfo TeleportRetryCountField = typeof(BotWorkflowCoordinator)
            .GetField("_teleportRetryCount", PrivateInstance)
            ?? throw new InvalidOperationException("_teleportRetryCount not found.");

        private static readonly MethodInfo TeleportToCityMethod = typeof(BotWorkflowCoordinator)
            .GetMethod("TeleportToCity", PrivateInstance)
            ?? throw new InvalidOperationException("TeleportToCity not found.");

        private static PositionSyncOptions FastOptions() => new()
        {
            MapConfirmationTimeoutMs = 500,
            MapStableReadCount = 2,
            PollMs = 10,
            SettleTimeoutMs = 150,
            WRefreshSettleTimeoutMs = 150,
            WRefreshPollMs = 10,
            MaxWRefreshAttempts = 2,
            WRefreshRetryDelayMs = 10,
            MaxTransitionRestarts = 3,
            NudgeKeyDownMs = 1
        };

        private static async Task<bool> RunStartProtectionAsync(
            BotWorkflowCoordinator coordinator, CancellationToken token = default, BotRouteStep? route = null)
        {
            var task = (Task<bool>?)RunRouteStartProtectionMethod.Invoke(
                coordinator, new object[] { route ?? CotRoute(), "Path step", token });
            Assert.NotNull(task);
            return await task!;
        }

        private static async Task<bool> RunExpRouteEntryGateAsync(
            BotWorkflowCoordinator coordinator,
            BotRouteStep route)
        {
            var task = (Task<bool>?)EnsureRouteEntryValidatedMethod.Invoke(
                coordinator,
                new object[] { route, "ExpLoop", CancellationToken.None });
            Assert.NotNull(task);
            return await task!;
        }

        private static BotRouteStep CotRoute() => new()
        {
            PathFile = "COT LEVEL 2.json",
            StartCheckEnabled = true,
            StartPositionX = 128,
            StartPositionY = 145,
            ProtectionMapNumber = 36,
            StartPositionTolerance = 5
        };

        /// <summary>
        /// THE confirmed runtime failure, end to end:
        /// Map 35 (335,144) -> portal -> Map 36 (335,146) stale -> bounded mini-W ->
        /// Map 36 (128,145). The first post-portal observation must not be READY, the W
        /// refresh must run, StartProtection must PASS with tolerance 5 and the town
        /// teleport must never be called.
        /// </summary>
        [Fact]
        public async Task CotPortalStalePositionIsRefreshedByMiniWBeforeStartProtectionPasses()
        {
            var memory = new SyncMemory { Map = 35, X = 335, Y = 144, InCity = false };
            int nudges = 0;
            int townTeleports = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                // The game publishes the real COT spawn only once the player moves.
                memory.X = 128;
                memory.Y = 145;
                return Task.CompletedTask;
            }, out List<string> log);

            var coordinator = CreateCoordinator(memory, service, log, _ =>
            {
                townTeleports++;
                return Task.FromResult(true);
            });

            // GoInsideCOT: transition marked at the portal, then the map changes while
            // X/Y lag behind by a couple of tiles (the exact reported failure).
            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;
            memory.X = 335;
            memory.Y = 146;

            bool passed = await RunStartProtectionAsync(coordinator);

            Assert.True(passed, "StartProtection must PASS once the mini-W revealed the real COT start.");
            Assert.Equal(1, nudges);
            Assert.Equal(0, townTeleports);
            Assert.Equal(PositionSyncState.PositionReady, service.State);
            Assert.False(service.HasPendingTransition);
            Assert.NotNull(service.LastValidatedState);
            Assert.Equal(36, service.LastValidatedState!.Value.Map);
            Assert.Equal(128, service.LastValidatedState!.Value.X);
            Assert.Equal(145, service.LastValidatedState!.Value.Y);

            // Diagnostics: the stale candidate was rejected, the W refresh ran and the
            // destination was confirmed — and the town teleport was explicitly blocked.
            Assert.Contains(log, line => line.Contains("PositionBefore=(335,146)"));
            Assert.Contains(log, line => line.Contains("W refresh requested"));
            Assert.Contains(log, line => line.Contains("DestinationMatch=True"));
            Assert.Contains(log, line => line.Contains("[StartProtection] PASS"));
            Assert.DoesNotContain(log, line => line.Contains("[StartProtection] Genuine mismatch confirmed"));
            Assert.DoesNotContain(log, line => line.Contains("[Teleport] Pressing key"));
        }

        [Fact]
        public async Task WalkingAwayFromSpawnDuringMiniWNeverConfirmsMismatchOrTeleports()
        {
            // The initial post-transition read is inside the previous location's
            // neighbourhood, so it is suspicious. Even if later refreshes publish a live
            // position far away (e.g. the player kept running), destructive recovery must
            // stay unreachable — the result has to be a safe UNCONFIRMED.
            var memory = new SyncMemory { Map = 35, X = 335, Y = 144, InCity = false };
            int townTeleports = 0;
            int nudges = 0;
            var options = FastOptions();
            var service = CreateService(memory, options, _ =>
            {
                nudges++;
                memory.X = (short)(120 - nudges * 10);
                memory.Y = 200;
                return Task.CompletedTask;
            }, out List<string> log);

            var coordinator = CreateCoordinator(memory, service, log, _ =>
            {
                townTeleports++;
                return Task.FromResult(true);
            });

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;
            memory.X = 335;
            memory.Y = 146;

            bool passed = await RunStartProtectionAsync(coordinator);

            Assert.False(passed);
            Assert.Equal(0, townTeleports);
            Assert.Equal(2, nudges);
            Assert.Contains(log, line => line.Contains("InitialSuspicious=True"));
            Assert.Contains(log, line => line.Contains("Genuine-mismatch recovery NOT allowed"));
            Assert.Contains(log, line => line.Contains("Town teleport BLOCKED"));
        }

        [Fact]
        public async Task TwoTileShiftAfterPortalIsNotAcceptedAsDestinationFreshness()
        {
            var memory = new SyncMemory { Map = 35, X = 335, Y = 144 };
            int nudges = 0;
            // The W press never registers: the stale coordinates stay put.
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                return Task.CompletedTask;
            }, out List<string> log);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;
            memory.X = 335;
            memory.Y = 146;

            PositionSyncResult result = await service.SynchronizeAsync(36, CancellationToken.None);

            Assert.False(result.IsReady);
            Assert.Equal(PositionSyncResultKind.Unconfirmed, result.Kind);
            Assert.True(nudges >= 1);
            Assert.Equal(335, result.State.X);
            Assert.Equal(146, result.State.Y);
            Assert.True(service.HasPendingTransition);
            Assert.DoesNotContain(log, line => line.Contains("freshness established without a W refresh"));
        }

        [Fact]
        public async Task MiniWFailureBlocksStartProtectionWithZeroTownTeleports()
        {
            var memory = new SyncMemory { Map = 35, X = 335, Y = 144, InCity = false };
            var options = FastOptions();
            options.SettleTimeoutMs = 20;
            options.WRefreshSettleTimeoutMs = 20;
            options.MaxWRefreshAttempts = 2;

            int nudges = 0;
            int townTeleports = 0;
            var service = CreateService(memory, options, _ =>
            {
                nudges++;
                return Task.CompletedTask;
            }, out List<string> log);

            var coordinator = CreateCoordinator(memory, service, log, _ =>
            {
                townTeleports++;
                return Task.FromResult(true);
            });

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;
            memory.X = 335;
            memory.Y = 146;

            bool passed = await RunStartProtectionAsync(coordinator);

            Assert.False(passed);
            Assert.Equal(2, nudges);
            Assert.Equal(0, townTeleports);
            Assert.Contains(log, line => line.Contains("Town teleport BLOCKED"));
            Assert.Contains(log, line => line.Contains("Destination validation UNCONFIRMED"));
            Assert.DoesNotContain(log, line => line.Contains("[StartProtection] Genuine mismatch confirmed"));
        }

        [Fact]
        public async Task CorrectDestinationPositionPublishedNaturallyNeedsNoMiniW()
        {
            var memory = new SyncMemory { Map = 35, X = 335, Y = 144, InCity = false };
            int nudges = 0;
            int townTeleports = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                return Task.CompletedTask;
            }, out List<string> log);

            var coordinator = CreateCoordinator(memory, service, log, _ =>
            {
                townTeleports++;
                return Task.FromResult(true);
            });

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;
            memory.X = 335;
            memory.Y = 146;

            // The game settles the destination position on its own within the settle window.
            memory.FreshX = 128;
            memory.FreshY = 145;
            memory.FreshAt = DateTime.UtcNow.AddMilliseconds(40);

            bool passed = await RunStartProtectionAsync(coordinator);

            Assert.True(passed);
            Assert.Equal(0, nudges);
            Assert.Equal(0, townTeleports);
            Assert.Contains(log, line => line.Contains("Destination position published by the game without a W refresh"));
            Assert.Contains(log, line => line.Contains("[StartProtection] PASS"));
        }

        [Fact]
        public async Task CancellationDuringMiniWReleasesKeyAndPerformsNoRecovery()
        {
            var memory = new SyncMemory { Map = 35, X = 335, Y = 144, InCity = false };
            using var cts = new CancellationTokenSource();
            int nudges = 0;
            int townTeleports = 0;
            var events = new List<(byte vk, byte scan, uint flags)>();

            var options = FastOptions();
            options.NudgeKeyDownMs = 1;
            var service = new PositionSyncService(
                memory.CreateMemory(_ => { }),
                _ => { },
                () => { },
                token =>
                {
                    nudges++;
                    cts.Cancel();
                    throw new OperationCanceledException(token);
                },
                options,
                (vk, scan, flags) => events.Add((vk, scan, flags)));

            var coordinator = CreateCoordinator(memory, service, new List<string>(), _ =>
            {
                townTeleports++;
                return Task.FromResult(true);
            });

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;
            memory.X = 335;
            memory.Y = 146;

            bool passed = await RunStartProtectionAsync(coordinator, cts.Token);

            Assert.False(passed);
            Assert.Equal(1, nudges);
            Assert.Equal(0, townTeleports);
            Assert.Empty(events); // the injected W helper owns the press; no extra key events
            Assert.Equal(PositionSyncState.PositionSynchronizationFailed, service.State);
            Assert.True(service.HasPendingTransition);
        }

        [Fact]
        public async Task UnexpectedMapChangeDuringMiniWDoesNotAuthorizeOldExpRoute()
        {
            var memory = new SyncMemory { Map = 35, X = 335, Y = 144, InCity = false };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                // The game lands on a different map entirely while refreshing.
                memory.Map = 37;
                memory.X = 200;
                memory.Y = 200;
                return Task.CompletedTask;
            }, out List<string> log);

            var coordinator = CreateCoordinator(memory, service, log);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;
            memory.X = 335;
            memory.Y = 146;

            bool passed = await RunStartProtectionAsync(coordinator);

            Assert.False(passed);
            Assert.True(nudges >= 1);
            Assert.True(service.TransitionId >= 2);
            Assert.True(service.LastValidatedState is null || service.LastValidatedState.Value.Map != 36);
            Assert.Contains(log, line => line.Contains("Map changed again"));

            // The EXP route entry gate must also refuse the old COT destination.
            var gate = (Task<bool>?)EnsureRouteEntryValidatedMethod.Invoke(
                coordinator,
                new object[] { CotRoute(), "ExpLoop", CancellationToken.None });
            Assert.NotNull(gate);
            Assert.False(await gate!);
        }

        [Fact]
        public async Task HershalExpStartRefreshesTheOldXEvenAfterThePortalReportsReady()
        {
            var memory = new SyncMemory { Map = 17, X = 865, Y = 747, InCity = false };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                memory.X = 32;
                return Task.CompletedTask;
            }, out List<string> log);
            var coordinator = CreateCoordinator(memory, service, log);
            var route = new BotRouteStep
            {
                PathFile = "3 EXP Castle Hershal 1.json",
                StartCheckEnabled = true,
                StartPositionX = 34,
                StartPositionY = 136,
                ProtectionMapNumber = 67,
                StartPositionTolerance = 5
            };

            service.MarkTransitionImminent("Hershal castle portal");
            memory.Map = 67;
            memory.Y = 136;
            var portal = await service.SynchronizeAsync(67, CancellationToken.None);
            Assert.True(portal.IsReady);
            Assert.Equal(865, portal.State.X);
            Assert.Equal(0, nudges);

            Assert.True(await RunStartProtectionAsync(coordinator, route: route));
            Assert.True(await RunExpRouteEntryGateAsync(coordinator, route));
            Assert.Equal(1, nudges);
            Assert.Equal(32, service.LastValidatedState!.Value.X);
            Assert.Contains(log, line => line.Contains("PositionBefore=(865,136)"));
        }

        [Fact]
        public async Task CorrectDestinationCoordinatesAreValidatedBeforeExpRouteEntry()
        {
            var memory = new SyncMemory { Map = 36, X = 128, Y = 145, InCity = false };
            var service = CreateService(memory, FastOptions(), _ => Task.CompletedTask, out List<string> log);
            var coordinator = CreateCoordinator(memory, service, log);

            Assert.True(await RunExpRouteEntryGateAsync(coordinator, CotRoute()));
        }

        [Fact]
        public async Task SuspiciousDestinationBlocksExpRouteEntryGate()
        {
            var memory = new SyncMemory { Map = 35, X = 335, Y = 144, InCity = false };
            var options = FastOptions();
            options.SettleTimeoutMs = 20;
            options.WRefreshSettleTimeoutMs = 20;
            options.MaxWRefreshAttempts = 1;
            var service = CreateService(memory, options, _ => Task.CompletedTask, out List<string> log);
            var coordinator = CreateCoordinator(memory, service, log);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;
            memory.X = 335;
            memory.Y = 146;

            Assert.False(await RunExpRouteEntryGateAsync(coordinator, CotRoute()));
            Assert.Contains(log, line => line.Contains("Route entry position NOT validated"));
        }

        [Fact]
        public async Task OperationStepContextFreeSyncCannotCompleteOnStalePortalCoordinates()
        {
            // Mirrors the exact runtime ordering: the GoInsideCOT operation completes and
            // the operation step synchronizes WITHOUT a destination context, while the
            // game still reports map 36 with the previous map's coordinates.
            var memory = new SyncMemory { Map = 35, X = 335, Y = 144 };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                memory.X = 128;
                memory.Y = 145;
                return Task.CompletedTask;
            }, out List<string> log);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;
            memory.X = 335;
            memory.Y = 146;

            PositionSyncResult operationSync = await service.SynchronizeAsync(36, CancellationToken.None);

            Assert.True(operationSync.IsReady);
            Assert.Equal(1, nudges);
            Assert.Equal(36, operationSync.State.Map);
            Assert.Equal(128, operationSync.State.X);
            Assert.Equal(145, operationSync.State.Y);
            Assert.Contains(log, line => line.Contains("PositionBefore=(335,146)"));
            Assert.Contains(log, line => line.Contains("Destination=none"));
        }

        [Fact]
        public async Task LiveDistantPositionWithDestinationContextIsReportedAsConfirmedMismatch()
        {
            var memory = new SyncMemory { Map = 35, X = 335, Y = 144 };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                memory.X = (short)(memory.X + 1);
                return Task.CompletedTask;
            }, out List<string> log);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;
            memory.X = 300;
            memory.Y = 300;

            var destination = DestinationValidationContext.ForStartPosition(36, 128, 145, "COT LEVEL 2 start");
            PositionSyncResult result = await service.SynchronizeAsync(36, destination, CancellationToken.None);

            Assert.False(result.IsReady);
            Assert.True(result.IsValidated);
            Assert.Equal(PositionSyncResultKind.DestinationMismatch, result.Kind);
            Assert.Equal(DestinationValidationStatus.ConfirmedMismatch, result.DestinationStatus);
            Assert.True(nudges >= 2);

            // The reported position is the REAL one — the expected coordinates are never fabricated.
            Assert.Equal(300 + nudges, result.State.X);
            Assert.Equal(300, result.State.Y);
            Assert.Contains(log, line => line.Contains("Destination mismatch confirmed (live position, not stale)"));
        }

        [Fact]
        public async Task DelayedCoordinateRefreshAfterMapChangeDoesNotPrematurelyFail()
        {
            var memory = new SyncMemory { Map = 35, X = 336, Y = 146 };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                return Task.CompletedTask;
            }, out _);

            service.MarkTransitionImminent("GoInsideCOT");

            memory.Map = 36;
            memory.FreshX = 128;
            memory.FreshY = 145;
            memory.FreshAt = DateTime.UtcNow.AddMilliseconds(60);

            PositionSyncResult result = await service.SynchronizeAsync(36, CancellationToken.None);

            Assert.True(result.IsReady);
            Assert.Equal(36, result.State.Map);
            Assert.Equal(128, result.State.X);
            Assert.Equal(145, result.State.Y);
            Assert.Equal(0, nudges);
            Assert.Equal(PositionSyncState.PositionReady, service.State);
            Assert.False(service.HasPendingTransition);
        }

        [Fact]
        public async Task MiniWRefreshUsesNewCoordinatesInsteadOfStaleOnes()
        {
            var memory = new SyncMemory { Map = 35, X = 336, Y = 146 };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                memory.X = 128;
                memory.Y = 145;
                return Task.CompletedTask;
            }, out _);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36; // X/Y intentionally remain stale

            PositionSyncResult result = await service.SynchronizeAsync(36, CancellationToken.None);

            Assert.True(result.IsReady);
            Assert.Equal(128, result.State.X);
            Assert.Equal(145, result.State.Y);
            Assert.Equal(36, result.State.Map);
            Assert.Equal(1, nudges);
            Assert.NotEqual((short)336, result.State.X);
        }

        [Fact]
        public async Task WRefreshThatDoesNotMovePlayerNeverFabricatesReady()
        {
            var memory = new SyncMemory { Map = 35, X = 336, Y = 146 };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                return Task.CompletedTask;
            }, out List<string> log);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;

            PositionSyncResult result = await service.SynchronizeAsync(36, CancellationToken.None);

            Assert.False(result.IsReady);
            Assert.Equal(PositionSyncResultKind.Unconfirmed, result.Kind);
            Assert.Equal(336, result.State.X);
            Assert.Equal(146, result.State.Y);
            Assert.Equal(2, nudges);
            Assert.Equal(PositionSyncState.PositionSynchronizationFailed, service.State);
            Assert.True(service.HasPendingTransition);
            Assert.Contains(log, line => line.Contains("Position could not be proven fresh"));
        }

        [Fact]
        public async Task GenuineFarStartPositionIsTrustworthyAndNotFabricatedAsExpected()
        {
            var memory = new SyncMemory { Map = 35, X = 214, Y = 211 };
            var service = CreateService(memory, FastOptions(), _ => Task.CompletedTask, out _);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;
            memory.X = 180;
            memory.Y = 210;

            PositionSyncResult result = await service.SynchronizeAsync(36, CancellationToken.None);

            Assert.True(result.IsReady);
            Assert.Equal(180, result.State.X);
            Assert.Equal(210, result.State.Y);
            Assert.Equal(36, result.State.Map);

            // The comparison must not accept the configured route start merely because
            // synchronization succeeded, and the map/position checks stay independent.
            object?[] arguments = { result.State, 128, 145, 36, 5, false, false };
            bool matches = (bool)(StartPositionMatchesMethod.Invoke(null, arguments) ?? false);
            Assert.False(matches);
            Assert.True((bool)arguments[5]!);  // map matches
            Assert.False((bool)arguments[6]!); // position is genuinely far
        }

        [Fact]
        public async Task MapNotReachedIsDistinctFromPositionMismatchAndDoesNotNudge()
        {
            var memory = new SyncMemory { Map = 35, X = 214, Y = 211 };
            int nudges = 0;
            var options = FastOptions();
            options.MapConfirmationTimeoutMs = 120;
            var service = CreateService(memory, options, _ =>
            {
                nudges++;
                return Task.CompletedTask;
            }, out _);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;

            PositionSyncResult result = await service.SynchronizeAsync(37, CancellationToken.None);

            Assert.False(result.IsReady);
            Assert.Equal(PositionSyncResultKind.MapNotReached, result.Kind);
            Assert.Equal(0, nudges);
        }

        [Fact]
        public async Task CancellationDuringWRefreshStopsTheAttemptWithoutRetrying()
        {
            var memory = new SyncMemory { Map = 35, X = 336, Y = 146 };
            int nudges = 0;
            using var cts = new CancellationTokenSource();
            var service = CreateService(memory, FastOptions(), token =>
            {
                nudges++;
                cts.Cancel();
                throw new OperationCanceledException(token);
            }, out _);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;

            PositionSyncResult result = await service.SynchronizeAsync(36, cts.Token);

            Assert.False(result.IsReady);
            Assert.Equal(PositionSyncResultKind.Cancelled, result.Kind);
            Assert.Equal(1, nudges);
            Assert.Equal(PositionSyncState.PositionSynchronizationFailed, service.State);
        }

        [Fact]
        public async Task SecondTransitionSupersedesFirstAndCannotBeValidatedByIt()
        {
            var memory = new SyncMemory { Map = 35, X = 100, Y = 100 };
            PositionSyncService? service = null;
            service = CreateService(memory, FastOptions(), _ =>
            {
                // First transition's refresh callback: a newer transition starts while
                // the old synchronization is still in flight.
                memory.Map = 37;
                memory.X = 200;
                memory.Y = 200;
                service!.BeginTransition(
                    "second transition",
                    new PlayerStateSnapshot(true, SyncMemory.PlayerBase, true, 36, true, 100, 100, DateTime.UtcNow));
                return Task.CompletedTask;
            }, out List<string> log);

            service.MarkTransitionImminent("first transition");
            memory.Map = 36;
            memory.X = 100;
            memory.Y = 100;

            PositionSyncResult first = await service.SynchronizeAsync(36, CancellationToken.None);

            Assert.False(first.IsReady);
            Assert.Contains(log, line => line.Contains("TransitionId=2") || line.Contains("MapNotReached"));

            PositionSyncResult second = await service.SynchronizeAsync(37, CancellationToken.None);

            Assert.True(second.IsReady);
            Assert.Equal(37, second.State.Map);
            Assert.Equal(200, second.State.X);
            Assert.Equal(200, second.State.Y);
            Assert.Equal(2, service.TransitionId);
            Assert.Equal(37, service.LastValidatedState!.Value.Map);
        }

        [Fact]
        public async Task OrdinaryMovementWithoutTransitionDoesNotNudge()
        {
            var memory = new SyncMemory { Map = 1, X = 10, Y = 10 };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                return Task.CompletedTask;
            }, out _);

            PositionSyncResult result = await service.EnsurePositionReadyAsync(
                "ordinary waypoint movement", 0, CancellationToken.None);

            Assert.True(result.IsReady);
            Assert.Equal(10, result.State.X);
            Assert.Equal(10, result.State.Y);
            Assert.Equal(0, nudges);
            Assert.Equal(PositionSyncState.PositionReady, service.State);
        }

        [Fact]
        public async Task NavigationRecoveryTownArrivalUsesValidatedCityTeleportAndContinuesRepotWorkflow()
        {
            string saveDirectory = Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "SavedPaths"));
            Directory.CreateDirectory(saveDirectory);
            string pathFile = $"NavigationRepot_{Guid.NewGuid():N}.json";
            string fullPath = Path.Combine(saveDirectory, pathFile);
            File.WriteAllText(fullPath,
                "{\"Name\":\"navigation-repot\",\"Points\":[{\"X\":300,\"Y\":300,\"Precision\":2,\"Mode\":0,\"ZoneRestriction\":2}]}" );

            try
            {
                var memory = new SyncMemory { Map = 35, X = 100, Y = 100, InCity = false };
                var service = CreateService(memory, FastOptions(), _ => Task.CompletedTask, out List<string> log);
                var coordinator = CreateCoordinator(memory, service, log, _ =>
                {
                    memory.InCity = true;
                    memory.X = 300;
                    memory.Y = 300;
                    return Task.FromResult(true);
                });
                coordinator.ActiveProfile.DryRunRepot = true;
                coordinator.ActiveProfile.MaxTeleportRetries = 2;

                var step = new BotFlowStep
                {
                    Type = BotFlowStepType.Repot,
                    RepotPaths = new List<BotRouteStep> { new() { PathFile = pathFile } }
                };
                var task = (Task<bool>?)ExecuteRepotStepMethod.Invoke(
                    coordinator, new object[] { step, CancellationToken.None });
                Assert.NotNull(task);

                Assert.True(await task!, string.Join(Environment.NewLine, log));
                Assert.True(memory.InCity);
                Assert.Contains(log, line => line.Contains("Town destination validated"));
                Assert.Contains(log, line => line.Contains("Town arrival validated"));
                Assert.Contains(log, line => line.Contains("continuing the existing Repot workflow"));
                Assert.Contains(log, line => line.Contains("DryRunRepot=true"));
            }
            finally
            {
                try { File.Delete(fullPath); } catch { }
            }
        }

        [Fact]
        public async Task FailedTownTeleportValidationRetriesWithinProfileLimitThenFailsWorkflow()
        {
            var memory = new SyncMemory { Map = 35, X = 100, Y = 100, InCity = false };
            var service = CreateService(memory, FastOptions(), _ => Task.CompletedTask, out List<string> log);
            int teleportInputs = 0;
            var coordinator = CreateCoordinator(memory, service, log, _ =>
            {
                teleportInputs++;
                memory.InCity = true; // The city flag alone is insufficient while coordinates remain stale.
                return Task.FromResult(true);
            });
            coordinator.ActiveProfile.MaxTeleportRetries = 2;
            var step = new BotFlowStep { Type = BotFlowStepType.Repot };

            var firstAttempt = (Task<bool>?)ExecuteRepotStepMethod.Invoke(
                coordinator, new object[] { step, CancellationToken.None });
            Assert.NotNull(firstAttempt);
            Assert.False(await firstAttempt!);
            Assert.Equal(1, (int)TeleportRetryCountField.GetValue(coordinator)!);

            var secondAttempt = (Task<bool>?)ExecuteRepotStepMethod.Invoke(
                coordinator, new object[] { step, CancellationToken.None });
            Assert.NotNull(secondAttempt);
            Assert.False(await secondAttempt!);

            Assert.Equal(2, teleportInputs);
            Assert.Equal(0, (int)TeleportRetryCountField.GetValue(coordinator)!);
            Assert.Equal(BotPhase.Failed, coordinator.CurrentPhase);
            Assert.Contains(log, line => line.Contains("bounded retry 1/2"));
            Assert.Contains(log, line => line.Contains("failed after 2/2 attempts"));
        }

        [Fact]
        public async Task TownTeleportWithUnchangedMapButChangedPositionStillRequiresTheMandatoryWRefresh()
        {
            // Same-map town teleport (source map 35 -> destination map 35). The map ID
            // never changes, so a map transition cannot be the freshness signal, and the
            // changed X/Y alone is NOT proof either: the mandatory W refresh must run and
            // the refreshed coordinates are the ones reported as ready.
            var memory = new SyncMemory { Map = 35, X = 214, Y = 211 };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                // The game publishes the real town position only once the player moves.
                memory.X = 220;
                memory.Y = 210;
                return Task.CompletedTask;
            }, out List<string> log);

            service.MarkTransitionImminent("TeleportToCity", requireWRefresh: true);
            memory.Map = 35;
            memory.X = 300;
            memory.Y = 300;

            PositionSyncResult result = await service.SynchronizeAsync(0, CancellationToken.None);

            Assert.True(result.IsReady);
            Assert.Equal(1, nudges);
            Assert.Equal(35, result.State.Map);
            Assert.Equal(220, result.State.X);
            Assert.Equal(210, result.State.Y);
            Assert.Equal(220, service.LastValidatedState!.Value.X);
            Assert.Equal(210, service.LastValidatedState!.Value.Y);
            Assert.Contains(log, line => line.Contains("[PositionSync] TeleportToCity detected."));
            Assert.Contains(log, line => line.Contains("Mandatory W refresh starting"));
            Assert.DoesNotContain(log, line => line.Contains("freshness established without a W refresh"));
        }

        /// <summary>
        /// The town teleport can land on the SAME map, near the previous stuck location,
        /// and the mandatory W refresh may only move a few tiles. The profile's town
        /// baseline is the destination expectation, so this is NOT SourceNeighbourhood
        /// staleness and must be accepted by the coordinator's TeleportToCity chain.
        /// </summary>
        [Fact]
        public async Task SameMapTownTeleportToTheNearbySpawnIsValidatedAgainstTheTownDestination()
        {
            var memory = new SyncMemory { Map = 35, X = 333, Y = 144, InCity = false };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                memory.X = 215;
                memory.Y = 213;
                return Task.CompletedTask;
            }, out List<string> log);

            var coordinator = CreateCoordinator(memory, service, log, _ =>
            {
                // Same-map town teleport to a position near the town spawn (214,212).
                memory.InCity = true;
                memory.Map = 35;
                memory.X = 219;
                memory.Y = 213;
                return Task.FromResult(true);
            }, profile =>
            {
                profile.EnableStartPositionCheck = true;
                profile.ProtectionMapNumber = 35;
                profile.StartPositionX = 214;
                profile.StartPositionY = 212;
            });

            var task = (Task<bool>?)TeleportToCityMethod.Invoke(
                coordinator, new object[] { CancellationToken.None });
            Assert.NotNull(task);
            bool ready = await task!;

            Assert.True(ready, string.Join(Environment.NewLine, log));
            Assert.Equal(1, nudges);
            Assert.Contains(log, line =>
                line.Contains("[Teleport] Waiting for PositionSync after town teleport") &&
                line.Contains("(214,212)"));
            Assert.Contains(log, line =>
                line.Contains("[Teleport] Town destination validated") &&
                line.Contains("DestinationStatus=MatchedDestination"));
            Assert.Contains(log, line =>
                line.Contains("the W press changed the coordinates") &&
                line.Contains("matches the destination expectation"));
        }

        /// <summary>
        /// A blocked W press at the town spawn must not invalidate a settled position that
        /// matches the known destination. Coordinate movement is not the ONLY freshness
        /// proof; the mandatory W press still runs and the settled destination is used.
        /// </summary>
        [Fact]
        public async Task MandatoryTownTeleportAcceptsAStableTownDestinationWhenWIsBlocked()
        {
            var memory = new SyncMemory { Map = 35, X = 219, Y = 211, InCity = true };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                // Movement is blocked: the post-W position is unchanged.
                return Task.CompletedTask;
            }, out List<string> log);

            var destination = DestinationValidationContext.ForStartPosition(
                35, 214, 212, "town start position (profile)");

            service.MarkTransitionImminent("TeleportToCity", requireWRefresh: true);
            memory.Map = 35;
            memory.X = 215;
            memory.Y = 213;

            PositionSyncResult result = await service.SynchronizeAsync(0, destination, CancellationToken.None);

            Assert.True(result.IsReady, string.Join(Environment.NewLine, log));
            Assert.Equal(DestinationValidationStatus.MatchedDestination, result.DestinationStatus);
            Assert.Equal(1, nudges);
            Assert.Equal(215, result.State.X);
            Assert.Equal(213, result.State.Y);
            Assert.Contains(log, line => line.Contains("Mandatory W refresh starting"));
            Assert.Contains(log, line =>
                line.Contains("the W press produced no coordinate change") &&
                line.Contains("matches the destination expectation"));
        }

        /// <summary>
        /// The destination expectation must still reject an unchanged stuck-spot position:
        /// a blocked W is never accepted unconditionally, only when the settled position
        /// really matches the known town destination.
        /// </summary>
        [Fact]
        public async Task MandatoryTownTeleportWithBlockedWAndNonMatchingDestinationStaysUnconfirmed()
        {
            var memory = new SyncMemory { Map = 35, X = 100, Y = 100, InCity = true };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                return Task.CompletedTask;
            }, out List<string> log);

            var destination = DestinationValidationContext.ForStartPosition(
                35, 214, 212, "town start position (profile)");

            service.MarkTransitionImminent("TeleportToCity", requireWRefresh: true);
            memory.Map = 35;
            memory.X = 101;
            memory.Y = 100; // still inside the stuck location neighbourhood

            PositionSyncResult result = await service.SynchronizeAsync(0, destination, CancellationToken.None);

            Assert.False(result.IsReady);
            Assert.Equal(PositionSyncResultKind.Unconfirmed, result.Kind);
            Assert.Equal(DestinationValidationStatus.Unconfirmed, result.DestinationStatus);
            Assert.Equal(2, nudges);
            Assert.True(service.HasPendingTransition);
            Assert.Contains(log, line => line.Contains("still sits in the pre-teleport neighbourhood"));
        }

        /// <summary>
        /// TEST A — the confirmed incident reproduced end to end through the coordinator's
        /// town teleport: (333,143) -> teleport -> the game reports (333,213) (only Y
        /// updated, X still belongs to the COT entrance) -> the real town position
        /// (211,210) is only published after W.
        ///
        /// The stale (333,213) snapshot must never become the navigation position, and W
        /// must be pressed BEFORE PositionSync reports READY.
        /// </summary>
        [Fact]
        public async Task TestA_TownTeleportUsesPostWCoordinatesAndNeverTheStaleSnapshot()
        {
            var memory = new SyncMemory { Map = 35, X = 333, Y = 143, InCity = false };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                // The game only publishes the real town position after the player moves.
                memory.X = 211;
                memory.Y = 210;
                return Task.CompletedTask;
            }, out List<string> log);

            var coordinator = CreateCoordinator(memory, service, log, _ =>
            {
                // Teleport lands on the SAME map with a partially stale coordinate.
                memory.InCity = true;
                memory.Map = 35;
                memory.X = 333;
                memory.Y = 213;
                return Task.FromResult(true);
            });

            var task = (Task<bool>?)TeleportToCityMethod.Invoke(
                coordinator, new object[] { CancellationToken.None });
            Assert.NotNull(task);
            bool ready = await task!;

            Assert.True(ready, string.Join(Environment.NewLine, log));
            Assert.Equal(1, nudges);
            Assert.Equal(PositionSyncState.PositionReady, service.State);
            Assert.False(service.HasPendingTransition);

            // The validated (navigation) position is the refreshed one — never (333,213).
            Assert.NotNull(service.LastValidatedState);
            Assert.Equal(211, service.LastValidatedState!.Value.X);
            Assert.Equal(210, service.LastValidatedState!.Value.Y);
            Assert.Equal(35, service.LastValidatedState!.Value.Map);

            // W is physically requested BEFORE the synchronization may report ready.
            int wRefreshIndex = log.FindIndex(line => line.Contains("Mandatory W refresh starting"));
            int readyIndex = log.FindIndex(line => line.Contains("Position ready:"));
            Assert.True(wRefreshIndex >= 0, "The mandatory W refresh was not requested.");
            Assert.True(readyIndex > wRefreshIndex,
                "PositionSync reported ready before the mandatory W refresh ran.");

            // The coordinates handed to the route/RouteResync are the refreshed ones.
            string validatedLine = log.Single(line => line.Contains("[Teleport] Town destination validated"));
            Assert.Contains("Position=(211,210)", validatedLine);
            Assert.DoesNotContain("Position=(333,213)", validatedLine);
            Assert.DoesNotContain(log, line => line.Contains("freshness established without a W refresh"));
            Assert.Contains(log, line => line.Contains("Position validation OK"));
        }

        /// <summary>
        /// TEST C — the post-teleport coordinates already changed and look valid. The
        /// mandatory town-teleport refresh must STILL execute before navigation.
        /// </summary>
        [Fact]
        public async Task TestC_AlreadyChangedPostTeleportCoordinatesStillRequireTheMandatoryWRefresh()
        {
            var memory = new SyncMemory { Map = 35, X = 100, Y = 100 };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                // The W press is blocked (wall) — the settled position simply confirms
                // the coordinates the game already published.
                return Task.CompletedTask;
            }, out List<string> log);

            service.MarkTransitionImminent("TeleportToCity", requireWRefresh: true);
            memory.Map = 35;
            memory.X = 300; // looks completely fresh: far outside the source neighbourhood
            memory.Y = 300;

            PositionSyncResult result = await service.SynchronizeAsync(0, CancellationToken.None);

            Assert.True(result.IsReady);
            Assert.Equal(1, nudges);
            Assert.Equal(300, result.State.X);
            Assert.Equal(300, result.State.Y);
            Assert.Contains(log, line => line.Contains("Mandatory W refresh starting"));
            Assert.Contains(log, line => line.Contains("Position validation OK"));
        }

        /// <summary>
        /// TEST D — the mandatory W refresh fails. No false READY may be published and no
        /// navigation may start from unverified coordinates; the bounded retries end in
        /// the existing failure handling.
        /// </summary>
        [Fact]
        public async Task TestD_MandatoryWRefreshFailureNeverReportsReadyAndBlocksNavigation()
        {
            var memory = new SyncMemory { Map = 35, X = 333, Y = 143, InCity = true };
            var options = FastOptions();
            options.MaxWRefreshAttempts = 2;
            int attempts = 0;
            var service = CreateService(memory, options, _ =>
            {
                attempts++;
                throw new InvalidOperationException("test W press failure");
            }, out List<string> log);

            var coordinator = CreateCoordinator(memory, service, log);

            service.MarkTransitionImminent("TeleportToCity", requireWRefresh: true);
            memory.Map = 35;
            memory.X = 333;
            memory.Y = 213;

            PositionSyncResult result = await service.SynchronizeAsync(0, CancellationToken.None);

            Assert.False(result.IsReady);
            Assert.Equal(PositionSyncResultKind.Unconfirmed, result.Kind);
            Assert.Equal(2, attempts);
            Assert.True(service.HasPendingTransition);
            Assert.Equal(PositionSyncState.PositionSynchronizationFailed, service.State);
            Assert.Null(service.LastValidatedState);
            Assert.DoesNotContain(log, line => line.Contains("Position ready:"));
            Assert.Contains(log, line => line.Contains("W refresh failed"));
            Assert.Contains(log, line => line.Contains("Position validation FAILED"));

            // The route entry gate refuses to initialise navigation from unvalidated data.
            Assert.False(await RunExpRouteEntryGateAsync(coordinator, CotRoute()));
        }

        /// <summary>
        /// TEST E — cancellation during the mandatory W press releases W and preserves the
        /// existing cancellation contract (no READY, transition stays pending).
        /// </summary>
        [Fact]
        public async Task TestE_CancellationDuringMandatoryWRefreshReleasesKeyAndNeverReportsReady()
        {
            var memory = new SyncMemory { Map = 35, X = 333, Y = 143 };
            var events = new List<(byte vk, byte scan, uint flags)>();
            var options = FastOptions();
            options.NudgeKeyDownMs = 5000;

            var service = new PositionSyncService(
                memory.CreateMemory(_ => { }),
                _ => { },
                () => { },
                wRefreshAsync: null,
                options,
                (vk, scan, flags) => events.Add((vk, scan, flags)));

            service.MarkTransitionImminent("TeleportToCity", requireWRefresh: true);
            memory.Map = 35;
            memory.X = 333;
            memory.Y = 213;

            using var cts = new CancellationTokenSource(1000);
            PositionSyncResult result = await service.SynchronizeAsync(0, cts.Token);

            Assert.False(result.IsReady);
            Assert.Equal(PositionSyncResultKind.Cancelled, result.Kind);
            Assert.Equal(2, events.Count);
            Assert.Equal(BotConstants.Keyboard.VkW, events[0].vk);
            Assert.Equal(0u, events[0].flags);
            Assert.Equal(BotConstants.Keyboard.VkW, events[1].vk);
            Assert.Equal((uint)BotConstants.Keyboard.KeyEventKeyUp, events[1].flags);
            Assert.Equal(PositionSyncState.PositionSynchronizationFailed, service.State);
            Assert.True(service.HasPendingTransition);
        }

        /// <summary>
        /// TEST F — ordinary navigation is untouched: no extra W refresh is introduced
        /// after the town transition was validated.
        /// </summary>
        [Fact]
        public async Task TestF_NormalNavigationAfterTownTeleportNeedsNoFurtherWRefresh()
        {
            var memory = new SyncMemory { Map = 35, X = 333, Y = 143 };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                memory.X = 211;
                memory.Y = 210;
                return Task.CompletedTask;
            }, out _);

            service.MarkTransitionImminent("TeleportToCity", requireWRefresh: true);
            memory.Map = 35;
            memory.X = 333;
            memory.Y = 213;

            Assert.True((await service.SynchronizeAsync(0, CancellationToken.None)).IsReady);
            Assert.Equal(1, nudges);
            Assert.False(service.HasPendingTransition);

            // Ordinary waypoint movement: a coherent read is enough, no W is pressed.
            PositionSyncResult ordinary = await service.EnsurePositionReadyAsync(
                "ordinary waypoint movement", 0, CancellationToken.None);

            Assert.True(ordinary.IsReady);
            Assert.Equal(1, nudges);
            Assert.Equal(211, ordinary.State.X);
            Assert.Equal(210, ordinary.State.Y);
        }

        [Fact]
        public async Task InvalidPlayerPointerIsNotReportedAsZeroPosition()
        {
            var memory = new SyncMemory { Map = 35, X = 336, Y = 146 };
            var service = CreateService(memory, FastOptions(), _ => Task.CompletedTask, out _);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;
            memory.FailPointer = true;

            PositionSyncResult result = await service.SynchronizeAsync(36, CancellationToken.None);

            Assert.False(result.IsReady);
            Assert.False(result.State.PlayerPointerReadSucceeded);
            Assert.False(result.State.HasCoherentState);
            Assert.True(result.Kind == PositionSyncResultKind.Timeout ||
                        result.Kind == PositionSyncResultKind.Unconfirmed);
        }

        [Fact]
        public async Task FailedCoordinateReadIsNotTreatedAsZeroPosition()
        {
            var memory = new SyncMemory { Map = 35, X = 336, Y = 146 };
            var options = FastOptions();
            options.MapConfirmationTimeoutMs = 100;
            var service = CreateService(memory, options, _ => Task.CompletedTask, out _);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;
            memory.FailPosition = true;

            PositionSyncResult result = await service.SynchronizeAsync(36, CancellationToken.None);

            Assert.False(result.IsReady);
            Assert.False(result.State.PositionReadSucceeded);
            Assert.False(result.State.HasCoherentState);
        }

        [Fact]
        public async Task FailedMapReadIsNotTreatedAsAConfirmedMap()
        {
            var memory = new SyncMemory { Map = 35, X = 336, Y = 146 };
            var options = FastOptions();
            options.MapConfirmationTimeoutMs = 100;
            var service = CreateService(memory, options, _ => Task.CompletedTask, out _);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.FailMap = true;

            PositionSyncResult result = await service.SynchronizeAsync(36, CancellationToken.None);

            Assert.False(result.IsReady);
            Assert.False(result.State.MapReadSucceeded);
            Assert.False(result.State.HasCoherentState);
        }

        [Fact]
        public async Task CancelledWPressAlwaysSendsKeyUp()
        {
            var memory = new SyncMemory();
            var options = FastOptions();
            options.NudgeKeyDownMs = 5000;
            var events = new List<(byte vk, byte scan, uint flags)>();
            var service = new PositionSyncService(
                memory.CreateMemory(_ => { }),
                _ => { },
                () => { },
                wRefreshAsync: null,
                options,
                (vk, scan, flags) => events.Add((vk, scan, flags)));

            using var cts = new CancellationTokenSource(50);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => service.PressWRefreshAsync(cts.Token));

            Assert.Equal(2, events.Count);
            Assert.Equal(BotConstants.Keyboard.VkW, events[0].vk);
            Assert.Equal(0u, events[0].flags);
            Assert.Equal(BotConstants.Keyboard.VkW, events[1].vk);
            Assert.Equal((uint)BotConstants.Keyboard.KeyEventKeyUp, events[1].flags);
        }

        [Fact]
        public async Task CancelledWPressRestoresStationaryCameraAfterKeyUp()
        {
            var memory = new SyncMemory { VerticalLock = BotConstants.Camera.StationaryVerticalLock };
            var events = memory.Events;
            using var controller = new WKeyCameraController(memory.CreateMemory(_ => { }), _ => { });
            var options = FastOptions();
            options.NudgeKeyDownMs = 5000;
            var service = new PositionSyncService(
                memory.CreateMemory(_ => { }),
                _ => { },
                () => { },
                wRefreshAsync: null,
                options,
                (vk, scan, flags) => events.Add(flags == 0 ? "W-down" : "W-up"),
                wKeyCameraController: controller);

            using var cts = new CancellationTokenSource(100);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => service.PressWRefreshAsync(cts.Token));

            Assert.Equal(
                new[]
                {
                    $"Vertical:{BotConstants.Camera.MovementVerticalLock}",
                    "W-down",
                    "W-up",
                    $"Vertical:{BotConstants.Camera.StationaryVerticalLock}"
                },
                events);
            Assert.Equal(BotConstants.Camera.StationaryVerticalLock, memory.VerticalLock);
            Assert.Equal(0, controller.ActiveWOwnerCount);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FailedWUpDuringRefreshBlocksTheSessionUntilCleanup(bool useRecovery)
        {
            var memory = new SyncMemory { VerticalLock = BotConstants.Camera.StationaryVerticalLock };
            var wEvents = new List<string>();
            using var controller = new WKeyCameraController(memory.CreateMemory(_ => { }), _ => { });
            var options = FastOptions();
            options.NudgeKeyDownMs = 1;
            bool failWUp = true;
            var service = new PositionSyncService(
                memory.CreateMemory(_ => { }),
                _ => { },
                () => { },
                wRefreshAsync: null,
                options,
                (vk, scan, flags) =>
                {
                    if (flags != 0 && failWUp)
                        throw new InvalidOperationException("test W-up failure");
                    wEvents.Add(flags == 0 ? "W-down" : "W-up");
                },
                wKeyCameraController: controller);

            try
            {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => service.PressWRefreshAsync(CancellationToken.None));

                Assert.True(controller.HasUnresolvedPhysicalWRelease);
                Assert.False(controller.IsEnded);
                Assert.False(controller.IsAcceptingOperations);
                Assert.Equal(BotConstants.Camera.MovementVerticalLock, memory.VerticalLock);
                Assert.Equal(new[] { "W-down" }, wEvents);

                if (useRecovery)
                {
                    Assert.False(controller.TryReleaseUnresolvedW());
                    Assert.True(controller.HasUnresolvedPhysicalWRelease);

                    failWUp = false;
                    Assert.True(controller.TryReleaseUnresolvedW());
                    Assert.False(controller.HasUnresolvedPhysicalWRelease);
                    Assert.True(controller.IsAcceptingOperations);
                    Assert.Equal(new[] { "W-down", "W-up" }, wEvents);
                }
            }
            finally
            {
                failWUp = false;
                controller.EndSession();
            }

            Assert.False(controller.HasUnresolvedPhysicalWRelease);
            Assert.True(controller.IsEnded);
            Assert.Equal(BotConstants.Camera.StationaryVerticalLock, memory.VerticalLock);
            Assert.Equal(new[] { "W-down", "W-up" }, wEvents);
        }

        [Fact]
        public void CoherentSnapshotReadsThePointerOnce()
        {
            const ulong moduleBase = 0x100000;
            const ulong playerBaseA = 0x200000;
            const ulong playerBaseB = 0x300000;
            int pointerReads = 0;

            GameMemoryService.ReadMemoryDelegate read = (uint pid, ulong address, byte[] buffer, out uint bytesRead) =>
            {
                bytesRead = 0;
                if (address == moduleBase + BotConstants.MemoryOffsets.PlayerPtr)
                {
                    pointerReads++;
                    return Copy(buffer, BitConverter.GetBytes(pointerReads == 1 ? playerBaseA : playerBaseB), out bytesRead);
                }

                ulong offset = address - playerBaseA;
                if (address >= playerBaseA && address < playerBaseA + 0x2000)
                {
                    return offset switch
                    {
                        BotConstants.MemoryOffsets.CurrentMap => Copy(buffer, BitConverter.GetBytes(36), out bytesRead),
                        BotConstants.MemoryOffsets.X => Copy(buffer, BitConverter.GetBytes((short)128), out bytesRead),
                        BotConstants.MemoryOffsets.Y => Copy(buffer, BitConverter.GetBytes((short)145), out bytesRead),
                        _ => false
                    };
                }

                offset = address - playerBaseB;
                if (address >= playerBaseB && address < playerBaseB + 0x2000)
                {
                    return offset switch
                    {
                        BotConstants.MemoryOffsets.CurrentMap => Copy(buffer, BitConverter.GetBytes(37), out bytesRead),
                        BotConstants.MemoryOffsets.X => Copy(buffer, BitConverter.GetBytes((short)900), out bytesRead),
                        BotConstants.MemoryOffsets.Y => Copy(buffer, BitConverter.GetBytes((short)900), out bytesRead),
                        _ => false
                    };
                }

                return false;
            };

            GameMemoryService.WriteMemoryDelegate write =
                (uint pid, ulong address, byte[] buffer, out uint bytesWritten) =>
                {
                    bytesWritten = 0;
                    return false;
                };

            var memory = new GameMemoryService(0, read, write, moduleBase, 8, _ => { });
            PlayerStateSnapshot snapshot = memory.GetPlayerStateSnapshot();

            Assert.Equal(1, pointerReads);
            Assert.Equal(playerBaseA, snapshot.PlayerBase);
            Assert.Equal(36, snapshot.Map);
            Assert.Equal(128, snapshot.X);
            Assert.Equal(145, snapshot.Y);
            Assert.True(snapshot.HasCoherentState);
        }

        [Fact]
        public async Task StartProtectionBlocksWhenPositionCannotBeValidated()
        {
            var memory = new SyncMemory { Map = 35, X = 336, Y = 146 };
            var options = FastOptions();
            options.SettleTimeoutMs = 20;
            options.WRefreshSettleTimeoutMs = 20;
            options.MaxWRefreshAttempts = 1;

            int nudges = 0;
            var service = CreateService(memory, options, _ =>
            {
                nudges++;
                return Task.CompletedTask;
            }, out List<string> log);

            service.MarkTransitionImminent("GoInsideCOT");
            memory.Map = 36;

            var coordinator = CreateCoordinator(memory, service, log);
            bool passed = await RunStartProtectionAsync(coordinator);

            Assert.False(passed);
            Assert.Equal(1, nudges);
            Assert.Contains(log, line => line.Contains("Town teleport BLOCKED"));
            Assert.Contains(log, line => line.Contains("Start check postponed"));
        }

        [Theory]
        [InlineData(145, 5)]
        [InlineData(152, 20)]
        public async Task StartProtectionPassesWhenSynchronizedPositionMatchesRouteStart(short y, int tolerance)
        {
            var memory = new SyncMemory { Map = 36, X = 128, Y = y };
            int nudges = 0;
            var service = CreateService(memory, FastOptions(), _ =>
            {
                nudges++;
                return Task.CompletedTask;
            }, out List<string> log);

            var coordinator = CreateCoordinator(memory, service, log);
            var route = CotRoute();
            route.StartPositionTolerance = tolerance;
            bool passed = await RunStartProtectionAsync(coordinator, route: route);

            Assert.True(passed);
            Assert.Equal(0, nudges);
            Assert.Contains(log, line => line.Contains("[StartProtection] PASS"));
        }

        [Theory]
        [InlineData(BotFlowStepType.Path, 36, 6, false, 1)]
        [InlineData(BotFlowStepType.Path, 36, 0, false, 1)]
        [InlineData(BotFlowStepType.ExpLoop, 36, 0, false, 1)]
        [InlineData(BotFlowStepType.Repot, 36, 0, false, 1)]
        [InlineData(BotFlowStepType.Path, 37, 0, false, 1)]
        [InlineData(BotFlowStepType.Path, 36, 0, true, 1)]
        [InlineData(BotFlowStepType.Path, 36, 0, false, 3)]
        public async Task ProtectedRouteRecoveryExecutesTheFirstOperationAgain(
            BotFlowStepType routeType, int actualMap, int blockedWPresses,
            bool blockFirstTownReturn, int restarts)
        {
            var memory = new SyncMemory { Map = 35, X = 214, Y = 211, InCity = true };
            int firstStepCalls = 0;
            int fieldWPresses = 0;
            int townTeleports = 0;
            int fieldWPressesBeforeFirstTeleport = 0;
            var options = RestartOptions();
            var service = CreateService(memory, options, _ =>
            {
                if (memory.Map != 35 && ++fieldWPresses > blockedWPresses)
                    memory.X++;
                return Task.CompletedTask;
            }, out var log);

            var coordinator = CreateCoordinator(memory, service, log, _ =>
            {
                if (++townTeleports == 1)
                    fieldWPressesBeforeFirstTeleport = fieldWPresses;
                if (blockFirstTownReturn && townTeleports == 1)
                    return Task.FromResult(false);

                memory.Map = 35;
                memory.X = 214;
                memory.Y = 211;
                memory.InCity = true;
                return Task.FromResult(true);
            }, profile => ConfigureProtectedWorkflow(profile, routeType));

            coordinator.StartProtectionRecoveryRetryDelayMs = 10;
            var phases = new List<string>();
            coordinator.OnPhaseChanged = phases.Add;
            var entries = new List<(int Map, bool InCity, BotPhase Phase)>();
            coordinator.OperationOverride = (_, _) =>
            {
                firstStepCalls++;
                entries.Add((memory.Map, memory.InCity, coordinator.CurrentPhase));
                if (firstStepCalls > restarts)
                {
                    coordinator.Stop();
                    return Task.FromResult(true);
                }

                memory.Map = actualMap;
                memory.X = 128;
                memory.Y = 153;
                memory.InCity = routeType == BotFlowStepType.Repot;
                return Task.FromResult(true);
            };

            await RunToStopAsync(coordinator);

            Assert.Equal(restarts + 1, firstStepCalls);
            Assert.All(entries, entry => Assert.Equal((35, true, BotPhase.OperationStep), entry));
            Assert.Equal(restarts + (blockFirstTownReturn ? 1 : 0), townTeleports);
            Assert.Equal(restarts, log.Count(line => line.Contains("reset to its first step")));
            Assert.DoesNotContain(nameof(BotPhase.Failed), phases);
            Assert.DoesNotContain(log, line => line.Contains("Loading hunting path") || line.Contains("loading path"));
            Assert.Equal(BotPhase.Stopping, coordinator.CurrentPhase);

            if (blockedWPresses > 0)
            {
                Assert.Contains(log, line => line.Contains("Operation 'GoInsideCOT' position ready") &&
                    line.Contains("Map=36 Position=(128,153)"));
                Assert.Contains(log, line => line.Contains("PositionSync UNCONFIRMED") &&
                    line.Contains("Map=36 Position=(128,153)"));
                Assert.Contains(log, line => line.Contains("ExpectedPosition=(128,145)") && line.Contains("Tolerance=5"));
                Assert.Contains(log, line => line.Contains("after 3 bounded W refresh attempt(s)"));
                Assert.Contains(log, line => line.Contains("Town teleport BLOCKED"));
                Assert.Contains(log, line => line.Contains("Position recovery result: Unconfirmed"));
                Assert.Contains(log, line => line.Contains("Retrying recovery"));
                Assert.Contains(log, line => line.Contains("Starting recovery attempt 2"));
                Assert.Equal(8, fieldWPressesBeforeFirstTeleport);
            }

            if (actualMap != 36)
                Assert.Contains(log, line => line.Contains("MapNotReached") && line.Contains("Automatic recovery requested"));

            if (blockFirstTownReturn)
                Assert.Contains(log, line => line.Contains("Town return result: unconfirmed"));

            Assert.Contains(log, line => line.Contains("Town return result: validated"));
            Assert.Contains(log, line => line.Contains("Town destination validated: Map=35 Position=(214,211)") &&
                line.Contains("DestinationStatus=MatchedDestination"));
        }

        [Fact]
        public async Task StopDuringPositionRecoveryCancelsThePressAndNeverRestarts()
        {
            var memory = new SyncMemory { Map = 35, X = 214, Y = 211, InCity = true };
            var recoveryPressStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int wPresses = 0;
            int firstStepCalls = 0;
            int townTeleports = 0;
            bool recoveryPressReleased = false;
            var service = CreateService(memory, RestartOptions(), async token =>
            {
                if (++wPresses <= 3)
                    return;

                try
                {
                    recoveryPressStarted.SetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
                finally
                {
                    recoveryPressReleased = true;
                }
            }, out var log);

            var coordinator = CreateCoordinator(memory, service, log, _ =>
            {
                townTeleports++;
                return Task.FromResult(false);
            }, profile => ConfigureProtectedWorkflow(profile, BotFlowStepType.Path));
            coordinator.OperationOverride = (_, _) =>
            {
                firstStepCalls++;
                memory.Map = 36;
                memory.X = 128;
                memory.Y = 153;
                memory.InCity = false;
                return Task.FromResult(true);
            };

            Task workflow = coordinator.StartAsync();
            try
            {
                await recoveryPressStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.Equal(BotPhase.StartProtectionRecovery, coordinator.CurrentPhase);
            }
            finally
            {
                coordinator.Stop();
                await workflow.WaitAsync(TimeSpan.FromSeconds(5));
            }

            Assert.True(recoveryPressReleased);
            Assert.Equal(1, firstStepCalls);
            Assert.Equal(0, townTeleports);
            Assert.Equal(BotPhase.Stopping, coordinator.CurrentPhase);
            Assert.DoesNotContain(log, line => line.Contains("reset to its first step") || line.Contains("Phase changed to: Failed"));
        }

        [Fact]
        public async Task OperationRestartBudgetSurvivesRepotAndResetsOnlyForSuccessfulStep()
        {
            var memory = new SyncMemory { Map = 35, X = 214, Y = 211, InCity = true };
            var service = CreateService(memory, RestartOptions(), _ => Task.CompletedTask, out var log);
            var coordinator = CreateCoordinator(memory, service, log);
            var operation = new BotFlowStep { Type = BotFlowStepType.Operation, OperationName = "missing-test-operation" };
            coordinator.ActiveProfile.FlowSteps = [
                new BotFlowStep { Type = BotFlowStepType.Repot, RepotPaths = [new BotRouteStep { PathFile = "repot.json" }] },
                operation, operation
            ];
            var index = typeof(BotWorkflowCoordinator).GetField("_flowIndex", PrivateInstance)!;
            var execute = typeof(BotWorkflowCoordinator).GetMethod("ExecuteOperationStepAsync", PrivateInstance)!;
            Task<bool> Run(int step)
            {
                index.SetValue(coordinator, step);
                return (Task<bool>)execute.Invoke(coordinator, [operation, CancellationToken.None])!;
            }

            Assert.False(await Run(1));
            Assert.False(await Run(1));
            Assert.Equal(0, index.GetValue(coordinator));
            Assert.False(await Run(2));
            coordinator.OperationOverride = (_, _) => Task.FromResult(true);
            Assert.True(await Run(1));
            coordinator.OperationOverride = null;
            Assert.False(await Run(1));
            Assert.False(await Run(2));
            Assert.False(coordinator.OperationRestartLimitReached);
            Assert.False(await Run(2));
            Assert.True(coordinator.OperationRestartLimitReached);
            Assert.Equal(BotPhase.Failed, coordinator.CurrentPhase);
            Assert.Equal(2, index.GetValue(coordinator));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ValidStartPassesAndMissingRequiredRouteStillFails(bool protectRoute)
        {
            var memory = new SyncMemory { Map = 35, X = 214, Y = 211, InCity = true };
            int wPresses = 0;
            int townTeleports = 0;
            int firstStepCalls = 0;
            var service = CreateService(memory, RestartOptions(), _ =>
            {
                wPresses++;
                return Task.CompletedTask;
            }, out var log);
            var coordinator = CreateCoordinator(memory, service, log, _ =>
            {
                townTeleports++;
                return Task.FromResult(false);
            }, profile => ConfigureProtectedWorkflow(profile, BotFlowStepType.ExpLoop, protectRoute));
            coordinator.OperationOverride = (_, _) =>
            {
                firstStepCalls++;
                memory.Map = 36;
                memory.X = 128;
                memory.Y = 145;
                memory.InCity = false;
                return Task.FromResult(true);
            };
            var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            coordinator.OnPhaseChanged = phase =>
            {
                if (phase == nameof(BotPhase.Failed))
                    failed.TrySetResult();
            };

            Task workflow = coordinator.StartAsync();
            try
            {
                await failed.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.Equal(BotPhase.Failed, coordinator.CurrentPhase);
            }
            finally
            {
                coordinator.Stop();
                await workflow.WaitAsync(TimeSpan.FromSeconds(5));
            }

            Assert.Equal(1, firstStepCalls);
            Assert.Equal(0, townTeleports);
            Assert.Equal(0, wPresses);
            Assert.Contains(log, line => line.Contains("Missing required segment"));
            Assert.DoesNotContain(log, line => line.Contains("Automatic recovery requested"));
            Assert.Equal(protectRoute, log.Any(line => line.Contains("[StartProtection] PASS")));
        }

        [Fact]
        public async Task BlockedWBetweenTwoLiveResponsesDoesNotEraseTheFirstConfirmation()
        {
            var memory = new SyncMemory { Map = 36, X = 128, Y = 153 };
            int wPresses = 0;
            var service = CreateService(memory, RestartOptions(), _ =>
            {
                if (++wPresses != 2)
                    memory.X++;
                return Task.CompletedTask;
            }, out var log);

            var result = await service.EnsurePositionReadyAsync(
                "protected start", 36, DestinationValidationContext.ForStartPosition(36, 128, 145, "COT"),
                CancellationToken.None);

            Assert.Equal(PositionSyncResultKind.DestinationMismatch, result.Kind);
            Assert.Equal(3, wPresses);
            Assert.Contains(log, line => line.Contains("W refresh completed: Attempt=2/3") &&
                line.Contains("Changed=False") && line.Contains("LiveMismatchConfirmations=1/2"));
            Assert.Contains(log, line => line.Contains("W refresh completed: Attempt=3/3") &&
                line.Contains("LiveMismatchConfirmations=2/2"));
        }

        private static PositionSyncOptions RestartOptions()
        {
            var options = FastOptions();
            options.MaxWRefreshAttempts = 3;
            options.SettleTimeoutMs = 25;
            options.WRefreshSettleTimeoutMs = 80;
            return options;
        }

        private static void ConfigureProtectedWorkflow(BotProfile profile, BotFlowStepType type, bool protectRoute = true)
        {
            profile.EnableStartPositionCheck = true;
            profile.ProtectionMapNumber = 35;
            profile.StartPositionX = 214;
            profile.StartPositionY = 211;
            var route = CotRoute();
            route.PathFile = "missing-start-protection-regression-segment.json";
            route.StartCheckEnabled = protectRoute;
            profile.FlowSteps = new()
            {
                new() { Type = BotFlowStepType.Operation, OperationName = "GoInsideCOT", StartMapNumber = 35 },
                type == BotFlowStepType.Repot
                    ? new() { Type = type, RepotPaths = new() { route } }
                    : new() { Type = type, Routes = new() { route } }
            };
        }

        private static async Task RunToStopAsync(BotWorkflowCoordinator coordinator)
        {
            Task workflow = coordinator.StartAsync();
            try
            {
                await workflow.WaitAsync(TimeSpan.FromSeconds(12));
            }
            finally
            {
                if (!workflow.IsCompleted)
                {
                    coordinator.Stop();
                    await workflow.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        }

        private static PositionSyncService CreateService(
            SyncMemory memory,
            PositionSyncOptions options,
            Func<CancellationToken, Task> nudge,
            out List<string> log)
        {
            log = new List<string>();
            var messages = log;
            void Log(string message)
            {
                lock (messages) messages.Add(message);
            }

            return new PositionSyncService(memory.CreateMemory(Log), Log, () => { }, nudge, options);
        }

        private static BotWorkflowCoordinator CreateCoordinator(
            SyncMemory memory,
            PositionSyncService positionSync,
            List<string> log,
            Func<CancellationToken, Task<bool>>? townTeleport = null,
            Action<BotProfile>? configureProfile = null)
        {
            void Log(string message)
            {
                lock (log) log.Add(message);
            }

            GameMemoryService memoryService = memory.CreateMemory(Log);
            var pathLoader = new SavedPathLoader(Log);
            var pathRunner = new PathRunnerService(memoryService, Log);
            var itemSeller = new ItemSellerService(memoryService, Log);
            var profile = new BotProfile();
            configureProfile?.Invoke(profile);
            var context = new OperationContext(
                memoryService,
                pathRunner,
                itemSeller,
                profile,
                Log,
                () => { },
                positionSync);
            var operationRunner = new OperationRunnerService(context, Log);
            var coordinator = new BotWorkflowCoordinator(
                memoryService,
                new RepotSystem(memoryService, Log),
                new RepotDetectorService(Log),
                pathLoader,
                pathRunner,
                operationRunner,
                profile,
                Log,
                () => { },
                positionSync);
            coordinator.TownTeleportOverride = townTeleport;
            return coordinator;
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

        /// <summary>
        /// Minimal memory simulation for the synchronization tests. Unknown player
        /// offsets fail the read, matching an unreadable game object.
        /// </summary>
        private sealed class SyncMemory
        {
            public const ulong ModuleBase = 0x100000;
            public const ulong PlayerBase = 0x200000;
            public const ulong CameraBase = 0x300000;

            public int Map = 35;
            public short X = 100;
            public short Y = 100;
            public bool InCity;
            public DateTime? FreshAt;
            public short FreshX = 100;
            public short FreshY = 100;
            public short VerticalLock = BotConstants.Camera.StationaryVerticalLock;
            public bool FailPointer;
            public bool FailMap;
            public bool FailPosition;
            public List<string> Events { get; } = new();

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

                if (address >= PlayerBase && address < PlayerBase + 0x2000)
                {
                    ulong offset = address - PlayerBase;
                    (short x, short y) position = FreshAt.HasValue && DateTime.UtcNow >= FreshAt.Value
                        ? (FreshX, FreshY)
                        : (X, Y);

                    return offset switch
                    {
                        BotConstants.MemoryOffsets.CurrentMap when !FailMap =>
                            Copy(buffer, BitConverter.GetBytes(Map), out bytesRead),
                        BotConstants.MemoryOffsets.X when !FailPosition =>
                            Copy(buffer, BitConverter.GetBytes(position.x), out bytesRead),
                        BotConstants.MemoryOffsets.Y when !FailPosition =>
                            Copy(buffer, BitConverter.GetBytes(position.y), out bytesRead),
                        BotConstants.MemoryOffsets.IsInCity =>
                            Copy(buffer, BitConverter.GetBytes(InCity ? 1 : 0), out bytesRead),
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
                    Events.Add($"Vertical:{VerticalLock}");
                    bytesWritten = 2;
                    return true;
                }
                return false;
            }
        }
    }
}
