using System;
using System.Collections.Generic;
using DriverScanTester.Models;
using DriverScanTester.Services;
using Xunit;

namespace DriverScanTester.Tests
{
    /// <summary>
    /// White (key 7) follows run speed for everyone. Only non-mages may also
    /// need red (key 6) for attack speed.
    /// </summary>
    public sealed class SpeedPotionClassTests
    {
        private const int Reserve = BotConstants.Repot.PotionSlotReserve;

        [Fact]
        public void Mage_UsesOnlyTheWhitePotion()
        {
            var plan = MovementSystem.PlanSpeedPotions(PlayerClass.Mage, 10, 10, true, true);

            Assert.False(plan.PressRed);
            Assert.True(plan.PressWhite);
        }

        [Fact]
        public void Mage_RedPotionCountNeverBlocksTheWhitePotion()
        {
            // A mage does not drink red pots, so a zero/one red count (the slot reserve)
            // must not suppress the white potion.
            Assert.True(MovementSystem.PlanSpeedPotions(PlayerClass.Mage, 0, 10, false, true).PressWhite);
            Assert.True(MovementSystem.PlanSpeedPotions(PlayerClass.Mage, Reserve, 10, false, true).PressWhite);
            Assert.False(MovementSystem.PlanSpeedPotions(PlayerClass.Mage, Reserve, 10, true, true).PressRed);
        }

        [Theory]
        [InlineData(Reserve)]
        [InlineData(0)]
        public void Mage_WhitePotionsAtReserveBlockTheRebuff(int whitePots)
        {
            var plan = MovementSystem.PlanSpeedPotions(PlayerClass.Mage, 50, whitePots, true, true);

            Assert.False(plan.PressRed);
            Assert.False(plan.PressWhite);
        }

        [Theory]
        [InlineData(PlayerClass.Knight)]
        [InlineData(PlayerClass.Archer)]
        [InlineData(PlayerClass.Spear)]
        [InlineData(PlayerClass.Unknown)]
        public void EveryOtherClass_KeepsBothPotions(PlayerClass playerClass)
        {
            var plan = MovementSystem.PlanSpeedPotions(playerClass, 10, 10, true, true);

            Assert.True(plan.PressRed);
            Assert.True(plan.PressWhite);
            Assert.Equal(new MovementSystem.SpeedPotionPlan(false, true),
                MovementSystem.PlanSpeedPotions(playerClass, 10, 10, false, true));
            Assert.Equal(new MovementSystem.SpeedPotionPlan(true, false),
                MovementSystem.PlanSpeedPotions(playerClass, 10, 10, true, false));
        }

        [Theory]
        [InlineData(PlayerClass.Knight)]
        [InlineData(PlayerClass.Archer)]
        [InlineData(PlayerClass.Spear)]
        [InlineData(PlayerClass.Unknown)]
        public void EveryOtherClass_ProtectsTheLastPotionAndPlansWhiteIndependently(PlayerClass playerClass)
        {
            Assert.Equal(new MovementSystem.SpeedPotionPlan(false, true),
                MovementSystem.PlanSpeedPotions(playerClass, Reserve, 10, true, true));
            Assert.Equal(new MovementSystem.SpeedPotionPlan(false, false),
                MovementSystem.PlanSpeedPotions(playerClass, 10, Reserve, true, true));
            Assert.Equal(new MovementSystem.SpeedPotionPlan(true, true, WhiteFirst: true),
                MovementSystem.PlanSpeedPotions(playerClass, Reserve + 1, Reserve + 1, true, true));
        }

        // ── class resolution (cached so one bad read cannot flip the behaviour) ──

        [Fact]
        public void ResolvePlayerClass_ReturnsTheClassReadFromMemory()
        {
            var memory = new Memory { ClassValue = BotConstants.PlayerClassIds.Mage };
            var rig = new Rig(memory.Create());

            Assert.Equal(PlayerClass.Mage, rig.ResolvePlayerClassForPotions());
        }

        [Fact]
        public void ResolvePlayerClass_KeepsTheLastConfirmedClassWhenTheReadFails()
        {
            var memory = new Memory { ClassValue = BotConstants.PlayerClassIds.Mage };
            var rig = new Rig(memory.Create());

            Assert.Equal(PlayerClass.Mage, rig.ResolvePlayerClassForPotions());

            memory.ClassValue = null; // transient unreadable sample
            Assert.Equal(PlayerClass.Mage, rig.ResolvePlayerClassForPotions());
            Assert.Equal(PlayerClass.Mage, rig.ResolvePlayerClassForPotions());
        }

        [Fact]
        public void ResolvePlayerClass_IsUnknownUntilAClassCanBeRead()
        {
            var memory = new Memory { ClassValue = null };
            var rig = new Rig(memory.Create());

            Assert.Equal(PlayerClass.Unknown, rig.ResolvePlayerClassForPotions());

            memory.ClassValue = BotConstants.PlayerClassIds.Spear;
            Assert.Equal(PlayerClass.Spear, rig.ResolvePlayerClassForPotions());
        }

        // ── white potion trigger: run speed ──

        [Theory]
        [InlineData(128)]
        [InlineData(179)]
        [InlineData(205)]
        public void MageTrigger_UsesAnyReadableSpeedForTheFirstComparison(byte speed)
        {
            var memory = new SpeedMemory { RunSpeed = speed };
            var combat = new CombatHandler(_ => { });

            Assert.True(combat.CheckRunSpeed(memory.Create()));
            Assert.Equal(speed, combat.LastRunSpeed);
        }

        [Fact]
        public void MageTrigger_UnreadableRunSpeedNeverSpamsTheWhitePotion()
        {
            var memory = new SpeedMemory { RunSpeedUnreadable = true };
            var combat = new CombatHandler(_ => { });

            Assert.False(combat.CheckRunSpeed(memory.Create()));
            Assert.Equal(0, combat.LastRunSpeed);
        }

        [Fact]
        public void MageTrigger_IsThrottledToTheSpeedPotionInterval()
        {
            GameMemoryService memory = new SpeedMemory().Create();
            var combat = new CombatHandler(_ => { });

            Assert.True(combat.CheckRunSpeed(memory));

            // The check is throttled even while waiting to make the first comparison.
            Assert.False(combat.CheckRunSpeed(memory));
            Assert.False(combat.CheckRunSpeed(memory));
        }

        [Fact]
        public void WhitePotionKeepsTheInitialTargetEvenWhenARefreshDoesNotRestoreIt()
        {
            GameMemoryService memory = new SpeedMemory { RunSpeed = 203 }.Create();
            memory.RecordWhitePotionSpeed(162, 203);
            memory.RecordWhitePotionSpeed(180, 180);
            Assert.False(new CombatHandler(_ => { }).CheckRunSpeed(memory));
            Assert.True(memory.ShouldUseWhitePotion(162));
            Assert.True(memory.ShouldUseWhitePotion(180));
            Assert.True(memory.ShouldUseWhitePotion(204));
            Assert.False(memory.ShouldUseWhitePotion(0));
        }

        [Fact]
        public void RunSpeedOffset_MatchesTheVerifiedLiveAddress()
        {
            Assert.Equal(0xEFAUL, BotConstants.MemoryOffsets.RunSpeed);
        }

        [Fact]
        public void GetRunSpeed_ReadsTheByteAtTheRunSpeedOffset()
        {
            const byte runSpeedValue = 0xB3;
            var memory = new SpeedMemory { RunSpeed = runSpeedValue };
            GameMemoryService service = memory.Create();

            Assert.Equal(runSpeedValue, service.GetRunSpeed());
            Assert.True(service.TryGetRunSpeed(out int runSpeed));
            Assert.Equal(runSpeedValue, runSpeed);
            Assert.Contains((PlayerBase + BotConstants.MemoryOffsets.RunSpeed, sizeof(byte)), memory.ReadRequests);
        }

        [Fact]
        public void GetRunSpeed_FailedReadIsZeroAndTryVariantReportsFailure()
        {
            var memory = new SpeedMemory { RunSpeedUnreadable = true };
            GameMemoryService service = memory.Create();

            Assert.Equal(0, service.GetRunSpeed());
            Assert.False(service.TryGetRunSpeed(out int runSpeed));
            Assert.Equal(0, runSpeed);
        }

        [Fact]
        public async Task RealPotionSendDefersBuffsButCanOverlapWeightDump()
        {
            var memory = new Memory().Create();
            var rig = new Rig(memory);
            using var pressed = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var sending = Task.Run(() =>
            {
                rig.OnPotion = key =>
                {
                    Assert.Equal(GameInput.VK_6, key);
                    pressed.Set();
                    Assert.True(resume.Wait(TimeSpan.FromSeconds(5)));
                };
                return rig.PressSpeedPotion(GameInput.VK_6, GameInput.SCAN_6);
            });

            try
            {
                Assert.True(pressed.Wait(TimeSpan.FromSeconds(5)));
                Assert.False(memory.TryReserveAutoBuffInput(out string? owner));
                Assert.Equal("a speed potion key press", owner);
                Assert.True(memory.TryReserveWeightDumpInput());
                memory.ReleaseWeightDumpInput();
                Assert.False(memory.TryReserveAutoBuffInput(out _));
                Assert.Equal(DateTime.MinValue, memory.LastSpeedPotionInputAt);
            }
            finally
            {
                resume.Set();
            }

            Assert.True(await sending);
            Assert.Equal(rig.Now, memory.LastSpeedPotionInputAt);
            Assert.True(memory.TryReserveWeightDumpInput());
            rig.Now = rig.Now.AddSeconds(1);
            rig.OnPotion = key => Assert.Equal(GameInput.VK_7, key);
            Assert.True(rig.PressSpeedPotion(GameInput.VK_7, GameInput.SCAN_7));
            Assert.Equal(rig.Now, memory.LastSpeedPotionInputAt);
            memory.ReleaseWeightDumpInput();

            Assert.True(memory.TryReserveAutoBuffInput(out _));
            rig.Now = rig.Now.AddSeconds(1);
            rig.OnPotion = _ => throw new InvalidOperationException("Input should be deferred.");
            Assert.False(rig.PressSpeedPotion(GameInput.VK_7, GameInput.SCAN_7));
            Assert.Equal(rig.Now.AddSeconds(-1), memory.LastSpeedPotionInputAt);
            memory.ReleaseAutoBuffInput();
        }

        private sealed class Rig : MovementSystem
        {
            public Rig(GameMemoryService memory) : base(memory, _ => { }, 5000, 5000,
                MovementPrecision.Medium, customPath: new List<Waypoint> {
                    new Waypoint(5000, 5000, MovementPrecision.Medium, BotMode.MoveAndAttack) },
                initialMode: BotMode.MoveAndAttack, loopPath: true,
                targetSafety: CombatSafetyFixtures.WithPresence(
                    () => 0, new StubCombatPlayerPresenceScanner())) { }

            public DateTime Now { get; set; } = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            public Action<byte>? OnPotion { get; set; }

            protected override DateTime AutoBuffNow => Now;
            protected override void SendSpeedPotionInput(byte key, byte scan) => OnPotion?.Invoke(key);
            protected override void SendSkillThreeKeyEvent(bool keyUp) { }
            protected override void SendSyntheticForwardKeyEvent(bool keyUp) { }
            protected override void SendSyntheticBackwardKeyEvent(bool keyUp) { }
        }

        private sealed class Memory
        {
            /// <summary>Class id stored at playerBase + 0xA9C; null = unreadable.</summary>
            public int? ClassValue = BotConstants.PlayerClassIds.Archer;

            public GameMemoryService Create()
            {
                GameMemoryService.ReadMemoryDelegate read =
                    (uint pid, ulong address, byte[] buffer, out uint count) =>
                    {
                        byte[]? value = address switch
                        {
                            0x489BC8 => BitConverter.GetBytes(0x100000UL),
                            0x100A9C => ClassValue.HasValue ? BitConverter.GetBytes(ClassValue.Value) : null,
                            _ => null
                        };

                        count = 0;
                        if (value == null || value.Length < buffer.Length) return false;

                        Buffer.BlockCopy(value, 0, buffer, 0, buffer.Length);
                        count = (uint)buffer.Length;
                        return true;
                    };

                GameMemoryService.WriteMemoryDelegate write =
                    (uint pid, ulong address, byte[] buffer, out uint count) => { count = 0; return false; };

                return new GameMemoryService(0, read, write, 0, 8, _ => { });
            }
        }

        private const ulong PlayerBase = 0x100000;

        /// <summary>
        /// Memory stub for the sorcerer run-speed trigger: player pointer + run-speed BYTE
        /// (+0xEFA) and attack speed (+0x47A), with an explicit unreadable switch.
        /// </summary>
        private sealed class SpeedMemory
        {
            public byte RunSpeed = 179;
            public bool RunSpeedUnreadable;

            public List<(ulong address, int length)> ReadRequests { get; } = new();

            public GameMemoryService Create()
            {
                GameMemoryService.ReadMemoryDelegate read =
                    (uint pid, ulong address, byte[] buffer, out uint count) =>
                    {
                        ReadRequests.Add((address, buffer.Length));
                        byte[]? value = address switch
                        {
                            0x489BC8 => BitConverter.GetBytes(PlayerBase),
                            PlayerBase + 0xEFA => RunSpeedUnreadable ? null : new[] { RunSpeed },
                            _ => null
                        };

                        count = 0;
                        if (value == null || value.Length < buffer.Length) return false;

                        Buffer.BlockCopy(value, 0, buffer, 0, buffer.Length);
                        count = (uint)buffer.Length;
                        return true;
                    };

                GameMemoryService.WriteMemoryDelegate write =
                    (uint pid, ulong address, byte[] buffer, out uint count) => { count = 0; return false; };

                return new GameMemoryService(0, read, write, 0, 8, _ => { });
            }
        }
    }
}
