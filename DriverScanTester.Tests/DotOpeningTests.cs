using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DriverScanTester.Models;
using DriverScanTester.Services;
using DriverScanTester.Utils;
using DriverScanTester.ViewModels;
using Xunit;

namespace DriverScanTester.Tests
{
    /// <summary>
    /// Exercises profile compatibility and the combat update with a simulated client.
    /// </summary>
    public sealed class DotOpeningTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private const int MonsterA = 700;
        private const int MonsterB = 701;
        private const short ExpectedDotCameraDistance = 17030;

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
            Assert.Equal(4, settings.SkillKey);
            Assert.Equal(3000, settings.AttackDurationMs);
        }

        [Fact]
        public void MageArcherAndSpearmanSettings_AreIndependent_AndSurviveJsonRoundTrip()
        {
            var profile = new BotProfile();
            DotOpeningSettings mage = profile.GetOrCreateDotOpeningSettings(PlayerClass.Mage);
            mage.Enabled = true;
            mage.SkillKey = 3;
            mage.AttackDurationMs = 650;

            DotOpeningSettings archer = profile.GetOrCreateDotOpeningSettings(PlayerClass.Archer);
            archer.Enabled = true;
            archer.AttackDurationMs = 1450;

            Assert.False(profile.GetDotOpeningSettings(PlayerClass.Spear).Enabled);
            DotOpeningSettings spear = profile.GetOrCreateDotOpeningSettings(PlayerClass.Spear);
            spear.Enabled = true;
            spear.AttackDurationMs = 2100;

            profile.DotOpeningByClass[PlayerClass.Knight] = new DotOpeningSettings { Enabled = true };

            var reloaded = JsonSerializer.Deserialize<BotProfile>(JsonSerializer.Serialize(profile))!;

            DotOpeningSettings reloadedMage = reloaded.GetDotOpeningSettings(PlayerClass.Mage);
            Assert.True(reloadedMage.Enabled);
            Assert.Equal(3, reloadedMage.SkillKey);
            Assert.Equal(650, reloadedMage.AttackDurationMs);

            DotOpeningSettings reloadedArcher = reloaded.GetDotOpeningSettings(PlayerClass.Archer);
            Assert.True(reloadedArcher.Enabled);
            Assert.Equal(4, reloadedArcher.SkillKey);
            Assert.Equal(1450, reloadedArcher.AttackDurationMs);

            DotOpeningSettings reloadedSpear = reloaded.GetDotOpeningSettings(PlayerClass.Spear);
            Assert.True(reloadedSpear.Enabled);
            Assert.Equal(2100, reloadedSpear.AttackDurationMs);

            // Unsupported classes never resolve a stored entry, even if one exists.
            Assert.False(reloaded.GetDotOpeningSettings(PlayerClass.Knight).Enabled);
            Assert.False(reloaded.GetDotOpeningSettings(PlayerClass.Unknown).Enabled);
        }

        [Fact]
        public void Validation_RejectsInvalidKeysDurationsAndUnsupportedClasses()
        {
            var profile = new BotProfile();
            DotOpeningSettings mage = profile.GetOrCreateDotOpeningSettings(PlayerClass.Mage);
            mage.Enabled = true;
            mage.SkillKey = 5;
            mage.AttackDurationMs = 499;

            DotOpeningSettings archer = profile.GetOrCreateDotOpeningSettings(PlayerClass.Archer);
            archer.AttackDurationMs = 3001;

            profile.DotOpeningByClass[PlayerClass.Knight] = new DotOpeningSettings();
            profile.DotOpeningByClass[PlayerClass.Unknown] = new DotOpeningSettings();
            profile.DotOpeningByClass[PlayerClass.Spear] = null!;

            var loader = new BotProfileLoader(_ => { });
            var errors = loader.ValidateProfile(profile);

            Assert.Contains(errors, e => e.Contains("Mage DoT opening settings: attack duration"));
            Assert.Contains(errors, e => e.Contains("Mage DoT opening settings: skill key must be 3 or 4"));
            Assert.Contains(errors, e => e.Contains("Archer DoT opening settings: attack duration"));
            Assert.Contains(errors, e => e.Contains("DoT opening: unsupported class Knight"));
            Assert.Contains(errors, e => e.Contains("DoT opening: unsupported class Unknown"));
            Assert.DoesNotContain(errors, e => e.Contains("DoT opening: unsupported class Spear"));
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
            editor.DotOpeningSkillKey = 3;
            editor.DotOpeningAttackDurationMs = 700;
            Assert.Single(profile.DotOpeningByClass);
            Assert.True(profile.GetDotOpeningSettings(PlayerClass.Mage).Enabled);
            Assert.False(profile.GetDotOpeningSettings(PlayerClass.Archer).Enabled);

            // The repot class selection and settings must stay untouched.
            Assert.Empty(profile.RepotSettingsByClass);
            Assert.Equal(PlayerClass.Unknown, editor.SelectedRepotClass);

            editor.SelectedDotOpeningClass = PlayerClass.Archer;
            Assert.False(editor.DotOpeningEnabled);
            Assert.Equal(4, editor.DotOpeningSkillKey);

            editor.DotOpeningEnabled = true;
            editor.DotOpeningAttackDurationMs = 1500;

            editor.SelectedDotOpeningClass = PlayerClass.Mage;
            Assert.True(editor.DotOpeningEnabled);
            Assert.Equal(3, editor.DotOpeningSkillKey);
            Assert.Equal(700, editor.DotOpeningAttackDurationMs);

            // Disabling only turns the inputs off visually; saved values are preserved.
            editor.DotOpeningEnabled = false;
            Assert.False(editor.DotOpeningInputsEnabled);
            Assert.Equal(3, editor.DotOpeningSkillKey);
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
            Assert.Equal(4, editor.DotOpeningSkillKey);
            Assert.Equal(DotOpeningSettings.DefaultAttackDurationMs, editor.DotOpeningAttackDurationMs);
        }

        [Theory]
        [InlineData(1, 0)]
        [InlineData(2, 0)]
        [InlineData(5, 0)]
        [InlineData(5, 1)]
        [InlineData(14, 0)]
        public async Task SweepDotsEveryDistinctIdBeforeNormalAttack(int mobs, int returnIndex)
        {
            var client = new FakeClient();
            // Every mob has the same attack observations and differs only in the selected ID.
            int[] targets = Enumerable.Range(MonsterA, mobs).ToArray();
            client.TabResults.EnqueueAll(targets.Skip(1).Append(targets[returnIndex]));
            var rig = new DotOpeningRig(client);

            foreach (int target in targets)
            {
                await rig.FinishDoT(target);
                Assert.Empty(rig.SkillThreeTargets);
                Assert.True(rig.IsSweeping);
                await rig.SettleTab();
            }

            bool lastTargetStayedSelected = returnIndex == mobs - 1;
            if (lastTargetStayedSelected)
                await rig.SettleTab();

            Assert.Equal(targets, rig.SkillFourTargets);
            Assert.Equal(new[] { targets[returnIndex] }, rig.SkillThreeTargets);
            Assert.Equal(mobs + (lastTargetStayedSelected ? 1 : 0), rig.TabCount);
            Assert.Equal(mobs, rig.DottedCount);
            Assert.False(rig.IsSweeping);
            Assert.Equal(lastTargetStayedSelected ? targets.Append(targets[^1]) : targets, rig.TabSources);
        }

        [Fact]
        public async Task DotApproachBeyondWaypointRangeDoesNotReleaseTheResumedAttack()
        {
            var client = new FakeClient();
            using var rig = new DotOpeningRig(client, mode: BotMode.MoveAndAttackAndLoot);
            var waypoint = new Waypoint(5005, 5005, MovementPrecision.Medium, BotMode.MoveAndAttackAndLoot,
                attackDisengageDistance: 33);
            typeof(MovementSystem).GetField("_waypoints", PrivateInstance)!
                .SetValue(rig, new Queue<Waypoint>([waypoint]));

            await rig.Tick();
            client.X += 64;
            await rig.FinishDoT(MonsterA);
            await rig.SettleTab();
            await rig.SettleTab();
            Assert.True(rig.IsAttackKeyHeld);

            client.CastDot();
            await rig.Tick(100);

            Assert.True(rig.IsAttackKeyHeld);
            Assert.Equal(new[] { MonsterA }, rig.SkillThreeTargets);
            Assert.Equal(0, rig.MovementDowns);
            Assert.DoesNotContain(rig.Logs, line => line.Contains("[CombatGate] Overshoot"));
        }

        [Fact]
        public async Task UnchangedTabAfterSecondMobRetriesAndFindsTheThirdMob()
        {
            const int thirdMob = MonsterB + 1;
            var client = new FakeClient();
            client.TabResults.EnqueueAll([MonsterB, MonsterB, thirdMob, MonsterB]);
            using var rig = new DotOpeningRig(client);

            await rig.FinishDoT(MonsterA);
            await rig.SettleTab();
            await rig.FinishDoT(MonsterB);
            await rig.SettleTab();

            Assert.Empty(rig.SkillThreeTargets);
            Assert.Equal(new[] { MonsterA, MonsterB, MonsterB }, rig.TabSources);
            await rig.SettleTab();
            await rig.FinishDoT(thirdMob);
            await rig.SettleTab();

            Assert.Equal(new[] { MonsterA, MonsterB, thirdMob }, rig.SkillFourTargets);
            Assert.Equal(new[] { MonsterB }, rig.SkillThreeTargets);
            Assert.False(rig.IsSweeping);
        }

        [Theory]
        [InlineData(PlayerClass.Mage, BotConstants.ActionValues.Attacking)]
        [InlineData(PlayerClass.Spear, (byte)90)]
        [InlineData(PlayerClass.Spear, (byte)91)]
        public async Task SharedSkillThreeReleasesBeforeEachTabAndResumesNormalAttackAfterTheSweep(
            PlayerClass playerClass, byte attackAction)
        {
            var client = new FakeClient { Class = playerClass };
            int[] targets = [MonsterA, MonsterB, MonsterB + 1];
            client.TabResults.EnqueueAll(targets.Skip(1).Append(MonsterA));
            using var rig = new DotOpeningRig(client, durationMs: 1000);
            rig.DotOpeningByClass![playerClass].SkillKey = 3;

            await rig.Tick();
            for (int i = 0; i < targets.Length; i++)
            {
                Assert.Equal(targets[i], rig.SkillThreeTargets.Last());
                client.CastDot(attackAction);
                await rig.Tick(100);
                Assert.True(rig.DotOpeningController.CastConfirmed);
                await rig.Tick(1000);
                await rig.SettleTab();
                if (i < targets.Length - 1)
                {
                    // The previous swing can carry across Tab and spend more mana.
                    client.CastDot(attackAction);
                    await rig.Tick(100);
                    Assert.Equal(i + 1, rig.SkillThreeTargets.Count);
                    Assert.False(rig.DotOpeningController.CastConfirmed);
                    client.Action = BotConstants.ActionValues.IdleOrStuck1;
                    await rig.Tick(100);
                }
            }

            Assert.Equal(targets.Append(MonsterA), rig.SkillThreeTargets);
            Assert.Equal(targets, rig.TabSources);
            Assert.Equal(new[] { "3 down", "3 up", "Tab", "3 down", "3 up", "Tab", "3 down", "3 up", "Tab", "3 down" },
                rig.SkillThreeAndTabEvents);
            Assert.Empty(rig.SkillFourTargets);
            Assert.Equal(targets.Length, rig.DottedCount);
            Assert.False(rig.IsSweeping);
            Assert.DoesNotContain(rig.Logs, line => line.Contains("Starting combat recovery"));
        }

        [Fact]
        public async Task SharedSkillThreeRechecksSelectionAfterReleasingThePreviousTarget()
        {
            var client = new FakeClient();
            using var rig = new DotOpeningRig(client);
            rig.DotOpeningByClass![PlayerClass.Mage].SkillKey = 3;
            await rig.Tick();

            int finalTarget = MonsterB + 1;
            client.Target = MonsterB;
            rig.OnSkillThreeRelease = () => client.Target = finalTarget;
            await rig.Tick(100);

            Assert.Equal(new[] { "3 down", "3 up" }, rig.SkillThreeAndTabEvents);
            Assert.Equal(MonsterA, rig.DotOpeningController.ActiveTargetId);
            Assert.Equal(0, rig.DottedCount);

            await rig.Tick(100);
            Assert.Equal(new[] { MonsterA, finalTarget }, rig.SkillThreeTargets);
            Assert.Equal(finalTarget, rig.DotOpeningController.ActiveTargetId);
        }

        [Fact]
        public async Task CancellingSharedSkillThreeReleasesTheSweepKeyOnce()
        {
            var client = new FakeClient();
            using var rig = new DotOpeningRig(client);
            rig.DotOpeningByClass![PlayerClass.Mage].SkillKey = 3;

            await rig.Tick();
            rig.CancelDotOpening("test cancellation");
            rig.ReleaseCombatKeys();

            Assert.Equal(new[] { "3 down", "3 up" }, rig.SkillThreeAndTabEvents);
            Assert.Empty(rig.SkillFourTargets);
            Assert.False(rig.IsSweeping);
        }

        [Fact]
        public async Task DelayedTabCanReadOldIdEmptyAndUnavailableBeforeSelectingNewMob()
        {
            var client = new FakeClient();
            var rig = new DotOpeningRig(client);
            await rig.FinishDoT(MonsterA);
            await rig.Tick(100);
            Assert.Empty(rig.SkillThreeTargets);
            client.Target = 0;
            await rig.Tick(100);
            client.Target = null;
            await rig.Tick(100);
            client.Target = MonsterB;
            await rig.Tick(100);
            Assert.Single(rig.SkillFourTargets);
            await rig.Tick(100);
            Assert.Equal(new[] { MonsterA, MonsterB }, rig.SkillFourTargets);
            Assert.Equal(1, rig.TabCount);
            Assert.Equal(1, rig.DottedCount);
        }

        [Fact]
        public async Task ConfirmedManaSpendRegistersTheTargetAndTabWaitsForTheConfiguredHold()
        {
            var client = new FakeClient();
            var rig = new DotOpeningRig(client, durationMs: 1800);
            await rig.Tick();
            await rig.Tick(1000);
            Assert.Equal(0, rig.DottedCount);
            Assert.Equal(0, rig.TabCount);
            client.Mana += 5;
            await rig.Tick(100);
            client.CastDot();
            await rig.Tick(900); // mana at the existing startup deadline still confirms the cast
            await rig.Tick(1700);
            Assert.Equal(1, rig.DottedCount);
            Assert.Equal(0, rig.TabCount);
            await rig.Tick(100);
            Assert.Equal(1, rig.DottedCount);
            Assert.Equal(1, rig.TabCount);
        }

        [Fact]
        public async Task MidCastDeathRemembersTheConfirmedAttackAndAcquiresTheNextMob()
        {
            var client = new FakeClient();
            client.TabResults.EnqueueAll([MonsterB, MonsterB + 1, MonsterA]);
            var rig = new DotOpeningRig(client);
            await rig.FinishDoT(MonsterA);
            await rig.SettleTab();
            await rig.Tick();
            client.CastDot();
            await rig.Tick(100);
            client.Target = -1;
            await rig.Tick(100);
            Assert.Equal(2, rig.SkillFourReleases);
            Assert.Equal(2, rig.DottedCount);
            await rig.Tick(100);
            await rig.SettleTab();
            await rig.FinishDoT(MonsterB + 1);
            await rig.SettleTab();
            Assert.Equal(3, rig.DottedCount);
            Assert.Equal(new[] { MonsterA }, rig.SkillThreeTargets);
        }

        [Fact]
        public async Task DirectTargetReplacementDoesNotInheritAnInterruptedHold()
        {
            var client = new FakeClient();
            var rig = new DotOpeningRig(client);
            await rig.Tick();
            client.CastDot();
            await rig.Tick(100);
            await rig.Tick(300);
            client.Target = MonsterB;
            await rig.Tick(200);
            Assert.Equal(1, rig.DottedCount);
            Assert.Equal(new[] { MonsterA, MonsterB }, rig.SkillFourTargets);
            await rig.Tick(500);
            Assert.Equal(1, rig.DottedCount);
            client.CastDot();
            await rig.Tick(100);
            await rig.Tick(500);
            Assert.True(rig.DotOpeningController.IsDotted(MonsterB));
            Assert.True(rig.DotOpeningController.IsDotted(MonsterA));
        }

        [Fact]
        public async Task IdentityChangeDuringKeyReleaseKeepsOnlyTheConfirmedAttack()
        {
            var client = new FakeClient();
            var rig = new DotOpeningRig(client);
            await rig.Tick();
            client.CastDot();
            await rig.Tick(100);
            rig.OnSkillFourRelease = () => client.Target = MonsterB;
            await rig.Tick(500);
            Assert.True(rig.DotOpeningController.IsDotted(MonsterA));
            Assert.False(rig.DotOpeningController.IsDotted(MonsterB));
            Assert.Equal(0, rig.TabCount);
            await rig.Tick();
            Assert.Equal(new[] { MonsterA, MonsterB }, rig.SkillFourTargets);
        }

        [Fact]
        public async Task DottedTargetsStayDottedAcrossASelectionGapAndDirectReplacement()
        {
            var client = new FakeClient();
            client.TabResults.EnqueueAll([MonsterB, MonsterA]);
            var rig = new DotOpeningRig(client);
            await rig.FinishDoT(MonsterA);
            await rig.SettleTab();
            await rig.FinishDoT(MonsterB);
            await rig.SettleTab();

            client.Target = 0;
            await rig.Tick(100); // kill/selection gap
            Assert.Equal(2, rig.DottedCount);
            client.Target = MonsterB;
            await rig.Tick(100);
            Assert.Equal(new[] { MonsterA, MonsterB }, rig.SkillThreeTargets);
            Assert.Equal(new[] { MonsterA, MonsterB }, rig.SkillFourTargets);

            client.Target = MonsterB + 1;
            client.TabResults.Enqueue(MonsterB);
            await rig.FinishDoT(MonsterB + 1);
            await rig.SettleTab();
            Assert.Equal(3, rig.DottedCount);
            Assert.Equal(new[] { MonsterA, MonsterB, MonsterB }, rig.SkillThreeTargets);
            Assert.Equal(3, rig.TabCount);
        }

        [Theory]
        [InlineData(BotMode.MoveAndAttack)]
        [InlineData(BotMode.MoveAndAttackAndLoot)]
        public async Task PostKillTabSweepsNewMobsAndReusesPriorDots(BotMode mode)
        {
            const int newMob = MonsterB + 1;
            const int nextNewMob = MonsterB + 2;
            var client = new FakeClient();
            client.TabResults.EnqueueAll([MonsterB, MonsterA]);
            using var rig = new DotOpeningRig(client, mode: mode);
            using var loot = new LootSystem(client.CreateMemory(), rig.Logs.Add);
            bool useLoot = mode == BotMode.MoveAndAttackAndLoot;
            if (useLoot)
            {
                rig.DisableAllLootOverride = false;
                rig.LootSystemRef = loot;
            }

            await rig.FinishDoT(MonsterA);
            await rig.SettleTab();
            await rig.FinishDoT(MonsterB);
            await rig.SettleTab();
            Assert.Equal(new[] { MonsterA }, rig.SkillThreeTargets);

            await RetargetAfterKill(newMob);
            Assert.Equal(new[] { MonsterA, MonsterB, newMob }, rig.SkillFourTargets);
            Assert.Equal(new[] { MonsterA }, rig.SkillThreeTargets);
            Assert.Equal(3, rig.TabCount);
            client.TabResults.EnqueueAll([nextNewMob, newMob]);
            client.CastDot();
            await rig.Tick(100);
            await rig.Tick(499);
            Assert.Equal(new[] { MonsterA }, rig.SkillThreeTargets);
            await rig.Tick(1);
            await rig.SettleTab();
            Assert.Equal(new[] { MonsterA }, rig.SkillThreeTargets);
            Assert.Equal(4, rig.TabCount);
            await rig.FinishDoT(nextNewMob);
            await rig.SettleTab();
            Assert.Equal(new[] { MonsterA, newMob }, rig.SkillThreeTargets);
            Assert.Equal(5, rig.TabCount);

            await RetargetAfterKill(MonsterB);
            Assert.Equal(new[] { MonsterA, MonsterB, newMob, nextNewMob }, rig.SkillFourTargets);
            Assert.Equal(new[] { MonsterA, newMob, MonsterB }, rig.SkillThreeTargets);
            Assert.Equal(6, rig.TabCount);
            Assert.False(rig.IsSweeping);
            Assert.Equal(0, rig.MovementDowns);

            async Task RetargetAfterKill(int nextTarget)
            {
                client.Target = -1;
                client.TabResults.Enqueue(nextTarget);
                await rig.Tick(100);
                await rig.Tick(100);
                Assert.Contains(rig.Logs, line => line.Contains("Combat: TabAfterKill"));

                if (useLoot)
                {
                    long requestId = rig.LootBarrier.RequestId;
                    typeof(LootSystem).GetMethod("ServiceMandatoryLootRequest", PrivateInstance)!.Invoke(loot, [false]);
                    Assert.True(loot.TryGetMandatoryLootRequestStatus(requestId, out LootRequestStatus status));
                    Assert.Equal(LootRequestState.Deferred, status.State);
                    await rig.Tick(100); // The deferred request starts the close-mob search.
                }

                await rig.Tick(100); // TAB at the close-mob camera distance.
                await rig.Tick(100); // Process the selected monster.
                Assert.Equal(nextTarget, client.Target);
            }
        }

        [Fact]
        public async Task AnotherDottedMobCanDieWhileTheCurrentNormalAttackContinues()
        {
            var client = new FakeClient();
            client.TabResults.EnqueueAll([MonsterB, MonsterB]);
            var rig = new DotOpeningRig(client);
            await rig.FinishDoT(MonsterA);
            await rig.SettleTab();
            await rig.FinishDoT(MonsterB);
            await rig.SettleTab();
            await rig.SettleTab();

            // A expires off-target and never appears in the simulated cycle again.
            client.Mana--;
            await rig.Tick(100);
            Assert.Equal(2, rig.DottedCount);
            Assert.Equal(new[] { MonsterB }, rig.SkillThreeTargets);
            Assert.Equal(new[] { MonsterA, MonsterB }, rig.SkillFourTargets);
            Assert.True(rig.IsAttackKeyHeld);
            Assert.Equal(3, rig.TabCount);
        }

        [Fact]
        public async Task SettledEmptyTabClearsTheIdsAndAllowsAReusedIdInTheNextEncounter()
        {
            var client = new FakeClient();
            client.TabResults.Enqueue(0);
            var rig = new DotOpeningRig(client);
            Assert.True(rig.TryMoveForward());
            await rig.Tick();
            await rig.Tick(200);
            await rig.FinishDoT(MonsterA);
            await rig.Tick(100);
            Assert.True(rig.IsSweeping);
            Assert.Equal(1, rig.DottedCount);
            client.Target = null;
            await rig.Tick(1000);
            Assert.Equal(1, rig.DottedCount);
            client.Target = 0;
            await rig.SettleTab();
            Assert.False(rig.IsSweeping);
            Assert.Equal(0, rig.DottedCount);
            Assert.Equal(1, rig.TabCount);
            Assert.Empty(rig.SkillThreeTargets);

            Assert.True(rig.TryMoveForward());
            client.Target = MonsterA;
            await rig.Tick(100);
            await rig.Tick(200);
            Assert.True(rig.IsSweeping);
            Assert.Equal(new[] { MonsterA, MonsterA }, rig.SkillFourTargets);
        }

        [Fact]
        public async Task ExhaustedNormalCombatRetargetSearchResetsTheEncounter()
        {
            var client = new FakeClient();
            var rig = new DotOpeningRig(client);
            await rig.FinishDoT(MonsterA);
            await rig.SettleTab();
            await rig.SettleTab();
            client.Target = -1;
            await rig.Tick(100);
            Assert.Equal(1, rig.DottedCount);
            await rig.Tick(100);
            for (int i = 0; i < 12 && rig.DottedCount > 0; i++)
                await rig.Tick(100);
            Assert.Equal(0, rig.DottedCount);
            Assert.Contains(rig.Logs, line => line.Contains("no available targets after combat retarget search"));

            client.Target = MonsterA;
            await rig.Tick(100);
            Assert.True(rig.IsSweeping);
            Assert.Equal(new[] { MonsterA, MonsterA }, rig.SkillFourTargets);
        }

        [Fact]
        public async Task AFinishedEncounterDoesNotTakeOverASubsequentStationaryRouteTick()
        {
            var client = new FakeClient();
            using var rig = new DotOpeningRig(client);
            await rig.FinishDoT(MonsterA);
            await rig.SettleTab();
            await rig.SettleTab();
            Assert.False(rig.IsSweeping);
            Assert.NotEmpty(rig.SkillThreeTargets);

            rig.ReleaseCombatKeys();
            typeof(MovementSystem).GetField("_routeResyncPendingAfterCombat", PrivateInstance)!
                .SetValue(rig, false);
            client.Target = 0;

            var dotTick = typeof(MovementSystem).GetMethod("TryTickDotOpening", PrivateInstance)!;
            object?[] args = [BotMode.MoveAndAttack, 5000f, 5000f, CancellationToken.None, 0];
            Assert.False((bool)dotTick.Invoke(rig, args)!);
            Assert.Equal("None", typeof(MovementSystem).GetField("_combatRetargetCameraStage", PrivateInstance)!
                .GetValue(rig)!.ToString());
        }

        [Fact]
        public async Task PlayerSelectionsAreSkippedWithoutRouteMovement()
        {
            var client = new FakeClient();
            client.TabResults.EnqueueAll([9_000_000, MonsterB, MonsterA]);
            var rig = new DotOpeningRig(client);
            await rig.FinishDoT(MonsterA);
            await rig.SettleTab();
            await rig.SettleTab();
            await rig.FinishDoT(MonsterB);
            await rig.SettleTab();
            Assert.Equal(new[] { MonsterA, MonsterB }, rig.SkillFourTargets);
            Assert.Equal(3, rig.TabCount);
            Assert.Equal(new[] { MonsterA }, rig.SkillThreeTargets);
            Assert.Equal(2, rig.DottedCount);
            Assert.Equal(0, rig.MovementDowns);
            Assert.False(rig.IsSweeping);
        }

        [Fact]
        public async Task RepeatedRejectedSelectionKeepsPreviouslyAttackedIds()
        {
            const int playerId = 9_000_000;
            var client = new FakeClient();
            client.TabResults.EnqueueAll([playerId, playerId]);
            using var rig = new DotOpeningRig(client);

            await rig.FinishDoT(MonsterA);
            await rig.SettleTab();
            await rig.SettleTab();

            Assert.False(rig.IsSweeping);
            Assert.Equal(1, rig.DottedCount);
            client.Target = MonsterA;
            await rig.Tick(100);
            Assert.Equal(new[] { MonsterA }, rig.SkillFourTargets);
            Assert.Equal(new[] { MonsterA }, rig.SkillThreeTargets);
        }

        [Fact]
        public async Task SkillFourApproachAfterTabKeepsHoldingUntilTheCastCompletes()
        {
            var client = new FakeClient();
            client.TabResults.EnqueueAll([MonsterB, MonsterA]);
            using var rig = new DotOpeningRig(client);
            await rig.FinishDoT(MonsterA);
            await rig.SettleTab();
            Assert.Equal(new[] { MonsterA, MonsterB }, rig.SkillFourTargets);

            client.Action = BotConstants.ActionValues.RunningWeapon;
            client.X++;
            client.Mana--; // A delayed mana change while the client is still approaching B.
            await rig.Tick(1000);
            Assert.False(rig.DotOpeningController.CastConfirmed);
            client.Action = 127;
            client.X++;
            await rig.Tick(1000);
            client.X++;
            await rig.Tick(1000);

            Assert.True(rig.IsSweeping);
            Assert.Equal(1, rig.SkillFourReleases);
            Assert.Equal(1, rig.TabCount);
            Assert.Equal(1, rig.DottedCount);

            client.CastDot();
            await rig.Tick(100);
            client.Y++;
            await rig.Tick(499);
            Assert.Equal(1, rig.SkillFourReleases);
            Assert.Equal(1, rig.TabCount);
            await rig.Tick(1);
            await rig.SettleTab();

            Assert.Equal(new[] { MonsterA, MonsterB }, rig.SkillFourTargets);
            Assert.Equal(new[] { MonsterA }, rig.SkillThreeTargets);
            Assert.Equal(2, rig.SkillFourReleases);
            Assert.Equal(2, rig.TabCount);
            Assert.Equal(2, rig.DottedCount);
            Assert.Equal(0, rig.MovementDowns);
            Assert.DoesNotContain(rig.Logs, line => line.Contains("Skipping target"));
        }

        [Fact]
        public async Task TabbingDuringThePreviousCastDoesNotRegisterTheNextMobFromItsManaDrop()
        {
            var client = new FakeClient();
            client.TabResults.EnqueueAll([MonsterB, MonsterA]);
            using var rig = new DotOpeningRig(client);
            rig.OnSkillFourRelease = () => client.Action = 137;
            await rig.FinishDoT(MonsterA);
            rig.OnSkillFourRelease = null;
            await rig.SettleTab();
            Assert.Equal(new[] { MonsterA }, rig.SkillFourTargets);

            client.Mana--; // The previous target's animation and mana spend carry across Tab.
            await rig.Tick(140);
            Assert.Equal(new[] { MonsterA }, rig.SkillFourTargets);
            client.Action = 125;
            await rig.Tick(100);
            Assert.Equal(new[] { MonsterA, MonsterB }, rig.SkillFourTargets);
            client.Action = 127;
            client.Mana--;
            await rig.Tick(510);

            Assert.False(rig.DotOpeningController.CastConfirmed);
            Assert.Equal(1, rig.DottedCount);
            Assert.Equal(1, rig.SkillFourReleases);
            Assert.Equal(1, rig.TabCount);

            client.Action = 137;
            await rig.Tick(100);
            Assert.False(rig.DotOpeningController.CastConfirmed);
            client.CastDot(137);
            await rig.Tick(100);
            await rig.Tick(499);
            Assert.Equal(1, rig.TabCount);
            await rig.Tick(1);
            await rig.SettleTab();

            Assert.True(rig.DotOpeningController.IsDotted(MonsterB));
            Assert.Equal(new[] { MonsterA }, rig.SkillThreeTargets);
        }

        [Fact]
        public async Task ResidualMovementAfterWUpDoesNotSkipTheSelectedMob()
        {
            var client = new FakeClient { Action = 127 };
            using var rig = new DotOpeningRig(client, mode: BotMode.MoveAndAttackAndLoot);
            Assert.True(rig.TryMoveForward());

            await rig.Tick();
            Assert.True(rig.IsSweeping);
            Assert.True(rig.WUps > 0);
            Assert.Empty(rig.SkillFourTargets);

            client.X++;
            await rig.Tick(60);
            await rig.Tick(100);
            client.Y++;
            await rig.Tick(60);
            await rig.Tick(199);
            Assert.Empty(rig.SkillFourTargets);
            Assert.Equal(0, rig.TabCount);
            Assert.Equal(1, rig.MovementDowns);

            await rig.Tick(1);
            await rig.FinishDoT(MonsterA);
            await rig.SettleTab();
            await rig.SettleTab();

            Assert.Equal(new[] { MonsterA }, rig.SkillFourTargets);
            Assert.Equal(new[] { MonsterA }, rig.SkillThreeTargets);
            Assert.Equal(1, rig.DottedCount);
            Assert.Equal(1, rig.MovementDowns);
            Assert.DoesNotContain(rig.Logs, line => line.Contains("Skipping target"));
        }

        [Fact]
        public async Task StationarySweepOwnsCameraAndDisablesMovementAndWatchdogRecovery()
        {
            var client = new FakeClient();
            using var rig = new DotOpeningRig(client, sharedCamera: true);
            Assert.True(rig.TryMoveForward());
            int originalWDowns = rig.MovementDowns;
            await rig.Tick();
            Assert.True(rig.WUps > 0);
            Assert.True(rig.SUps > 0);
            Assert.True(rig.TurnUps > 0);
            Assert.Equal(ExpectedDotCameraDistance, client.Distance);
            Assert.Equal(BotConstants.Camera.StationaryVerticalLock, client.Vertical);
            Assert.False(rig.TryMoveForward());
            Assert.False(rig.Camera!.TryAcquireExternalCameraOwner(new object()));
            await rig.Tick(200);
            await rig.Tick(1000);
            Assert.True(rig.IsSweeping);
            Assert.Equal(originalWDowns, rig.MovementDowns);
            client.CastDot();
            await rig.Tick(100);
            await rig.Tick(500);
            Assert.Equal(ExpectedDotCameraDistance, client.Distance);
            Assert.Equal(BotConstants.Camera.StationaryVerticalLock, client.Vertical);
            await rig.SettleTab();
            await rig.SettleTab();
            Assert.False(rig.IsSweeping);
            Assert.True(rig.TryMoveForward());
            Assert.Equal(originalWDowns + 1, rig.MovementDowns);
        }

        [Theory]
        [InlineData(BotMode.MoveAndAttack, 25, 1500)]
        [InlineData(BotMode.MoveAndAttackAndLoot, 137, 2000)]
        public async Task StalledDotReleasesSkillAndTargetBeforeMoving(BotMode mode, byte action, int timeoutMs)
        {
            var client = new FakeClient();
            using var rig = new DotOpeningRig(client, mode: mode, sharedCamera: true);
            using var loot = new LootSystem(client.CreateMemory(), rig.Logs.Add, rig.Camera);
            rig.LootSystemRef = loot;
            int clicks = 0;
            rig.OnCenterClick = () =>
            {
                Assert.Equal(1, rig.SkillFourReleases);
                Assert.Equal(0, rig.MovementDowns);
                clicks++;
                client.Target = 0;
            };

            await rig.Tick();
            client.Action = action;
            await rig.Tick(timeoutMs - 1);
            Assert.Equal(0, clicks);
            await rig.Tick(1);
            Assert.Equal(1, clicks);
            Assert.False(rig.IsSweeping);
            Assert.True(loot.SuppressTargetCycle!());
            Assert.Equal(BotMode.OnlyMove, rig.CurrentMode);
            await rig.Tick();
            Assert.Equal(0, rig.TabCount);
            Assert.Empty(rig.SkillThreeTargets);
        }

        [Fact]
        public async Task UnreadableTargetAfterClickWaitsForConfirmedRelease()
        {
            var client = new FakeClient();
            using var rig = new DotOpeningRig(client);
            rig.OnCenterClick = () => client.Target = null;
            await rig.Tick();
            await rig.Tick((int)BotConstants.Combat.CombatManaStuckTimeoutMs);
            await rig.Tick();
            Assert.Equal(0, rig.MovementDowns);
            Assert.Equal(0, rig.TabCount);
            client.Target = 0;
            await rig.Tick();
            await rig.Tick();
            Assert.Equal(BotMode.OnlyMove, rig.CurrentMode);
            Assert.Contains(rig.Logs, line => line.Contains("Target release result: Cleared"));
            Assert.Equal(0, rig.TabCount);
        }

        [Fact]
        public async Task PersistentReadFailureDoesNotFreezeFailedAttackReturn()
        {
            var client = new FakeClient();
            using var rig = new DotOpeningRig(client);
            rig.OnCenterClick = () => client.Target = null;
            await rig.Tick();
            await rig.Tick((int)BotConstants.Combat.CombatManaStuckTimeoutMs);
            typeof(MovementSystem).GetField("_combatGateTargetReadDeadlineUtc", PrivateInstance)!
                .SetValue(rig, DateTime.UtcNow.AddSeconds(-1));
            await rig.Tick();
            Assert.Contains(rig.Logs, line => line.Contains("Target release FAILED"));
            await rig.Tick();
            Assert.Equal(BotMode.OnlyMove, rig.CurrentMode);
            Assert.Equal(0, rig.TabCount);
            Assert.True(rig.MovementDowns > 0, string.Join(Environment.NewLine, rig.Logs));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FailedAttackPreservesPendingPostKillScanAndWaitsForLoot(bool clickClearsTarget)
        {
            var client = new FakeClient();
            using var rig = new DotOpeningRig(client, mode: BotMode.MoveAndAttackAndLoot, sharedCamera: true);
            using var loot = new LootSystem(client.CreateMemory(), rig.Logs.Add, rig.Camera);
            rig.DisableAllLootOverride = false;
            rig.LootSystemRef = loot;
            if (clickClearsTarget)
                rig.OnCenterClick = () => client.Target = 0;
            typeof(MovementSystem).GetMethod("ArmMandatoryLootBarrier", PrivateInstance)!
                .Invoke(rig, [LootBarrierReason.PostKill]);
            long request = rig.LootBarrier.RequestId;
            typeof(LootSystem).GetMethod("ServiceMandatoryLootRequest", PrivateInstance)!.Invoke(loot, [true]);
            await rig.Tick();
            await rig.Tick((int)BotConstants.Combat.CombatManaStuckTimeoutMs);
            if (!clickClearsTarget)
                typeof(MovementSystem).GetField("_combatGateTargetReleaseRetryAtUtc", PrivateInstance)!
                    .SetValue(rig, DateTime.MinValue);
            await rig.Tick();

            Assert.Equal(BotMode.OnlyMove, rig.CurrentMode);
            Assert.Equal(BotMode.MoveAndAttackAndLoot, rig.CurrentLootMode);
            Assert.True(loot.TryGetMandatoryLootRequestStatus(request, out var status));
            Assert.Equal(LootRequestState.Deferred, status.State);
            Assert.Equal(request, rig.LootBarrier.RequestId);
            Assert.Equal(0, rig.MovementDowns);
            Assert.Equal(0, rig.TabCount);
            bool selected = loot.HasSelectedCombatMob(out bool ignored);
            Assert.Equal(!clickClearsTarget, ignored);
            typeof(LootSystem).GetMethod("ServiceMandatoryLootRequest", PrivateInstance)!.Invoke(loot, [selected]);
            Assert.True(loot.TryGetMandatoryLootRequestStatus(request, out status));
            Assert.Equal(LootRequestState.Running, status.State);
        }

        [Theory]
        [InlineData(25)]
        [InlineData(39)]
        public async Task FailedNormalAttackReleasesSkillBeforeClickAndBlocksTab(byte action)
        {
            var client = new FakeClient { Action = action };
            using var rig = new DotOpeningRig(client, enabled: false);
            int clicks = 0;
            rig.OnCenterClick = () =>
            {
                Assert.False(rig.IsAttackKeyHeld);
                clicks++;
                client.Target = 0;
            };
            await rig.Tick();
            Assert.True(rig.IsAttackKeyHeld);
            await rig.Tick();
            var combat = (CombatHandler)typeof(MovementSystem).GetField("_combatHandler", PrivateInstance)!
                .GetValue(rig)!;
            foreach (string field in new[] { "_attackInputAt", "_lastManaChangeAt", "_lastMovementProgressAt", "_combatIdleStartTime" })
                typeof(CombatHandler).GetField(field, PrivateInstance)!.SetValue(combat, DateTime.Now.AddSeconds(-5));

            await rig.Tick();
            Assert.True(clicks == 1, string.Join(Environment.NewLine, rig.Logs));
            Assert.Equal(BotMode.OnlyMove, rig.CurrentMode);
            await rig.Tick();
            Assert.Equal(0, rig.TabCount);
            Assert.Equal(new[] { "3 down", "3 up" }, rig.SkillThreeAndTabEvents);
        }

        [Fact]
        public async Task FailedDotStillLetsNavigationHandleAStall()
        {
            var client = new FakeClient { Action = 25, X = 5005, Y = 4980 };
            using var rig = new DotOpeningRig(client) { StopOnNavigationStuck = true };
            rig.OnCenterClick = () => client.Target = 0;
            await rig.Tick();
            await rig.Tick(1500);
            await rig.Tick();
            typeof(MovementSystem).GetField("_lastNavigationProgressTime", PrivateInstance)!
                .SetValue(rig, DateTime.UtcNow.AddSeconds(-16));
            await rig.Tick();

            Assert.Equal(new[] { MonsterA }, rig.SkillFourTargets);
            Assert.Empty(rig.SkillThreeTargets);
            Assert.Equal(0, rig.TabCount);
            Assert.True(rig.Logs.Any(line => line.Contains("[NavigationStall]")), string.Join(Environment.NewLine, rig.Logs));
        }

        [Fact]
        public async Task FailedAttackReturnsToAnchorThenWalksTwoThreeAndFourPointsWithoutTab()
        {
            var client = new FakeClient();
            using var rig = new DotOpeningRig(client, sharedCamera: true);
            var route = Enumerable.Range(0, 12).Select(i =>
                new Waypoint(4990 + i * 10, 4990 + i * 10, MovementPrecision.Medium, BotMode.MoveAndAttack)).ToList();
            typeof(MovementSystem).GetField("_initialPath", PrivateInstance)!.SetValue(rig, route);
            typeof(MovementSystem).GetField("_waypoints", PrivateInstance)!.SetValue(rig, new Queue<Waypoint>(route.Skip(1)));
            typeof(MovementSystem).GetField("_lastReachedWaypoint", PrivateInstance)!.SetValue(rig, route[0]);
            typeof(MovementSystem).GetField("_initialResyncDone", PrivateInstance)!.SetValue(rig, true);
            rig.OnCenterClick = () => client.Target = 0;
            var clock = new StallClock();
            var combat = new CombatHandler(rig.Logs.Add, clock);
            typeof(MovementSystem).GetField("_combatHandler", PrivateInstance)!.SetValue(rig, combat);
            int anchor = 0;
            foreach (int distance in new[] { 2, 3, 4 })
            {
                client.Target = MonsterA;
                client.X = client.Y = (short)(4995 + anchor * 10);
                await rig.Tick();
                await rig.Tick((int)BotConstants.Combat.CombatManaStuckTimeoutMs);
                Assert.Equal(BotMode.OnlyMove, rig.CurrentMode);
                for (int step = 0; step <= distance; step++)
                {
                    client.X = client.Y = (short)(4990 + (anchor + step) * 10);
                    await rig.Tick();
                    Assert.Equal(0, rig.TabCount);
                    Assert.Equal(step < distance ? BotMode.OnlyMove : BotMode.MoveAndAttack, rig.CurrentMode);
                }
                anchor += distance;
                if (distance == 3)
                {
                    Assert.True(combat.IsIgnoringStalledTarget(MonsterA));
                    clock.Now += TimeSpan.FromSeconds(59);
                    Assert.True(combat.IsIgnoringStalledTarget(MonsterA));
                    clock.Now += TimeSpan.FromSeconds(1);
                    Assert.False(combat.IsIgnoringStalledTarget(MonsterA));
                }
            }
        }

        [Fact]
        public async Task DistinctFailedTargetsRequestRepotAfterCompletedBacktrack()
        {
            var client = new FakeClient();
            using var rig = new DotOpeningRig(client, sharedCamera: true);
            var route = Enumerable.Range(0, 10).Select(i =>
                new Waypoint(4990 + i * 10, 4990 + i * 10, MovementPrecision.Medium, BotMode.MoveAndAttack)).ToList();
            typeof(MovementSystem).GetField("_initialPath", PrivateInstance)!.SetValue(rig, route);
            typeof(MovementSystem).GetField("_waypoints", PrivateInstance)!.SetValue(rig, new Queue<Waypoint>(route.Skip(1)));
            typeof(MovementSystem).GetField("_lastReachedWaypoint", PrivateInstance)!.SetValue(rig, route[0]);
            typeof(MovementSystem).GetField("_initialResyncDone", PrivateInstance)!.SetValue(rig, true);
            rig.OnCenterClick = () => client.Target = 0;

            for (int attempt = 0; attempt < 4; attempt++)
            {
                client.Target = attempt % 2 == 0 ? MonsterA : MonsterB;
                client.X = client.Y = (short)(4995 + attempt * 20);
                await rig.Tick();
                await rig.Tick((int)BotConstants.Combat.CombatManaStuckTimeoutMs);
                if (attempt == 3)
                    break;
                Assert.False(rig.IsWaypointRepotRequested);
                // On the second distinct target, the legacy retreat goes one bend farther.
                for (int step = attempt == 1 ? -1 : 0; step <= 2; step++)
                {
                    client.X = client.Y = (short)(4990 + attempt * 20 + step * 10);
                    await rig.Tick();
                }
                Assert.Equal(BotMode.MoveAndAttack, rig.CurrentMode);
            }

            Assert.True(rig.IsWaypointRepotRequested, string.Join(Environment.NewLine, rig.Logs));
            Assert.Equal(1, rig.StuckScreenshots);
            Assert.Equal(0, rig.TabCount);
        }

        [Fact]
        public async Task ReturnAtFinalWaypointRestoresStandbyCombatMode()
        {
            var client = new FakeClient { Target = null, X = 5005, Y = 5005 };
            using var rig = new DotOpeningRig(client, sharedCamera: true);
            rig.OnCenterClick = () => client.Target = 0;
            await rig.Tick();
            int tabsBeforeAttack = rig.TabCount;
            client.Target = MonsterA;
            await rig.Tick();
            await rig.Tick((int)BotConstants.Combat.CombatManaStuckTimeoutMs);
            Assert.Equal(BotMode.OnlyMove, rig.CurrentMode);
            await rig.Tick();
            Assert.Equal(BotMode.MoveAndAttack, rig.CurrentMode);
            Assert.Equal(tabsBeforeAttack, rig.TabCount);
        }

        private sealed class StallClock : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
            public override DateTimeOffset GetUtcNow() => Now;
        }

        [Fact]
        public void CombatManaStallRequiresTwoTargetsAndClearsBacktrackAfterManaProgress()
        {
            var recovery = new CombatManaStallRecovery();
            Assert.False(recovery.RecordStalledAttack(MonsterA));
            for (int i = 0; i < 3; i++)
            {
                recovery.RecordReposition(1);
                Assert.False(recovery.RecordStalledAttack(MonsterA));
            }
            Assert.Equal(0, recovery.Repositions);
            Assert.Equal(1, recovery.StalledTargets);

            recovery.RecordReposition(2);
            Assert.True(recovery.RecordStalledAttack(MonsterB));
            Assert.Equal(2, recovery.StalledTargets);
            recovery.CompleteBacktrack();
            Assert.True(recovery.BacktrackCompleted);
            Assert.Equal(0, recovery.StalledTargets);
            recovery.ResetObservations();
            Assert.True(recovery.BacktrackCompleted);
            recovery.Reset();
            Assert.False(recovery.BacktrackCompleted);
            Assert.Equal(0, recovery.Repositions);
            Assert.Equal(0, recovery.StalledTargets);

            Assert.False(recovery.RecordStalledAttack(MonsterB));
            for (int i = 0; i < 3; i++)
                recovery.RecordReposition(2);
            Assert.False(recovery.RecordStalledAttack(MonsterB));
            Assert.Equal(1, recovery.StalledTargets);
            Assert.True(recovery.RecordStalledAttack(MonsterA));
        }

        [Fact]
        public async Task SweepDefersLootInputUntilCameraAndCombatOwnershipAreReleased()
        {
            var client = new FakeClient();
            using var rig = new DotOpeningRig(client, sharedCamera: true);
            var loot = new LootSystem(client.CreateMemory(), rig.Logs.Add, rig.Camera);
            rig.DisableAllLootOverride = false;
            rig.LootSystemRef = loot;

            await rig.FinishDoT(MonsterA);
            Assert.False(loot.TryReserveInputForAutoBuff());
            await rig.SettleTab();
            await rig.SettleTab();
            Assert.True(loot.TryReserveInputForAutoBuff());
            loot.ReleaseInputForAutoBuff();
        }

        [Theory]
        [InlineData("death")]
        [InlineData("map")]
        [InlineData("character")]
        [InlineData("profile")]
        [InlineData("disabled")]
        [InlineData("cancellation")]
        [InlineData("stop")]
        [InlineData("reattach")]
        public async Task DiscardedCombatContextClearsDottedIdsAndReleasesInput(string change)
        {
            var client = new FakeClient();
            client.TabResults.Enqueue(MonsterB);
            using var rig = new DotOpeningRig(client, sharedCamera: true);
            if (change == "map")
                rig.ExpectedMap = client.Map;
            await rig.FinishDoT(MonsterA);
            await rig.SettleTab();
            Assert.True(rig.IsSweeping);
            Assert.Equal(1, rig.DottedCount);
            Assert.Equal(2, rig.SkillFourTargets.Count);

            switch (change)
            {
                case "death":
                    client.Hp = 0;
                    await rig.Tick(100);
                    break;
                case "map":
                    client.Map++;
                    for (int i = 0; i < BotConstants.Delays.MapTransitionStableReadCount; i++)
                        await rig.Tick(100);
                    Assert.True(rig.IsMapRouteInvalidated);
                    break;
                case "character":
                    client.PlayerAddress += 0x10000;
                    client.Target = 0;
                    await rig.Tick(100);
                    break;
                case "profile":
                    rig.DotOpeningByClass = Settings();
                    break;
                case "disabled":
                    rig.DotOpeningByClass![PlayerClass.Mage].Enabled = false;
                    await rig.Tick(100);
                    break;
                case "cancellation":
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Update(new CancellationToken(true)));
                    break;
                case "stop":
                case "reattach":
                    rig.Stop();
                    var newClient = new FakeClient();
                    if (change == "stop")
                        newClient.ProcessId = client.ProcessId;
                    var restarted = new DotOpeningRig(newClient);
                    await restarted.Tick();
                    Assert.Equal(new[] { MonsterA }, restarted.SkillFourTargets);
                    break;
            }

            Assert.Equal(0, rig.DottedCount);
            Assert.False(rig.IsSweeping);
            Assert.Equal(2, rig.SkillFourReleases);
            var cameraOwner = new object();
            Assert.True(rig.Camera!.TryAcquireExternalCameraOwner(cameraOwner));
            rig.Camera.ReleaseExternalCameraOwner(cameraOwner);
        }

        [Theory]
        [InlineData(PlayerClass.Mage, true, true, BotMode.MoveAndAttack, true, false)]
        [InlineData(PlayerClass.Archer, true, true, BotMode.MoveAndAttack, true, false)]
        [InlineData(PlayerClass.Mage, true, true, BotMode.MoveAndAttackAndLoot, true, false)]
        [InlineData(PlayerClass.Mage, false, true, BotMode.MoveAndAttack, false, true)]
        [InlineData(PlayerClass.Archer, false, true, BotMode.MoveAndAttack, false, true)]
        [InlineData(PlayerClass.Knight, true, true, BotMode.MoveAndAttack, false, true)]
        [InlineData(PlayerClass.Spear, true, true, BotMode.MoveAndAttack, true, false)]
        [InlineData(PlayerClass.Spear, false, true, BotMode.MoveAndAttack, false, true)]
        [InlineData(PlayerClass.Unknown, true, true, BotMode.MoveAndAttack, false, true)]
        [InlineData(PlayerClass.Mage, true, false, BotMode.MoveAndAttack, true, false)]
        [InlineData(PlayerClass.Archer, true, false, BotMode.MoveAndAttackAndLoot, true, false)]
        [InlineData(PlayerClass.Archer, true, false, BotMode.OnlyMove, false, false)]
        [InlineData(PlayerClass.Mage, true, true, BotMode.OnlyMove, false, false)]
        public async Task ConfiguredCombatClassesRunTheSweepOnPathAndExpWaypoints(PlayerClass playerClass, bool enabled,
            bool exp, BotMode mode, bool useDot, bool useNormal)
        {
            var client = new FakeClient { Class = playerClass };
            var rig = new DotOpeningRig(client, enabled: enabled, mode: mode);
            rig.ExpHuntLoopMode = exp;
            await rig.Tick();

            Assert.Equal(useDot ? 1 : 0, rig.SkillFourTargets.Count);
            Assert.Equal(useNormal ? 1 : 0, rig.SkillThreeTargets.Count);
            Assert.Equal(useDot, client.Distance == ExpectedDotCameraDistance);
        }

        private static Dictionary<PlayerClass, DotOpeningSettings> Settings(bool enabled = true, int durationMs = 500) => new()
        {
            [PlayerClass.Mage] = new() { Enabled = enabled, AttackDurationMs = durationMs },
            [PlayerClass.Archer] = new() { Enabled = enabled, AttackDurationMs = durationMs },
            [PlayerClass.Knight] = new() { Enabled = true },
            [PlayerClass.Spear] = new() { Enabled = enabled, AttackDurationMs = durationMs }
        };

        private sealed class DotOpeningRig : MovementSystem, IDisposable
        {
            private DateTime _now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            private readonly FakeClient _client;
            public readonly List<int> SkillFourTargets = new();
            public readonly List<int> SkillThreeTargets = new();
            public readonly List<string> SkillThreeAndTabEvents = new();
            public readonly List<int> TabSources = new();
            public readonly List<string> Logs;
            public readonly WKeyCameraController? Camera;
            public Action? OnSkillFourRelease;
            public Action? OnSkillThreeRelease;
            public Action? OnForwardDown;
            public Action? OnCenterClick;
            private (int X, int Y) _cursor;
            public int TabCount => TabSources.Count;
            public int SkillFourReleases;
            public int MovementDowns;
            public int WUps;
            public int SUps;
            public int TurnUps;
            public int StuckScreenshots;
            public bool IsSweeping => DotOpeningController.IsOpeningActive;
            public int DottedCount => DotOpeningController.DottedTargetCount;

            public DotOpeningRig(FakeClient client, bool enabled = true, int durationMs = 500,
                BotMode mode = BotMode.MoveAndAttack, bool sharedCamera = false)
                : this(client, client.CreateMemory(), new List<string>(), enabled, durationMs, mode, sharedCamera) { }

            private DotOpeningRig(FakeClient client, GameMemoryService memory, List<string> logs,
                bool enabled, int durationMs, BotMode mode, bool sharedCamera)
                : this(client, memory, logs, enabled, durationMs, mode,
                    sharedCamera ? new WKeyCameraController(memory, logs.Add) : null) { }

            private DotOpeningRig(FakeClient client, GameMemoryService memory, List<string> logs,
                bool enabled, int durationMs, BotMode mode, WKeyCameraController? camera)
                : base(memory, logs.Add, 5005, 5005, initialMode: mode, wKeyCameraController: camera,
                    targetSafety: CombatSafetyFixtures.WithPresence(() => client.Target ?? 0,
                        new StubCombatPlayerPresenceScanner()))
            {
                _client = client;
                Camera = camera;
                Logs = logs;
                ExpHuntLoopMode = true;
                InternalRepotEnabled = false;
                AllowSpeedPotionBuff = false;
                DisableAllLootOverride = true;
                DotOpeningByClass = Settings(enabled, durationMs);
                DotOpeningNowProvider = () => _now;
            }

            public Task Tick(int elapsedMs = 0)
            {
                _now = _now.AddMilliseconds(elapsedMs);
                return Update(CancellationToken.None);
            }

            public async Task FinishDoT(int target)
            {
                if (!SkillFourTargets.Contains(target))
                    await Tick();
                Assert.True(SkillFourTargets.LastOrDefault() == target, string.Join(Environment.NewLine, Logs));
                _client.CastDot();
                await Tick(100);
                await Tick(500);
            }

            public async Task SettleTab()
            {
                await Tick(100);
                await Tick(100);
            }

            public bool TryMoveForward() => (bool)typeof(MovementSystem)
                .GetMethod("TryStartMoving", PrivateInstance)!.Invoke(this, null)!;

            public void Dispose()
            {
                Stop();
                Camera?.Dispose();
            }

            protected override bool IsGameClientForegroundForRecovery() => true;
            protected override bool TryResolveCombatGateClientArea(
                out nint hwnd, out int left, out int top, out int width, out int height)
            {
                hwnd = 1;
                left = top = 0;
                width = 1024;
                height = 768;
                return true;
            }

            protected override bool IsCombatGateClientForeground(nint hwnd) => true;
            protected override void MoveCombatGateMouseCursor(int screenX, int screenY) => _cursor = (screenX, screenY);
            protected override bool TryGetCombatGateCursorPosition(out int screenX, out int screenY)
            {
                (screenX, screenY) = _cursor;
                return true;
            }

            protected override void SendCombatGateMouseEvent(MouseOperations.MouseEventFlags flags)
            {
                if (flags == MouseOperations.MouseEventFlags.LeftUp)
                    OnCenterClick?.Invoke();
            }

            protected override void CaptureStuckScreenshot() => StuckScreenshots++;
            protected override Task RunAttackStartPlayerMarkerCheck(CancellationToken token) => Task.CompletedTask;
            protected override void SendSyntheticForwardKeyEvent(bool keyUp)
            {
                if (keyUp) WUps++;
                else
                {
                    MovementDowns++;
                    OnForwardDown?.Invoke();
                }
            }
            protected override void SendSyntheticBackwardKeyEvent(bool keyUp)
            {
                if (keyUp) SUps++;
                else MovementDowns++;
            }
            protected override void SendTurnKeyEvent(bool leftA, bool keyUp)
            {
                if (keyUp) TurnUps++;
                else MovementDowns++;
            }
            protected override void SendSkillFourKeyEvent(bool keyUp)
            {
                if (keyUp)
                {
                    SkillFourReleases++;
                    if (_client.Action == BotConstants.ActionValues.Attacking)
                        _client.Action = BotConstants.ActionValues.IdleOrStuck1;
                    OnSkillFourRelease?.Invoke();
                }
                else SkillFourTargets.Add(_client.Target!.Value);
            }
            protected override void SendSkillThreeKeyEvent(bool keyUp)
            {
                SkillThreeAndTabEvents.Add(keyUp ? "3 up" : "3 down");
                if (keyUp)
                    OnSkillThreeRelease?.Invoke();
                else
                    SkillThreeTargets.Add(_client.Target!.Value);
            }
            protected override void SendTargetCycleKey()
            {
                SkillThreeAndTabEvents.Add("Tab");
                TabSources.Add(_client.Target ?? 0);
                if (_client.TabResults.TryDequeue(out int target))
                    _client.Target = target;
            }
        }

        private sealed class FakeClient
        {
            private const ulong CameraAddress = 0x200000;
            private static int _nextProcessId = 90000;
            public ulong PlayerAddress = 0x100000;
            public uint ProcessId = (uint)Interlocked.Increment(ref _nextProcessId);
            public PlayerClass Class = PlayerClass.Mage;
            public int? Target = MonsterA;
            public short Hp = 500;
            public short Mana = 1400;
            public short X = 5000;
            public short Y = 5000;
            public int Map = 5;
            public byte Action = BotConstants.ActionValues.IdleOrStuck1;
            public short Distance = 17800;
            public short Vertical = BotConstants.Camera.MovementVerticalLock;
            public readonly TabQueue TabResults = new();

            public void CastDot(byte action = BotConstants.ActionValues.Attacking)
            {
                Action = action;
                Mana--;
            }

            public GameMemoryService CreateMemory() => new(ProcessId, Read, Write, 0, 8, _ => { });

            private bool Read(uint pid, ulong address, byte[] buffer, out uint bytesRead)
            {
                byte[]? value = address switch
                {
                    BotConstants.MemoryOffsets.PlayerPtr => BitConverter.GetBytes(PlayerAddress),
                    BotConstants.MemoryOffsets.CameraPtr => BitConverter.GetBytes(CameraAddress),
                    CameraAddress + BotConstants.MemoryOffsets.CameraDistance => BitConverter.GetBytes(Distance),
                    CameraAddress + BotConstants.MemoryOffsets.CameraVerticalLockOffset => BitConverter.GetBytes(Vertical),
                    CameraAddress + BotConstants.MemoryOffsets.CameraAngle => BitConverter.GetBytes(0f),
                    _ => (address - PlayerAddress) switch
                    {
                        BotConstants.MemoryOffsets.TargetSelected => Target is int target ? BitConverter.GetBytes(target) : null,
                        BotConstants.MemoryOffsets.CurrentClassPlayer => BitConverter.GetBytes((int)Class),
                        BotConstants.MemoryOffsets.Hp => BitConverter.GetBytes(Hp),
                        BotConstants.MemoryOffsets.Mana => BitConverter.GetBytes(Mana),
                        BotConstants.MemoryOffsets.CurrentMap => BitConverter.GetBytes(Map),
                        BotConstants.MemoryOffsets.X => BitConverter.GetBytes(X),
                        BotConstants.MemoryOffsets.Y => BitConverter.GetBytes(Y),
                        BotConstants.MemoryOffsets.CurrentAction => [Action],
                        _ => null
                    }
                };
                bytesRead = 0;
                if (value == null || value.Length > buffer.Length)
                    return false;
                value.CopyTo(buffer, 0);
                bytesRead = (uint)value.Length;
                return true;
            }

            private bool Write(uint pid, ulong address, byte[] buffer, out uint bytesWritten)
            {
                bytesWritten = 0;
                if (address == CameraAddress + BotConstants.MemoryOffsets.CameraDistance)
                    Distance = BitConverter.ToInt16(buffer);
                else if (address == CameraAddress + BotConstants.MemoryOffsets.CameraVerticalLockOffset)
                    Vertical = BitConverter.ToInt16(buffer);
                else
                    return false;
                bytesWritten = (uint)buffer.Length;
                return true;
            }
        }

        private sealed class TabQueue : Queue<int>
        {
            public void EnqueueAll(IEnumerable<int> targets)
            {
                foreach (int target in targets)
                    Enqueue(target);
            }
        }
    }
}
