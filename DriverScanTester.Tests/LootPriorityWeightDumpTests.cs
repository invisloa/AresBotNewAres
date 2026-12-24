using DriverScanTester;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests
{
    /// <summary>
    /// LOOT PRIORITY weight relief: before the weight-triggered town teleport the bot
    /// drinks surplus potions — white/red buff potions first, then mana down to 4, then
    /// HP down to 4 — preserving each stack's reserve.
    /// </summary>
    public sealed class LootPriorityWeightDumpTests
    {
        [Theory]
        [InlineData(5, 5, 2, 2, true)]
        [InlineData(5, 4, 1, 1, true)]
        [InlineData(4, 5, 1, 1, true)]
        [InlineData(4, 4, 2, 2, true)]
        [InlineData(4, 4, 1, 2, true)]
        [InlineData(4, 4, 2, 1, true)]
        [InlineData(4, 4, 1, 1, false)]
        [InlineData(0, 0, 0, 0, false)]
        public void DumpCanStartWhenThereIsUsableSurplus(
            int hp, int mana, int white, int red, bool expected)
        {
            var counts = new LootPriorityWeightDumpService.PotionCounts(hp, mana, white, red);
            Assert.Equal(expected, LootPriorityWeightDumpService.HasSurplus(counts));
        }


        [Fact]
        public async Task Dump_DrinksBuffsFirstThenAlternatesEqualStacks()
        {
            var simulation = new SimulatedPotions
            {
                HpPotions = 20,
                ManaPotions = 20,
                WhitePotions = 3,
                RedPotions = 3
            };
            var log = new List<string>();
            var service = new RecordingWeightDumpService(simulation, log.Add);

            var dumped = await service.TryDumpSurplusAsync(CancellationToken.None);

            Assert.Equal(WeightDumpResult.Consumed, dumped);
            Assert.Equal(1, simulation.WhitePotions);
            Assert.Equal(1, simulation.RedPotions);
            Assert.Equal(4, simulation.ManaPotions);
            Assert.Equal(4, simulation.HpPotions);

            Assert.Equal(new[] { "White", "Red", "White", "Red" }, service.Presses.Take(4));
            Assert.Equal(Enumerable.Range(0, 32).Select(i => i % 2 == 0 ? "Hp" : "Mana"), service.Presses.Skip(4));
            Assert.Contains(log, line => line.Contains("[WeightDump] Dump finished"));
            service.Presses.Clear();
            simulation.RedPotions = 2;
            Assert.Equal(WeightDumpResult.Consumed, await service.TryDumpSurplusAsync(CancellationToken.None));
            Assert.Equal("Red", Assert.Single(service.Presses));
            Assert.Equal(1, simulation.RedPotions);
            Assert.Equal(1, simulation.WhitePotions);
        }

        [Theory]
        [InlineData(1, 2, "Red")]
        [InlineData(2, 1, "White")]
        public async Task Dump_PreservesEachPotionReserveIndependently(int white, int red, string buffKey)
        {
            var simulation = new SimulatedPotions
            {
                HpPotions = 5,
                ManaPotions = 5,
                WhitePotions = white,
                RedPotions = red
            };
            var service = new RecordingWeightDumpService(simulation, _ => { });

            var dumped = await service.TryDumpSurplusAsync(CancellationToken.None);

            Assert.Equal(WeightDumpResult.Consumed, dumped);
            Assert.Equal(4, simulation.HpPotions);
            Assert.Equal(4, simulation.ManaPotions);
            Assert.Equal(1, simulation.WhitePotions);
            Assert.Equal(1, simulation.RedPotions);
            Assert.Equal(new[] { buffKey, "Hp", "Mana" }, service.Presses);
        }

        [Theory]
        [InlineData(12, 8, 1, 1, 3, "Hp,Hp,Mana")]
        [InlineData(8, 12, 1, 1, 3, "Mana,Mana,Hp")]
        [InlineData(8, 8, 1, 1, 2, "Hp,Mana")]
        [InlineData(12, 8, 1, 1, 1, "Hp")]
        [InlineData(12, 8, 3, 3, 1, "White")]
        [InlineData(12, 8, 3, 3, 2, "White,Red")]
        public async Task StopsAtFirstWeightBelowThreshold(int hp, int mana, int white, int red, int needed, string expected)
        {
            var simulation = new SimulatedPotions
            {
                HpPotions = hp, ManaPotions = mana, WhitePotions = white, RedPotions = red,
                WeightThreshold = hp + mana + white + red - needed + 1
            };
            var service = new RecordingWeightDumpService(simulation, _ => { });
            await service.TryDumpSurplusAsync(CancellationToken.None);
            Assert.Equal(expected.Split(','), service.Presses);
        }

        [Fact]
        public async Task Dump_WaitsForWhiteWhenAnEarlierRedCountUpdateArrivesFirst()
        {
            var simulation = new SimulatedPotions { WhitePotions = 3, RedPotions = 4, WeightThreshold = 13 };
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var whiteUpdateAt = DateTime.MaxValue;
            Action<string> log = _ => { };
            var service = new RecordingWeightDumpService(simulation.CreateMemory(log), log, () => now,
                (ms, _) =>
                {
                    now = now.AddMilliseconds(ms);
                    if (now >= whiteUpdateAt)
                    {
                        simulation.WhitePotions--;
                        whiteUpdateAt = DateTime.MaxValue;
                    }
                    return Task.CompletedTask;
                },
                key =>
                {
                    if (key == "White")
                    {
                        simulation.RedPotions--;
                        whiteUpdateAt = now.AddMilliseconds(200);
                    }
                    else
                    {
                        Assert.Equal("Red", key);
                        Assert.Equal(2, simulation.WhitePotions);
                        simulation.RedPotions--;
                    }
                }, simulation.WeightAtLimit);

            Assert.Equal(WeightDumpResult.Consumed, await service.TryDumpSurplusAsync(CancellationToken.None));
            Assert.Equal(new[] { "White", "Red" }, service.Presses);
            Assert.Equal(2, simulation.WhitePotions);
            Assert.Equal(2, simulation.RedPotions);
        }

        [Fact]
        public async Task Dump_DoesNotSpamBuffKeysThatConsumeNothing()
        {
            var simulation = new SimulatedPotions
            {
                HpPotions = 20,
                ManaPotions = 20,
                WhitePotions = 3,
                RedPotions = 3
            };
            var log = new List<string>();
            var service = new RecordingWeightDumpService(simulation, log.Add)
            {
                WhiteKeyConsumes = false,
                RedKeyConsumes = false
            };

            var dumped = await service.TryDumpSurplusAsync(CancellationToken.None);

            Assert.Equal(WeightDumpResult.Consumed, dumped);
            // Both buff keys are abandoned after the bounded stall count (3 presses each).
            Assert.Equal(3, service.Presses.Count(key => key == "Red"));
            Assert.Equal(3, service.Presses.Count(key => key == "White"));
            Assert.Equal(3, simulation.WhitePotions);
            Assert.Equal(3, simulation.RedPotions);
            // The drinkable stacks are still dumped to their keep values.
            Assert.Equal(4, simulation.ManaPotions);
            Assert.Equal(4, simulation.HpPotions);
            Assert.Contains(log, line => line.Contains("consumed nothing after 3 presses"));
        }

        [Fact]
        public async Task DumpLeavesKeySixForTheAssignedBuff()
        {
            var simulation = new SimulatedPotions { HpPotions = 10, ManaPotions = 10, WhitePotions = 3, RedPotions = 3 };
            var service = new RecordingWeightDumpService(simulation, _ => { });

            Assert.Equal(WeightDumpResult.Consumed,
                await service.TryDumpSurplusAsync(CancellationToken.None, reserveKeySix: true));
            Assert.DoesNotContain("Red", service.Presses);
            Assert.Equal(3, simulation.RedPotions);
            Assert.Equal(1, simulation.WhitePotions);
            Assert.Equal(4, simulation.ManaPotions);
            Assert.Equal(4, simulation.HpPotions);
        }

        [Fact]
        public async Task Dump_NeverDrinksTheLastBuffPotionOfEitherType()
        {
            var simulation = new SimulatedPotions
            {
                HpPotions = 20,
                ManaPotions = 20,
                WhitePotions = 3,
                RedPotions = 3
            };
            var log = new List<string>();
            // The white key consumes nothing (e.g. buff already active on that key).
            var service = new RecordingWeightDumpService(simulation, log.Add) { WhiteKeyConsumes = false };

            await service.TryDumpSurplusAsync(CancellationToken.None);

            Assert.Equal(3, simulation.WhitePotions);
            Assert.Equal(1, simulation.RedPotions);
            Assert.Equal(4, simulation.ManaPotions);
            Assert.Equal(4, simulation.HpPotions);
        }

        [Fact]
        public async Task Dump_AbortsWhenThePlayerAppearsInTheCity()
        {
            var simulation = new SimulatedPotions
            {
                InCity = true,
                HpPotions = 20,
                ManaPotions = 20,
                WhitePotions = 3,
                RedPotions = 3
            };
            var log = new List<string>();
            var service = new RecordingWeightDumpService(simulation, log.Add);

            var dumped = await service.TryDumpSurplusAsync(CancellationToken.None);

            Assert.Equal(WeightDumpResult.NoPotionConsumed, dumped);
            Assert.Empty(service.Presses);
            Assert.Contains(log, line => line.Contains("Player is in the city during the potion dump"));
        }

        // ── The dump must not run when the profile limit would repot right after it ──

        [Theory]
        [InlineData(0, 0, true)]
        [InlineData(2, 2, true)]
        [InlineData(3, 3, true)]
        [InlineData(4, 2, false)]
        [InlineData(2, 4, false)]
        [InlineData(10, 10, false)]
        public void DumpIsSkippedWhenTheProfilePotionLimitWouldRepotRightAfterIt(
            int minHpPotions, int minManaPotions, bool expected)
        {
            Assert.Equal(expected, LootPriorityWeightDumpService.IsDumpUseful(minHpPotions, minManaPotions));
        }

        [Fact]
        public async Task Dump_AbortsImmediatelyWhenThePlayerIsDead()
        {
            var simulation = new SimulatedPotions
            {
                HpValue = 0,
                HpPotions = 20,
                ManaPotions = 20,
                WhitePotions = 3,
                RedPotions = 3
            };
            var log = new List<string>();
            var service = new RecordingWeightDumpService(simulation, log.Add);

            var dumped = await service.TryDumpSurplusAsync(CancellationToken.None);

            Assert.Equal(WeightDumpResult.NoPotionConsumed, dumped);
            Assert.Empty(service.Presses);
            Assert.Contains(log, line => line.Contains("Player death detected during the buff potion dump"));
        }

        // ── Repot reason classification (only a pure weight trigger may dump) ──

        [Fact]
        public void WeightTrigger_IsReportedSeparatelyFromLowPotionTriggers()
        {
            var detector = new RepotDetectorService(_ => { })
            {
                MinHpPotions = 2,
                MinManaPotions = 2,
                MaxWeightValue = 1600,
                WeightRepotEnabled = true
            };

            Assert.Equal(RepotReason.Weight, detector.Diagnose(Snapshot(hpPotions: 40, manaPotions: 40, weight: 1600)));
            Assert.Equal(RepotReason.None, detector.Diagnose(Snapshot(hpPotions: 40, manaPotions: 40, weight: 1599)));
            // A low potion stock wins over the weight trigger — that repot must never dump.
            Assert.Equal(RepotReason.LowHpPotions, detector.Diagnose(Snapshot(hpPotions: 2, manaPotions: 40, weight: 1600)));
            Assert.Equal(RepotReason.LowManaPotions, detector.Diagnose(Snapshot(hpPotions: 40, manaPotions: 2, weight: 1600)));
        }

        [Fact]
        public void WeightTrigger_IsIgnoredWithoutLootPriority()
        {
            var detector = new RepotDetectorService(_ => { })
            {
                MinHpPotions = 2,
                MinManaPotions = 2,
                MaxWeightValue = 1600,
                WeightRepotEnabled = false
            };

            Assert.False(detector.IsWeightRepotNeeded(Snapshot(40, 40, 1600)));
            Assert.Equal(RepotReason.None, detector.Diagnose(Snapshot(40, 40, 1600)));
        }

        private static GameSnapshot Snapshot(int hpPotions, int manaPotions, int weight) =>
            new(0f, 0f, 1, 1, false, hp: 5000, mana: 5000,
                hpPotions: hpPotions, manaPotions: manaPotions,
                currentWeight: weight, maxWeight: 1631,
                whitePotions: 4, redPotions: 4);

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WeightDumpReleasesInputAfterAnExceptionOrCancellation(bool cancel)
        {
            var simulation = new SimulatedPotions { HpPotions = 5, ManaPotions = 5, WhitePotions = 2, RedPotions = 2 };
            GameMemoryService memory = simulation.CreateMemory(_ => { });
            DateTime pressTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            using var cts = new CancellationTokenSource();
            var service = new RecordingWeightDumpService(memory, _ => { }, () => pressTime, (_, token) =>
            {
                if (!cancel)
                    throw new InvalidOperationException("Injected wait failure.");

                cts.Cancel();
                return Task.FromCanceled(token);
            }, _ => simulation.WhitePotions--);

            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryDumpSurplusAsync(cts.Token));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.TryDumpSurplusAsync(cts.Token));

            Assert.Equal("White", Assert.Single(service.Presses));
            Assert.Equal(pressTime, memory.LastSpeedPotionInputAt);
            Assert.True(memory.TryReserveAutoBuffInput(out _));
            memory.ReleaseAutoBuffInput();
            Assert.True(memory.TryReserveWeightDumpInput());
            memory.ReleaseWeightDumpInput();
        }

        /// <summary>
        /// Potion-count simulation backed by a real <see cref="GameMemoryService"/> read
        /// delegate, so the service reads exactly what the game memory would report.
        /// </summary>
        internal sealed class SimulatedPotions
        {
            private const ulong ModuleBase = 0x100000;
            private const ulong PlayerBase = 0x200000;
            private const ulong PlayerRange = 0x2000;

            public short HpValue = 1000;
            public short ManaValue = 1000;
            public bool InCity;
            public int WeightThreshold = 0;
            public int WeightAtLimit()
            {
                int weight = HpPotions + ManaPotions + WhitePotions + RedPotions;
                return weight >= WeightThreshold ? weight : 0;
            }
            public int HpPotions = 4;
            public int ManaPotions = 4;
            public int WhitePotions = 1;
            public int RedPotions = 1;

            public GameMemoryService CreateMemory(Action<string> log)
                => new(0, Read, Write, ModuleBase, 8, log);

            private bool Read(uint pid, ulong address, byte[] buffer, out uint bytesRead)
            {
                bytesRead = 0;
                if (buffer.Length == 0)
                    return false;

                if (address == ModuleBase + BotConstants.MemoryOffsets.PlayerPtr)
                    return Copy(buffer, BitConverter.GetBytes(PlayerBase), out bytesRead);

                if (address < PlayerBase || address >= PlayerBase + PlayerRange)
                    return false;

                ulong offset = address - PlayerBase;
                byte[] value = offset switch
                {
                    BotConstants.MemoryOffsets.Hp => BitConverter.GetBytes(HpValue),
                    BotConstants.MemoryOffsets.Mana => BitConverter.GetBytes(ManaValue),
                    BotConstants.MemoryOffsets.IsInCity => BitConverter.GetBytes(InCity ? 1 : 0),
                    BotConstants.MemoryOffsets.MaxHp => BitConverter.GetBytes((short)2000),
                    BotConstants.MemoryOffsets.MaxMp => BitConverter.GetBytes((short)2000),
                    BotConstants.MemoryOffsets.InventorySlotHPCount => BitConverter.GetBytes((short)HpPotions),
                    BotConstants.MemoryOffsets.ManaPotionsCount => BitConverter.GetBytes((short)ManaPotions),
                    BotConstants.MemoryOffsets.WhitePotionsCount => BitConverter.GetBytes((short)WhitePotions),
                    BotConstants.MemoryOffsets.RedPotionsCount => BitConverter.GetBytes((short)RedPotions),
                    _ => Array.Empty<byte>()
                };
                return Copy(buffer, value, out bytesRead);
            }

            private static bool Write(uint pid, ulong address, byte[] buffer, out uint bytesWritten)
            {
                bytesWritten = (uint)buffer.Length;
                return true;
            }

            private static bool Copy(byte[] buffer, byte[] value, out uint bytesRead)
            {
                Array.Clear(buffer, 0, buffer.Length);
                int count = Math.Min(buffer.Length, value.Length);
                if (count > 0)
                    Array.Copy(value, buffer, count);
                bytesRead = (uint)buffer.Length;
                return true;
            }
        }

        /// <summary>
        /// Records drink keys and applies their simulated potion consumption.
        /// </summary>
        internal sealed class RecordingWeightDumpService : LootPriorityWeightDumpService
        {
            private readonly Func<DateTime> _clock;
            private readonly Action<string> _consume;

            public List<string> Presses { get; } = new();

            /// <summary>False simulates a white-potion key that cannot be consumed (buff active).</summary>
            public bool WhiteKeyConsumes { get; init; } = true;

            /// <summary>False simulates a red-potion key that cannot be consumed.</summary>
            public bool RedKeyConsumes { get; init; } = true;

            private sealed class TestClock
            {
                public DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

                public Task Delay(int milliseconds, CancellationToken token)
                {
                    token.ThrowIfCancellationRequested();
                    Now = Now.AddMilliseconds(milliseconds);
                    return Task.CompletedTask;
                }
            }

            internal RecordingWeightDumpService(SimulatedPotions simulation, Action<string> log)
                : this(simulation, log, new TestClock())
            {
            }

            private RecordingWeightDumpService(SimulatedPotions simulation, Action<string> log, TestClock clock)
                : base(simulation.CreateMemory(log), log, simulation.WeightAtLimit, clock.Delay)
            {
                _clock = () => clock.Now;
                _consume = key =>
                {
                    switch (key)
                    {
                        case "Hp" when simulation.HpPotions > 0:
                            simulation.HpPotions--;
                            break;
                        case "Mana" when simulation.ManaPotions > 0:
                            simulation.ManaPotions--;
                            break;
                        case "Red" when RedKeyConsumes && simulation.RedPotions > 0:
                            simulation.RedPotions--;
                            break;
                        case "White" when WhiteKeyConsumes && simulation.WhitePotions > 0:
                            simulation.WhitePotions--;
                            break;
                    }
                };
            }

            internal RecordingWeightDumpService(GameMemoryService memory, Action<string> log, Func<DateTime> clock,
                Func<int, CancellationToken, Task> delay, Action<string> consume, Func<int>? weightAtLimit = null)
                : base(memory, log, weightAtLimit ?? (() => memory.GetHpPotionCount() + memory.GetManaPotionCount() +
                    memory.GetRedPotionCount() + memory.GetWhitePotionCount()), delay)
            {
                _clock = clock;
                _consume = consume;
            }

            protected override DateTime UtcNow => _clock();
            protected override void PressHpPotion() => Press("Hp");
            protected override void PressManaPotion() => Press("Mana");
            protected override void PressRedPotion() => Press("Red");
            protected override void PressWhitePotion() => Press("White");

            private void Press(string key)
            {
                Presses.Add(key);
                _consume(key);
            }
        }
    }
}
