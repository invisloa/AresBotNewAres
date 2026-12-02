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
        [InlineData(false)]
        [InlineData(true)]
        public async Task PortalLoadingTapsWUntilPositionChangesOrTheOperationIsCancelled(bool cancelDuringTap)
        {
            const ulong moduleBase = 0x100000;
            const ulong playerBase = 0x200000;
            const ulong cameraBase = 0x300000;
            int map = 36;
            short destinationY = 120;
            int yawBits = 0;
            short verticalLock = 0;
            int recoveryRequests = 0;
            bool portalWasActiveAtMovementStop = false;
            var wEvents = new List<bool>();
            var yawAtKeyDown = new List<int>();
            var memory = new GameMemoryService(65002, Read, Write, moduleBase, 8, _ => { });
            using var camera = new WKeyCameraController(memory, Log);
            var runner = new PathRunnerService(memory, Log, wKeyCameraController: camera)
            {
                OnGameUnresponsiveDetected = _ => recoveryRequests++
            };
            var sync = new PositionSyncService(memory, Log, () => { });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var context = new OperationContext(
                memory, runner, new ItemSellerService(memory, Log), new BotProfile(),
                Log, () => { if (map == 36) map = 0; }, sync, camera, SendW);

            bool success = await new OperationRunnerService(context, Log)
                .RunOnceAsync("GoInsideCOT2", timeout.Token);

            Assert.Equal(!cancelDuringTap, success);
            Assert.True(portalWasActiveAtMovementStop);
            Assert.Equal(PathRunStopReason.GameUnresponsive, runner.LastStopReason);
            Assert.Equal(0, recoveryRequests);
            Assert.Equal(0, camera.ActiveWOwnerCount);
            Assert.False(memory.IsPortalTraversalActive);
            Assert.Equal(cancelDuringTap, sync.HasPendingTransition);
            Assert.Equal(cancelDuringTap ? new[] { false, true } : new[] { false, true, false, true }, wEvents);
            Assert.All(yawAtKeyDown, bits => Assert.Equal(1078677768, bits));
            if (!cancelDuringTap)
            {
                PlayerStateSnapshot validated = Assert.IsType<PlayerStateSnapshot>(sync.LastValidatedState);
                Assert.Equal(37, validated.Map);
                Assert.Equal(121, validated.Y);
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
                else if (wEvents.Count == 4)
                    destinationY++;
            }

            void Log(string message)
            {
                if (message.StartsWith("[ConnectionWatchdog]", StringComparison.Ordinal))
                {
                    portalWasActiveAtMovementStop = memory.IsPortalTraversalActive;
                    map = 37;
                }
            }

            bool Read(uint pid, ulong address, byte[] buffer, out uint bytesRead)
            {
                byte[]? value = address switch
                {
                    moduleBase + BotConstants.MemoryOffsets.PlayerPtr when map > 0 => BitConverter.GetBytes(playerBase),
                    moduleBase + BotConstants.MemoryOffsets.CameraPtr => BitConverter.GetBytes(cameraBase),
                    playerBase + BotConstants.MemoryOffsets.CurrentMap => BitConverter.GetBytes(map),
                    playerBase + BotConstants.MemoryOffsets.X => BitConverter.GetBytes((short)67),
                    playerBase + BotConstants.MemoryOffsets.Y => BitConverter.GetBytes(map == 36 ? (short)198 : destinationY),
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
