using System;
using System.Collections.Generic;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests
{
    /// <summary>
    /// Covers the money ("segel") read at <c>[Ares.exe + 0x489BC8] + 0xEBC</c>
    /// (lock-tool name: XMoneySegel, ValueType = CLong). The bot only observes the
    /// value: the balance read at profile start is the money zero point.
    /// </summary>
    public sealed class MoneySegelReadTests
    {
        private const uint Pid = 4343;
        private const int PointerSize = 4; // Ares.exe is a 32-bit client
        private const ulong ModuleBase = 0x400000;
        private const ulong PlayerBase = 0x2468A000;

        [Fact]
        public void SaleStatisticsDistinguishEmptySlotFromFailedRead()
        {
            var memory = new MemoryFixture();
            memory.SetPlayerBase(PlayerBase);
            ulong address = PlayerBase + (ulong)BotConstants.MemoryOffsets.SlotFirstSell + 6;
            memory.Set(address, new byte[] { 0 });
            var service = memory.CreateService();
            Assert.Equal(0, service.ReadSellSlotCountOrNull(0));
            memory.FailRead(address);
            Assert.Null(service.ReadSellSlotCountOrNull(0));
        }

        [Fact]
        public void LiveBalanceIncludesChangesBetweenSalesAndKeepsThemAcrossRestart()
        {
            var memory = new MemoryFixture();
            memory.SetPlayerBase(PlayerBase);
            var service = memory.CreateService();
            var stats = new BotStatisticsService(samplerEnabled: false);
            stats.BeginProfileMoney(service, 1000);
            stats.UpdateMoney(1200);
            memory.SetMoney(1350);
            stats.PollProfileMoney();
            Assert.Equal(350L, stats.MoneyChangeSinceProfileStart);
            memory.SetMoney(1300);
            stats.SampleMoney(service);
            stats.SampleMoney(service);
            stats.BeginProfileMoney(service, 1300);
            memory.FailRead(PlayerBase + BotConstants.MemoryOffsets.MoneySegel);
            stats.SampleMoney(service);
            Assert.Equal(300L, stats.MoneyChangeSinceProfileStart);
        }

        [Fact]
        public void LateReadAndStopFromOldProfileCannotOverwriteRestartedProfile()
        {
            var memory = new MemoryFixture();
            memory.SetPlayerBase(PlayerBase);
            memory.SetMoney(150);
            var old = memory.CreateService();
            var current = memory.CreateService();
            var stats = new BotStatisticsService(samplerEnabled: false);
            stats.BeginProfileMoney(old, 100);
            Assert.Equal(50L, stats.SampleMoney(old));
            memory.AfterBalanceRead = () => stats.BeginProfileMoney(current, null);
            Assert.Null(stats.SampleMoney(old));
            stats.EndProfileMoney(old);
            memory.SetMoney(900);
            Assert.Equal(50L, stats.SampleMoney(current));
            memory.SetMoney(920);
            Assert.Equal(70L, stats.SampleMoney(current));
            stats.EndProfileMoney(current);
            Assert.Null(stats.SampleMoney(current));
        }

        [Fact]
        public void NewerSaleSampleWinsOverPendingPollAndPortalReadsAreIgnored()
        {
            var memory = new MemoryFixture();
            memory.SetPlayerBase(PlayerBase);
            memory.SetMoney(110);
            var service = memory.CreateService();
            var stats = new BotStatisticsService(samplerEnabled: false);
            stats.BeginProfileMoney(service, 100);
            memory.AfterBalanceRead = () =>
            {
                memory.SetMoney(140);
                Assert.Equal(40L, stats.SampleMoney(service));
            };
            Assert.Null(stats.SampleMoney(service));
            Assert.True(service.TryBeginPortalTraversal());
            memory.SetMoney(0);
            Assert.Null(stats.SampleMoney(service));
            Assert.Equal(40L, stats.MoneyChangeSinceProfileStart);
            service.EndPortalTraversal();
            Assert.Equal(-100L, stats.SampleMoney(service));
        }

        [Fact]
        public void MoneySegelOffsetMatchesTheLockToolAddress()
        {
            Assert.Equal(0xEBCUL, BotConstants.MemoryOffsets.MoneySegel);
            Assert.Equal(0x489BC8UL, BotConstants.MemoryOffsets.PlayerPtr);
        }

        [Fact]
        public void TryReadMoneySegel_ReadsTheIntAtTheVerifiedPlayerOffset()
        {
            var memory = new MemoryFixture();
            memory.SetPlayerBase(PlayerBase);
            memory.SetMoney(4321);

            GameMemoryService service = memory.CreateService();

            Assert.True(service.TryReadMoneySegel(out int money));
            Assert.Equal(4321, money);
            Assert.Contains(
                (PlayerBase + BotConstants.MemoryOffsets.MoneySegel, sizeof(int)),
                memory.ReadRequests);
        }

        [Fact]
        public void TryReadMoneySegel_ReturnsTheLiveBalanceIncludingZero()
        {
            var memory = new MemoryFixture();
            memory.SetPlayerBase(PlayerBase);
            memory.SetMoney(0);

            Assert.True(memory.CreateService().TryReadMoneySegel(out int money));
            Assert.Equal(0, money);
        }

        [Fact]
        public void TryReadMoneySegel_FailedReadIsReportedAsFailureNotAsZero()
        {
            var memory = new MemoryFixture();
            memory.SetPlayerBase(PlayerBase);
            memory.SetMoney(999);
            memory.FailRead(PlayerBase + BotConstants.MemoryOffsets.MoneySegel);

            Assert.False(memory.CreateService().TryReadMoneySegel(out int money));
            Assert.Equal(0, money);
        }

        [Fact]
        public void TryReadMoneySegel_UnreadablePlayerPointerNeverReadsTheMoneyValue()
        {
            var memory = new MemoryFixture();
            memory.FailRead(ModuleBase + BotConstants.MemoryOffsets.PlayerPtr);

            Assert.False(memory.CreateService().TryReadMoneySegel(out int money));
            Assert.Equal(0, money);
            Assert.Single(memory.ReadRequests);
            Assert.Equal(
                (ModuleBase + BotConstants.MemoryOffsets.PlayerPtr, PointerSize),
                memory.ReadRequests[0]);
        }

        private sealed class MemoryFixture
        {
            private readonly Dictionary<ulong, byte[]> _memory = new();
            private readonly HashSet<ulong> _failedReads = new();

            public List<(ulong address, int length)> ReadRequests { get; } = new();
            public Action? AfterBalanceRead { get; set; }

            public void Set(ulong address, byte[] value) => _memory[address] = value;

            public void SetPlayerBase(ulong playerBase) =>
                Set(ModuleBase + BotConstants.MemoryOffsets.PlayerPtr, BitConverter.GetBytes((uint)playerBase));

            public void SetMoney(int value) =>
                Set(PlayerBase + BotConstants.MemoryOffsets.MoneySegel, BitConverter.GetBytes(value));

            public void FailRead(ulong address) => _failedReads.Add(address);

            public GameMemoryService CreateService()
            {
                GameMemoryService.ReadMemoryDelegate read =
                    (uint pid, ulong address, byte[] buffer, out uint bytesRead) =>
                    {
                        ReadRequests.Add((address, buffer.Length));
                        bytesRead = 0;
                        if (_failedReads.Contains(address) ||
                            !_memory.TryGetValue(address, out byte[]? value) ||
                            value.Length < buffer.Length)
                            return false;

                        Buffer.BlockCopy(value, 0, buffer, 0, buffer.Length);
                        bytesRead = (uint)buffer.Length;
                        if (address == PlayerBase + BotConstants.MemoryOffsets.MoneySegel)
                        {
                            var callback = AfterBalanceRead;
                            AfterBalanceRead = null;
                            callback?.Invoke();
                        }
                        return true;
                    };

                GameMemoryService.WriteMemoryDelegate write =
                    (uint pid, ulong address, byte[] buffer, out uint bytesWritten) =>
                    {
                        bytesWritten = 0;
                        return false;
                    };

                return new GameMemoryService(Pid, read, write, ModuleBase, PointerSize, _ => { });
            }
        }
    }
}
