using System.Reflection;
using DriverScanTester.Models;
using DriverScanTester.Services;
using DriverScanTester.ViewModels;
using Xunit;
using MemoryFixture = DriverScanTester.Tests.BuffSlotReadTests.MemoryFixture;
using RecordingWeightDumpService = DriverScanTester.Tests.LootPriorityWeightDumpTests.RecordingWeightDumpService;

namespace DriverScanTester.Tests
{
    public sealed class AutoBuffTests : IDisposable
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private const ulong Player = 0x21010000;
        private const ulong ModuleBase = 0x400000;
        private const PlayerClass Class = PlayerClass.Mage;
        private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("AutoBuffTests-");
        private readonly MemoryFixture _memory = new();
        private readonly List<string> _log = new();
        private readonly Dictionary<Guid, short> _initialValues = new();
        private AutoBuffController? _controller;
        private readonly BotProfile _profile;

        public AutoBuffTests()
        {
            _profile = new BotProfile
            {
                Name = Path.Combine(_directory.FullName, "TestProfile"),
                FlowSteps = new() { new BotFlowStep() }
            };
            Assert.True(new BotProfileLoader(_log.Add).SaveProfile(_profile));

            _memory.Set(ModuleBase + BotConstants.MemoryOffsets.PlayerPtr, BitConverter.GetBytes((uint)Player));
            SetPlayerInt(BotConstants.MemoryOffsets.IsInCity, 0);
            SetPlayerInt(BotConstants.MemoryOffsets.CurrentMap, 45);
            SetPlayerInt(BotConstants.MemoryOffsets.CurrentClassPlayer, (int)Class);
            SetPlayerInt(BotConstants.MemoryOffsets.TargetSelected, 0);
            SetPlayerShort(BotConstants.MemoryOffsets.Hp, 750);
            SetPlayerShort(BotConstants.MemoryOffsets.RedPotionsCount, 7);
            SetPlayerShort(BotConstants.MemoryOffsets.WhitePotionsCount, 9);
            SetSlots();
        }

        [Fact]
        public void ProfileRoundTripPreservesMultipleBuffsAndIndependentClasses()
        {
            var (first, second) = (Add('4'), Add('5'));
            var archer = Add('4', PlayerClass.Archer);
            archer.Enabled = false;
            var loader = new BotProfileLoader(_log.Add);
            Assert.True(loader.SaveProfile(_profile));
            var loaded = Assert.IsType<BotProfile>(loader.LoadProfile(_profile.Name));

            var mage = loaded.GetAutoBuffSettings(Class);
            Assert.True(mage.Enabled);
            Assert.Equal(new[] { first.Id, second.Id }, mage.Buffs.Select(buff => buff.Id));
            Assert.Equal(new[] { (int)'4', '5' }, mage.Buffs.Select(buff => buff.VirtualKey));
            var archerBuff = Assert.Single(loaded.GetAutoBuffSettings(PlayerClass.Archer).Buffs);
            Assert.Equal(archer.Id, archerBuff.Id);
            Assert.False(archerBuff.Enabled);
            Assert.False(loaded.GetAutoBuffSettings(PlayerClass.Spear).Enabled);
            Assert.Equal(2, loaded.AutoBuffByClass.Count);
        }

        [Fact]
        public async Task FirstExitLearnsAllThreeMageBuffsFromSlotsWhenTheGameSelectsARecipient()
        {
            var rapid = Add('4');
            var first = Add('5');
            var second = Add('6');
            SetPlayerInt(BotConstants.MemoryOffsets.IsInCity, 1);
            ulong actionAddress = Player + BotConstants.MemoryOffsets.CurrentAction;
            _memory.FailRead(actionAddress);
            var rig = CreateRig();

            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Empty(rig.Keys);

            SetPlayerInt(BotConstants.MemoryOffsets.IsInCity, 0);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            rig.Now = Start.AddMilliseconds(2500);
            var castStart = rig.Now;
            rig.OnCast = _ =>
            {
                SetPlayerInt(BotConstants.MemoryOffsets.TargetSelected, 606);
                if (rig.Keys.Count % 3 == 0)
                    SetSlots(rig.Keys.Count switch
                    {
                        3 => [0, 12],
                        6 => [0, 12, 1445],
                        _ => [0, 12, 1445, 3389]
                    });
            };
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '4', '5', '6');
            Assert.Equal(new[] { 200, 300, 400, 1400, 1500, 1600, 2600, 2700, 2800 }.Select(ms => castStart.AddMilliseconds(ms)),
                rig.CastTimes);
            Assert.Equal(rig.CastTimes[^1], rig.Now);
            Assert.Equal((short)12, Load(rapid));
            Assert.Equal((short)1445, Load(first));
            Assert.Equal((short)3389, Load(second));
            Assert.DoesNotContain(_memory.ReadRequests, read => read.address == actionAddress);

            var validateTarget = typeof(MovementSystem).GetMethod("ValidateCurrentTarget", PrivateInstance)!;
            var selection = (CombatTargetValidation)validateTarget.Invoke(rig, [false])!;
            Assert.Equal(TargetEntityKind.Unknown, selection.Kind);
            Assert.Equal("auto-buff-cast", selection.Source);
            Assert.False(selection.AttackAllowed);

            SetSlots(1445, 0, 12, 3389);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '4', '5', '6');
        }

        [Fact]
        public async Task MageKeySixLearnsAndRebuffsWhenTheGameSelectsTheCastRecipient()
        {
            var buff = Add('6');
            var rig = CreateRig();
            rig.OnCast = _ =>
            {
                SetPlayerInt(BotConstants.MemoryOffsets.TargetSelected, 606);
                _memory.Set(Player + BotConstants.MemoryOffsets.CurrentAction, [214]);
                SetSlots(3389);
            };

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal((short)3389, Load(buff));
            AssertBuffKeys(rig, '6');

            SetSlots();
            rig.Now = rig.Now.AddSeconds(5);
            var renewalStarted = rig.Now;
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '6', '6');
            Assert.Equal(renewalStarted.AddMilliseconds(400), rig.Now);
            Assert.Contains(_log, line => line.Contains("Rebuff successful"));
        }

        [Fact]
        public async Task ASecondTargetSelectionInterruptsMageBuffLearning()
        {
            var buff = Add('6');
            var rig = CreateRig();
            rig.OnCast = _ => SetPlayerInt(BotConstants.MemoryOffsets.TargetSelected, rig.Keys.Count == 1 ? 606 : 10246);

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal(2, rig.Keys.Count);
            Assert.Null(Load(buff));
            Assert.Contains(_log, line => line.Contains("target selection changed (TargetId=10246)"));
        }

        [Fact]
        public async Task AfterRebuffCombatCyclesPastTheRecipientAndAttacksTheNextMonster()
        {
            const uint camera = 0x21020000;
            var buff = Add('5');
            Learn(buff, 12);
            SetPlayerShort(BotConstants.MemoryOffsets.X, 100);
            SetPlayerShort(BotConstants.MemoryOffsets.Y, 100);
            var memory = _memory.CreateService();
            var safety = new CombatTargetSafety(memory.GetSelectedTargetId, new StubCombatPlayerPresenceScanner(),
                memory.GetIsInCity, _log.Add);
            var mode = BotMode.MoveAndAttackAndLoot;
            var waypoint = new Waypoint(140, 100, MovementPrecision.Medium, mode)
            {
                SteeringMode = MovementSteeringMode.DirectCamera
            };
            _memory.Set(ModuleBase + BotConstants.MemoryOffsets.CameraPtr, BitConverter.GetBytes(camera));
            _memory.SetShort(camera + BotConstants.MemoryOffsets.CameraDistance, waypoint.CameraDistanceLock);
            var rig = new Rig(memory, CreateController(), _log.Add, targetSafety: safety, mode: mode,
                path: [waypoint]);
            rig.AllowSpeedPotionBuff = false;
            Field(typeof(MovementSystem), "_initialHeadingAlignmentPending").SetValue(rig, false);
            rig.OnCast = _ =>
            {
                SetSlots(12);
                SetPlayerInt(BotConstants.MemoryOffsets.TargetSelected, 193);
            };

            await rig.Update(CancellationToken.None);
            AssertBuffKeys(rig, '5');

            _memory.Set(Player + BotConstants.MemoryOffsets.CurrentAction, [125]);
            await rig.Update(CancellationToken.None);
            Assert.Equal(1, rig.TargetCyclePresses);
            Assert.Equal(0, rig.AttackCameraChecks);
            Assert.False(rig.IsAttackKeyHeld);
            Assert.Contains(_log, line => line.Contains("TargetId=193 Type=Unknown Source=auto-buff-cast"));
            Assert.DoesNotContain(_log, line => line.Contains("TargetId=193 Type=Monster"));

            await rig.Update(CancellationToken.None);
            Assert.True(rig.ForwardKeyDowns > 0);
            Assert.Equal(0, rig.AttackCameraChecks);

            SetPlayerInt(BotConstants.MemoryOffsets.TargetSelected, 16353);
            await rig.Update(CancellationToken.None);
            Assert.Equal(1, rig.AttackCameraChecks);
            Assert.True(rig.IsAttackKeyHeld);
        }

        [Fact]
        public async Task SameProcessRelogClearsLearningAfterConfirmedPlayerAbsence()
        {
            var buff = Add('5');
            var rig = CreateRig();
            rig.OnCast = _ => SetSlots(12);
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal((short)12, Load(buff));

            ulong playerPointer = ModuleBase + BotConstants.MemoryOffsets.PlayerPtr;
            _memory.FailRead(playerPointer);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            rig.Now = rig.Now.AddSeconds(6);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal((short)12, Load(buff));

            _memory.RestoreRead(playerPointer);
            _memory.Set(playerPointer, BitConverter.GetBytes(0u));
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal((short)12, Load(buff));
            rig.Now = rig.Now.AddSeconds(1);
            _memory.Set(playerPointer, BitConverter.GetBytes((uint)Player));
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal((short)12, Load(buff));

            _memory.Set(playerPointer, BitConverter.GetBytes(0u));
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            rig.Now = rig.Now.AddSeconds(5);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Null(Load(buff));

            _memory.Set(playerPointer, BitConverter.GetBytes((uint)Player));
            SetSlots();
            rig.OnCast = _ => SetSlots(20);
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal((short)20, Load(buff));
            AssertBuffKeys(rig, '5', '5');
        }

        [Fact]
        public async Task OldProfilesAndDisabledSettingsDoNotStartMonitoring()
        {
            string path = Path.Combine(_directory.FullName, "Old.json");
            File.WriteAllText(path, """{"Name":"Old","FlowSteps":[{}]}""");
            var profile = Assert.IsType<BotProfile>(new BotProfileLoader(_log.Add).LoadProfile(path));
            Assert.False(profile.GetAutoBuffSettings(Class).Enabled);
            Assert.Empty(profile.AutoBuffByClass);
            Assert.Null(AutoBuffController.Create(profile, _log.Add));

            Add('4');
            _profile.GetAutoBuffSettings(Class).Enabled = false;
            var rig = new Rig(_memory.CreateService(), AutoBuffController.Create(_profile, _log.Add), _log.Add);
            _memory.ReadRequests.Clear();
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Empty(_memory.ReadRequests);
            Assert.Empty(rig.Keys);
        }

        [Theory]
        [InlineData(0x31)]
        [InlineData(0x32)]
        [InlineData(0x33)]
        [InlineData(0x37)]
        [InlineData(0x38)]
        [InlineData(0x41)]
        [InlineData(0x60)]
        [InlineData(0x64)]
        [InlineData(0x65)]
        [InlineData(0x69)]
        [InlineData(0x1B)]
        public void ReservedAndUnsupportedKeysAreRejected(int key)
        {
            Add(key);
            Assert.Contains(ValidationErrors(), error => error.Contains("unavailable"));
        }

        [Fact]
        public void ClassKeyValidationChecksDotTeleportDuplicatesAndCapacity()
        {
            _profile.EnableManaRegen = true;
            Add('4', PlayerClass.Archer);
            Add('4');
            _profile.GetOrCreateDotOpeningSettings(Class).Enabled = true;
            _profile.TeleportKey = '9';
            Add('9');
            var duplicate = Add('5');
            Add('5');
            Assert.Contains(ValidationErrors(), error => error.StartsWith("Mage") && error.Contains("key 4"));
            Assert.DoesNotContain(ValidationErrors(), error => error.StartsWith("Archer"));
            Assert.Contains(ValidationErrors(), error => error.Contains("key 9"));
            Assert.Contains(ValidationErrors(), error => error.Contains("more than one enabled buff"));
            duplicate.Enabled = false;
            Assert.DoesNotContain(ValidationErrors(), error => error.Contains("more than one enabled buff"));

            Assert.Contains(ValidationErrors(), error => error.Contains("at most 2"));
        }

        [Theory]
        [InlineData(false, 4, '8', "04569")]
        [InlineData(true, 4, '8', "0569")]
        [InlineData(false, 4, '9', "0456")]
        [InlineData(true, 4, '9', "056")]
        [InlineData(true, 3, '8', "04569")]
        public void ActiveBuffCapacityMatchesTheAvailableKeys(bool dot, int dotKey, char teleport, string available)
        {
            var dotSettings = _profile.GetOrCreateDotOpeningSettings(Class);
            dotSettings.Enabled = dot;
            dotSettings.SkillKey = dotKey;
            _profile.TeleportKey = teleport;
            Assert.Equal(available.Select(key => (int)key), BotProfileLoader.GetAvailableAutoBuffKeys(_profile, Class));
            foreach (char key in available)
                Add(key);
            Assert.Empty(ValidationErrors());

            Add(available[0]);
            Assert.Contains(ValidationErrors(), error => error.Contains($"enable at most {available.Length} buffs"));
        }

        [Theory]
        [InlineData(PlayerClass.Mage, false, '8', true)]
        [InlineData(PlayerClass.Mage, true, '8', false)]
        [InlineData(PlayerClass.Mage, false, '6', false)]
        [InlineData(PlayerClass.Archer, false, '8', false)]
        [InlineData(PlayerClass.Knight, false, '8', false)]
        [InlineData(PlayerClass.Spear, false, '8', false)]
        public void KeySixIsAvailableOnlyForMageWithoutAnotherAssignment(PlayerClass playerClass,
            bool manaRegen, char teleportKey, bool available)
        {
            _profile.EnableManaRegen = manaRegen;
            _profile.TeleportKey = teleportKey;
            Add('6', playerClass);

            Assert.Equal(available, BotProfileLoader.GetAvailableAutoBuffKeys(_profile, playerClass).Contains('6'));
            Assert.Equal(!available, ValidationErrors().Any(error => error.Contains("key 6 is unavailable")));
            Assert.Equal(available, AutoBuffController.Create(_profile, _log.Add)?.HasEnabledKey(playerClass, '6') == true);
        }

        [Fact]
        public async Task AllFunctionKeysAreRejectedByValidationControllerAndPhysicalInput()
        {
            for (int key = 0x70; key <= 0x7B; key++)
            {
                var entry = Add(key);
                string keyName = GameInput.FormatVirtualKey(key);
                Assert.Contains(ValidationErrors(), error => error.Contains($"key {keyName} is unavailable"));
                Assert.Null(AutoBuffController.Create(_profile, _log.Add));
                Assert.Contains(_log, line => line.Contains($"Invalid configuration for {Class}: key {keyName} is unavailable"));
                Assert.False(GameInput.PressVirtualKey(key));
                _profile.GetAutoBuffSettings(Class).Buffs.Remove(entry);
            }

            Add(0x70);
            Add('4', PlayerClass.Archer);
            var rig = CreateRig();
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Empty(rig.Keys);
            Assert.True(rig.AutoBuffController!.IsConfigured(PlayerClass.Archer));
        }

        [Fact]
        public void EditorMaintainsSeparateClassRowsAndAvailableKeyChoices()
        {
            var editor = new ProfileEditorViewModel { CurrentProfile = _profile };
            editor.EnableManaRegen = true;
            editor.SelectedAutoBuffClass = PlayerClass.Knight;
            editor.AutoBuffEnabled = true;
            editor.AddAutoBuffCommand.Execute(null);
            var knight = Assert.Single(editor.AutoBuffs);

            editor.SelectedAutoBuffClass = Class;
            Assert.False(editor.AutoBuffEnabled);
            Assert.Empty(editor.AutoBuffs);
            editor.SelectedDotOpeningClass = Class;
            editor.DotOpeningEnabled = true;
            editor.TeleportKey = '9';
            Assert.Equal(new[] { (int)'0', '5' }, editor.AutoBuffKeyOptions.Select(option => option.Key));
            editor.AddAutoBuffCommand.Execute(null);
            editor.AddAutoBuffCommand.Execute(null);
            Assert.Equal(new[] { (int)'0', '5' }, editor.AutoBuffs.Select(buff => buff.VirtualKey));
            Assert.Equal("Active buffs: 2 / 2", editor.AutoBuffCapacityStatus);
            Assert.False(editor.AddAutoBuffCommand.CanExecute(null));
            Assert.Equal("All available buff keys are in use.", editor.AutoBuffCapacityHint);
            editor.AddAutoBuffCommand.Execute(null);
            Assert.Equal(2, editor.AutoBuffs.Count);

            var first = editor.AutoBuffs[0];
            first.Enabled = false;
            Assert.True(editor.AddAutoBuffCommand.CanExecute(null));
            editor.AddAutoBuffCommand.Execute(null);
            var replacement = editor.AutoBuffs[^1];
            Assert.Equal(first.VirtualKey, replacement.VirtualKey);
            replacement.RemoveCommand.Execute(null);
            Assert.True(editor.AddAutoBuffCommand.CanExecute(null));

            editor.DotOpeningEnabled = false;
            Assert.Equal(new[] { (int)'0', '4', '5' }, editor.AutoBuffKeyOptions.Select(option => option.Key));
            Assert.Equal("Active buffs: 1 / 3", editor.AutoBuffCapacityStatus);
            editor.TeleportKey = '8';
            Assert.Equal("Active buffs: 1 / 4", editor.AutoBuffCapacityStatus);

            editor.SelectedAutoBuffClass = PlayerClass.Knight;
            Assert.True(editor.AutoBuffEnabled);
            Assert.Contains(editor.AutoBuffKeyOptions, option => option.Key == 0x34);
            Assert.Equal(knight.VirtualKey, Assert.Single(editor.AutoBuffs).VirtualKey);
        }

        [Theory]
        [InlineData(0x34)]
        [InlineData(0x36)]
        [InlineData(0x39)]
        [InlineData(0x70)]
        [InlineData(0x7B)]
        public void EditorPreservesUnavailableKeysUntilTheUserChangesTheKey(int key)
        {
            var entry = Add(key);
            Guid originalId = entry.Id;
            _profile.FlowSteps = [new() { Type = BotFlowStepType.Operation, OperationName = "Enter_COT" }];
            var loader = new BotProfileLoader(_log.Add);
            Assert.True(loader.SaveProfile(_profile));
            var editor = new ProfileEditorViewModel()
                { SelectedProfileName = _profile.Name, SelectedAutoBuffClass = Class, SelectedDotOpeningClass = Class };
            var loaded = Assert.IsType<BotProfile>(editor.CurrentProfile);
            var loadedEntry = Assert.Single(loaded.GetAutoBuffSettings(Class).Buffs);
            var row = Assert.Single(editor.AutoBuffs);

            if (key == '4')
                editor.DotOpeningEnabled = true;
            if (key == '6')
                editor.EnableManaRegen = true;
            if (key == '9')
                editor.TeleportKey = '9';

            string keyName = GameInput.FormatVirtualKey(key);
            Assert.Null(row.SelectedKey);
            row.SelectedKey = null; // WPF clears SelectedValue when this key leaves ItemsSource.
            Assert.Equal(keyName, row.UnavailableKey);
            Assert.Contains($"key {keyName} is unavailable", editor.AutoBuffKeyConflicts);
            string savedJson = File.ReadAllText(_profile.SavedProfilePath!);
            editor.SaveProfileCommand.Execute(null);
            Assert.Contains($"key {keyName} is unavailable", editor.StatusText);
            Assert.Equal(savedJson, File.ReadAllText(_profile.SavedProfilePath!));
            Assert.Equal(originalId, loadedEntry.Id);
            Assert.Equal(key, loadedEntry.VirtualKey);

            editor.DotOpeningEnabled = false;
            editor.EnableManaRegen = false;
            editor.TeleportKey = '8';
            if (key is '4' or '6' or '9')
            {
                Assert.Equal(key, row.SelectedKey);
                Assert.Equal(originalId, loadedEntry.Id);
            }
            row.SelectedKey = '0';
            Assert.Equal((int)'0', loadedEntry.VirtualKey);
            Assert.Equal(originalId, loadedEntry.Id);
            editor.SaveProfileCommand.Execute(null);
            Assert.StartsWith("Saved profile", editor.StatusText);
            var corrected = Assert.IsType<BotProfile>(loader.LoadProfile(_profile.Name));
            Assert.Equal((int)'0', Assert.Single(corrected.GetAutoBuffSettings(Class).Buffs).VirtualKey);
        }

        [Theory]
        [InlineData(PlayerClass.Knight)]
        [InlineData(PlayerClass.Archer)]
        [InlineData(PlayerClass.Mage)]
        [InlineData(PlayerClass.Spear)]
        public async Task UsesLiveClassAndTheWorkflowCopyOfTheConfiguration(PlayerClass playerClass)
        {
            Add('0', PlayerClass.Knight);
            Add('4', PlayerClass.Archer);
            Add('5', PlayerClass.Mage);
            Add('9', PlayerClass.Spear);

            var entry = Assert.Single(_profile.GetAutoBuffSettings(playerClass).Buffs);
            int originalKey = entry.VirtualKey;
            Guid originalId = entry.Id;
            var controller = CreateController();
            entry.Enabled = false;
            entry.VirtualKey = '5';
            entry.Id = Guid.NewGuid();
            SetPlayerInt(BotConstants.MemoryOffsets.CurrentClassPlayer, (int)playerClass);
            var rig = CreateRig(controller);
            rig.OnCast = _ => SetSlots(1224);

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, originalKey);
            var state = Assert.Single(controller.GetBuffs(playerClass));
            Assert.Equal(originalId, state.Id);
            Assert.Equal((short)1224, state.Value);
        }

        [Theory]
        [InlineData((short)1452)]
        [InlineData(short.MinValue)]
        public async Task LearnsExactlyOneNewInt16ValueImmediatelyAfterTheKeySequence(short value)
        {
            var buff = Add('4');
            SetSlots(720, 810);
            var rig = CreateRig();
            rig.OnCast = _ =>
            {
                SetSlots(810, 720, value);
                rig.Now = rig.Now.AddMilliseconds(20);
            };

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '4');
            Assert.Equal(value, Load(buff));
            Assert.Equal(new[] { 200, 300, 400 }.Select(ms => Start.AddMilliseconds(ms)), rig.CastTimes);
            Assert.Equal(Start.AddMilliseconds(420), rig.Now);
            Assert.Equal(1, rig.Delays.Count(ms => ms == 200));
            Assert.False(rig.IsAutoBuffCastActive);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task UnchangedSlotsTriggerOneRetryOnlyWhenLearning(bool learned)
        {
            const short value = 1452;
            var buff = Add('4');
            if (learned)
                Learn(buff, value);
            var rig = CreateRig();
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal(Enumerable.Repeat((int)'4', learned ? 3 : 4), rig.Keys);
            Assert.Equal(Start.AddMilliseconds(learned ? 400 : 6400), rig.Now);
            Assert.Equal(Start.AddMilliseconds(learned ? 400 : 1400), rig.CastTimes[^1]);
            Assert.Equal(learned ? (short?)value : null, Load(buff));
            if (learned)
            {
                Assert.DoesNotContain(_log, line => line.Contains("Rebuff failed"));
                AssertBuffInputReleased(rig.Memory);
                rig.Now = rig.Now.AddSeconds(5);
                Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
                AssertBuffKeys(rig, '4');
            }
            Assert.Contains(_log, line => line.Contains(learned ? "Rebuff failed" : "Learning failed"));
        }

        [Theory]
        [InlineData(700, 3)]
        [InlineData(1400, 3)]
        [InlineData(1700, 4)]
        [InlineData(6400, 4)]
        public async Task LearningEndsWhenTheSlotAppearsAndRetriesOnlyIfItIsStillMissing(int slotAppearsAfterMs, int keyCount)
        {
            var buff = Add('4');
            var rig = CreateRig();
            DateTime slotAppearsAt = Start.AddMilliseconds(slotAppearsAfterMs);
            rig.OnDelay = () =>
            {
                if (rig.Now == slotAppearsAt)
                    SetSlots(1452);
            };

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal(Enumerable.Repeat((int)'4', keyCount), rig.Keys);
            Assert.Equal((short)1452, Load(buff));
            Assert.Equal(slotAppearsAt, rig.Now);
            AssertBuffInputReleased(rig.Memory);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DelayedRebuffIsConfirmedByTheMonitorWithInputReleased(bool immediateReadFails)
        {
            Learn(Add('4'), 1452);
            var rig = CreateRig();
            if (immediateReadFails)
                rig.OnCast = _ => _memory.FailRead(MemoryFixture.SlotAddress(5));

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal(Start.AddMilliseconds(400), rig.Now);
            AssertBuffKeys(rig, '4');
            AssertBuffInputReleased(rig.Memory);
            Assert.DoesNotContain(_log, line => line.Contains("Rebuff failed"));

            SetSlots(1452);
            _memory.RestoreRead(MemoryFixture.SlotAddress(5));
            rig.Now = rig.Now.AddSeconds(5);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '4');
            Assert.Contains(_log, line => line.Contains("Rebuff successful"));
        }

        [Fact]
        public async Task DelayedRebuffDefersLearningUntilItsValueHasSettled()
        {
            Learn(Add('4'), 1452);
            var unknown = Add('5');
            var rig = CreateRig();
            rig.OnCast = key =>
            {
                if (key == '5') SetSlots(1452, 2910);
            };

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '4');
            Assert.Equal(Start.AddMilliseconds(400), rig.Now);
            Assert.Null(Load(unknown));

            SetSlots(1452);
            rig.Now = rig.Now.AddSeconds(5);
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '4', '5');
            Assert.Equal((short)2910, Load(unknown));
        }

        [Fact]
        public async Task OnlyMoveUpdatePerformsConfiguredBuffThroughTheNormalMovementTick()
        {
            var buff = Add('4');
            var rig = CreateRig();
            rig.AllowSpeedPotionBuff = false;
            rig.OnCast = _ => SetSlots(1901);

            await rig.Update(CancellationToken.None);

            Assert.Equal(BotMode.OnlyMove, rig.CurrentMode);
            AssertBuffKeys(rig, '4');
            Assert.Equal((short)1901, Load(buff));
            Assert.False(rig.IsAttackKeyHeld);
            Assert.Empty(rig.PotionKeys);
            Assert.Equal(0, rig.ForwardKeyDowns);
        }

        [Fact]
        public async Task OnlyMoveRetriesWhitePotionAfterAnUnrelatedRedCountDropAndStillLearnsBuffs()
        {
            var buff = Add('4');
            var rig = CreateRig();
            rig.AllowSpeedPotionBuff = true;
            var runSpeed = Player + BotConstants.MemoryOffsets.RunSpeed;
            _memory.Set(runSpeed, [170]);
            rig.OnPotion = _ => SetPlayerShort(BotConstants.MemoryOffsets.RedPotionsCount, 6);
            rig.OnCast = _ => SetSlots(1901);

            await rig.Update(CancellationToken.None);
            Assert.Equal(BotMode.OnlyMove, rig.CurrentMode);
            Assert.Equal(new byte[] { GameInput.VK_7 }, rig.PotionKeys);
            Assert.Contains(_log, line => line.Contains("Key 7 buff unconfirmed"));

            rig.Now = Start.AddMinutes(1);
            rig.OnPotion = _ =>
            {
                SetPlayerShort(BotConstants.MemoryOffsets.WhitePotionsCount, 8);
                SetTimedSlot(1, 2002, 299);
            };
            await rig.Update(CancellationToken.None);
            AssertBuffKeys(rig, '4');
            Assert.Equal((short)1901, Load(buff));
            Assert.Equal(new byte[] { GameInput.VK_7, GameInput.VK_7 }, rig.PotionKeys);
        }

        [Fact]
        public async Task MageBuffOnKeySixStillCastsAfterAnUnconfirmedWhitePotion()
        {
            var buff = Add('6');
            var rig = CreateRig();
            rig.AllowSpeedPotionBuff = true;
            _memory.Set(Player + BotConstants.MemoryOffsets.RunSpeed, [170]);
            rig.OnPotion = _ => SetPlayerShort(BotConstants.MemoryOffsets.RedPotionsCount, 6);
            rig.OnCast = _ => SetSlots(1901);

            await rig.Update(CancellationToken.None);
            Assert.Equal(new byte[] { GameInput.VK_7 }, rig.PotionKeys);
            AssertBuffKeys(rig, '6');
            Assert.Equal((short)1901, Load(buff));
            Assert.DoesNotContain(GameInput.VK_6, rig.PotionKeys);

            rig.Now = rig.Now.AddSeconds(5);
            await rig.Update(CancellationToken.None);
            Assert.Equal(new byte[] { GameInput.VK_7 }, rig.PotionKeys);
        }

        [Fact]
        public async Task PotionsStayActiveAcrossRoutesDespiteSpeedChangesAndRenewIndependently()
        {
            SetPlayerInt(BotConstants.MemoryOffsets.CurrentClassPlayer, (int)PlayerClass.Archer);
            var memory = _memory.CreateService(_log.Add);
            var firstRoute = new Rig(memory, null, _log.Add);
            SetSlots(1452);
            uint redVariant = 2001;

            void ApplyPotion(byte key)
            {
                bool red = key == GameInput.VK_6;
                ulong offset = red ? BotConstants.MemoryOffsets.RedPotionsCount : BotConstants.MemoryOffsets.WhitePotionsCount;
                int count = red ? memory.GetRedPotionCount() : memory.GetWhitePotionCount();
                SetPlayerShort(offset, (short)(count - 1));
                SetTimedSlot(red ? 1 : 2, red ? redVariant : 2002, 300);
            }

            firstRoute.OnPotion = ApplyPotion;
            await firstRoute.Update(CancellationToken.None);
            Assert.Equal(new byte[] { GameInput.VK_6, GameInput.VK_7 }, firstRoute.PotionKeys);
            Assert.Contains(_log, line => line.Contains("key 7 result:") &&
                line.Contains("stock before=(red=6, white=9), after=(red=6, white=8)") &&
                line.Contains("2001/") && line.Contains("2002/"));

            SetPlayerShort(BotConstants.MemoryOffsets.AttackSpeed1, 16384);
            _memory.Set(Player + BotConstants.MemoryOffsets.RunSpeed, [179]);
            var secondRoute = new Rig(memory, null, _log.Add) { Now = Start.AddSeconds(5), OnPotion = ApplyPotion };
            await secondRoute.Update(CancellationToken.None);
            Assert.Empty(secondRoute.PotionKeys);
            Assert.Contains(_log, line => line.Contains("Key 7 check: buff active, expected=[2002]"));

            SetTimedSlot(2, 2002, 0);
            secondRoute.Now = Start.AddSeconds(10);
            await secondRoute.Update(CancellationToken.None);
            Assert.Equal(new byte[] { GameInput.VK_7 }, secondRoute.PotionKeys);
            Assert.Contains(_log, line => line.Contains("Key 7 check: buff missing, expected=[2002]"));

            SetTimedSlot(1, 2001, 0);
            redVariant = 70_001;
            secondRoute.Now = Start.AddSeconds(15);
            await secondRoute.Update(CancellationToken.None);
            Assert.Equal(new byte[] { GameInput.VK_7, GameInput.VK_6 }, secondRoute.PotionKeys);
            Assert.Contains(_log, line => line.Contains("Learned buff for key 6: value=70001"));

            secondRoute.Now = Start.AddSeconds(20);
            await secondRoute.Update(CancellationToken.None);
            Assert.Equal(new byte[] { GameInput.VK_7, GameInput.VK_6 }, secondRoute.PotionKeys);

            SetTimedSlot(1, 2001, 175);
            secondRoute.Now = Start.AddSeconds(25);
            await secondRoute.Update(CancellationToken.None);
            Assert.Equal(new byte[] { GameInput.VK_7, GameInput.VK_6 }, secondRoute.PotionKeys);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WhitePotionRetriesAfterUnconfirmedBuffWithoutLearningExistingSlots(bool consumed)
        {
            var memory = _memory.CreateService(_log.Add);
            var rig = new Rig(memory, null, _log.Add);
            SetSlots(1452);
            rig.OnPotion = _ =>
            {
                if (consumed)
                    SetPlayerShort(BotConstants.MemoryOffsets.WhitePotionsCount, 8);
                else
                    SetTimedSlot(1, 2002, 300);
            };

            await rig.Update(CancellationToken.None);
            Assert.Equal(new byte[] { GameInput.VK_7 }, rig.PotionKeys);
            Assert.Contains(_log, line => line.Contains("buff unconfirmed"));
            Assert.DoesNotContain(_log, line => line.Contains("Learned buff for key 7"));

            SetSlots(1452);
            rig.Now = Start.AddSeconds(5);
            await rig.Update(CancellationToken.None);
            Assert.Single(rig.PotionKeys);

            rig.Now = Start.AddMinutes(1);
            rig.OnPotion = _ =>
            {
                SetPlayerShort(BotConstants.MemoryOffsets.WhitePotionsCount, 7);
                SetTimedSlot(1, 2002, 300);
            };
            await rig.Update(CancellationToken.None);
            Assert.Equal(new byte[] { GameInput.VK_7, GameInput.VK_7 }, rig.PotionKeys);
            Assert.Contains(_log, line => line.Contains("Learned buff for key 7: value=2002"));
        }

        [Fact]
        public async Task SpeedPotionWaitsForLateConsumptionBeforeSendingTheOtherPotion()
        {
            SetPlayerInt(BotConstants.MemoryOffsets.CurrentClassPlayer, (int)PlayerClass.Archer);
            var rig = new Rig(_memory.CreateService(_log.Add), null, _log.Add);
            rig.OnPotionDelay = () =>
            {
                if (rig.PotionKeys.Count != 1 || rig.Now < Start.AddMilliseconds(1200))
                    return;
                SetPlayerShort(BotConstants.MemoryOffsets.RedPotionsCount, 6);
                SetTimedSlot(0, 3011, 299);
            };
            rig.OnPotion = key =>
            {
                if (key == GameInput.VK_6)
                {
                    SetPlayerShort(BotConstants.MemoryOffsets.WhitePotionsCount, 8);
                    return;
                }
                Assert.Equal(6, rig.Memory.GetRedPotionCount());
                SetPlayerShort(BotConstants.MemoryOffsets.WhitePotionsCount, 7);
                SetTimedSlot(1, 3012, 299);
            };

            await rig.Update(CancellationToken.None);

            Assert.Equal(new byte[] { GameInput.VK_6, GameInput.VK_7 }, rig.PotionKeys);
            Assert.Contains(_log, line => line.Contains("Learned buff for key 6: value=3011"));
            Assert.Contains(_log, line => line.Contains("Learned buff for key 7: value=3012"));
        }

        [Fact]
        public async Task WhitePotionStillFiresWhenRedConsumptionIsUnconfirmed()
        {
            SetPlayerInt(BotConstants.MemoryOffsets.CurrentClassPlayer, (int)PlayerClass.Archer);
            var rig = new Rig(_memory.CreateService(_log.Add), null, _log.Add);

            await rig.Update(CancellationToken.None);
            Assert.Equal(new byte[] { GameInput.VK_6, GameInput.VK_7 }, rig.PotionKeys);
        }

        [Fact]
        public async Task WhitePotionLearnsAnActiveVariantWhenConsumptionRefreshesItsTimer()
        {
            var memory = _memory.CreateService(_log.Add);
            var rig = new Rig(memory, null, _log.Add);
            SetTimedSlot(0, 3011, 150);
            SetTimedSlot(1, 3012, 100);
            rig.OnPotion = _ =>
            {
                SetPlayerShort(BotConstants.MemoryOffsets.WhitePotionsCount, 8);
                SetTimedSlot(0, 3011, 299);
                SetTimedSlot(1, 3012, 99);
            };

            await rig.Update(CancellationToken.None);
            Assert.Contains(_log, line => line.Contains("Learned buff for key 7: value=3011"));

            rig.Now = Start.AddSeconds(5);
            await rig.Update(CancellationToken.None);
            Assert.Equal(new byte[] { GameInput.VK_7 }, rig.PotionKeys);
        }

        [Fact]
        public void SpeedPotionSampleFromDifferentBuffHolderIsDiscarded()
        {
            var memory = _memory.CreateService(_log.Add);
            var snapshot = Assert.IsType<GameMemoryService.SpeedPotionSnapshot>(memory.ReadSpeedPotionSnapshot());
            var previous = new GameMemoryService.SpeedPotionSnapshot(snapshot.HolderAddress - 0x1000, snapshot.Slots);
            SetTimedSlot(0, 3011, 299);

            Assert.False(memory.RecordSpeedPotionAttempt(GameInput.WhitePotionKey, "test",
                previous, (7, 9), (7, 8), Start));
            Assert.Contains(_log, line => line.Contains("Buff slot holder changed"));
            Assert.DoesNotContain(_log, line => line.Contains("Learned buff for key 7"));
        }

        [Fact]
        public async Task PotionsWaitWhenBuffSlotsAreFull()
        {
            SetPlayerInt(BotConstants.MemoryOffsets.CurrentClassPlayer, (int)PlayerClass.Archer);
            SetSlots(1, 2, 3, 4, 5, 6);
            var rig = new Rig(_memory.CreateService(_log.Add), null, _log.Add);

            await rig.Update(CancellationToken.None);

            Assert.Empty(rig.PotionKeys);
        }
        [Fact]
        public async Task HealAndManaInputsStillRunDuringAnAutomaticBuffCast()
        {
            Add('4');
            var rig = CreateRig();
            var heal = new RecordingHealMana(rig.Memory, static () => 1297);
            SetPlayerShort(BotConstants.MemoryOffsets.Hp, 999);
            SetPlayerShort(BotConstants.MemoryOffsets.Mana, 1);
            SetPlayerShort(BotConstants.MemoryOffsets.InventorySlotHPCount, 5);
            SetPlayerShort(BotConstants.MemoryOffsets.ManaPotionsCount, 5);
            rig.OnCast = _ => SetSlots(1234);
            rig.WaitDuringCast = async token =>
            {
                Assert.True(rig.IsAutoBuffCastActive);
                await heal.Update(token);
            };

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal(new byte[] { GameInput.VK_2, GameInput.VK_1 }, heal.Keys);
            Assert.Equal(DateTime.MinValue, rig.Memory.LastSpeedPotionInputAt);
        }

        [Theory]
        [InlineData(1500, 5, 0)]
        [InlineData(750, 5, 1)]
        [InlineData(749, 5, 2)]
        [InlineData(450, 5, 2)]
        [InlineData(449, 5, 3)]
        [InlineData(449, 3, 2)]
        [InlineData(449, 2, 1)]
        [InlineData(449, 1, 0)]
        public async Task HealUsesMultiplePotionsBelowEmergencyThresholds(short hp, short stock, int expected)
        {
            var heal = new RecordingHealMana(_memory.CreateService(_log.Add), static () => 1500);
            SetPlayerShort(BotConstants.MemoryOffsets.Hp, hp);
            SetPlayerShort(BotConstants.MemoryOffsets.Mana, short.MaxValue);
            SetPlayerShort(BotConstants.MemoryOffsets.InventorySlotHPCount, stock);

            await heal.Update(CancellationToken.None);
            await heal.Update(CancellationToken.None);

            Assert.Equal(Enumerable.Repeat((byte)GameInput.VK_1, expected), heal.Keys);
        }

        [Fact]
        public async Task LearnsAllFourAvailableBuffsWithFreshSnapshotsAndOneStop()
        {
            int[] keys = ['4', '5', '9', '0'];
            var entries = keys.Select(key => Add(key)).ToArray();
            SetSlots(720);
            var rig = CreateRig();
            rig.OnCast = key => SetSlot(Array.IndexOf(keys, key) + 1, (short)(key + 1500));

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, keys);
            Assert.Equal(keys.Select(key => (short?)(key + 1500)), entries.Select(entry => Load(entry)));
            Assert.Equal(1, rig.Delays.Count(ms => ms == 200));
            Assert.Equal(Enumerable.Range(0, keys.Length).SelectMany(index =>
                new[] { 200, 300, 400 }.Select(ms => Start.AddMilliseconds(ms + 1200 * index))), rig.CastTimes);
            Assert.Contains(_log, line => line.Contains("Before=[720,1552,1553"));
        }

        [Fact]
        public async Task ReorderedSlotsAndUntrackedPotionsUseOneSharedMonitorRead()
        {
            Learn(Add('4'), 1452);
            Learn(Add('5'), -2910);
            SetSlots(720, -2910, 810, 1452);
            var rig = CreateRig();
            _memory.ReadRequests.Clear();
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));

            rig.Now = Start.AddSeconds(4);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            var reads = _memory.ReadRequests.Select(read => read.address).ToArray();
            for (int slot = 0; slot < 6; slot++)
                Assert.Equal(1, reads.Count(address => address == MemoryFixture.SlotAddress(slot)));

            SetSlots(1452, 720, 810, -2910);
            rig.Now = Start.AddSeconds(5);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Empty(rig.Keys);
            Assert.DoesNotContain(_log, line => line.Contains("Buff expired"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RebuffsMissingValuesInOneStopAndChecksEachAgain(bool bothExpire)
        {
            var first = Add('4');
            var second = Add('5');
            var third = Add('9');
            Learn(first, 1452);
            Learn(second, 2910);
            Learn(third, 3521);
            SetSlots(720, 810, 1452, bothExpire ? (short)0 : (short)3521);
            var rig = CreateRig();
            rig.OnCast = key => SetSlot(key == '5' ? 4 : 5, key == '5' ? (short)2910 : (short)3521);

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, bothExpire ? [(int)'5', '9'] : [(int)'5']);
            Assert.Equal(1, rig.Delays.Count(ms => ms == 200));
            Assert.Equal(Start.AddMilliseconds(bothExpire ? 600 : 400), rig.Now);
            Assert.Equal((short)2910, Load(second));
            Assert.Equal((short)3521, Load(third));
        }

        [Fact]
        public async Task RebuffSkipsAnotherQueuedValueThatReappearsBeforeItsPress()
        {
            Learn(Add('4'), 1452);
            Learn(Add('5'), 2910);
            var rig = CreateRig();
            rig.OnCast = _ => SetSlots(1452, 2910);

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '4');
        }

        [Fact]
        public async Task RouteReplacementPreservesStateAndCompletedRepotRearmsOnlyUnlearnedBuffs()
        {
            var successful = Add('4');
            var failed = Add('5');
            var controller = CreateController();
            var firstRoute = CreateRig(controller);
            firstRoute.OnCast = key =>
            {
                if (key == '4') SetSlots(125);
            };
            Assert.True(await firstRoute.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal((short)125, Load(successful));
            Assert.Null(Load(failed));

            var followingRoute = CreateRig(controller);
            Assert.False(await followingRoute.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Empty(followingRoute.Keys);

            controller.OnRepotCompleted();
            var afterRepot = CreateRig(controller);
            afterRepot.OnCast = _ => SetSlots(125, 321);
            Assert.True(await afterRepot.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(afterRepot, '5');
            Assert.Equal((short)125, Load(successful));
            Assert.Equal((short)321, Load(failed));

            var restart = CreateRig();
            Assert.Null(Load(successful));
            Assert.Null(Load(failed));
            SetSlots();
            restart.OnCast = key =>
            {
                if (key == '4')
                    SetSlots(225);
                else
                    SetSlots(225, 321);
            };
            Assert.True(await restart.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(restart, '4', '5');
            Assert.Equal((short)321, Load(failed));
            Assert.Equal((short)225, Load(successful));
        }

        [Fact]
        public async Task CalibrationWaitsForPotionsAndPreventsPotionInputUntilConfirmation()
        {
            var buff = Add('4');
            var rig = CreateRig();
            rig.PressSpeedPotion(GameInput.VK_7, GameInput.SCAN_7);
            rig.PressSpeedPotion(GameInput.VK_6, GameInput.SCAN_6);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            rig.Now = Start.AddMilliseconds(1999);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            rig.Now = Start.AddMilliseconds(2000);
            rig.OnCast = _ =>
            {
                Assert.True(rig.IsAutoBuffCastActive);
                rig.PressSpeedPotion(GameInput.VK_7, GameInput.SCAN_7);
                SetSlots(3342);
            };
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal(new byte[] { GameInput.VK_7, GameInput.VK_6 }, rig.PotionKeys);
            Assert.Equal((short)3342, Load(buff));
            rig.PressSpeedPotion(GameInput.VK_7, GameInput.SCAN_7);
            Assert.Equal(3, rig.PotionKeys.Count);
        }

        [Fact]
        public async Task PotionInputOnAnAuxiliaryRouteProtectsLearningOnTheNormalRoute()
        {
            var buff = Add('4');
            var attachment = _memory.CreateService();
            var recovery = new Rig(attachment, null, _log.Add);
            recovery.PressSpeedPotion(GameInput.VK_6, GameInput.SCAN_6);
            var normal = new Rig(attachment, CreateController(), _log.Add) { Now = Start.AddMilliseconds(1999) };
            normal.OnCast = _ => SetSlots(1234);

            Assert.False(await normal.TryCastAutoBuffsAsync(CancellationToken.None));
            normal.Now = Start.AddSeconds(2);
            Assert.True(await normal.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal((short)1234, Load(buff));
        }

        [Fact]
        public async Task ActiveCalibrationDefersTheRealWeightDumpUntilTheValueIsConfirmed()
        {
            var buff = Add('4');
            var memory = _memory.CreateService();
            var rig = new Rig(memory, CreateController(), _log.Add);
            var inCastWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.OnCast = _ => SetSlots(1423);
            rig.WaitDuringCast = token =>
            {
                inCastWait.TrySetResult();
                return resume.Task.WaitAsync(token);
            };
            var dump = CreateWeightDump(memory, rig);
            var before = memory.ReadSpeedPotionCounts();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var casting = rig.TryCastAutoBuffsAsync(cts.Token);
            try
            {
                await inCastWait.Task.WaitAsync(cts.Token);
                Assert.Equal(WeightDumpResult.Deferred, await dump.TryDumpSurplusAsync(cts.Token));
                Assert.Equal(WeightDumpResult.Deferred, await dump.TryDumpSurplusAsync(cts.Token));
                Assert.Single(_log, line => line.StartsWith("[WeightDump] Deferred"));
                Assert.Empty(dump.Presses);
                Assert.Equal(before, memory.ReadSpeedPotionCounts());
                Assert.Equal(DateTime.MinValue, memory.LastSpeedPotionInputAt);
                Assert.Null(Load(buff));
            }
            finally
            {
                resume.TrySetResult();
            }

            Assert.True(await casting);
            Assert.Equal((short)1423, Load(buff));
            Assert.Equal(WeightDumpResult.Consumed, await dump.TryDumpSurplusAsync(cts.Token));
            Assert.Contains("Red", dump.Presses);
            Assert.Contains("White", dump.Presses);
            Assert.Equal(rig.Now, memory.LastSpeedPotionInputAt);
            AssertBuffInputReleased(memory);
        }

        [Fact]
        public async Task ActiveWeightDumpDefersTheWholeCastAndLearningWaitsExactlyTwoSeconds()
        {
            var unlearned = Add('4');
            var learned = Add('5');
            Learn(learned, 1204);
            var memory = _memory.CreateService();
            var controller = CreateController();
            var states = controller.Plan(Class, AutoBuffController.Snapshot.Read(memory)!, Start);
            var camera = new WKeyCameraController(memory, _log.Add);
            var rig = new Rig(memory, controller, _log.Add, camera);
            var cameraProbe = new object();
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dump = CreateWeightDump(memory, rig, (_, token) => resume.Task.WaitAsync(token));
            Field(typeof(MovementSystem), "_isMovingForward").SetValue(rig, true);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var dumping = dump.TryDumpSurplusAsync(cts.Token);
            try
            {
                Assert.False(dumping.IsCompleted);
                Assert.Single(dump.Presses);
                Assert.False(await rig.TryCastAutoBuffsAsync(cts.Token));
                Assert.False(await rig.TryCastAutoBuffsAsync(cts.Token));
                Assert.Single(_log, line => line.StartsWith("[AutoBuff] Activation deferred") &&
                    line.Contains("Weight Dump"));
                Assert.Empty(rig.Keys);
                Assert.Empty(rig.Delays);
                Assert.Equal(0, rig.ForwardKeyUps);
                Assert.True((bool)Field(typeof(MovementSystem), "_isMovingForward").GetValue(rig)!);
                Assert.True(camera.TryAcquireExternalCameraOwner(cameraProbe));
                camera.ReleaseExternalCameraOwner(cameraProbe, restoreStationary: false);
                Assert.All(states, state =>
                {
                    Assert.False(state.LearningAttempted);
                    Assert.Equal(0, state.RebuffFailures);
                });
            }
            finally
            {
                resume.TrySetResult();
                // The fixture only marked W as held to observe whether deferral stops it.
                Field(typeof(MovementSystem), "_isMovingForward").SetValue(rig, false);
            }

            try
            {
                Assert.Equal(WeightDumpResult.Consumed, await dumping);
                Assert.Equal(Start, memory.LastSpeedPotionInputAt);
                rig.OnCast = key => SetSlots(key == '5' ? new short[] { 1204 } : new short[] { 1204, 1423 });
                Assert.True(await rig.TryCastAutoBuffsAsync(cts.Token)); // A known buff can renew immediately.
                AssertBuffKeys(rig, '5');
                Assert.Null(Load(unlearned));
            }
            finally
            {
                camera.EndSession();
            }
        }

        [Fact]
        public async Task LastWeightDumpKeyStartsThe1999And2000MillisecondLearningBoundary()
        {
            var buff = Add('4');
            var memory = _memory.CreateService();
            var rig = new Rig(memory, CreateController(), _log.Add);
            var dump = CreateWeightDump(memory, rig, (ms, _) =>
            {
                rig.Now = rig.Now.AddMilliseconds(ms);
                return Task.CompletedTask;
            });
            Assert.Equal(WeightDumpResult.Consumed, await dump.TryDumpSurplusAsync(CancellationToken.None));
            DateTime lastPotionInput = memory.LastSpeedPotionInputAt;
            Assert.True(lastPotionInput > Start);

            rig.Now = lastPotionInput.AddMilliseconds(1999);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Empty(rig.Keys);
            Assert.Empty(rig.Delays);
            Assert.Null(Load(buff));
            Assert.Contains(_log, line => line.Contains("waiting for the speed potion effect to settle"));
            rig.Now = lastPotionInput.AddMilliseconds(2000);
            rig.OnCast = _ => SetSlots(1423);
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '4');
            Assert.Equal((short)1423, Load(buff));
            AssertBuffInputReleased(memory);
        }

        [Theory]
        [InlineData(BotConstants.MemoryOffsets.WhitePotionsCount)]
        [InlineData(BotConstants.MemoryOffsets.RedPotionsCount)]
        public async Task CalibrationRejectsAChangedPotionCount(ulong offset)
        {
            var buff = Add('4');
            var rig = CreateRig();
            rig.OnCast = _ =>
            {
                SetSlots(342);
                SetPlayerShort(offset, 6);
            };
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Null(Load(buff));
            Assert.Contains(_log, line => line.Contains("speed potion counts changed"));

            rig.Now = Start.AddSeconds(5);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Single(rig.Keys);
        }

        [Theory]
        [InlineData("no new value", 0)]
        [InlineData("multiple new values", 2)]
        public async Task RejectsUnconfirmedLearningAndContinuesWithTheNextBuff(string reason, int newValues)
        {
            var failed = Add('4');
            var next = Add('5');
            SetSlots(720, 810);
            var rig = CreateRig();
            rig.OnCast = key =>
            {
                if (key == '5') SetSlot(4, 412);
                else if (newValues == 2) SetSlots(720, 810, 411, 421);
            };

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Null(Load(failed));
            Assert.Equal((short)412, Load(next));
            AssertBuffInputReleased(rig.Memory);
            Assert.Contains(_log, line => line.Contains(reason));
            Assert.Contains(_log, line => line.Contains("Will retry after the next completed repot"));
            rig.Now = rig.Now.AddSeconds(5);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal(Enumerable.Repeat((int)'4', newValues == 0 ? 4 : 3).Concat(Enumerable.Repeat((int)'5', 3)), rig.Keys);
        }

        [Fact]
        public async Task RejectsValueAlreadyAssignedToADisabledBuff()
        {
            var learned = Add('4');
            learned.Enabled = false;
            Learn(learned, 4001);
            var unknown = Add('5');
            var rig = CreateRig();
            rig.OnCast = _ => SetSlots(4001);

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Null(Load(unknown));
            Assert.Contains(_log, line => line.Contains("already assigned to another buff"));
        }

        [Theory]
        [InlineData("monitor", 0)]
        [InlineData("before", 0)]
        [InlineData("after", 3)]
        public async Task PartialSlotReadNeverAuthorizesOrConfirmsLearning(string window, int casts)
        {
            var buff = Add('4');
            var rig = CreateRig();
            ulong unreadable = MemoryFixture.SlotAddress(5);
            var failAt = window switch
            {
                "monitor" => Start,
                "before" => Start.AddMilliseconds(200),
                _ => Start.AddMilliseconds(400)
            };
            rig.OnCast = _ => SetSlots(111);
            rig.OnDelay = () =>
            {
                if (rig.Now == failAt) _memory.FailRead(unreadable);
            };
            if (window == "monitor") _memory.FailRead(unreadable);

            await rig.TryCastAutoBuffsAsync(CancellationToken.None);
            Assert.Equal(casts, rig.Keys.Count);
            Assert.Null(Load(buff));
            AssertBuffInputReleased(rig.Memory);
            _memory.RestoreRead(unreadable);
            SetSlots();
            rig.Now = Start.AddSeconds(10);
            await rig.TryCastAutoBuffsAsync(CancellationToken.None);
            AssertBuffKeys(rig, '4');
            Assert.Equal(casts == 0 ? (short?)111 : null, Load(buff));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SixNonzeroSlotsEvenWithDuplicatesDeferUntilASlotFrees(bool learned)
        {
            var buff = Add('4');
            if (learned) Learn(buff, 2000);
            var rig = CreateRig();
            SetSlots(12, 12, 100, 400, 600, -1);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            rig.Now = Start.AddSeconds(5);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Single(_log.Where(line => line.Contains("no free buff slot")));

            rig.Now = Start.AddSeconds(10);
            SetSlot(0, 0);
            rig.OnCast = _ => SetSlot(0, 2000);
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '4');
            Assert.Equal((short)2000, Load(buff));
        }

        [Fact]
        public async Task ActivePotionOccupiesASlotForNormalAutoBuff()
        {
            Add('4');
            var rig = CreateRig();
            SetSlots(12, 100, 400, 600, 800);
            SetTimedSlot(5, 3011, 100);

            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Empty(rig.Keys);

            rig.Now = Start.AddSeconds(5);
            SetTimedSlot(5, 3011, 0);
            rig.OnCast = _ => SetSlot(5, 2000);
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '4');
        }

        [Fact]
        public async Task StopsRetryingAfterTwoFailuresUntilLearnedValueReappears()
        {
            var buff = Add('4');
            Learn(buff, 1452);
            var rig = CreateRig();
            rig.OnCast = _ => SetSlots(412);
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffInputReleased(rig.Memory);
            rig.Now = rig.Now.AddSeconds(5);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            DateTime firstFailure = rig.Now;
            for (int seconds = 5; seconds <= 25; seconds += 5)
            {
                rig.Now = firstFailure.AddSeconds(seconds);
                Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            }

            rig.Now = firstFailure.AddSeconds(30);
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            rig.Now = rig.Now.AddSeconds(5);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            rig.Now = firstFailure.AddMinutes(1).AddSeconds(5);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '4', '4');
            Assert.Equal((short)1452, Load(buff));
            Assert.Contains(_log, line => line.Contains("Retry in 30 seconds"));
            Assert.Contains(_log, line => line.Contains("Renewal suspended"));

            SetSlots(1452);
            rig.Now = rig.Now.AddSeconds(5);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            SetSlots();
            rig.Now = rig.Now.AddSeconds(5);
            rig.OnCast = _ => SetSlots(1452);
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '4', '4', '4');
            Assert.Contains(_log, line => line.Contains("Rebuff successful"));
        }

        [Fact]
        public async Task InterruptedLearningWaitsForRepotAndSafeCasting()
        {
            var buff = Add('4');
            var controller = CreateController();
            var rig = CreateRig(controller);
            rig.OnCast = _ => rig.Foreground = false;

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Single(rig.Keys);
            Assert.Null(Load(buff));
            Assert.Contains(_log, line => line.Contains("Will retry after the next completed repot"));
            AssertBuffInputReleased(rig.Memory);
            DateTime failure = rig.Now;

            rig.Foreground = true;
            rig.Now = failure.AddMinutes(2);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Single(rig.Keys);

            controller.OnRepotCompleted();
            SetPlayerInt(BotConstants.MemoryOffsets.TargetSelected, 78);
            rig.Now = rig.Now.AddSeconds(5);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));

            SetPlayerInt(BotConstants.MemoryOffsets.TargetSelected, 0);
            rig.Now = rig.Now.AddSeconds(5);
            rig.OnCast = _ => SetSlots(1144);
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal((short)1144, Load(buff));

            SetSlots();
            rig.Now = rig.Now.AddSeconds(5);
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Contains(_log, line => line.Contains("Rebuff successful"));
        }

        [Fact]
        public async Task CityExitDelaysFirstRebuffKeyAcrossRoutesAndReentryRestartsTheDelay()
        {
            Learn(Add('4'), 1144);
            var controller = CreateController();
            var rig = CreateRig(controller);
            for (int visit = 0; visit < 2; visit++)
            {
                SetPlayerInt(BotConstants.MemoryOffsets.IsInCity, 1);
                Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
                SetPlayerInt(BotConstants.MemoryOffsets.IsInCity, 0);
                Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
                Assert.Empty(rig.Delays);
                Assert.Empty(rig.Keys);
                rig.Now = rig.Now.AddMilliseconds(299);
            }

            var nextRoute = CreateRig(controller);
            nextRoute.OnCast = _ => SetSlots(1144);
            var exit = Start.AddMilliseconds(299);
            for (int ms = 299; ms <= 2300; ms++)
            {
                nextRoute.Now = exit.AddMilliseconds(ms);
                if (await nextRoute.TryCastAutoBuffsAsync(CancellationToken.None))
                    break;
                Assert.Empty(nextRoute.Delays);
            }
            AssertBuffKeys(nextRoute, '4');
            Assert.InRange((nextRoute.CastTimes.First() - exit).TotalMilliseconds, 500, 2500);
        }

        [Fact]
        public async Task UnchangedActiveBuffWaitsForTheNextRepotAndTownExit()
        {
            var buff = Add('4');
            SetSlots(1144);
            var controller = CreateController();
            var rig = CreateRig(controller);

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Null(Load(buff));
            Assert.Equal(Enumerable.Repeat((int)'4', 4), rig.Keys);

            SetSlots();
            rig.Now = rig.Now.AddMinutes(5);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal(Enumerable.Repeat((int)'4', 4), rig.Keys);

            SetPlayerInt(BotConstants.MemoryOffsets.IsInCity, 1);
            controller.OnRepotCompleted();
            var nextRoute = CreateRig(controller);
            Assert.False(await nextRoute.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Empty(nextRoute.Keys);

            SetPlayerInt(BotConstants.MemoryOffsets.IsInCity, 0);
            nextRoute.OnCast = _ => SetSlots(1144);
            Assert.False(await nextRoute.TryCastAutoBuffsAsync(CancellationToken.None));
            nextRoute.Now = nextRoute.Now.AddMilliseconds(2500);
            Assert.True(await nextRoute.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(nextRoute, '4');
            Assert.Equal((short)1144, Load(buff));
        }

        [Theory]
        [InlineData("stop")]
        [InlineData("pause")]
        [InlineData("death")]
        [InlineData("map")]
        [InlineData("cancel")]
        [InlineData("focus")]
        public async Task ActiveCastInterruptionsReleaseOwnershipWithoutLearning(string cause)
        {
            var first = Add('4');
            var second = Add('5');
            using var token = new CancellationTokenSource();
            var rig = CreateRig();
            rig.OnCast = _ =>
            {
                SetSlots(1144);
                switch (cause)
                {
                    case "stop": rig.Stop(); break;
                    case "pause": rig.MobGroupingPausePredicate = () => true; break;
                    case "death": SetPlayerShort(BotConstants.MemoryOffsets.Hp, 0); break;
                    case "map": SetPlayerInt(BotConstants.MemoryOffsets.CurrentMap, 46); break;
                    case "cancel": token.Cancel(); break;
                    case "focus": rig.Foreground = false; break;
                }
            };
            if (cause == "cancel")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.TryCastAutoBuffsAsync(token.Token));
            else
                Assert.True(await rig.TryCastAutoBuffsAsync(token.Token));

            Assert.False(rig.IsAutoBuffCastActive);
            Assert.Single(rig.Keys);
            Assert.Null(Load(first));
            Assert.Null(Load(second));
            Assert.Contains(_log, line => line.Contains("Learning failed"));
            AssertBuffInputReleased(rig.Memory);
        }

        [Theory]
        [InlineData("focus")]
        [InlineData("pause")]
        [InlineData("combat")]
        [InlineData("DoT")]
        [InlineData("grouping")]
        [InlineData("recovery")]
        [InlineData("mana regen")]
        [InlineData("retarget")]
        [InlineData("town")]
        [InlineData("unknown town")]
        [InlineData("unknown HP")]
        [InlineData("unknown class")]
        public async Task BlockedStatesDeferWithoutConsumingLearningAttempt(string state)
        {
            var buff = Add('4');
            var rig = CreateRig();
            Action restore = () => { };
            switch (state)
            {
                case "focus":
                    rig.Foreground = false;
                    restore = () => rig.Foreground = true;
                    break;
                case "pause":
                    rig.MobGroupingPausePredicate = () => true;
                    restore = () => rig.MobGroupingPausePredicate = null;
                    break;
                case "combat":
                    SetPlayerInt(BotConstants.MemoryOffsets.TargetSelected, 51);
                    restore = () => SetPlayerInt(BotConstants.MemoryOffsets.TargetSelected, 0);
                    break;
                case "DoT":
                    rig.DotOpeningController.BeginEncounter(51, Class, 500);
                    restore = () => rig.DotOpeningController.Cancel("test");
                    break;
                case "grouping":
                    var controller = Field(typeof(MovementSystem), "_mobGroupingController").GetValue(rig)!;
                    var field = Field(controller.GetType(), "_state");
                    field.SetValue(controller, (int)MobGroupingState.GroupingMove);
                    restore = () => field.SetValue(controller, (int)MobGroupingState.Idle);
                    break;
                case "recovery":
                case "mana regen":
                case "retarget":
                    string fieldName = state switch
                    {
                        "recovery" => "_isUnstuckRoutineActive",
                        "mana regen" => "_manaRegenActive",
                        _ => "_combatRetargetAwaitingSelection"
                    };
                    Field(typeof(MovementSystem), fieldName).SetValue(rig, true);
                    restore = () => Field(typeof(MovementSystem), fieldName).SetValue(rig, false);
                    break;
                case "town":
                    SetPlayerInt(BotConstants.MemoryOffsets.IsInCity, 1);
                    restore = () => SetPlayerInt(BotConstants.MemoryOffsets.IsInCity, 0);
                    break;
                default:
                    ulong offset = state switch
                    {
                        "unknown town" => BotConstants.MemoryOffsets.IsInCity,
                        "unknown HP" => BotConstants.MemoryOffsets.Hp,
                        _ => BotConstants.MemoryOffsets.CurrentClassPlayer
                    };
                    _memory.FailRead(Player + offset);
                    restore = () => _memory.RestoreRead(Player + offset);
                    break;
            }

            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Empty(rig.Keys);
            Assert.Empty(rig.Delays);
            restore();
            if (state == "town")
                Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            rig.Now = Start.AddSeconds(5);
            rig.OnCast = _ => SetSlots(2104);
            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Equal((short)2104, Load(buff));
        }

        [Fact]
        public async Task LootBarrierAndActiveScanDeferBuffsAndNewLootWaitsForBuffLease()
        {
            Add('4');
            var memory = _memory.CreateService();
            using var loot = new LootSystem(memory, _log.Add);
            var rig = new Rig(memory, CreateController(), _log.Add) { LootSystemRef = loot };
            rig.OnCast = _ =>
            {
                Assert.False(loot.TryReserveInputForAutoBuff());
                Assert.True(loot.Update(CancellationToken.None).IsCompletedSuccessfully);
                SetSlots(2501);
            };

            long request = loot.BeginMandatoryLootRequest(LootBarrierReason.PostKill);
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.True(loot.HasActiveMandatoryLootRequest);
            loot.CancelMandatoryLootRequest(request, "test");
            var state = Field(typeof(LootSystem), "_lootState");
            var originalState = state.GetValue(loot);
            state.SetValue(loot, Enum.Parse(state.FieldType, "Scan"));
            Assert.False(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            Assert.Empty(rig.Keys);
            AssertBuffInputReleased(memory);
            state.SetValue(loot, originalState);

            Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
            AssertBuffKeys(rig, '4');
            Assert.True(loot.TryReserveInputForAutoBuff());
            loot.ReleaseInputForAutoBuff();
            AssertBuffInputReleased(memory);
        }

        [Fact]
        public async Task CameraAcquisitionFailureReleasesBothReservationsWithoutSpendingAnAttempt()
        {
            var buff = Add('4');
            var memory = _memory.CreateService();
            using var loot = new LootSystem(memory, _log.Add);
            var camera = new WKeyCameraController(memory, _log.Add);
            var cameraOwner = new object();
            var rig = new Rig(memory, CreateController(), _log.Add, camera) { LootSystemRef = loot };
            try
            {
                Assert.True(camera.TryAcquireExternalCameraOwner(cameraOwner));
                Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
                Assert.Empty(rig.Keys);
                AssertBuffInputReleased(memory);
                Assert.True(loot.TryReserveInputForAutoBuff());
                loot.ReleaseInputForAutoBuff();
                camera.ReleaseExternalCameraOwner(cameraOwner, restoreStationary: false);
                rig.OnCast = _ => SetSlots(1717);
                Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
                Assert.Equal((short)1717, Load(buff));
            }
            finally
            {
                camera.EndSession();
            }
        }

        private RecordingWeightDumpService CreateWeightDump(GameMemoryService memory, Rig rig,
            Func<int, CancellationToken, Task>? delay = null)
        {
            SetPlayerShort(BotConstants.MemoryOffsets.InventorySlotHPCount, 5);
            SetPlayerShort(BotConstants.MemoryOffsets.ManaPotionsCount, 5);
            var counts = new Dictionary<string, (ulong Offset, short Count)>
            {
                ["Hp"] = (BotConstants.MemoryOffsets.InventorySlotHPCount, 5),
                ["Mana"] = (BotConstants.MemoryOffsets.ManaPotionsCount, 5),
                ["Red"] = (BotConstants.MemoryOffsets.RedPotionsCount, 7),
                ["White"] = (BotConstants.MemoryOffsets.WhitePotionsCount, 9)
            };
            return new RecordingWeightDumpService(memory, _log.Add, () => rig.Now,
                delay ?? ((_, _) => Task.CompletedTask), key =>
                {
                    var (offset, value) = counts[key];
                    counts[key] = (offset, --value);
                    SetPlayerShort(offset, value);
                });
        }

        private static void AssertBuffInputReleased(GameMemoryService memory)
        {
            Assert.True(memory.TryReserveWeightDumpInput());
            memory.ReleaseWeightDumpInput();
        }

        private static void AssertBuffKeys(Rig rig, params int[] keys) =>
            Assert.Equal(keys.SelectMany(key => Enumerable.Repeat(key, 3)), rig.Keys);

        [Fact]
        public async Task CastOwnsCameraAndResetsStuckProgressWithoutRestartingW()
        {
            Add('4');
            var memory = _memory.CreateService();
            var camera = new WKeyCameraController(memory, _log.Add);
            try
            {
                var rig = new Rig(memory, CreateController(), _log.Add, camera);
                var another = new object();
                var movementProgress = Field(typeof(MovementSystem), "_lastMoveProgressTime");
                var waypointProgress = Field(typeof(MovementSystem), "_lastNavigationProgressTime");
                movementProgress.SetValue(rig, Start.AddSeconds(-10));
                waypointProgress.SetValue(rig, Start.AddSeconds(-10));
                rig.OnCast = _ =>
                {
                    Assert.False(camera.TryAcquireExternalCameraOwner(another));
                    SetSlots(346);
                };

                Assert.True(await rig.TryCastAutoBuffsAsync(CancellationToken.None));
                Assert.True(camera.TryAcquireExternalCameraOwner(another));
                camera.ReleaseExternalCameraOwner(another, restoreStationary: false);
                Assert.Equal(DateTime.MinValue, movementProgress.GetValue(rig));
                Assert.Equal(DateTime.MinValue, waypointProgress.GetValue(rig));
                Assert.Equal(0, rig.ForwardKeyDowns);
            }
            finally
            {
                camera.EndSession();
            }
        }

        private List<string> ValidationErrors() =>
            new BotProfileLoader(_log.Add).ValidateProfile(_profile).Where(error => error.Contains("Automatic Buffs")).ToList();

        private AutoBuffEntry Add(int key, PlayerClass playerClass = Class)
        {
            var settings = _profile.GetOrCreateAutoBuffSettings(playerClass);
            settings.Enabled = true;
            var buff = new AutoBuffEntry { Name = $"Buff {GameInput.FormatVirtualKey(key)}", VirtualKey = key };
            settings.Buffs.Add(buff);
            return buff;
        }

        private void Learn(AutoBuffEntry buff, short value) => _initialValues.Add(buff.Id, value);

        private short? Load(AutoBuffEntry buff) =>
            _controller!.GetBuffs(Class).Single(state => state.Id == buff.Id).Value;

        private AutoBuffController CreateController()
        {
            var controller = Assert.IsType<AutoBuffController>(AutoBuffController.Create(_profile, _log.Add));
            foreach (var (id, value) in _initialValues)
                controller.GetBuffs(Class).Single(state => state.Id == id).Value = value;
            _initialValues.Clear();
            _controller = controller;
            return controller;
        }

        private Rig CreateRig(AutoBuffController? controller = null) =>
            new(_memory.CreateService(_log.Add), controller ?? CreateController(), _log.Add);

        private void SetSlots(params short[] values)
        {
            for (int slot = 0; slot < 6; slot++)
                SetSlot(slot, slot < values.Length ? values[slot] : (short)0);
        }

        private void SetSlot(int slot, short value) => SetTimedSlot(slot, 0, 0, value);

        private void SetTimedSlot(int slot, uint id, float remaining, short spellValue = 0)
        {
            const int idOffset = BotConstants.MemoryOffsets.TimedBuffIdOffset;
            const int timeOffset = BotConstants.MemoryOffsets.TimedBuffRemainingSecondsOffset;
            var bytes = new byte[timeOffset + sizeof(float)];
            BitConverter.GetBytes(spellValue).CopyTo(bytes, 0);
            BitConverter.GetBytes(id).CopyTo(bytes, idOffset);
            BitConverter.GetBytes(remaining).CopyTo(bytes, timeOffset);
            _memory.Set(MemoryFixture.SlotAddress(slot), bytes);
        }
        private void SetPlayerShort(ulong offset, short value) => _memory.SetShort(Player + offset, value);
        private void SetPlayerInt(ulong offset, int value) => _memory.Set(Player + offset, BitConverter.GetBytes(value));
        private static FieldInfo Field(Type type, string name) => type.GetField(name, PrivateInstance)!;

        public void Dispose() => _directory.Delete(recursive: true);

        private sealed class RecordingHealMana(GameMemoryService memory, Func<short> getAttachedHpThreshold)
            : HealManaSystem(memory, _ => { }, getAttachedHpThreshold)
        {
            public List<byte> Keys { get; } = new();

            protected override Task PressKey(byte vkCode, byte scanCode, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                Keys.Add(vkCode);
                return Task.CompletedTask;
            }
        }

        private sealed class Rig : MovementSystem
        {
            public Rig(GameMemoryService memory, AutoBuffController? controller, Action<string> log,
                WKeyCameraController? camera = null, CombatTargetSafety? targetSafety = null,
                BotMode mode = BotMode.OnlyMove, IEnumerable<Waypoint>? path = null)
                : base(memory, log, 5000, 5000, MovementPrecision.Medium, customPath: path, initialMode: mode,
                    wKeyCameraController: camera, targetSafety: targetSafety)
            {
                Memory = memory;
                AutoBuffController = controller;
                InternalRepotEnabled = false;
            }

            public DateTime Now { get; set; } = Start;
            public GameMemoryService Memory { get; }
            public bool Foreground { get; set; } = true;
            public Action<int>? OnCast { get; set; }
            public Action<byte>? OnPotion { get; set; }
            public Action? OnPotionDelay { get; set; }
            public int PotionElapsedMs { get; private set; }
            public Action? OnDelay { get; set; }
            public Func<CancellationToken, Task>? WaitDuringCast { get; set; }
            public List<int> Keys { get; } = new();
            public List<byte> PotionKeys { get; } = new();
            public List<DateTime> CastTimes { get; } = new();
            public List<int> Delays { get; } = new();
            public int ForwardKeyDowns { get; private set; }
            public int ForwardKeyUps { get; private set; }
            public int TargetCyclePresses { get; private set; }
            public int AttackCameraChecks { get; private set; }

            protected override DateTime AutoBuffNow => Now;
            protected override bool IsAutoBuffGameForeground() => Foreground;
            protected override bool SendAutoBuffKey(int key)
            {
                Keys.Add(key);
                CastTimes.Add(Now);
                OnCast?.Invoke(key);
                return true;
            }

            protected override void SendSpeedPotionInput(byte key, byte scan)
            {
                PotionKeys.Add(key);
                OnPotion?.Invoke(key);
            }

            protected override Task DelaySpeedPotionAsync(int milliseconds, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                PotionElapsedMs = milliseconds;
                Now = Now.AddMilliseconds(PotionElapsedMs);
                OnPotionDelay?.Invoke();
                return Task.CompletedTask;
            }

            protected override Task DelayAutoBuffAsync(int milliseconds, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                Delays.Add(milliseconds);
                Now = Now.AddMilliseconds(milliseconds);
                OnDelay?.Invoke();
                return Keys.Count != 0 ? WaitDuringCast?.Invoke(token) ?? Task.CompletedTask : Task.CompletedTask;
            }

            protected override void SendSkillThreeKeyEvent(bool keyUp) { }
            protected override void SendSkillFourKeyEvent(bool keyUp) { }
            protected override void SendTargetCycleKey() => TargetCyclePresses++;
            protected override Task RunAttackStartPlayerMarkerCheck(CancellationToken token)
            {
                AttackCameraChecks++;
                return Task.CompletedTask;
            }
            protected override void SendTurnKeyEvent(bool leftA, bool keyUp) { }
            protected override void SendSyntheticBackwardKeyEvent(bool keyUp) { }
            protected override void SendSyntheticForwardKeyEvent(bool keyUp)
            {
                if (!keyUp) ForwardKeyDowns++;
                else ForwardKeyUps++;
            }
        }
    }
}
