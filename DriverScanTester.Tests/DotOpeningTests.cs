using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Services;
using DriverScanTester.ViewModels;
using Xunit;

namespace DriverScanTester.Tests
{
    /// <summary>
    /// Verifies the timed skill-4 hold and skill-3 handoff with a deterministic clock
    /// and recorded keyboard events.
    /// </summary>
    public sealed class DotOpeningTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private const int MonsterA = 700;
        private const int MonsterB = 701;
        private const int PlayerTargetId = 9_000_000;

        // ─────────────────────────── profile model / persistence ───────────────────────────

        [Fact]
        public void LegacyProfile_HasNoDotSettings_AndReadsDisabledWithoutCreatingEntries()
        {
            var profile = JsonSerializer.Deserialize<BotProfile>("""{"Name":"Legacy"}""")!;

            Assert.Empty(profile.DotOpeningByClass);

            foreach (PlayerClass playerClass in Enum.GetValues<PlayerClass>())
            {
                DotOpeningSettings settings = profile.GetDotOpeningSettings(playerClass);
                Assert.False(settings.Enabled);
                Assert.Equal(DotOpeningSettings.DefaultAttackDurationMs, settings.AttackDurationMs);
            }

            // Reading must not create or mutate entries.
            Assert.Empty(profile.DotOpeningByClass);
        }

        [Fact]
        public void ExistingProfileIntervalBecomesTheHoldDuration()
        {
            var settings = JsonSerializer.Deserialize<DotOpeningSettings>(
                """{"Enabled":true,"Skill4AttackCount":3,"AttackIntervalMs":3000}""")!;

            Assert.True(settings.Enabled);
            Assert.Equal(3000, settings.AttackDurationMs);
        }

        [Fact]
        public void MageAndArcherSettings_AreIndependent_AndSurviveJsonRoundTrip()
        {
            var profile = new BotProfile();
            DotOpeningSettings mage = profile.GetOrCreateDotOpeningSettings(PlayerClass.Mage);
            mage.Enabled = true;
            mage.AttackDurationMs = 650;

            DotOpeningSettings archer = profile.GetOrCreateDotOpeningSettings(PlayerClass.Archer);
            archer.Enabled = true;
            archer.AttackDurationMs = 1450;

            profile.DotOpeningByClass[PlayerClass.Knight] = new DotOpeningSettings { Enabled = true };

            var reloaded = JsonSerializer.Deserialize<BotProfile>(JsonSerializer.Serialize(profile))!;

            DotOpeningSettings reloadedMage = reloaded.GetDotOpeningSettings(PlayerClass.Mage);
            Assert.True(reloadedMage.Enabled);
            Assert.Equal(650, reloadedMage.AttackDurationMs);

            DotOpeningSettings reloadedArcher = reloaded.GetDotOpeningSettings(PlayerClass.Archer);
            Assert.True(reloadedArcher.Enabled);
            Assert.Equal(1450, reloadedArcher.AttackDurationMs);

            // Unsupported classes never resolve a stored entry, even if one exists.
            Assert.False(reloaded.GetDotOpeningSettings(PlayerClass.Knight).Enabled);
            Assert.False(reloaded.GetDotOpeningSettings(PlayerClass.Spear).Enabled);
            Assert.False(reloaded.GetDotOpeningSettings(PlayerClass.Unknown).Enabled);
        }

        [Fact]
        public void Validation_RejectsInvalidDurationsAndUnsupportedClasses()
        {
            var profile = new BotProfile();
            DotOpeningSettings mage = profile.GetOrCreateDotOpeningSettings(PlayerClass.Mage);
            mage.Enabled = true;
            mage.AttackDurationMs = 499;

            DotOpeningSettings archer = profile.GetOrCreateDotOpeningSettings(PlayerClass.Archer);
            archer.AttackDurationMs = 3001;

            profile.DotOpeningByClass[PlayerClass.Knight] = new DotOpeningSettings();
            profile.DotOpeningByClass[PlayerClass.Unknown] = new DotOpeningSettings();
            profile.DotOpeningByClass[PlayerClass.Spear] = null!;

            var loader = new BotProfileLoader(_ => { });
            var errors = loader.ValidateProfile(profile);

            Assert.Contains(errors, e => e.Contains("Mage DoT opening settings: attack duration"));
            Assert.Contains(errors, e => e.Contains("Archer DoT opening settings: attack duration"));
            Assert.Contains(errors, e => e.Contains("DoT opening: unsupported class Knight"));
            Assert.Contains(errors, e => e.Contains("DoT opening: unsupported class Unknown"));
            Assert.Contains(errors, e => e.Contains("DoT opening: unsupported class Spear"));
            Assert.Contains(errors, e => e.Contains("Spear DoT opening settings are missing"));
        }

        [Fact]
        public void Validation_AcceptsValidSettings()
        {
            var profile = new BotProfile();
            DotOpeningSettings mage = profile.GetOrCreateDotOpeningSettings(PlayerClass.Mage);
            mage.Enabled = true;
            mage.AttackDurationMs = 500;

            DotOpeningSettings archer = profile.GetOrCreateDotOpeningSettings(PlayerClass.Archer);
            archer.Enabled = false;
            archer.AttackDurationMs = 3000;

            var loader = new BotProfileLoader(_ => { });
            Assert.DoesNotContain(loader.ValidateProfile(profile), e => e.Contains("DoT opening"));
        }

        [Fact]
        public void Editor_ClassSelectionKeepsIndependentValues_AndRefreshesOnProfileChange()
        {
            var profile = new BotProfile();
            var editor = new ProfileEditorViewModel { CurrentProfile = profile };

            Assert.Equal(PlayerClass.Mage, editor.SelectedDotOpeningClass);
            Assert.False(editor.DotOpeningEnabled);
            Assert.False(editor.DotOpeningInputsEnabled);

            // Editing creates an independent configuration only for the selected class.
            editor.DotOpeningEnabled = true;
            editor.DotOpeningAttackDurationMs = 700;
            Assert.Single(profile.DotOpeningByClass);
            Assert.True(profile.GetDotOpeningSettings(PlayerClass.Mage).Enabled);
            Assert.False(profile.GetDotOpeningSettings(PlayerClass.Archer).Enabled);

            // The repot class selection and settings must stay untouched.
            Assert.Empty(profile.RepotSettingsByClass);
            Assert.Equal(PlayerClass.Unknown, editor.SelectedRepotClass);

            editor.SelectedDotOpeningClass = PlayerClass.Archer;
            Assert.False(editor.DotOpeningEnabled);

            editor.DotOpeningEnabled = true;
            editor.DotOpeningAttackDurationMs = 1500;

            editor.SelectedDotOpeningClass = PlayerClass.Mage;
            Assert.True(editor.DotOpeningEnabled);
            Assert.Equal(700, editor.DotOpeningAttackDurationMs);

            // Disabling only turns the inputs off visually; saved values are preserved.
            editor.DotOpeningEnabled = false;
            Assert.False(editor.DotOpeningInputsEnabled);
            Assert.Equal(700, editor.DotOpeningAttackDurationMs);
            editor.DotOpeningEnabled = true;

            // Loading another profile refreshes the whole section.
            var replacement = new BotProfile();
            DotOpeningSettings replacementArcher = replacement.GetOrCreateDotOpeningSettings(PlayerClass.Archer);
            replacementArcher.Enabled = false;
            replacementArcher.AttackDurationMs = 900;

            editor.CurrentProfile = replacement;
            editor.SelectedDotOpeningClass = PlayerClass.Archer;
            Assert.False(editor.DotOpeningEnabled);
            Assert.Equal(900, editor.DotOpeningAttackDurationMs);

            editor.SelectedDotOpeningClass = PlayerClass.Mage;
            Assert.False(editor.DotOpeningEnabled);
            Assert.Equal(DotOpeningSettings.DefaultAttackDurationMs, editor.DotOpeningAttackDurationMs);
        }

        // ─────────────────────────── controller state machine ───────────────────────────

        [Fact]
        public void Controller_StartsOnceOnTheFirstDropFromThePreviousValidManaSample()
        {
            var controller = new DotOpeningController(_ => { });
            DateTime start = new TestClock().Now;
            controller.BeginEncounter(MonsterA, PlayerClass.Mage, 500);
            controller.StartHold(start, manaBeforeKeyDown: 1400);

            controller.ObserveMana(start.AddMilliseconds(100), sampledMana: null);
            controller.ObserveMana(start.AddMilliseconds(400), sampledMana: 1400);
            controller.ObserveMana(start.AddMilliseconds(500), sampledMana: 1420);
            Assert.False(controller.CanSwitchToMainAttack(start.AddMilliseconds(600)));

            controller.ObserveMana(start.AddMilliseconds(800), sampledMana: 1410);
            controller.ObserveMana(start.AddMilliseconds(1100), sampledMana: 1390);
            Assert.False(controller.CanSwitchToMainAttack(start.AddMilliseconds(1299)));
            Assert.True(controller.CanSwitchToMainAttack(start.AddMilliseconds(1300)));
        }

        [Fact]
        public void Controller_FirstReadableManaIsABaselineAndZeroCanBeARealDrop()
        {
            var controller = new DotOpeningController(_ => { });
            DateTime start = new TestClock().Now;
            controller.BeginEncounter(MonsterA, PlayerClass.Mage, 500);
            controller.StartHold(start, manaBeforeKeyDown: null);

            controller.ObserveMana(start.AddMilliseconds(100), sampledMana: 10);
            Assert.False(controller.CanSwitchToMainAttack(start.AddMilliseconds(700)));
            controller.ObserveMana(start.AddMilliseconds(800), sampledMana: 0);
            Assert.True(controller.CanSwitchToMainAttack(start.AddMilliseconds(1300)));
        }

        [Fact]
        public void Controller_DirectTargetChange_DiscardsOldProgress()
        {
            var log = new LogSink();
            var controller = new DotOpeningController(log.Add);
            DateTime now = new TestClock().Now;
            controller.BeginEncounter(MonsterA, PlayerClass.Mage, 500);
            controller.StartHold(now, manaBeforeKeyDown: 1400);
            controller.ObserveMana(now, sampledMana: 1390);
            Assert.True(controller.CanSwitchToMainAttack(now.AddMilliseconds(500)));

            controller.BeginEncounter(MonsterB, PlayerClass.Archer, 900);
            Assert.Equal(MonsterB, controller.ActiveTargetId);
            Assert.Equal(PlayerClass.Archer, controller.ActiveClass);
            Assert.False(controller.CanSwitchToMainAttack(now.AddMilliseconds(500)));
            Assert.Contains(log.Snapshot(), l => l.Contains("Target changed 700 -> 701, new opening"));
        }

        // ─────────────────────────── integration: attack sequence ───────────────────────────

        [Theory]
        [InlineData(BotConstants.ActionValues.Attacking)]
        [InlineData(139)]
        [InlineData(BotConstants.ActionValues.AttackingNoWeapon)]
        public async Task SkillFourWaitsThroughApproachAndAnimationThenHoldsForThreeSecondsAfterManaDrops(byte attackAction)
        {
            var clock = new TestClock();
            var memory = new FakeMemory { Target = MonsterA };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 3000);

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down" }, rig.Events);

            clock.Advance(800);
            memory.Action = 127;
            memory.X += 2;
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down" }, rig.Events);

            clock.Advance(200);
            memory.Action = attackAction;
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));

            clock.Advance(2100);
            memory.X += 2;
            memory.Mana = 1420;
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down" }, rig.Events);

            clock.Advance(500);
            memory.Mana = 1410;
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            clock.Advance(2999);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down" }, rig.Events);

            clock.Advance(1);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down", "4-up", "3-down" }, rig.Events);
            Assert.True(rig.DotOpeningController.IsMainAttackActive);
        }

        [Theory]
        [InlineData(137, true, 2000, "Skill 4 attack not connecting", "RepositionAndRetry")]
        [InlineData(137, false, 10000, "Skill 4 position and mana unchanged", "Unstuck")]
        [InlineData(25, true, 1500, "Skill 4 attack input produced no animation", "RepositionAndRetry")]
        public async Task SkillFourUsesTheNormalWatchdogAndRecoversBeforeTryingSkillThree(
            byte action, bool manaReadable, int timeoutMs, string diagnostic, string recoveryAction)
        {
            var clock = new TestClock();
            var log = new LogSink();
            var memory = new FakeMemory { Target = MonsterA, Mana = manaReadable ? (short)1400 : null };
            var rig = CreateRig(memory, log);
            rig.AllowSpeedPotionBuff = false;
            rig.InternalRepotEnabled = false;
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            await rig.Update(CancellationToken.None);
            memory.Action = action;
            memory.Mana = manaReadable ? (short)1420 : null;
            clock.Advance(timeoutMs - 1);
            await rig.Update(CancellationToken.None);
            Assert.Equal(new[] { "4-down" }, rig.Events);

            clock.Advance(1);
            await rig.Update(CancellationToken.None);
            Assert.Equal(new[] { "4-down", "4-up" }, rig.Events);
            Assert.Contains(log.Snapshot(), line => line.Contains(diagnostic));
            Assert.Contains(log.Snapshot(), line => line.Contains($"{recoveryAction} (DoT opening)"));
            Assert.Contains(log.Snapshot(), line => line.Contains("starting standard unstuck"));
        }

        [Fact]
        public async Task ManaDropAtTheStallDeadlineStartsTheConfiguredHold()
        {
            var clock = new TestClock();
            var log = new LogSink();
            var memory = new FakeMemory { Target = MonsterA, Action = 137 };
            var rig = CreateRig(memory, log);
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 1000);

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            clock.Advance(1000);
            memory.Mana = 1420;
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            clock.Advance(1000);
            memory.Mana = 1414;
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down" }, rig.Events);

            clock.Advance(999);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down" }, rig.Events);

            clock.Advance(1);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down", "4-up", "3-down" }, rig.Events);
            Assert.Contains(log.Snapshot(), line => line.Contains("mana dropped 1420 -> 1414"));
            Assert.DoesNotContain(log.Snapshot(), line => line.Contains("attack not connecting"));
        }

        [Fact]
        public async Task ArcherUsesItsOwnIndependentSettings()
        {
            var clock = new TestClock();
            var memory = new FakeMemory { ClassId = BotConstants.PlayerClassIds.Archer, Target = MonsterA };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = new Dictionary<PlayerClass, DotOpeningSettings>
            {
                [PlayerClass.Mage] = new() { Enabled = true, AttackDurationMs = 500 },
                [PlayerClass.Archer] = new() { Enabled = true, AttackDurationMs = 900 }
            };

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            memory.Mana = 1390;
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));

            clock.Advance(899);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down" }, rig.Events);

            clock.Advance(1);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down", "4-up", "3-down" }, rig.Events);
        }

        [Fact]
        public async Task DisabledOrLegacyConfiguration_UsesOriginalSkill3Only()
        {
            var memory = new FakeMemory { ClassId = BotConstants.PlayerClassIds.Mage, Target = MonsterA };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningByClass = MageSettings(enabled: false, durationMs: 1000);

            Assert.False(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(0, rig.SkillFourPresses);
            Assert.False(rig.DotOpeningController.OwnsAttackSequence);

            // The original Attack branch then holds skill 3.
            Invoke(rig, "HoldSkillThree");
            Assert.Equal(1, rig.SkillThreePresses);
        }

        [Theory]
        [InlineData(BotConstants.PlayerClassIds.Knight)]
        [InlineData(BotConstants.PlayerClassIds.Spear)]
        public async Task KnightAndSpear_NeverPressSkill4(int classId)
        {
            var memory = new FakeMemory { ClassId = classId, Target = MonsterA };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 1000);

            Assert.False(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(0, rig.SkillFourPresses);
            Assert.False(rig.DotOpeningController.OwnsAttackSequence);
        }

        [Fact]
        public async Task UnknownOrUnreadableClass_NeverPressSkill4()
        {
            var memory = new FakeMemory { ClassId = null, Target = MonsterA };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            Assert.False(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(0, rig.SkillFourPresses);
            Assert.False(rig.DotOpeningController.OwnsAttackSequence);
        }

        [Fact]
        public async Task DirectTargetReplacement_StartsFreshOpeningForNewMonster()
        {
            var clock = new TestClock();
            var log = new LogSink();
            var memory = new FakeMemory { ClassId = BotConstants.PlayerClassIds.Mage, Target = MonsterA };
            var rig = CreateRig(memory, log);
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 600);

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            clock.Advance(600);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down" }, rig.Events);

            // Direct A → B replacement (no empty-target interval).
            memory.Target = MonsterB;
            clock.Advance(600);
            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));

            Assert.Equal(MonsterB, rig.DotOpeningController.ActiveTargetId);
            Assert.Equal(new[] { "4-down", "4-up", "4-down" }, rig.Events);
            Assert.Contains(log.Snapshot(), l => l.Contains("Target changed 700 -> 701, new opening"));
        }

        [Fact]
        public async Task SameMonsterAcrossRepeatedTicks_NeverRestartsTheOpening()
        {
            var clock = new TestClock();
            var memory = new FakeMemory { ClassId = BotConstants.PlayerClassIds.Mage, Target = MonsterA };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);

            // Repeated Attack/CombatWait evaluations for the same monster do not restart.
            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);

            clock.Advance(500);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down" }, rig.Events);
        }

        [Fact]
        public async Task NewTargetAfterKill_StartsNewOpening()
        {
            var clock = new TestClock();
            var log = new LogSink();
            var memory = new FakeMemory { ClassId = BotConstants.PlayerClassIds.Mage, Target = MonsterA };
            var rig = CreateRig(memory, log);
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);

            // The monster dies/loses selection while its opening is incomplete.
            memory.Target = 0;
            clock.Advance(300);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.False(rig.DotOpeningController.OwnsAttackSequence);
            Assert.Equal(1, rig.SkillFourReleases);
            Assert.Equal(1, rig.SkillFourPresses);
            Assert.Equal(0, rig.SkillThreePresses);
            Assert.Contains(log.Snapshot(), l => l.Contains("[DoT] Target=700, opening cancelled: target lost"));

            // The next acquired monster gets a completely fresh opening.
            memory.Target = MonsterB;
            clock.Advance(1000);
            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(MonsterB, rig.DotOpeningController.ActiveTargetId);
            Assert.Equal(2, rig.SkillFourPresses);
        }

        [Fact]
        public async Task MonsterDiesDuringOpening_ReleasesSkillFourWithoutPressingSkillThree()
        {
            var clock = new TestClock();
            var memory = new FakeMemory { ClassId = BotConstants.PlayerClassIds.Mage, Target = MonsterA };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);

            memory.Target = 0;
            clock.Advance(5000);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));

            Assert.Equal(1, rig.SkillFourPresses);
            Assert.Equal(0, rig.SkillThreePresses);
            Assert.False(rig.DotOpeningController.OwnsAttackSequence);
            Assert.Equal(1, rig.SkillFourReleases);
        }

        [Fact]
        public async Task TargetBecomingPlayer_NeverReceivesFurtherAttackInput()
        {
            var clock = new TestClock();
            var memory = new FakeMemory { ClassId = BotConstants.PlayerClassIds.Mage, Target = MonsterA };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);

            memory.Target = PlayerTargetId;
            clock.Advance(500);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));

            Assert.Equal(1, rig.SkillFourPresses);
            Assert.Equal(0, rig.SkillThreePresses);
            Assert.False(rig.DotOpeningController.OwnsAttackSequence);
            Assert.Equal(1, rig.SkillFourReleases);
        }

        [Fact]
        public async Task GroupingReleasesSkillFourAndResumesForTheRemainingDuration()
        {
            var clock = new TestClock();
            var memory = new FakeMemory { Target = MonsterA };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            memory.Mana = 1390;
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            clock.Advance(200);

            SetMobGroupingState(rig, MobGroupingState.GroupingMove);
            Invoke(rig, "StartMobGroupingMove", new MobGroupingDecision(MobGroupingDirective.StartMove));
            clock.Advance(2000);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down", "4-up" }, rig.Events);

            SetMobGroupingState(rig, MobGroupingState.Idle);
            Invoke(rig, "FinishMobGroupingOwnership", true, clock.Now);
            memory.Mana = 1410;
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            clock.Advance(299);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down", "4-up", "4-down" }, rig.Events);

            clock.Advance(1);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down", "4-up", "4-down", "4-up", "3-down" }, rig.Events);
        }

        [Fact]
        public async Task GroupingInterceptsInitialAttack_OpenerStillInitializesThroughCombatWait()
        {
            var clock = new TestClock();
            var memory = new FakeMemory { ClassId = BotConstants.PlayerClassIds.Mage, Target = MonsterA };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            // Grouping starts BEFORE the first Attack switch executes: the controller has not
            // been initialized yet, but the grouping resume flag is already armed.
            SetMobGroupingState(rig, MobGroupingState.GroupingMove);
            Invoke(rig, "StartMobGroupingMove", new MobGroupingDecision(MobGroupingDirective.StartMove));

            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(0, rig.SkillFourPresses);
            Assert.Equal(0, rig.SkillThreePresses);
            Assert.False(rig.DotOpeningController.OwnsAttackSequence);

            // Combat resumes through CombatWait: start the opener instead of holding skill 3.
            SetMobGroupingState(rig, MobGroupingState.Idle);
            Invoke(rig, "FinishMobGroupingOwnership", true, clock.Now);

            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);
            Assert.Equal(0, rig.SkillThreePresses);
            Assert.Equal(MonsterA, rig.DotOpeningController.ActiveTargetId);
        }

        [Fact]
        public async Task BotStopDuringOpening_StopsAllFurtherSkill4Input()
        {
            var clock = new TestClock();
            var memory = new FakeMemory { ClassId = BotConstants.PlayerClassIds.Mage, Target = MonsterA };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);

            rig.Stop();
            clock.Advance(2000);

            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);
            Assert.Equal(0, rig.SkillThreePresses);
            Assert.False(rig.DotOpeningController.OwnsAttackSequence);
            Assert.Equal(1, rig.SkillFourReleases);
        }

        [Fact]
        public async Task SwitchingToOnlyMoveDuringOpening_StopsSkill4()
        {
            var memory = new FakeMemory { ClassId = BotConstants.PlayerClassIds.Mage, Target = MonsterA };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);

            Assert.False(await rig.TryTickDotOpeningAsync(BotMode.OnlyMove, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);
            Assert.Equal(0, rig.SkillThreePresses);
            Assert.False(rig.DotOpeningController.OwnsAttackSequence);
            Assert.Equal(1, rig.SkillFourReleases);

            // Returning to the attack mode must not restart the interrupted opening for the
            // SAME monster; ordinary skill 3 continues instead.
            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);
            Assert.Equal(1, rig.SkillThreePresses);
        }

        [Fact]
        public async Task UnreadableLiveClassReleasesSkillFourAndFallsBackToSkillThree()
        {
            var memory = new FakeMemory { Target = MonsterA };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            memory.ClassId = null;
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down", "4-up", "3-down" }, rig.Events);

            memory.ClassId = BotConstants.PlayerClassIds.Mage;
            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(new[] { "4-down", "4-up", "3-down" }, rig.Events);
        }

        [Fact]
        public async Task RecoveryInterruption_BlocksRepeatedOpenersForTheSameMonster()
        {
            var clock = new TestClock();
            var log = new LogSink();
            var memory = new FakeMemory { ClassId = BotConstants.PlayerClassIds.Mage, Target = MonsterA };
            var rig = CreateRig(memory, log);
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);

            rig.BlockDotOpeningForRecovery("combat unstuck recovery");
            clock.Advance(5000);

            // The same stuck monster is reselected after recovery: ordinary skill 3, no loop
            // of fresh skill-4 openings.
            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);
            Assert.Equal(1, rig.SkillThreePresses);
            Assert.False(rig.DotOpeningController.OwnsAttackSequence);
            Assert.Equal(1, rig.SkillFourReleases);
            Assert.Contains(log.Snapshot(), l => l.Contains("Falling back to skill 3 for Target=700"));

            // A genuinely different monster still receives its own opening.
            memory.Target = MonsterB;
            clock.Advance(1000);
            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(2, rig.SkillFourPresses);
            Assert.Equal(MonsterB, rig.DotOpeningController.ActiveTargetId);
        }

        [Fact]
        public async Task Skill3Retry_IsSuppressedDuringOpening_AndWorksAfterOpening()
        {
            var clock = new TestClock();
            var memory = new FakeMemory { ClassId = BotConstants.PlayerClassIds.Mage, Target = MonsterA, Mana = 1400 };
            var rig = CreateRig(memory, new LogSink());
            rig.DotOpeningNowProvider = () => clock.Now;
            rig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            Assert.True(await rig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillFourPresses);

            Invoke(rig, "CheckAttackKeyRetry", CancellationToken.None);
            Assert.Equal(0, rig.SkillThreePresses);
            Assert.Equal(1, rig.SkillFourPresses);

            memory.Mana = 1390;
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            clock.Advance(500);
            Assert.True(await rig.TryTickDotOpeningAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(1, rig.SkillThreePresses);

            // Existing one-second skill-3 retry still applies after the opening.
            memory.Action = 25;
            AgeAttackRetry(rig);
            Invoke(rig, "CheckAttackKeyRetry", CancellationToken.None);
            Assert.Equal(2, rig.SkillThreePresses);
            Assert.Equal(1, rig.SkillFourPresses);
        }

        [Fact]
        public async Task NonExpRouteAndNonCombatMode_NeverPressSkill4()
        {
            var memory = new FakeMemory { ClassId = BotConstants.PlayerClassIds.Mage, Target = MonsterA };
            var nonExpRig = CreateRig(memory, new LogSink(), expHuntLoop: false);
            nonExpRig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);

            Assert.False(await nonExpRig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.MoveAndAttack, CancellationToken.None));
            Assert.Equal(0, nonExpRig.SkillFourPresses);

            var expRig = CreateRig(memory, new LogSink());
            expRig.DotOpeningByClass = MageSettings(enabled: true, durationMs: 500);
            Assert.False(await expRig.TryBeginOrResumeDotOpeningOnAttackAsync(BotMode.OnlyMove, CancellationToken.None));
            Assert.Equal(0, expRig.SkillFourPresses);
        }

        // ─────────────────────────── combat handler target identity ───────────────────────────

        [Fact]
        public void CombatHandler_SameMonster_DoesNotReturnAttackTwice()
        {
            var stub = new CombatMemory { Target = MonsterA };
            var safety = CombatSafetyFixtures.WithPresence(
                () => stub.Target, new StubCombatPlayerPresenceScanner());
            var handler = new CombatHandler(_ => { });
            GameMemoryService memory = stub.Create();

            Assert.Equal(CombatAction.Attack, Evaluate(handler, memory, safety));
            Assert.Equal(CombatAction.CombatWait, Evaluate(handler, memory, safety));
        }

        [Fact]
        public void CombatHandler_DirectMonsterReplacement_ReturnsAttackWhenDotIsCapable()
        {
            var stub = new CombatMemory { Target = MonsterA };
            var safety = CombatSafetyFixtures.WithPresence(
                () => stub.Target, new StubCombatPlayerPresenceScanner());
            var handler = new CombatHandler(_ => { });
            GameMemoryService memory = stub.Create();

            Assert.Equal(CombatAction.Attack, Evaluate(handler, memory, safety, dotOpeningCapable: true));
            Assert.Equal(CombatAction.CombatWait, Evaluate(handler, memory, safety, dotOpeningCapable: true));

            stub.Target = MonsterB;
            Assert.Equal(CombatAction.Attack, Evaluate(handler, memory, safety, dotOpeningCapable: true));
        }

        [Fact]
        public void CombatHandler_DirectMonsterReplacement_KeepsOriginalBehaviorWhenDotIsDisabled()
        {
            var stub = new CombatMemory { Target = MonsterA };
            var safety = CombatSafetyFixtures.WithPresence(
                () => stub.Target, new StubCombatPlayerPresenceScanner());
            var handler = new CombatHandler(_ => { });
            GameMemoryService memory = stub.Create();

            Assert.Equal(CombatAction.Attack, Evaluate(handler, memory, safety, dotOpeningCapable: false));
            stub.Target = MonsterB;
            Assert.Equal(CombatAction.CombatWait, Evaluate(handler, memory, safety, dotOpeningCapable: false));
        }

        [Fact]
        public void CombatHandler_ActiveDotOpeningDefersSkillThreeWatchdogsAndStillDetectsLostTarget()
        {
            var stub = new CombatMemory { Target = MonsterA, Action = 0 };
            var safety = CombatSafetyFixtures.WithPresence(
                () => stub.Target, new StubCombatPlayerPresenceScanner());
            var handler = new CombatHandler(_ => { });
            GameMemoryService memory = stub.Create();

            Assert.Equal(CombatAction.Attack, Evaluate(handler, memory, safety, dotOpeningCapable: true, dotOpeningActive: true));

            Backdate(handler, "_combatIdleStartTime", TimeSpan.FromSeconds(5));
            Assert.Equal(CombatAction.CombatWait, Evaluate(handler, memory, safety, dotOpeningCapable: true, dotOpeningActive: true));

            stub.Action = BotConstants.ActionValues.Attacking;
            Backdate(handler, "_lastManaChangeAt", TimeSpan.FromSeconds(5));
            Backdate(handler, "_lastMovementProgressAt", TimeSpan.FromSeconds(5));
            Assert.Equal(CombatAction.CombatWait, Evaluate(handler, memory, safety, dotOpeningCapable: true, dotOpeningActive: true));

            stub.Target = 0;
            Assert.Equal(CombatAction.TabAfterKill, Evaluate(handler, memory, safety, dotOpeningCapable: true, dotOpeningActive: true));
        }

        // ─────────────────────────── test rig ───────────────────────────

        private sealed class TestClock
        {
            public DateTime Now { get; private set; } =
                new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            public void Advance(int milliseconds) => Now = Now.AddMilliseconds(milliseconds);
        }

        private sealed class LogSink
        {
            private readonly object _gate = new();
            private readonly List<string> _lines = new();

            public void Add(string message)
            {
                lock (_gate) _lines.Add(message);
            }

            public IReadOnlyList<string> Snapshot()
            {
                lock (_gate) return _lines.ToList();
            }
        }

        private static Dictionary<PlayerClass, DotOpeningSettings> MageSettings(
            bool enabled, int durationMs) =>
            new()
            {
                [PlayerClass.Mage] = new DotOpeningSettings
                {
                    Enabled = enabled,
                    AttackDurationMs = durationMs
                }
            };

        private static DotOpeningRig CreateRig(
            FakeMemory memory,
            LogSink log,
            bool expHuntLoop = true,
            BotMode mode = BotMode.MoveAndAttack)
        {
            var rig = new DotOpeningRig(memory, log.Add, mode, expHuntLoop);
            return rig;
        }

        private sealed class DotOpeningRig : MovementSystem
        {
            private readonly List<string> _events = new();

            public DotOpeningRig(
                FakeMemory memory,
                Action<string> log,
                BotMode mode,
                bool expHuntLoop)
                : base(
                    memory.Create(),
                    log,
                    5000,
                    5000,
                    MovementPrecision.Medium,
                    customPath: new List<Waypoint>
                    {
                        new Waypoint(5000, 5000, MovementPrecision.Medium, mode)
                    },
                    initialMode: mode,
                    loopPath: true,
                    targetSafety: CombatSafetyFixtures.WithPresence(
                        () => memory.Target,
                        new StubCombatPlayerPresenceScanner()))
            {
                ExpHuntLoopMode = expHuntLoop;
            }

            public IReadOnlyList<string> Events => _events;
            public int SkillFourPresses => _events.Count(e => e == "4-down");
            public int SkillFourReleases => _events.Count(e => e == "4-up");
            public int SkillThreePresses => _events.Count(e => e == "3-down");

            protected override void SendSkillFourKeyEvent(bool keyUp) =>
                _events.Add(keyUp ? "4-up" : "4-down");

            protected override void SendSkillThreeKeyEvent(bool keyUp) =>
                _events.Add(keyUp ? "3-up" : "3-down");

            protected override void SendSyntheticForwardKeyEvent(bool keyUp) { }
            protected override void SendSyntheticBackwardKeyEvent(bool keyUp) { }

            // Tests never touch the desktop: the production implementation still runs the
            // real attack-start marker check before every first skill-4 press.
            protected override Task RunAttackStartPlayerMarkerCheck(CancellationToken token) =>
                Task.CompletedTask;
        }

        /// <summary>
        /// Game memory stub with a live class and selected-target id. An unreadable class
        /// (null) reproduces the "live class cannot be established" fallback.
        /// </summary>
        private sealed class FakeMemory
        {
            private const ulong ModuleBase = 0;
            private const ulong PlayerBase = 0x100000;

            public int? ClassId = BotConstants.PlayerClassIds.Mage;
            public int Target;
            public short? Mana = 1400;
            public short X = 5000;
            public short Y = 5000;
            public byte Action = 125;

            public GameMemoryService Create()
            {
                GameMemoryService.ReadMemoryDelegate read =
                    (uint pid, ulong address, byte[] buffer, out uint bytesRead) =>
                    {
                        bytesRead = 0;

                        if (address == ModuleBase + BotConstants.MemoryOffsets.PlayerPtr)
                            return Fill(buffer, BitConverter.GetBytes(PlayerBase), out bytesRead);

                        byte[]? value = address switch
                        {
                            PlayerBase + BotConstants.MemoryOffsets.TargetSelected =>
                                BitConverter.GetBytes(Target),
                            PlayerBase + BotConstants.MemoryOffsets.CurrentClassPlayer =>
                                ClassId.HasValue ? BitConverter.GetBytes(ClassId.Value) : null,
                            PlayerBase + BotConstants.MemoryOffsets.Mana =>
                                Mana is short mana ? BitConverter.GetBytes(mana) : null,
                            PlayerBase + BotConstants.MemoryOffsets.X =>
                                BitConverter.GetBytes(X),
                            PlayerBase + BotConstants.MemoryOffsets.Y =>
                                BitConverter.GetBytes(Y),
                            PlayerBase + BotConstants.MemoryOffsets.CurrentAction => [Action],
                            _ => null
                        };

                        if (value == null)
                            return false;

                        return Fill(buffer, value, out bytesRead);
                    };

                GameMemoryService.WriteMemoryDelegate write =
                    (uint pid, ulong address, byte[] buffer, out uint bytesWritten) =>
                    {
                        bytesWritten = 0;
                        return false;
                    };

                return new GameMemoryService(0, read, write, 0, 8, _ => { });
            }

            private static bool Fill(byte[] buffer, byte[] value, out uint bytesRead)
            {
                if (value.Length > buffer.Length)
                {
                    bytesRead = 0;
                    return false;
                }

                Buffer.BlockCopy(value, 0, buffer, 0, value.Length);
                bytesRead = (uint)value.Length;
                return true;
            }
        }

        /// <summary>Memory stub for the isolated <see cref="CombatHandler"/> tests.</summary>
        private sealed class CombatMemory
        {
            private const ulong ModuleBase = 0;
            private const ulong PlayerBase = 0x100000;

            public int Target;
            public byte Action = 39;

            public GameMemoryService Create()
            {
                GameMemoryService.ReadMemoryDelegate read =
                    (uint pid, ulong address, byte[] buffer, out uint bytesRead) =>
                    {
                        bytesRead = 0;

                        if (address == ModuleBase + BotConstants.MemoryOffsets.PlayerPtr)
                        {
                            byte[] player = BitConverter.GetBytes(PlayerBase);
                            Buffer.BlockCopy(player, 0, buffer, 0, player.Length);
                            bytesRead = (uint)player.Length;
                            return true;
                        }

                        byte[]? value = address switch
                        {
                            PlayerBase + BotConstants.MemoryOffsets.TargetSelected =>
                                BitConverter.GetBytes(Target),
                            PlayerBase + BotConstants.MemoryOffsets.Animation1 =>
                                BitConverter.GetBytes(0),
                            PlayerBase + BotConstants.MemoryOffsets.CurrentAction =>
                                new[] { Action },
                            PlayerBase + BotConstants.MemoryOffsets.Mana =>
                                BitConverter.GetBytes((short)1400),
                            _ => null
                        };

                        if (value == null)
                            return false;

                        Buffer.BlockCopy(value, 0, buffer, 0, value.Length);
                        bytesRead = (uint)value.Length;
                        return true;
                    };

                GameMemoryService.WriteMemoryDelegate write =
                    (uint pid, ulong address, byte[] buffer, out uint bytesWritten) =>
                    {
                        bytesWritten = 0;
                        return false;
                    };

                return new GameMemoryService(0, read, write, 0, 8, _ => { });
            }
        }

        private static CombatAction Evaluate(
            CombatHandler handler,
            GameMemoryService memory,
            CombatTargetSafety safety,
            bool dotOpeningCapable = false,
            bool dotOpeningActive = false)
            => handler.EvaluateCombatAction(
                memory,
                BotMode.MoveAndAttack,
                isUnstuckActive: false,
                currX: 10f,
                currY: 10f,
                targetSafety: safety,
                dotOpeningCapable: dotOpeningCapable,
                dotOpeningActive: dotOpeningActive);

        private static void Backdate(CombatHandler handler, string fieldName, TimeSpan amount)
        {
            FieldInfo field = typeof(CombatHandler).GetField(fieldName, PrivateInstance)
                ?? throw new InvalidOperationException($"Field {fieldName} not found.");
            DateTime current = (DateTime)field.GetValue(handler)!;
            if (current == DateTime.MinValue)
                current = DateTime.Now;
            field.SetValue(handler, current - amount);
        }

        private static void AgeAttackRetry(MovementSystem rig)
        {
            FieldInfo field = typeof(MovementSystem).GetField("_attackRetryStartedAt", PrivateInstance)
                ?? throw new InvalidOperationException("_attackRetryStartedAt not found.");
            field.SetValue(rig, DateTime.UtcNow.AddMilliseconds(-1100));
        }

        private static void SetMobGroupingState(MovementSystem rig, MobGroupingState state)
        {
            FieldInfo controllerField = typeof(MovementSystem)
                .GetField("_mobGroupingController", PrivateInstance)
                ?? throw new InvalidOperationException("_mobGroupingController not found.");
            object controller = controllerField.GetValue(rig)!;

            FieldInfo stateField = controller.GetType().GetField("_state", PrivateInstance)
                ?? throw new InvalidOperationException("MobGroupingController._state not found.");
            stateField.SetValue(controller, (int)state);
        }

        private static object? Invoke(object target, string methodName, params object?[] args)
        {
            for (Type? type = target.GetType(); type != null; type = type.BaseType)
            {
                MethodInfo? method = type.GetMethod(
                    methodName,
                    PrivateInstance | BindingFlags.DeclaredOnly);
                if (method != null)
                    return method.Invoke(target, args);
            }

            throw new InvalidOperationException($"Method {methodName} not found.");
        }
    }
}
