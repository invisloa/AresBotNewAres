using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests
{
    public sealed class GoInsideCOT2Tests
    {
        [Theory]
        [InlineData(false, false, 144, true, false)]
        [InlineData(false, true, 144, false, false)]
        [InlineData(true, false, 149, true, false)]
        [InlineData(true, false, 150, false, false)]
        [InlineData(false, false, 144, true, true)]
        public async Task ConfirmsArrivalOnlyWithinFiveUnitsAfterOneWTap(
            bool startOnDestinationMap, bool cancelDuringTap, short postTapY, bool expectedSuccess, bool stallOnApproach)
        {
            const ulong moduleBase = 0x100000;
            const ulong playerBase = 0x200000;
            const ulong cameraBase = 0x300000;
            int map = startOnDestinationMap ? 37 : 36;
            short sourceY = 199;
            short destinationX = 69;
            short destinationY = 147;
            int yawBits = 0;
            short verticalLock = 0;
            int recoveryRequests = 0;
            bool portalWasActiveAtMovementStop = false;
            var wEvents = new List<bool>();
            var yawAtKeyDown = new List<int>();
            var pathStarts = new List<(short Y, int YawBits)>();
            var logMessages = new List<string>();
            Action? stopSimulatedW = null;
            var memory = new GameMemoryService(65002, Read, Write, moduleBase, 8, _ => { });
            using var camera = new WKeyCameraController(memory, Log);
            if (stallOnApproach)
            {
                WKeyCameraOwner simulatedW = camera.CreateOwner("Test movement", _ => { });
                Assert.True(camera.TryAcquireW(simulatedW));
                stopSimulatedW = () => camera.ReleaseW(simulatedW);
            }

            var runner = new PathRunnerService(memory, Log, wKeyCameraController: camera)
            {
                OnGameUnresponsiveDetected = _ => recoveryRequests++
            };
            var sync = new PositionSyncService(memory, Log, () => { });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var context = new OperationContext(
                memory, runner, new ItemSellerService(memory, Log), new BotProfile(),
                Log, () => { if (map == 36 && !stallOnApproach) map = 0; }, sync, camera, SendW);

            bool success = await new OperationRunnerService(context, Log)
                .RunOnceAsync("GoInsideCOT2", timeout.Token);

            Assert.Equal(expectedSuccess, success);
            Assert.Equal(!startOnDestinationMap, portalWasActiveAtMovementStop);
            PathRunStopReason expectedStop = startOnDestinationMap ? PathRunStopReason.None
                : stallOnApproach ? PathRunStopReason.MapTransition : PathRunStopReason.GameUnresponsive;
            Assert.Equal(expectedStop, runner.LastStopReason);
            Assert.Equal(0, recoveryRequests);
            Assert.Equal(0, camera.ActiveWOwnerCount);
            Assert.False(memory.IsPortalTraversalActive);
            Assert.Equal(!expectedSuccess, sync.HasPendingTransition);
            Assert.Equal(new[] { false, true }, wEvents);
            Assert.All(yawAtKeyDown, bits => Assert.Equal(1078677768, bits));
            if (stallOnApproach)
            {
                Assert.Equal(new[]
                {
                    ((short)199, 0),
                    ((short)199, BitConverter.SingleToInt32Bits(GeometryUtils.ConvertBearingToRadians(180))),
                    ((short)187, BitConverter.SingleToInt32Bits(GeometryUtils.ConvertBearingToRadians(0)))
                }, pathStarts);
                Assert.Contains(logMessages, line => line.Contains("final stop reason=NavigationStuck."));
                Assert.DoesNotContain(logMessages, line => line.StartsWith("[ReverseDiagonal]", StringComparison.Ordinal));
                Assert.DoesNotContain(logMessages, line => line.Contains("[Steering] A down") || line.Contains("[Steering] D down"));
            }
            if (expectedSuccess)
            {
                PlayerStateSnapshot validated = Assert.IsType<PlayerStateSnapshot>(sync.LastValidatedState);
                Assert.Equal(37, validated.Map);
                Assert.Equal(106, validated.X);
                Assert.Equal(postTapY, validated.Y);
            }

            void SendW(bool keyUp)
            {
                wEvents.Add(keyUp);
                if (!keyUp)
                {
                    yawAtKeyDown.Add(yawBits);
                    if (cancelDuringTap)
                        timeout.Cancel();
                }
                else if (!cancelDuringTap)
                {
                    destinationX = 106;
                    destinationY = postTapY;
                }
            }

            void Log(string message)
            {
                logMessages.Add(message);
                if (message.StartsWith("[ConnectionWatchdog]", StringComparison.Ordinal))
                {
                    portalWasActiveAtMovementStop = memory.IsPortalTraversalActive;
                    map = 37;
                }
                if (!stallOnApproach)
                    return;

                if (message.StartsWith("[Input] W down (StartMoving)", StringComparison.Ordinal))
                {
                    pathStarts.Add((sourceY, yawBits));
                    if (pathStarts.Count == 2)
                        sourceY = 187;
                    else if (pathStarts.Count == 3)
                        map = 37;
                }

                if (message.StartsWith("[GoInsideCOT2] Portal transition", StringComparison.Ordinal))
                {
                    portalWasActiveAtMovementStop = memory.IsPortalTraversalActive;
                    stopSimulatedW?.Invoke();
                }
            }

            bool Read(uint pid, ulong address, byte[] buffer, out uint bytesRead)
            {
                byte[]? value = address switch
                {
                    moduleBase + BotConstants.MemoryOffsets.PlayerPtr when map > 0 => BitConverter.GetBytes(playerBase),
                    moduleBase + BotConstants.MemoryOffsets.CameraPtr => BitConverter.GetBytes(cameraBase),
                    playerBase + BotConstants.MemoryOffsets.CurrentMap => BitConverter.GetBytes(map),
                    playerBase + BotConstants.MemoryOffsets.X => BitConverter.GetBytes(map == 36 ? (short)67 : destinationX),
                    playerBase + BotConstants.MemoryOffsets.Y => BitConverter.GetBytes(map == 36 ? sourceY : destinationY),
                    playerBase + BotConstants.MemoryOffsets.CurrentAction => new byte[] { 100 },
                    cameraBase + BotConstants.MemoryOffsets.CameraAngle => BitConverter.GetBytes(yawBits),
                    cameraBase + BotConstants.MemoryOffsets.CameraVerticalLockOffset => BitConverter.GetBytes(verticalLock),
                    _ => null
                };
                bytesRead = 0;
                if (value == null || value.Length != buffer.Length)
                    return false;

                value.CopyTo(buffer, 0);
                bytesRead = (uint)value.Length;
                return true;
            }

            bool Write(uint pid, ulong address, byte[] buffer, out uint bytesWritten)
            {
                if (address == cameraBase + BotConstants.MemoryOffsets.CameraAngle && buffer.Length == sizeof(int))
                    yawBits = BitConverter.ToInt32(buffer);
                else if (address == cameraBase + BotConstants.MemoryOffsets.CameraVerticalLockOffset && buffer.Length == sizeof(short))
                    verticalLock = BitConverter.ToInt16(buffer);
                else
                {
                    bytesWritten = 0;
                    return false;
                }

                bytesWritten = (uint)buffer.Length;
                return true;
            }
        }
    }
}
