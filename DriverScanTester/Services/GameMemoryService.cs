using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    public readonly record struct MaxHpManaReadResult(
        ulong ModuleBase,
        ulong PlayerPointerAddress,
        bool PlayerPointerReadSucceeded,
        ulong PlayerBase,
        ulong MaxHpAddress,
        bool MaxHpReadSucceeded,
        int MaxHp,
        ulong MaxManaAddress,
        bool MaxManaReadSucceeded,
        int MaxMana)
    {
        public bool PlayerBaseResolved => PlayerPointerReadSucceeded && PlayerBase != 0;
        public bool Success => PlayerBaseResolved && MaxHpReadSucceeded && MaxManaReadSucceeded;
    }

    public partial class GameMemoryService
    {
        internal readonly record struct InventorySnapshot(
            int[] ItemTypes,
            int[] ItemCounts,
            (byte Stat1, byte Stat2)[]? ItemStats = null);

        public delegate bool ReadMemoryDelegate(uint pid, ulong address, byte[] buffer, out uint bytesRead);
        public delegate bool WriteMemoryDelegate(uint pid, ulong address, byte[] buffer, out uint bytesWritten);

        private readonly uint _pid;
        private readonly ReadMemoryDelegate _read;
        private readonly WriteMemoryDelegate _write;
        private readonly ulong _moduleBase;
        private readonly int _pointerSize;
        private readonly Action<string> _log;
        private int _portalTraversalActive;

        internal bool IsPortalTraversalActive => Volatile.Read(ref _portalTraversalActive) != 0;

        internal bool TryBeginPortalTraversal()
            => Interlocked.CompareExchange(ref _portalTraversalActive, 1, 0) == 0;

        internal void EndPortalTraversal()
            => Volatile.Write(ref _portalTraversalActive, 0);

        internal (uint ProcessId, ulong ModuleBase) CameraSessionIdentity => (_pid, _moduleBase);

        /// <summary>
        /// Identity of the attached game session (process id + module base). Used to scope
        /// session-only state that must never leak into another game launch (e.g. the
        /// MouseOver calibration markers). Never persisted.
        /// </summary>
        internal (uint ProcessId, ulong ModuleBase) GameSessionIdentity => (_pid, _moduleBase);
        private readonly Lazy<long> _gameStartTicks;
        internal (uint ProcessId, ulong ModuleBase, long StartTicks) CalibrationLaunch =>
            (_pid, _moduleBase, _gameStartTicks.Value);

        internal bool TryGetPlayerAddress(out ulong address) =>
            TryReadPointer(_moduleBase + PlayerPtrOffset, out address);

        // Normal, repot and auxiliary recovery runners share this game attachment.
        private readonly object _buffInputGate = new();
        private bool _autoBuffInputReserved;
        private bool _weightDumpInputReserved;
        private bool _speedPotionRebuffReserved;
        private int _speedPotionInputsInProgress;
        private long _lastSpeedPotionInputTicks;
        internal DateTime LastSpeedPotionInputAt => new(Interlocked.Read(ref _lastSpeedPotionInputTicks), DateTimeKind.Utc);

        private readonly SpeedPotionBuff _redPotionBuff = new();
        private readonly SpeedPotionBuff _whitePotionBuff = new();

        private sealed class SpeedPotionBuff
        {
            internal HashSet<uint> Values { get; } = new();
            internal DateTime RetryAfter;
            internal string? LastDecision;
        }

        private SpeedPotionBuff GetSpeedPotionBuff(byte key) =>
            key == GameInput.RedPotionKey ? _redPotionBuff : _whitePotionBuff;

        internal bool NeedsSpeedPotion(byte key, SpeedPotionSnapshot? snapshot, DateTime now)
        {
            var buff = GetSpeedPotionBuff(key);
            bool active = snapshot?.ActiveIds.Overlaps(buff.Values) == true;
            if (active)
                buff.RetryAfter = DateTime.MinValue;

            string decision = snapshot switch
            {
                null => "buff slots unreadable",
                _ when active => "buff active",
                _ when !snapshot.HasFreeSlot => "buff slots full",
                _ when now < buff.RetryAfter => "waiting to retry",
                _ when buff.Values.Count == 0 => "learning needed",
                _ => "buff missing"
            };
            if (buff.LastDecision != decision)
            {
                buff.LastDecision = decision;
                _log($"[SpeedPot] Key {GameInput.FormatVirtualKey(key)} check: {decision}, " +
                     $"expected={FormatPotionBuffIds(buff.Values)}, slots={FormatPotionBuffSlots(snapshot)}.");
            }

            return snapshot?.HasFreeSlot == true && !active && now >= buff.RetryAfter;
        }

        private static string FormatPotionBuffSlots(SpeedPotionSnapshot? snapshot) =>
            snapshot is null ? "unreadable" : $"[{string.Join(",", snapshot.Slots.Select(slot => $"{slot.Id}/{slot.RemainingSeconds:F1}s"))}]";

        private static string FormatPotionBuffIds(IEnumerable<uint> ids) => $"[{string.Join(",", ids)}]";

        private static string FormatSpeedPotionCounts((short Red, short White)? counts) =>
            counts is { } stock ? $"red={stock.Red}, white={stock.White}" : "unreadable";

        internal async Task<(short Red, short White)?> WaitForSpeedPotionConsumptionAsync(
            byte key, (short Red, short White) before, Func<int, CancellationToken, Task> delay, CancellationToken token)
        {
            const int pollMs = 100;
            const int maximumWaitMs = 3_000;
            bool redKey = key == GameInput.RedPotionKey;
            int elapsed = BotConstants.SpeedPotion.BuffConfirmationDelayMs;
            await delay(elapsed, token);

            while (true)
            {
                token.ThrowIfCancellationRequested();
                var after = ReadSpeedPotionCounts();
                if (elapsed >= maximumWaitMs ||
                    after is { } counts && (redKey ? counts.Red < before.Red : counts.White < before.White))
                    return after;

                await delay(pollMs, token);
                elapsed += pollMs;
            }
        }

        internal bool RecordSpeedPotionAttempt(byte key, string source, SpeedPotionSnapshot before,
            (short Red, short White) stockBefore, (short Red, short White)? stockAfter, DateTime now)
        {
            var after = ReadSpeedPotionSnapshot();
            _log($"[SpeedPot] {source} key {GameInput.FormatVirtualKey(key)} result: " +
                 $"stock before=({FormatSpeedPotionCounts(stockBefore)}), after=({FormatSpeedPotionCounts(stockAfter)}), " +
                 $"slots before={FormatPotionBuffSlots(before)}, after={FormatPotionBuffSlots(after)}.");

            if (after is not null && after.HolderAddress != before.HolderAddress)
            {
                var buff = GetSpeedPotionBuff(key);
                buff.RetryAfter = now + BotConstants.AutoBuff.RetryDelay;
                _log($"[SpeedPot] Buff slot holder changed from 0x{before.HolderAddress:X} to 0x{after.HolderAddress:X} during the key press. Result discarded.");
                return false;
            }

            bool consumed = stockAfter is { } counts && (key == GameInput.RedPotionKey
                ? counts.Red < stockBefore.Red
                : counts.White < stockBefore.White);
            RecordSpeedPotionBuff(key, before, after, consumed, now);
            return consumed;
        }

        private void RecordSpeedPotionBuff(byte key, SpeedPotionSnapshot before,
            SpeedPotionSnapshot? after, bool consumed, DateTime now)
        {
            var buff = GetSpeedPotionBuff(key);
            var label = GameInput.FormatVirtualKey(key);
            // An already-active variant may keep its ID when the game resets its timer.
            const float refreshThresholdSeconds = 1f;
            uint[] changed = after?.Slots
                .Where(slot => slot.IsActive && !before.Slots.Any(previous =>
                    previous.IsActive && previous.Id == slot.Id &&
                    previous.RemainingSeconds + refreshThresholdSeconds >= slot.RemainingSeconds))
                .Select(slot => slot.Id).Distinct().ToArray() ?? [];
            if (consumed && changed.Length == 1 && !_redPotionBuff.Values.Contains(changed[0]) &&
                !_whitePotionBuff.Values.Contains(changed[0]))
            {
                buff.Values.Add(changed[0]);
                buff.RetryAfter = DateTime.MinValue;
                _log($"[SpeedPot] Learned buff for key {label}: value={changed[0]}.");
                return;
            }

            if (after?.ActiveIds.Overlaps(buff.Values) == true)
            {
                buff.RetryAfter = DateTime.MinValue;
                _log($"[SpeedPot] Key {label} buff confirmed: active={FormatPotionBuffIds(after.ActiveIds.Intersect(buff.Values))}.");
                return;
            }
            buff.RetryAfter = now + BotConstants.AutoBuff.RetryDelay;
            _log($"[SpeedPot] Key {label} buff unconfirmed: expected={FormatPotionBuffIds(buff.Values)}, " +
                 $"consumptionConfirmed={consumed}, newOrRefreshed=[{string.Join(",", changed)}]. " +
                 $"Retrying in {BotConstants.AutoBuff.RetryDelay.TotalSeconds:F0}s.");
        }

        internal static bool CanUseSpeedPotion(byte key, int red, int white)
        {
            const int reserve = BotConstants.Repot.PotionSlotReserve;
            return key switch
            {
                GameInput.RedPotionKey => red > reserve,
                GameInput.WhitePotionKey => white > reserve,
                _ => false
            };
        }

        internal bool TryReserveSpeedPotionRebuff()
        {
            lock (_buffInputGate)
            {
                if (_speedPotionRebuffReserved || _weightDumpInputReserved || _autoBuffInputReserved)
                    return false;
                _speedPotionRebuffReserved = true;
                return true;
            }
        }

        internal void ReleaseSpeedPotionRebuff()
        {
            lock (_buffInputGate)
                _speedPotionRebuffReserved = false;
        }

        internal bool TryReserveAutoBuffInput(out string? owner)
        {
            lock (_buffInputGate)
            {
                owner = (_weightDumpInputReserved, _autoBuffInputReserved, _speedPotionInputsInProgress) switch
                {
                    (true, _, _) => "Loot Priority Weight Dump",
                    (_, true, _) => "Automatic Buffs",
                    (_, _, > 0) => "a speed potion key press",
                    _ when _speedPotionRebuffReserved => "a speed potion rebuff",
                    _ => null
                };
                if (owner != null)
                    return false;
                _autoBuffInputReserved = true;
                return true;
            }
        }

        internal void ReleaseAutoBuffInput()
        {
            lock (_buffInputGate)
                _autoBuffInputReserved = false;
        }

        internal bool TryReserveWeightDumpInput()
        {
            lock (_buffInputGate)
            {
                if (_autoBuffInputReserved || _weightDumpInputReserved || _speedPotionRebuffReserved)
                    return false;
                _weightDumpInputReserved = true;
                return true;
            }
        }

        internal void ReleaseWeightDumpInput()
        {
            lock (_buffInputGate)
                _weightDumpInputReserved = false;
        }

        // A press holds a reservation for its full synchronous send.
        internal bool TryExecuteSpeedPotionInput(Action send, Func<DateTime> utcNow)
        {
            lock (_buffInputGate)
            {
                if (_autoBuffInputReserved)
                    return false;

                _speedPotionInputsInProgress++;
            }

            DateTime? sentAt = null;
            try
            {
                send();
                sentAt = utcNow();
                return true;
            }
            finally
            {
                lock (_buffInputGate)
                {
                    if (sentAt is { } time && time.Ticks > _lastSpeedPotionInputTicks)
                        Interlocked.Exchange(ref _lastSpeedPotionInputTicks, time.Ticks);
                    _speedPotionInputsInProgress--;
                }
            }
        }

        // --- Offsets from MovementSystem ---
        private const ulong PlayerPtrOffset = BotConstants.MemoryOffsets.PlayerPtr;
        private const ulong XOffset = BotConstants.MemoryOffsets.X;
        private const ulong YOffset = BotConstants.MemoryOffsets.Y;
        private const ulong HpOffset = BotConstants.MemoryOffsets.Hp;
        private const ulong MaxHpOffset = BotConstants.MemoryOffsets.MaxHp;
        private const ulong ManaOffset = BotConstants.MemoryOffsets.Mana;
        private const ulong MaxMpOffset = BotConstants.MemoryOffsets.MaxMp;
        private const ulong IsInCityOffset = BotConstants.MemoryOffsets.IsInCity;
        private const ulong MapNumberOffset = BotConstants.MemoryOffsets.MapNumber;
        private const ulong CurrentMapOffset = BotConstants.MemoryOffsets.CurrentMap;
        private const ulong CurrentWeightOffset = BotConstants.MemoryOffsets.CurrentWeight;
        private const ulong MaxWeightOffset = BotConstants.MemoryOffsets.MaxWeight;
        private const ulong RunSpeedOffset = BotConstants.MemoryOffsets.RunSpeed;
        private const ulong SkillSpeedOffset = BotConstants.MemoryOffsets.SkillSpeed;
        private const ulong Animation1Offset = BotConstants.MemoryOffsets.Animation1;
        private const ulong Animation2Offset = BotConstants.MemoryOffsets.Animation2;
        private const ulong InventorySlotHPCountOffset = BotConstants.MemoryOffsets.InventorySlotHPCount;
        private const ulong ManaPotionsCountOffset = BotConstants.MemoryOffsets.ManaPotionsCount;
        private const ulong WhitePotionsCountOffset = BotConstants.MemoryOffsets.WhitePotionsCount;
        private const ulong RedPotionsCountOffset = BotConstants.MemoryOffsets.RedPotionsCount;
        private const ulong SorPotionsCountOffset = BotConstants.MemoryOffsets.SorPotionsCount;
        private const ulong InventoryFirstSlotSellValueOffset = BotConstants.MemoryOffsets.InventoryFirstSlotSellValue;
        private const ulong TargetSelectedOffset = BotConstants.MemoryOffsets.TargetSelected;
        private const ulong AttackSpeed1Offset = BotConstants.MemoryOffsets.AttackSpeed1;
        private const ulong AttackSpeed2Offset = BotConstants.MemoryOffsets.AttackSpeed2;
        private const ulong CurrentActionOffset = BotConstants.MemoryOffsets.CurrentAction;
        private const ulong CurrentClassPlayerOffset = BotConstants.MemoryOffsets.CurrentClassPlayer;
        private const ulong MoneySegelOffset = BotConstants.MemoryOffsets.MoneySegel;
        // A_CurrentAction values: 0=idle, 3=running, 4=being hit, 7=attacking -knight no weapon
        // A_CurrentAction values: 25=idle, 27=running, 28wd=being hit, 39=attacking -knight sword


        private const ulong CameraPtrOffset = BotConstants.MemoryOffsets.CameraPtr;
        private const ulong CameraDistanceOffset = BotConstants.MemoryOffsets.CameraDistance;
        private const ulong CameraAngleOffset = BotConstants.MemoryOffsets.CameraAngle;
        private const ulong CameraVerticalAngleOffset = BotConstants.MemoryOffsets.CameraVerticalAngle;

        /// <summary>
        /// Horizontal camera yaw offset — full 32-bit float.
        /// Reads/writes must treat this as a 4-byte value; reading only the
        /// upper 2 bytes (i.e. <c>+0x1AA</c>) yields a corrupt, partial value.
        /// </summary>
        private const int CameraAngleOffsetLocal = (int)BotConstants.MemoryOffsets.CameraAngle;

        // --- Offsets from RepotAddress ---
        private const ulong BaseNormalMOffset = BotConstants.MemoryOffsets.BaseNormalM;
        private const ulong UiWindowMOffset = BotConstants.MemoryOffsets.UiWindowM;
        private const int ShopWindow2MOffset = BotConstants.MemoryOffsets.ShopWindow2M;
        private const int ShopWindowOffset1 = BotConstants.MemoryOffsets.ShopWindow1;
        private const int InventoryOpenOffset = BotConstants.MemoryOffsets.InventoryOpen;

        // --- Dialog box open state (S_IsDialogOpen1) ---
        private const int DialogOpenPtrOffset = BotConstants.MemoryOffsets.DialogOpenPtr;
        private const int DialogOpen1Offset = BotConstants.MemoryOffsets.DialogOpen1;

        // --- Cast-speed buff state ([[Ares.exe + 0x489BE8] + 0x178] + 0x13A) ---
        private const int CastSpeedBuffPtrOffset = BotConstants.MemoryOffsets.CastSpeedBuffPtr;
        private const int CastSpeedBuffOffset = BotConstants.MemoryOffsets.CastSpeedBuff;

        // --- Buff-slot array ([[Ares.exe + 0x489BE8] + 0x178] + 0x12C + i * 0x50) ---
        private const int BuffSlotsPtrOffset = BotConstants.MemoryOffsets.BuffSlotsPtr;
        private const int FirstBuffSlotOffset = BotConstants.MemoryOffsets.FirstBuffSlot;
        private const int BuffSlotSize = BotConstants.MemoryOffsets.BuffSlotSize;

        private const int SellerWindow2MOffset = BotConstants.MemoryOffsets.SellerWindow2M;
        private const int InventoryWindow2MOffset = BotConstants.MemoryOffsets.InventoryWindow2M;
        private const int StorageWindow2MOffset = BotConstants.MemoryOffsets.StorageWindow2M;
        private const int ShopWindowOffset2 = BotConstants.MemoryOffsets.ShopWindow2;
        private const int SellerWindowOffset1 = BotConstants.MemoryOffsets.SellerWindow1;
        private const int StorageWindowOffset1 = BotConstants.MemoryOffsets.StorageWindow1;
        private const int StorageWindowOffset2 = BotConstants.MemoryOffsets.StorageWindow2;
        private const int StorageWindowOffset3 = BotConstants.MemoryOffsets.StorageWindow3;
        private const int InventoryWindowOffset1 = BotConstants.MemoryOffsets.InventoryWindow1;
        private const int InventoryWindowOffset2 = BotConstants.MemoryOffsets.InventoryWindow2;
        private const int InventoryCurrentTabOffset = BotConstants.MemoryOffsets.InventoryCurrentTab;
        private const int InventoryCurrentTabMOffset = BotConstants.MemoryOffsets.InventoryCurrentTabM;
        private const int DeleteWindowOffset = BotConstants.MemoryOffsets.DeleteWindow;
        private const int SellItemSelectedOffset = BotConstants.MemoryOffsets.SellItemSelected;
        private const int SlotHPOffset = BotConstants.MemoryOffsets.SlotHP;
        private const int SlotMannaOffset = BotConstants.MemoryOffsets.SlotManna;
        private const int SlotRedPotOffset = BotConstants.MemoryOffsets.SlotRedPot;
        private const int SlotWhitePotOffset = BotConstants.MemoryOffsets.SlotWhitePot;
        private const int SlotFirstSellOffset = BotConstants.MemoryOffsets.SlotFirstSell;
        private const int SlotFirstStorageValueOffset = BotConstants.MemoryOffsets.SlotFirstStorageValue;

        private const ulong InventoryTestPtrOffset = BotConstants.MemoryOffsets.InventoryTestPtr;
        private const ulong InventoryTestSubOffset = BotConstants.MemoryOffsets.InventoryTestSub;

        // --- Constants from RepotAddress ---
        public const int ItemCount1 = BotConstants.GameMagicValues.ItemCount1;
        public const int MannaPotionsCountValue = BotConstants.GameMagicValues.MannaPotionsCountValue;
        public const int WhitePotionsCountValue = BotConstants.GameMagicValues.WhitePotionsCountValue;
        public const int RedPotionsCountValue = BotConstants.GameMagicValues.RedPotionsCountValue;
        public static readonly int[] ItemsNotForSaleValues = BotConstants.GameMagicValues.ItemsNotForSale;

        // --- Offsets from LootAddress ---
        public const int SOD = BotConstants.GameMagicValues.Sod;
        public const int SOP = BotConstants.GameMagicValues.Sop;
        private const ulong CurrentItemHighlightedTypeOffset = BotConstants.MemoryOffsets.CurrentItemHighlightedType;
        private const int PositionXOffset = BotConstants.MemoryOffsets.PositionX;

        // --- Offsets from HealManaSystem ---
        private const ulong HealManaBasePtrAddr2 = BotConstants.MemoryOffsets.HealManaBasePtr2;
        private const ulong HealManaOffset2 = BotConstants.MemoryOffsets.HealManaOffset2;
        private const ulong HealManaBasePtrAddr1 = BotConstants.MemoryOffsets.HealManaBasePtr1;
        private const ulong HealManaOffset1 = BotConstants.MemoryOffsets.HealManaOffset1;

        // --- Offsets for NPC mouseover ---
        private const ulong IsNpcMousePointedPtrOffset = BotConstants.MemoryOffsets.IsNpcMousePointedPtr;
        private const ulong IsNpcMousePointedOffset = BotConstants.MemoryOffsets.IsNpcMousePointed;

        // --- Offsets for S_IsSellerPointed (seller mouseover) ---
        private const ulong IsSellerPointedPtrOffset = BotConstants.MemoryOffsets.IsSellerPointedPtr;
        private const ulong IsSellerPointedOffset = BotConstants.MemoryOffsets.IsSellerPointed;

        public GameMemoryService(uint pid, ReadMemoryDelegate read, WriteMemoryDelegate write, ulong moduleBase, int pointerSize, Action<string> log)
        {
            _pid = pid;
            _gameStartTicks = new Lazy<long>(() =>
            {
                try
                {
                    using var process = Process.GetProcessById(checked((int)pid));
                    return process.StartTime.ToUniversalTime().Ticks;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                    or System.ComponentModel.Win32Exception or OverflowException)
                {
                    return 0; // No reliable launch timestamp: keep confirmation in memory only.
                }
            });
            _read = read;
            _write = write;
            _moduleBase = moduleBase;
            _pointerSize = pointerSize;
            _log = log;
        }

        #region Memory Helpers

        private bool TryReadPointer(ulong address, out ulong value)
        {
            value = 0;
            if (_pointerSize != 4 && _pointerSize != 8)
                return false;

            byte[] buf = new byte[_pointerSize];
            if (!_read(_pid, address, buf, out uint bytesRead) || bytesRead != _pointerSize)
                return false;

            value = _pointerSize == 8 ? BitConverter.ToUInt64(buf, 0) : BitConverter.ToUInt32(buf, 0);
            return true;
        }

        private bool TryReadByte(ulong address, out byte value)
        {
            value = 0;
            byte[] buf = new byte[sizeof(byte)];
            if (!_read(_pid, address, buf, out uint bytesRead) || bytesRead != sizeof(byte))
                return false;

            value = buf[0];
            return true;
        }

        private bool TryReadShort(ulong address, out short value)
        {
            value = 0;
            byte[] buf = new byte[sizeof(short)];
            if (!_read(_pid, address, buf, out uint bytesRead) || bytesRead != sizeof(short))
                return false;

            // A_MaxHP and A_MaxMP are configured as LockValueType.Short in the
            // existing address files; LockAddressEntryViewModel decodes Short as Int16.
            value = BitConverter.ToInt16(buf, 0);
            return true;
        }

        private bool TryReadInt(ulong address, out int value)
        {
            value = 0;
            byte[] buf = new byte[sizeof(int)];
            if (!_read(_pid, address, buf, out uint bytesRead) || bytesRead != sizeof(int))
                return false;

            value = BitConverter.ToInt32(buf, 0);
            return true;
        }

        private ulong ReadPointer(ulong address)
        {
            byte[] buf = new byte[_pointerSize];
            if (_read(_pid, address, buf, out uint bytesRead) && bytesRead == _pointerSize)
            {
                return _pointerSize == 8 ? BitConverter.ToUInt64(buf, 0) : BitConverter.ToUInt32(buf, 0);
            }
            return 0;
        }

        private byte ReadByte(ulong address)
        {
            byte[] buf = new byte[1];
            if (_read(_pid, address, buf, out uint bytesRead) && bytesRead == 1)
            {
                return buf[0];
            }
            return 0;
        }

        private short ReadShort(ulong address)
        {
            byte[] buf = new byte[2];
            if (_read(_pid, address, buf, out uint bytesRead) && bytesRead == 2)
            {
                return BitConverter.ToInt16(buf, 0);
            }
            return 0;
        }

        private ushort ReadUShort(ulong address)
        {
            byte[] buf = new byte[2];
            if (_read(_pid, address, buf, out uint bytesRead) && bytesRead == 2)
            {
                return BitConverter.ToUInt16(buf, 0);
            }
            return 0;
        }

        private int ReadInt(ulong address)
        {
            byte[] buf = new byte[4];
            if (_read(_pid, address, buf, out uint bytesRead) && bytesRead == 4)
            {
                return BitConverter.ToInt32(buf, 0);
            }
            return 0;
        }

        private float ReadFloat(ulong address)
        {
            byte[] buf = new byte[4];
            if (_read(_pid, address, buf, out uint bytesRead) && bytesRead == 4)
            {
                return BitConverter.ToSingle(buf, 0);
            }
            return 0;
        }

        private bool WriteFloat(ulong address, float value)
        {
            byte[] buf = BitConverter.GetBytes(value);
            return _write(_pid, address, buf, out _);
        }

        private bool WriteInt(ulong address, int value)
        {
            byte[] buf = BitConverter.GetBytes(value);
            return _write(_pid, address, buf, out _);
        }

        private bool WriteShort(ulong address, short value)
        {
            byte[] buf = BitConverter.GetBytes(value);
            return _write(_pid, address, buf, out _);
        }

        #endregion

        #region Movement System Data

        public (float x, float y, bool success) GetPlayerPosition()
        {
            ulong ptrAddr = _moduleBase + PlayerPtrOffset;
            ulong playerBase = ReadPointer(ptrAddr);
            if (playerBase == 0) return (0, 0, false);

            bool xRead = TryReadShort(playerBase + XOffset, out short xVal);
            bool yRead = TryReadShort(playerBase + YOffset, out short yVal);
            if (!xRead || !yRead)
                return (0, 0, false);

            return ((float)xVal, (float)yVal, true);
        }

        /// <summary>
        /// Reads the player pointer ONCE and then reads the map, X and Y from that same
        /// player base. This is the coherent snapshot used by position synchronization:
        /// separate <see cref="GetMapNumber"/> / <see cref="GetPlayerPosition"/> calls
        /// can otherwise pair a new map with coordinates from a different player object
        /// during a map transition.
        ///
        /// Failed reads are reported through the snapshot flags — never as a silent
        /// position (0, 0) or a fabricated map.
        /// </summary>
        public PlayerStateSnapshot GetPlayerStateSnapshot()
        {
            ulong pointerAddress = _moduleBase + PlayerPtrOffset;
            bool pointerRead = TryReadPointer(pointerAddress, out ulong playerBase) && playerBase != 0;

            bool mapRead = false;
            int map = 0;
            bool positionRead = false;
            short x = 0;
            short y = 0;

            if (pointerRead)
            {
                mapRead = TryReadInt(playerBase + CurrentMapOffset, out map);
                bool xRead = TryReadShort(playerBase + XOffset, out x);
                bool yRead = TryReadShort(playerBase + YOffset, out y);
                positionRead = xRead && yRead;
            }

            return new PlayerStateSnapshot(
                pointerRead,
                playerBase,
                mapRead,
                map,
                positionRead,
                x,
                y,
                DateTime.UtcNow);
        }

        internal (float X, float Y)? ReadPrecisePlayerPosition(PlayerStateSnapshot player, int expectedMap)
        {
            if (!player.HasCoherentState || player.Map != expectedMap)
                return null;

            var bytes = new byte[PrecisePlayerPosition.ReadLength];
            if (!_read(_pid, player.PlayerBase + PrecisePlayerPosition.XOffset, bytes, out uint bytesRead) ||
                bytesRead != bytes.Length ||
                !TryReadInt(player.PlayerBase + CurrentMapOffset, out int map) || map != player.Map ||
                !TryReadPointer(_moduleBase + PlayerPtrOffset, out ulong playerBase) || playerBase != player.PlayerBase)
                return null;

            return PrecisePlayerPosition.Decode(bytes, player.X, player.Y);
        }

        internal const ulong MovementDiagnosticCandidateXOffset = PrecisePlayerPosition.XOffset;
        internal const ulong MovementDiagnosticCandidateYOffset = PrecisePlayerPosition.YOffset;
        internal const int MovementDiagnosticPositionScanRadius = 20;

        internal (int? XBits, int? YBits, byte? Action, int? Animation1, bool? SamePlayerAndMap,
            byte[]? XNeighborhood, byte[]? YNeighborhood)
            ReadMovementDiagnosticFields(PlayerStateSnapshot snapshot)
        {
            if (!snapshot.PlayerPointerReadSucceeded || snapshot.PlayerBase == 0)
                return default;

            ulong playerBase = snapshot.PlayerBase;
            byte[]? xNeighborhood = ReadMovementDiagnosticPositionNeighborhood(playerBase + XOffset);
            byte[]? yNeighborhood = ReadMovementDiagnosticPositionNeighborhood(playerBase + YOffset);
            const int candidateXIndex = MovementDiagnosticPositionScanRadius + (int)MovementDiagnosticCandidateXOffset - (int)XOffset;
            int? x = xNeighborhood != null && xNeighborhood.Length >= candidateXIndex + sizeof(int)
                ? BitConverter.ToInt32(xNeighborhood, candidateXIndex)
                : TryReadInt(playerBase + MovementDiagnosticCandidateXOffset, out int xBits) ? xBits : null;
            int? y = TryReadInt(playerBase + MovementDiagnosticCandidateYOffset, out int yBits) ? yBits : null;
            byte? action = TryReadByte(playerBase + CurrentActionOffset, out byte actionByte) ? actionByte : null;
            int? animation = TryReadInt(playerBase + Animation1Offset, out int animationValue) ? animationValue : null;

            // These are sequential reads. Check whether the player or map changed across
            // them before treating the tile and candidate values as comparable.
            bool mapRead = TryReadInt(playerBase + CurrentMapOffset, out int currentMap) && currentMap != 0;
            bool pointerRead = TryReadPointer(_moduleBase + PlayerPtrOffset, out ulong currentPlayer) && currentPlayer != 0;
            bool? samePlayerAndMap = snapshot.MapReadSucceeded && snapshot.Map != 0 && mapRead && pointerRead
                ? currentPlayer == playerBase && currentMap == snapshot.Map
                : null;

            return (x, y, action, animation, samePlayerAndMap, xNeighborhood, yNeighborhood);
        }

        private byte[]? ReadMovementDiagnosticPositionNeighborhood(ulong centerAddress)
        {
            // The final candidate starts at +radius and also needs four readable bytes.
            var bytes = new byte[2 * MovementDiagnosticPositionScanRadius + sizeof(int)];
            if (!_read(_pid, centerAddress - MovementDiagnosticPositionScanRadius, bytes, out uint bytesRead) ||
                bytesRead == 0 || bytesRead > bytes.Length)
                return null;

            return bytesRead == bytes.Length ? bytes : bytes[..(int)bytesRead];
        }

        /// <summary>
        /// Reads the raw camera rotation (horizontal yaw) from memory as a
        /// 32-bit float in radians. The value is normalised to the [0, 2π)
        /// range so callers always see a positive, monotonically-comparable angle.
        /// </summary>
        public float GetCameraAngle()
        {
            return NormalizeRadians(ReadCameraAngleRadians());
        }

        /// <summary>
        /// Reads the raw 32-bit camera-yaw value. Unlike <see cref="ReadCameraAngleRadians"/>,
        /// this reports pointer/read failures explicitly so a caller never mistakes a failed
        /// read for the valid angle 0.
        /// </summary>
        public bool TryGetCameraAngleBits(out int angleBits)
        {
            angleBits = 0;
            if (!TryReadPointer(_moduleBase + CameraPtrOffset, out ulong cameraBase) || cameraBase == 0)
                return false;

            return TryReadInt(cameraBase + (ulong)CameraAngleOffsetLocal, out angleBits);
        }

        /// <summary>
        /// Writes and verifies the raw 32-bit camera-yaw value. The exact bits are preserved
        /// because camera-angle values are stored as a float, not an integer angle.
        /// </summary>
        public bool TrySetCameraAngleBits(int angleBits)
        {
            if (!TryReadPointer(_moduleBase + CameraPtrOffset, out ulong cameraBase) || cameraBase == 0)
                return false;

            ulong address = cameraBase + (ulong)CameraAngleOffsetLocal;
            return WriteInt(address, angleBits) &&
                   TryReadInt(address, out int actualBits) &&
                   actualBits == angleBits;
        }

        /// <summary>
        /// Writes the camera rotation (horizontal yaw) to memory as a
        /// 32-bit float in radians. The caller is expected to pass an angle
        /// in the [0, 2π) range, matching what <see cref="GetCameraAngle"/> returns.
        /// Internally the float is serialised to its <see cref="int"/> bit
        /// pattern and written as a 32-bit integer at <c>+0x1A8</c>, so the
        /// value round-trips without truncation.
        /// </summary>
        public void SetCameraAngle(float radians)
        {
            ulong ptrAddr = _moduleBase + CameraPtrOffset;
            ulong cameraBase = ReadPointer(ptrAddr);
            if (cameraBase == 0) return;

            int bits = BitConverter.SingleToInt32Bits(radians);
            WriteInt(cameraBase + (ulong)CameraAngleOffsetLocal, bits);
        }

        // ────────────────────────────────────────────────────────────
        //  CENTRAL CAMERA-ANGLE HELPER
        //  All camera-angle reads/writes should go through this set of
        //  methods so the address, byte-width, and serialisation format
        //  are kept in one place. The legacy approach of reading the upper
        //  2 bytes at +0x1AA or interpreting partial-byte values like
        //  16585/16635 as a real angle is incorrect — those are fragments
        //  of the 32-bit float at +0x1A8.
        // ────────────────────────────────────────────────────────────

        /// <summary>
        /// Cardinal directions that have a pre-computed exact bit-pattern
        /// stored under <see cref="BotConstants.CameraAngleBits"/>. Use
        /// <see cref="SetCameraAngle(CameraCardinalAngle)"/> to set the
        /// camera to one of these exact angles without any rounding error.
        /// </summary>
        public enum CameraCardinalAngle
        {
            North0,
            East90,
            South180,
            Deg240,
            West270,
            North360
        }

        /// <summary>
        /// Resolves a <see cref="CameraCardinalAngle"/> to its exact
        /// 32-bit float bit-pattern (as <see cref="int"/>). These values
        /// come from a measured read of the 4-byte float at +0x1A8.
        /// </summary>
        public static int GetCameraAngleInt(CameraCardinalAngle angle)
        {
            return angle switch
            {
                CameraCardinalAngle.North0   => BotConstants.CameraAngleBits.North_0Deg,
                CameraCardinalAngle.East90   => BotConstants.CameraAngleBits.East_90Deg,
                CameraCardinalAngle.South180 => BotConstants.CameraAngleBits.South_180Deg,
                CameraCardinalAngle.West270  => BotConstants.CameraAngleBits.West_270Deg,
                CameraCardinalAngle.North360 => BotConstants.CameraAngleBits.North_360Deg,
                _ => BotConstants.CameraAngleBits.North_0Deg
            };
        }

        /// <summary>
        /// Reads the camera horizontal yaw as the raw 4-byte float stored
        /// at <c>+0x1A8</c>. The returned value is in radians and is NOT
        /// normalised — multiple full rotations will accumulate.
        /// </summary>
        public float ReadCameraAngleRadians()
        {
            ulong ptrAddr = _moduleBase + CameraPtrOffset;
            ulong cameraBase = ReadPointer(ptrAddr);
            if (cameraBase == 0) return 0f;
            return ReadFloat(cameraBase + (ulong)CameraAngleOffsetLocal);
        }

        /// <summary>
        /// Reads the camera horizontal yaw and returns it as a normalised
        /// degree value in <c>[0, 360)</c>.
        /// </summary>
        public float ReadCameraAngleDegreesNormalized()
        {
            float radians = ReadCameraAngleRadians();
            float degrees = RadiansToDegrees(radians);
            return NormalizeDegrees(degrees);
        }

        /// <summary>
        /// Writes the exact 32-bit float bit-pattern (as <see cref="int"/>)
        /// to <c>+0x1A8</c>. Use this when the bit-pattern is already known,
        /// e.g. from <see cref="GetCameraAngleInt(CameraCardinalAngle)"/>.
        /// </summary>
        public void WriteCameraAngleInt(int angleIntValue)
        {
            ulong ptrAddr = _moduleBase + CameraPtrOffset;
            ulong cameraBase = ReadPointer(ptrAddr);
            if (cameraBase == 0) return;
            WriteInt(cameraBase + (ulong)CameraAngleOffsetLocal, angleIntValue);
        }

        /// <summary>
        /// Sets the camera horizontal yaw to a known cardinal direction by
        /// writing its pre-computed exact bit-pattern. This bypasses any
        /// float-to-int conversion rounding, so the result is exact.
        /// </summary>
        public void SetCameraAngle(CameraCardinalAngle angle)
        {
            WriteCameraAngleInt(GetCameraAngleInt(angle));
        }

        /// <summary>
        /// Emits a one-line diagnostic log of the camera angle: raw 32-bit
        /// integer at <c>+0x1A8</c>, hex representation, radians, degrees,
        /// and degrees normalised to <c>[0, 360)</c>.
        /// </summary>
        public void LogCameraAngleDebug()
        {
            ulong ptrAddr = _moduleBase + CameraPtrOffset;
            ulong cameraBase = ReadPointer(ptrAddr);
            if (cameraBase == 0)
            {
                _log?.Invoke($"[CameraAngle] cameraBase=0 (pointer chain failed).");
                return;
            }

            int raw = ReadInt(cameraBase + (ulong)CameraAngleOffsetLocal);
            float radians = BitConverter.Int32BitsToSingle(raw);
            float degrees = RadiansToDegrees(radians);
            float normalized = NormalizeDegrees(degrees);

            _log?.Invoke($"[CameraAngle] rawInt={raw}, hex=0x{raw:X8}, radians={radians:F6}, degrees={degrees:F3}, normalized={normalized:F3}");
        }

        // ── Unit-conversion helpers used by the camera-angle API ──

        /// <summary>Wraps an angle in degrees into the <c>[0, 360)</c> range.</summary>
        public static float NormalizeDegrees(float degrees)
        {
            degrees %= 360.0f;
            if (degrees < 0.0f) degrees += 360.0f;
            return degrees;
        }

        /// <summary>Wraps an angle in radians into the <c>[0, 2π)</c> range.</summary>
        public static float NormalizeRadians(float radians)
        {
            float twoPi = (float)(2.0 * Math.PI);
            if (float.IsNaN(radians) || float.IsInfinity(radians)) return 0f;
            float normalized = radians % twoPi;
            if (normalized < 0.0f) normalized += twoPi;
            return normalized;
        }

        /// <summary>Converts radians to degrees.</summary>
        public static float RadiansToDegrees(float radians) => radians * 180.0f / (float)Math.PI;

        /// <summary>Converts degrees to radians.</summary>
        public static float DegreesToRadians(float degrees) => degrees * (float)Math.PI / 180.0f;

        /// <summary>Reinterprets a 32-bit bit-pattern as a <see cref="float"/>.</summary>
        public static float IntBitsToFloat(int value) => BitConverter.Int32BitsToSingle(value);

        /// <summary>Reinterprets a <see cref="float"/> as its 32-bit bit-pattern.</summary>
        public static int FloatToIntBits(float value) => BitConverter.SingleToInt32Bits(value);

        /// <summary>
        /// Reads the raw unbounded vertical camera angle from memory (radians as 4-byte float).
        /// </summary>
        private float ReadRawCameraVerticalRadians()
        {
            ulong ptrAddr = _moduleBase + CameraPtrOffset;
            ulong cameraBase = ReadPointer(ptrAddr);
            if (cameraBase == 0) return 0;

            return ReadFloat(cameraBase + CameraVerticalAngleOffset);
        }

        /// <summary>
        /// Gets the camera vertical angle normalized to the [0, 2π) range (radians).
        /// Uses modulo (%) to prevent infinitely growing radian values from multiple full rotations.
        /// </summary>
        public float GetCameraVerticalRadians()
        {
            float raw = ReadRawCameraVerticalRadians();
            float twoPi = (float)(2 * Math.PI);
            float normalized = raw % twoPi;
            if (normalized < 0) normalized += twoPi;
            return normalized;
        }

        /// <summary>
        /// Gets the camera vertical angle in degrees (0–360), derived from the normalized radians.
        /// </summary>
        public float CameraVerticalDegrees
        {
            get { return GetCameraVerticalRadians() * (180f / (float)Math.PI); }
        }

        /// <summary>
        /// Sets the camera vertical angle from a radian float value.
        /// </summary>
        public void SetCameraVerticalAngle(float radians)
        {
            ulong ptrAddr = _moduleBase + CameraPtrOffset;
            ulong cameraBase = ReadPointer(ptrAddr);
            if (cameraBase == 0) return;

            WriteFloat(cameraBase + CameraVerticalAngleOffset, radians);
        }

        public void SetCameraDistance(short distance)
        {
            ulong ptrAddr = _moduleBase + CameraPtrOffset;
            ulong cameraBase = ReadPointer(ptrAddr);
            if (cameraBase == 0) return;

            WriteShort(cameraBase + CameraDistanceOffset, distance);
        }

        public bool TryGetCameraDistance(out short distance)
        {
            distance = 0;
            if (!TryReadPointer(_moduleBase + CameraPtrOffset, out ulong cameraBase) || cameraBase == 0)
                return false;

            return TryReadShort(cameraBase + CameraDistanceOffset, out distance);
        }

        public bool TrySetCameraDistance(short distance)
            => TrySetCameraShort(CameraDistanceOffset, distance);

        /// <summary>
        /// Reads the current camera vertical lock (16-bit, +0x1BE). Used by the W-key
        /// camera controller and loot-camera verification before and after a write.
        /// </summary>
        public bool TryGetCameraVerticalLock(out short verticalLock)
        {
            verticalLock = 0;
            if (!TryReadPointer(_moduleBase + CameraPtrOffset, out ulong cameraBase) || cameraBase == 0)
                return false;

            return TryReadShort(cameraBase + (ulong)BotConstants.MemoryOffsets.CameraVerticalLockOffset, out verticalLock);
        }

        /// <summary>
        /// Writes the camera vertical "lock" (16-bit) value, e.g. 16330 for the top-down
        /// stationary/NPC scan view or 16160 for the tilted movement view. The address is
        /// +0x1BE relative to the camera base, which is distinct from the float vertical
        /// angle at +0x1B0 (CameraVerticalAngle).
        /// </summary>
        public void SetCameraVerticalLock(short value)
        {
            ulong ptrAddr = _moduleBase + CameraPtrOffset;
            ulong cameraBase = ReadPointer(ptrAddr);
            if (cameraBase == 0) return;

            WriteShort(cameraBase + (ulong)BotConstants.MemoryOffsets.CameraVerticalLockOffset, value);
        }

        public bool TrySetCameraVerticalLock(short value)
            => TrySetCameraShort((ulong)BotConstants.MemoryOffsets.CameraVerticalLockOffset, value);

        private bool TrySetCameraShort(ulong cameraFieldOffset, short value)
        {
            ulong cameraBase = ReadPointer(_moduleBase + CameraPtrOffset);
            if (cameraBase == 0)
                return false;

            ulong address = cameraBase + cameraFieldOffset;
            return WriteShort(address, value) && ReadShort(address) == value;
        }

        public int GetSelectedTargetId()
        {
            return ReadSelectedTargetId();
        }

        internal bool TryGetSelectedTargetId(out int targetId)
        {
            // The current target ID is stored in the player structure. All target
            // classification must use this same source.
            targetId = 0;
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            return playerBase != 0 && TryReadInt(playerBase + TargetSelectedOffset, out targetId);
        }

        private int ReadSelectedTargetId() => TryGetSelectedTargetId(out int targetId) ? targetId : 0;

        /// <summary>
        /// Raw "an entity is selected" indicator: a positive target id below the legacy
        /// mob/player boundary. It is NOT proof of a monster (a real player was selected with
        /// TargetId=718 below that boundary on 2026-10-29), so it must never authorize an
        /// attack on its own. Use <see cref="CombatTargetSafety"/> for attack permission.
        /// </summary>
        public bool IsMobSelected()
        {
            return IsMobTargetId(ReadSelectedTargetId());
        }

        /// <summary>
        /// Classifies a raw target ID using the game's legacy mob/player ID boundary. A value
        /// ABOVE the boundary is a confirmed player; a value BELOW it is only a candidate
        /// monster — never proof. Attack permission additionally requires the independent
        /// other-player check in <see cref="CombatTargetSafety"/>.
        /// </summary>
        public static bool IsMobTargetId(int targetId)
        {
            // -1 (0xFFFFFFFF) means no target; valid mob/NPC IDs are positive and below the boundary.
            return targetId > 0 && targetId < BotConstants.Combat.MaxMobTargetId;
        }

        /// <summary>Returns true when a raw target ID belongs to a player character.</summary>
        public static bool IsPlayerTargetId(int targetId)
        {
            return targetId > BotConstants.Combat.MaxMobTargetId;
        }

        /// <summary>
        /// Returns true only when the current target ID in the player structure is a player character.
        /// </summary>
        public bool IsPlayerSelected()
        {
            return IsPlayerTargetId(ReadSelectedTargetId());
        }

        /// <summary>
        /// Checks whether the mouse is currently pointing at an NPC/mob (highlighted).
        /// Pointer: [Ares.exe + 0x489BC4] + 0x7C
        /// Returns 1 if pointed, 0 if not.
        /// </summary>
        public bool IsNpcMousePointed()
        {
            ulong ptrAddr = _moduleBase + IsNpcMousePointedPtrOffset;
            ulong baseAddr = ReadPointer(ptrAddr);
            if (baseAddr == 0) return false;
            return ReadByte(baseAddr + IsNpcMousePointedOffset) == 1;
        }

        /// <summary>
        /// Explicit-success variant of <see cref="IsNpcMousePointed"/>: distinguishes a
        /// failed pointer chain / read (false) from a successfully read "not highlighted"
        /// flag (true + <paramref name="pointed"/> = false). The slow NPC discovery scan
        /// uses the flag only as a diagnostic hint next to the hovered value.
        /// </summary>
        public bool TryReadIsNpcMousePointed(out bool pointed)
        {
            pointed = false;

            ulong ptrAddr = _moduleBase + IsNpcMousePointedPtrOffset;
            if (!TryReadPointer(ptrAddr, out ulong baseAddr) || baseAddr == 0)
                return false;

            if (!TryReadByte(baseAddr + IsNpcMousePointedOffset, out byte value))
                return false;

            pointed = value == 1;
            return true;
        }

        /// <summary>
        /// Reads the seller mouseover int (clong / 32-bit) from <c>[Ares.exe + 0x4883E8] + 0xC</c>.
        /// Returns 0 when the pointer chain fails (treat 0 as "not pointed").
        /// The expected value while the mouse is pointing at the seller/NPC is 138599240
        /// (0x0842DB48) — stable across sessions (Sesja 2-4, see MouseOverValues_Log.txt),
        /// because the game allocates the same NPC at the same address every launch.
        /// </summary>
        public int ReadIsSellerPointed()
        {
            ulong ptrAddr = _moduleBase + IsSellerPointedPtrOffset;
            ulong baseAddr = ReadPointer(ptrAddr);
            if (baseAddr == 0) return 0;
            return ReadInt(baseAddr + IsSellerPointedOffset);
        }

        /// <summary>
        /// Explicit-success variant of <see cref="ReadIsSellerPointed"/>: distinguishes a
        /// failed pointer chain / memory read (false) from a successfully read value —
        /// including a real 0 that means "nothing is under the cursor". The slow NPC
        /// discovery scan must never mistake a transient read failure for "no object".
        /// </summary>
        public bool TryReadIsSellerPointed(out int value)
        {
            value = 0;

            ulong ptrAddr = _moduleBase + IsSellerPointedPtrOffset;
            if (!TryReadPointer(ptrAddr, out ulong baseAddr) || baseAddr == 0)
                return false;

            return TryReadInt(baseAddr + IsSellerPointedOffset, out value);
        }

        /// <summary>
        /// Checks whether a loot item is currently under the mouse cursor by reading
        /// L_LootSelectedItem1 at <c>[Ares.exe + 0x4883E8] + 0xC</c> (same pointer as
        /// seller mouseover but interpreted as a 32-bit clong value).
        ///
        /// VALUE-BASED check against <see cref="BotConstants.GameMagicValues.LootMouseOverValue"/>:
        /// the item value is captured per session via the 'Mouseover Item' calibrate button
        /// (MainViewModel.CaptureItemMouseOver, persisted in MouseCalibration.json) and equals
        /// the hovered object's cl int (e.g. 0x073DEA10 = 121498128 for an item vs
        /// 0x0842DB48 = 138599240 for the seller NPC, hover dump 2026-08-04).
        ///
        /// A MOB or NPC under the cursor produces a DIFFERENT cl value, so exact matching
        /// cleanly separates ground items from mobs/NPCs. The previous STRUCTURAL check
        /// (value != 0 && !IsNpcMousePointed()) mistook mobs for items, because mobs do
        /// not set the NPC-highlight flag ([Ares.exe + 0x489BC4] + 0x7C).
        /// </summary>
        public bool IsLootMouseOver(int? expectedValue = null)
        {
            ulong ptrAddr = _moduleBase + IsSellerPointedPtrOffset;
            ulong baseAddr = ReadPointer(ptrAddr);
            if (baseAddr == 0) return false;
            int value = ReadInt(baseAddr + IsSellerPointedOffset);

            int itemValue = expectedValue ?? BotConstants.GameMagicValues.LootMouseOverValue;
            if (itemValue == 0)
            {
                // No calibration captured yet this session — warn once so the user
                // knows to hover an item and press 'Mouseover Item'.
                if (!_warnedNoLootCalibration)
                {
                    _warnedNoLootCalibration = true;
                    _log?.Invoke("[Loot] No item mouseover calibration (LootMouseOverValue=0) — hover a loot item and press the 'Mouseover Item' button in the Bot window to calibrate.");
                }
                return false;
            }

            return value != 0 && value == itemValue && !IsNpcMousePointed();
        }

        /// <summary>One-time warning flag for a missing item mouseover calibration.</summary>
        private static bool _warnedNoLootCalibration = false;

        /// <summary>
        /// Captures the FULL mouseover value dump at <c>[Ares.exe + 0x4883E8] + 0xA..+0xF</c>
        /// (bytes, shorts, ints) plus the NPC-highlight flag (<c>[Ares.exe + 0x489BC4] + 0x7C</c>).
        ///
        /// The cl int at +0xC is the hovered object's heap address/ID (48-bit pointer in
        /// bytes +0xA..+0xF) — it changes every game launch and per object, so it cannot be
        /// used as a flag. This dump exists so NPC vs item hovers can be compared across
        /// sessions to decide whether detection can be automated structurally.
        /// Returns a dump with <see cref="MouseOverDumpData.Success"/> = false when the
        /// pointer chain fails (treat as "no hover").
        /// </summary>
        public MouseOverDumpData ReadMouseOverDump()
        {
            var dump = new MouseOverDumpData();
            ulong ptrAddr = _moduleBase + IsSellerPointedPtrOffset;
            ulong baseAddr = ReadPointer(ptrAddr);
            if (baseAddr == 0)
            {
                dump.Success = false;
                return dump;
            }

            dump.Success = true;
            dump.BufferAddress = baseAddr;
            dump.A = ReadByte(baseAddr + 0xA);
            dump.B = ReadByte(baseAddr + 0xB);
            dump.C = ReadByte(baseAddr + 0xC);
            dump.D = ReadByte(baseAddr + 0xD);
            dump.E = ReadByte(baseAddr + 0xE);
            dump.F = ReadByte(baseAddr + 0xF);
            dump.As = ReadShort(baseAddr + 0xA);
            dump.Bs = ReadShort(baseAddr + 0xB);
            dump.Cs = ReadShort(baseAddr + 0xC);
            dump.Ds = ReadShort(baseAddr + 0xD);
            dump.Al = ReadInt(baseAddr + 0xA);
            dump.Bl = ReadInt(baseAddr + 0xB);
            dump.Cl = ReadInt(baseAddr + 0xC);
            dump.Dl = ReadInt(baseAddr + 0xD);
            dump.NpcFlag = IsNpcMousePointed();
            return dump;
        }

        public short GetAttackSpeed()
        {
            return TryGetAttackSpeed(out short attackSpeed) ? attackSpeed : (short)0;
        }

        /// <summary>
        /// Explicit-success variant of <see cref="GetAttackSpeed"/> for A_attack1
        /// (<c>[Ares.exe + 0x489BC8] + 0x47A</c>). Returns false when the player pointer
        /// cannot be read or the value behind it cannot be read — the same condition the
        /// lock tool renders as "?". The connection watchdog uses this as the crash
        /// heartbeat, so a failed read must never be confused with a real 0 value.
        /// </summary>
        public bool TryGetAttackSpeed(out short attackSpeed)
        {
            attackSpeed = 0;

            ulong playerPointerAddress = _moduleBase + PlayerPtrOffset;
            if (!TryReadPointer(playerPointerAddress, out ulong playerBase) || playerBase == 0)
                return false;

            return TryReadShort(playerBase + AttackSpeed1Offset, out attackSpeed);
        }

        public short GetSkillSpeed()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;

            return ReadShort(playerBase + SkillSpeedOffset);
        }

        /// <summary>
        /// Reads the player's current run-speed value (single BYTE at
        /// <c>[Ares.exe + 0x489BC8] + 0xEFA</c>). Both white-potion speeds depend on
        /// the character. Zero indicates an unavailable sample.
        /// </summary>
        public int GetRunSpeed()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;

            return ReadByte(playerBase + RunSpeedOffset);
        }

        /// <summary>
        /// Explicit-success variant of <see cref="GetRunSpeed"/> so a failed read is never
        /// mistaken for a real run-speed value.
        /// </summary>
        public bool TryGetRunSpeed(out int runSpeed)
        {
            runSpeed = 0;

            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return false;

            if (!TryReadByte(playerBase + RunSpeedOffset, out byte value))
                return false;

            runSpeed = value;
            return true;
        }

        public (int hp, int mana, bool success) GetHpMana()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return (0, 0, false);

            int hp = ReadShort(playerBase + HpOffset);
            int mana = ReadShort(playerBase + ManaOffset);
            return (hp, mana, true);
        }

        public MaxHpManaReadResult GetMaxHpMana()
        {
            ulong playerPointerAddress = _moduleBase + PlayerPtrOffset;
            bool playerPointerReadSucceeded = TryReadPointer(playerPointerAddress, out ulong playerBase);
            bool playerBaseResolved = playerPointerReadSucceeded && playerBase != 0;

            ulong maxHpAddress = playerBaseResolved ? playerBase + MaxHpOffset : 0;
            ulong maxManaAddress = playerBaseResolved ? playerBase + MaxMpOffset : 0;
            short maxHpValue = 0;
            short maxManaValue = 0;
            bool maxHpReadSucceeded = playerBaseResolved && TryReadShort(maxHpAddress, out maxHpValue);
            bool maxManaReadSucceeded = playerBaseResolved && TryReadShort(maxManaAddress, out maxManaValue);

            return new MaxHpManaReadResult(
                _moduleBase,
                playerPointerAddress,
                playerPointerReadSucceeded,
                playerBase,
                maxHpAddress,
                maxHpReadSucceeded,
                maxHpReadSucceeded ? maxHpValue : 0,
                maxManaAddress,
                maxManaReadSucceeded,
                maxManaReadSucceeded ? maxManaValue : 0);
        }

        internal (short Hp, short MaxHp, short Mana, short MaxMana)? ReadRepotVitals()
        {
            if (!TryGetPlayerAddress(out ulong player) || player == 0 ||
                !TryReadShort(player + HpOffset, out short hp) ||
                !TryReadShort(player + MaxHpOffset, out short maxHp) ||
                !TryReadShort(player + ManaOffset, out short mana) ||
                !TryReadShort(player + MaxMpOffset, out short maxMana) ||
                !TryGetPlayerAddress(out ulong currentPlayer) || currentPlayer != player)
                return null;

            return (hp, maxHp, mana, maxMana);
        }

        public int GetMapNumber()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;

            // NOTE: the original MapNumber read (short at 0x5F0) always returned 0 in
            // this game build, which broke every map-transition route (WaitForValidMapAsync
            // never saw a nonzero map). The working map value is the int at CurrentMap
            // (0x5F8) — same numbering as the old bot's int read (Kharon=44, Plateau=45),
            // and it matches the profile's ExpectedDestinationMapNumber. Read that instead.
            return ReadInt(playerBase + CurrentMapOffset);
        }

        public int GetCurrentMap()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;
            return ReadInt(playerBase + CurrentMapOffset);
        }

        /// <summary>
        /// Returns current action state: 0=idle, 3=running, 4=being hit, 7=attacking
        /// </summary>
        public byte GetCurrentAction()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;

            return ReadByte(playerBase + CurrentActionOffset);
        }

        internal bool TryGetCurrentAction(out byte action)
        {
            action = 0;
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            return playerBase != 0 && TryReadByte(playerBase + CurrentActionOffset, out action);
        }

        public bool GetIsInCity()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return false;
            return (ReadInt(playerBase + IsInCityOffset) & 1) != 0;
        }

        /// <summary>
        /// Explicit-success variant of <see cref="GetIsInCity"/> so callers that must never
        /// act on a failed read (e.g. a rebuff that is forbidden inside the city) can tell
        /// "not in city" apart from "could not read".
        /// </summary>
        public bool TryGetIsInCity(out bool isInCity)
        {
            isInCity = false;

            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return false;

            if (!TryReadInt(playerBase + IsInCityOffset, out int value))
                return false;

            isInCity = (value & 1) != 0;
            return true;
        }

        /// <summary>
        /// Reads the currently playing character class id from the player structure
        /// (<c>[Ares.exe + 0x489BC8] + 0xA9C</c>, 32-bit int; lock-tool name
        /// M_CurrentCLassPlayer). Values: 0 = Knight, 1 = Archer, 2 = Mage/Sorcerer,
        /// 3 = Spear (see <see cref="BotConstants.PlayerClassIds"/>).
        /// Returns false when the player pointer or the class value cannot be read, so a
        /// failed read is never reported as a valid class.
        /// </summary>
        public bool TryGetPlayerClass(out int classId)
        {
            // Never let the low-level reader's failure default (0) escape as a valid
            // class: 0 means Knight, so a failed read must stay Unknown.
            classId = BotConstants.PlayerClassIds.Unknown;

            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return false;

            if (!TryReadInt(playerBase + CurrentClassPlayerOffset, out int value))
                return false;

            classId = value;
            return true;
        }

        /// <summary>
        /// Convenience wrapper around <see cref="TryGetPlayerClass"/> that maps the raw
        /// value onto <see cref="PlayerClass"/>. Unreadable or unrecognized values are
        /// reported as <see cref="PlayerClass.Unknown"/>, never as Knight (0).
        /// </summary>
        public PlayerClass GetPlayerClass()
        {
            if (!TryGetPlayerClass(out int classId))
                return PlayerClass.Unknown;

            return classId switch
            {
                BotConstants.PlayerClassIds.Knight => PlayerClass.Knight,
                BotConstants.PlayerClassIds.Archer => PlayerClass.Archer,
                BotConstants.PlayerClassIds.Mage => PlayerClass.Mage,
                BotConstants.PlayerClassIds.Spear => PlayerClass.Spear,
                _ => PlayerClass.Unknown,
            };
        }

        /// <summary>
        /// Reads the money ("segel") 32-bit int from the player structure
        /// (<c>[Ares.exe + 0x489BC8] + 0xEBC</c>, lock-tool name: XMoneySegel,
        /// ValueType = CLong). The bot only observes the value: the difference between
        /// the value at profile start and the current balance is what the
        /// Statistics section shows.
        /// Returns false when the player pointer or the money value cannot be read, so a
        /// failed read is never reported as a real balance (0 would look like free money).
        /// </summary>
        public bool TryReadMoneySegel(out int money)
        {
            money = 0;

            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return false;

            return TryReadInt(playerBase + MoneySegelOffset, out money);
        }

        public (int current, int max) GetWeight()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return (0, 0);
            return (ReadShort(playerBase + CurrentWeightOffset), ReadShort(playerBase + MaxWeightOffset));
        }

        #endregion

        #region Repot System Data

        public ulong GetBaseNormalAddress()
        {
            return ReadPointer(_moduleBase + BaseNormalMOffset);
        }

        public ulong GetUiWindowAddress()
        {
            return ReadPointer(_moduleBase + UiWindowMOffset);
        }

        public ulong GetShopWindowAddress()
        {
            ulong uiWindow = GetUiWindowAddress();
            if (uiWindow == 0) return 0;
            return ReadPointer(uiWindow + (ulong)ShopWindow2MOffset);
        }

        public bool IsShopOpen()
        {
            ulong shopWindow = GetShopWindowAddress();
            if (shopWindow == 0) return false;
            return ReadByte(shopWindow + (ulong)ShopWindowOffset1) == 1;
        }

        /// <summary>
        /// Checks whether an NPC/game dialog box is open using the confirmed
        /// S_IsDialogOpen1 address (rooted at UiWindow [Ares.exe + 0x489BE8]):
        ///   S_IsDialogOpen1 = [[UiWindow] + 0xBC] + 0xE8   (== 1 → dialog open)
        /// A broken pointer chain counts as "not open".
        /// </summary>
        public bool IsDialogOpen()
        {
            ulong uiWindow = GetUiWindowAddress();
            if (uiWindow == 0) return false;

            ulong dialogPtr = ReadPointer(uiWindow + (ulong)DialogOpenPtrOffset);
            if (dialogPtr == 0) return false;

            return ReadByte(dialogPtr + (ulong)DialogOpen1Offset) == 1;
        }

        /// <summary>
        /// Reads the cast-speed buff state, rooted at the UI window pointer:
        ///   [[Ares.exe + 0x489BE8] + 0x178] + 0x13A   (16-bit)
        /// A verified live value of -16512 (0xBF80) means the buff is NOT active
        /// (<see cref="BotConstants.CastSpeed.BuffInactiveValue"/>).
        /// Returns false when any link of the pointer chain or the value cannot be read, so
        /// an unreadable sample is never mistaken for an active or inactive buff.
        /// </summary>
        public bool TryGetCastSpeedBuff(out short value)
        {
            value = 0;

            ulong uiWindow = GetUiWindowAddress();
            if (uiWindow == 0) return false;

            ulong castSpeedHolder = ReadPointer(uiWindow + (ulong)CastSpeedBuffPtrOffset);
            if (castSpeedHolder == 0) return false;

            return TryReadShort(castSpeedHolder + (ulong)CastSpeedBuffOffset, out value);
        }

        /// <summary>
        /// Cast-speed buff state as a tri-state: <c>true</c> = active, <c>false</c> = inactive,
        /// <c>null</c> = unreadable (callers must decide, never guess).
        /// The only verified fingerprint is the inactive value
        /// <see cref="BotConstants.CastSpeed.BuffInactiveValue"/>; any other readable value is
        /// reported as active.
        /// </summary>
        public bool? IsCastSpeedBuffActive()
        {
            if (!TryGetCastSpeedBuff(out short value))
                return null;

            return value != BotConstants.CastSpeed.BuffInactiveValue;
        }

        /// <summary>
        /// Reads one 16-bit buff-slot value from the six-slot array:
        ///   [[Ares.exe + 0x489BE8] + 0x178] + 0x12C + slotIndex * 0x50
        /// where slotIndex 0 = FirstSlotBuff (verified live at 0x3EFF9FEC, value 3384)
        /// and slotIndex 1 = SecondSlotBuff (0x3EFFA03C). Slots 2..5 continue with the
        /// same 0x50 stride. Returns false for an out-of-range index, a broken pointer
        /// chain, or an unreadable value — it never fabricates a zero sample.
        /// </summary>
        public bool TryGetBuffSlotValue(int slotIndex, out short value)
        {
            value = 0;
            if (slotIndex < 0 || slotIndex >= BotConstants.MemoryOffsets.BuffSlotCount)
                return false;

            ulong uiWindow = GetUiWindowAddress();
            if (uiWindow == 0) return false;

            ulong buffHolder = ReadPointer(uiWindow + (ulong)BuffSlotsPtrOffset);
            if (buffHolder == 0) return false;

            ulong slotAddress = buffHolder
                + (ulong)FirstBuffSlotOffset
                + (ulong)(slotIndex * BuffSlotSize);
            return TryReadShort(slotAddress, out value);
        }

        /// <summary>
        /// Reads all six 16-bit buff-slot values in one pass:
        ///   [[Ares.exe + 0x489BE8] + 0x178] + 0x12C + i * 0x50   (i = 0..5)
        /// Returns false when any link of the pointer chain or ANY slot value cannot be
        /// read. Automatic buffing requires a successful full read.
        /// </summary>
        public bool TryGetBuffSlotValues(out short[] values)
        {
            values = new short[BotConstants.MemoryOffsets.BuffSlotCount];

            ulong uiWindow = GetUiWindowAddress();
            if (uiWindow == 0) return false;

            ulong buffHolder = ReadPointer(uiWindow + (ulong)BuffSlotsPtrOffset);
            if (buffHolder == 0) return false;

            for (int i = 0; i < values.Length; i++)
            {
                ulong slotAddress = buffHolder
                    + (ulong)FirstBuffSlotOffset
                    + (ulong)(i * BuffSlotSize);
                if (!TryReadShort(slotAddress, out values[i]))
                    return false;
            }

            return true;
        }

        internal readonly record struct SpeedPotionSlot(short SpellValue, uint Id, float RemainingSeconds)
        {
            internal bool IsActive => Id is not (0 or uint.MaxValue) &&
                float.IsFinite(RemainingSeconds) && RemainingSeconds > 0;
        }

        internal sealed class SpeedPotionSnapshot(ulong holderAddress, SpeedPotionSlot[] slots)
        {
            internal ulong HolderAddress { get; } = holderAddress;
            internal SpeedPotionSlot[] Slots { get; } = slots;
            internal HashSet<uint> ActiveIds { get; } = slots.Where(slot => slot.IsActive).Select(slot => slot.Id).ToHashSet();
            internal bool HasFreeSlot { get; } = slots.Any(slot => slot.SpellValue == 0 && !slot.IsActive);
        }

        internal SpeedPotionSnapshot? ReadSpeedPotionSnapshot()
        {
            ulong uiWindow = GetUiWindowAddress();
            if (uiWindow == 0)
                return null;

            ulong buffHolder = ReadPointer(uiWindow + (ulong)BuffSlotsPtrOffset);
            if (buffHolder == 0)
                return null;

            const int idOffset = BotConstants.MemoryOffsets.TimedBuffIdOffset;
            const int timeOffset = BotConstants.MemoryOffsets.TimedBuffRemainingSecondsOffset;
            var slots = new SpeedPotionSlot[BotConstants.MemoryOffsets.BuffSlotCount];
            var bytes = new byte[timeOffset + sizeof(float)];
            for (int i = 0; i < slots.Length; i++)
            {
                ulong address = buffHolder + (ulong)(FirstBuffSlotOffset + i * BuffSlotSize);
                if (!_read(_pid, address, bytes, out uint bytesRead) || bytesRead != bytes.Length)
                    return null;

                slots[i] = new SpeedPotionSlot(BitConverter.ToInt16(bytes, 0), BitConverter.ToUInt32(bytes, idOffset),
                    BitConverter.ToSingle(bytes, timeOffset));
            }

            return new SpeedPotionSnapshot(buffHolder, slots);
        }

        private const int BuffSlotScanRadius = 100;
        internal sealed record BuffSlotNeighborhood(ulong StartAddress, byte[] Bytes);

        internal BuffSlotNeighborhood? ReadBuffSlotNeighborhood()
        {
            ulong uiWindow = GetUiWindowAddress();
            if (uiWindow == 0)
                return null;

            ulong buffHolder = ReadPointer(uiWindow + (ulong)BuffSlotsPtrOffset);
            if (buffHolder == 0)
                return null;

            // The six windows overlap. Read their union, including the 16-bit value
            // whose start address is 100 bytes after the last known slot.
            int length = (BotConstants.MemoryOffsets.BuffSlotCount - 1) * BuffSlotSize
                         + 2 * BuffSlotScanRadius + sizeof(short);
            ulong start = buffHolder + (ulong)(FirstBuffSlotOffset - BuffSlotScanRadius);
            var bytes = new byte[length];
            if (!_read(_pid, start, bytes, out uint bytesRead) || bytesRead != bytes.Length)
                return null;

            return new BuffSlotNeighborhood(start, bytes);
        }

        internal void LogBuffSlotNeighborhoodChanges(byte key, BuffSlotNeighborhood? before)
        {
            string prefix = $"[SpeedPot Scan] Key {GameInput.FormatVirtualKey(key)}";
            var after = ReadBuffSlotNeighborhood();
            if (before is null || after is null)
            {
                _log($"{prefix} ±{BuffSlotScanRadius} bytes: sample unreadable " +
                     $"(before={before is not null}, after={after is not null}).");
                return;
            }

            if (before.StartAddress != after.StartAddress)
            {
                _log($"{prefix} buff region moved from 0x{before.StartAddress:X} to 0x{after.StartAddress:X}. Comparison skipped.");
                return;
            }

            int changed = 0;
            for (int i = 0; i < before.Bytes.Length; i += sizeof(short))
            {
                ushort previous = BitConverter.ToUInt16(before.Bytes, i);
                ushort current = BitConverter.ToUInt16(after.Bytes, i);
                if (previous == current)
                    continue;

                int relative = i - BuffSlotScanRadius;
                int slot = Math.Clamp((relative + BuffSlotSize / 2) / BuffSlotSize,
                    0, BotConstants.MemoryOffsets.BuffSlotCount - 1);
                int offset = relative - slot * BuffSlotSize;
                _log($"{prefix} 0x{before.StartAddress + (ulong)i:X} slot {slot + 1} " +
                     $"offset {offset:+0;-0;0} bytes: {previous}→{current} (0x{previous:X4}→0x{current:X4}).");
                changed++;
            }

            ulong end = before.StartAddress + (ulong)before.Bytes.Length - 1;
            _log($"{prefix} ±{BuffSlotScanRadius} bytes, 0x{before.StartAddress:X}–0x{end:X}: {changed} changed 16-bit values.");
        }

        public bool IsInventoryOpen()
        {
            ulong uiWindow = GetUiWindowAddress();
            if (uiWindow == 0) return false;
            ulong invWindow = ReadPointer(uiWindow + (ulong)InventoryWindow2MOffset);
            if (invWindow == 0) return false;
            return ReadByte(invWindow + (ulong)InventoryOpenOffset) == 1;
        }

        public int GetManaPotionCount()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;
            return ReadShort(playerBase + ManaPotionsCountOffset);
        }

        public int GetRedPotionCount()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;
            return ReadShort(playerBase + RedPotionsCountOffset);
        }

        public int GetWhitePotionCount()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;
            return ReadShort(playerBase + WhitePotionsCountOffset);
        }

        internal (short Red, short White)? ReadSpeedPotionCounts()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0 ||
                !TryReadShort(playerBase + RedPotionsCountOffset, out short red) ||
                !TryReadShort(playerBase + WhitePotionsCountOffset, out short white))
                return null;

            return (red, white);
        }

        public int GetHpPotionCount()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;
            return ReadShort(playerBase + InventorySlotHPCountOffset);
        }

        internal short? ReadRecoveryPotionCount(bool hp)
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            return playerBase != 0 &&
                TryReadShort(playerBase + (hp ? InventorySlotHPCountOffset : ManaPotionsCountOffset), out short count) &&
                count >= 0 ? count : null;
        }

        /// <summary>
        /// Reads the SOR (Scroll of Return) count from the 5th potion inventory slot
        /// (playerBase + 0xFA0) — the slot right after HP/Mana/White/Red
        /// (0xF20/0xF40/0xF60/0xF80, each slot 0x20 bytes).
        /// </summary>
        public int GetSorPotionCount()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;
            return ReadShort(playerBase + SorPotionsCountOffset);
        }

        /// <summary>
        /// Reads the inventory item type (2 bytes, short) for a given slot index (0-based).
        /// ORIGINAL implementation — reads from playerBase + 0x191A (slot 0 only).
        /// </summary>
        public int GetInventoryItemType(int slotIndex)
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;
            // NOTE: Original only supported slot 0 via offset 0x191A.
            // Full slot array reading uses offset 0xc5a from old bot (see TryGetSellSlotItemType).
            if (slotIndex == 0) return ReadShort(playerBase + InventoryFirstSlotSellValueOffset);
            return 0;
        }

        // ════════════════════════════════════════════════════════════════
        //  OLD-BOT INVENTORY SLOT READING (UNVERIFIED OFFSETS)
        //  The old bot (AresTrainerV3) stored inventory slot data at
        //  playerBase + 0xC5A, with each slot = 0x1C bytes.
        //  These offsets have NOT been verified with the new game version.
        //  If they return 0 or garbage, the sell logic will simply skip items.
        // ════════════════════════════════════════════════════════════════

        /// <summary>
        /// Gets the base address for inventory sell slots.
        /// Slot 0 item type is at [Ares.exe + 0x489BC8] + 0xF1A (playerBase + 0xF1A).
        /// Each slot is 0x20 bytes. Slot 1 item type is at playerBase + 0x10BA.
        /// </summary>
        private ulong TryGetInventorySlotBase()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;
            return playerBase + (ulong)BotConstants.MemoryOffsets.SlotFirstSell; // 0xF1A
        }

        /// <summary>
        /// Reads inventory slot item type (2 bytes, short).
        /// Item type is at offset 0 of each 0x20-byte slot.
        /// Slot 0: [Ares.exe + 0x489BC8] + 0xF1A
        /// Slot 1: [Ares.exe + 0x489BC8] + 0x10BA
        /// </summary>
        public int TryGetSellSlotItemType(int slotIndex)
        {
            ulong slotBase = TryGetInventorySlotBase();
            if (slotBase == 0) return 0;
            ulong addr = slotBase + (ulong)(slotIndex * BotConstants.GameMagicValues.InventorySlotSize);
            return ReadShort(addr);
        }

        /// <summary>
        /// Reads inventory slot item count.
        /// Verified: [Ares.exe + 0x489BC8] + 0x10A0 → slot offset +6.
        /// </summary>
        public int TryGetSellSlotItemCount(int slotIndex)
            => ReadSellSlotCountOrNull(slotIndex) ?? 0;

        internal int? ReadSellSlotCountOrNull(int slotIndex)
        {
            ulong slotBase = TryGetInventorySlotBase();
            if (slotBase == 0) return null;
            ulong addr = slotBase + (ulong)(slotIndex * BotConstants.GameMagicValues.InventorySlotSize) + 6;
            return TryReadByte(addr, out byte count) ? count : null;
        }

        /// <summary>
        /// Reads all inventory slot item types and returns a simple checksum (sum of non-zero item types).
        /// For pickup confirmation use a complete inventory snapshot with stack counts.
        /// Reads in bulk for performance: 72 slots × 2 bytes = 144 bytes.
        /// </summary>
        public int ComputeInventoryChecksum()
        {
            ulong slotBase = TryGetInventorySlotBase();
            if (slotBase == 0) return 0;

            // Read all 72 slot item types in one bulk read (72 × 2 = 144 bytes).
            byte[] buffer = new byte[BotConstants.GameMagicValues.TotalInventorySlots * 2];
            if (_read(_pid, slotBase, buffer, out uint bytesRead) && bytesRead >= 2)
            {
                int checksum = 0;
                int slotsToRead = Math.Min(BotConstants.GameMagicValues.TotalInventorySlots, (int)bytesRead / 2);
                for (int i = 0; i < slotsToRead; i++)
                {
                    short itemType = BitConverter.ToInt16(buffer, i * 2);
                    if (itemType != 0) 
                        checksum += itemType;
                }
                return checksum;
            }
            return 0;
        }

        /// <summary>
        /// Captures inventory slot types, counts and optionally stats in one complete read.
        /// A failed or partial read is not returned as an empty inventory.
        /// </summary>
        internal bool TryGetInventorySnapshot(out InventorySnapshot snapshot, bool includeItemStats = false)
        {
            snapshot = default;
            try
            {
                ulong playerPointerAddress = _moduleBase + PlayerPtrOffset;
                if (!TryReadPointer(playerPointerAddress, out ulong playerBase) || playerBase == 0)
                    return false;

                ulong slotBase = playerBase + (ulong)SlotFirstSellOffset;
                int slotCount = BotConstants.GameMagicValues.TotalInventorySlots;
                int slotSize = BotConstants.GameMagicValues.InventorySlotSize;
                byte[] buffer = new byte[slotCount * slotSize];
                if (!_read(_pid, slotBase, buffer, out uint bytesRead) || bytesRead != buffer.Length)
                    return false;

                var itemTypes = new int[slotCount];
                var itemCounts = new int[slotCount];
                var itemStats = includeItemStats ? new (byte Stat1, byte Stat2)[slotCount] : null;
                for (int i = 0; i < slotCount; i++)
                {
                    int slotOffset = i * slotSize;
                    int itemType = BitConverter.ToInt16(buffer, slotOffset);
                    itemTypes[i] = itemType;
                    if (itemType != 0)
                        itemCounts[i] = buffer[slotOffset + 6];
                    if (itemStats != null)
                        itemStats[i] = (buffer[slotOffset + 2], buffer[slotOffset + 4]);
                }

                snapshot = new InventorySnapshot(itemTypes, itemCounts, itemStats);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Reads inventory slot item stat1 (Baruch).
        /// Verified offset: Baruch = [Ares.exe + 0x489BC8] + 0x109C → slot offset +2.
        /// </summary>
        public int TryGetSellSlotItemStat1(int slotIndex)
        {
            ulong slotBase = TryGetInventorySlotBase();
            if (slotBase == 0) return 0;
            ulong addr = slotBase + (ulong)(slotIndex * BotConstants.GameMagicValues.InventorySlotSize) + 2;
            return ReadByte(addr);
        }

        /// <summary>
        /// Reads inventory slot item stat2 (Keluchi).
        /// First sell slot: [Ares.exe + 0x489BC8] + 0xF1E (slot offset +4).
        /// The next byte (slot offset +5) has an unverified meaning. Earlier Dalphon
        /// tooltip observations suggested +8, but a later edit showed Dexterity +10.
        /// The edited address and both byte values must be confirmed before interpreting it.
        /// </summary>
        public int TryGetSellSlotItemStat2(int slotIndex)
        {
            ulong slotBase = TryGetInventorySlotBase();
            if (slotBase == 0) return 0;
            ulong addr = slotBase + (ulong)(slotIndex * BotConstants.GameMagicValues.InventorySlotSize) + 4;
            return ReadByte(addr);
        }

        /// <summary>
        /// Reads storage item type using old-bot offsets (UI chain + 0x116).
        /// UNVERIFIED.
        /// </summary>
        public int TryGetStorageItemType(int slotIndex)
        {
            ulong storageSlotBase = TryGetStorageSlotBase();
            if (storageSlotBase == 0) return 0;
            ulong addr = storageSlotBase + (ulong)(slotIndex * BotConstants.GameMagicValues.InventorySlotSize) - 4;
            return ReadShort(addr);
        }

        /// <summary>
        /// Reads storage item count using old-bot offsets.
        /// UNVERIFIED.
        /// </summary>
        public int TryGetStorageItemCount(int slotIndex)
        {
            ulong storageSlotBase = TryGetStorageSlotBase();
            if (storageSlotBase == 0) return 0;
            ulong addr = storageSlotBase + (ulong)(slotIndex * BotConstants.GameMagicValues.InventorySlotSize);
            return ReadByte(addr);
        }

        /// <summary>
        /// Reads storage item stat1 using old-bot offsets.
        /// UNVERIFIED.
        /// </summary>
        public int TryGetStorageItemStat1(int slotIndex)
        {
            ulong storageSlotBase = TryGetStorageSlotBase();
            if (storageSlotBase == 0) return 0;
            ulong addr = storageSlotBase + (ulong)(slotIndex * BotConstants.GameMagicValues.InventorySlotSize) - 2;
            return ReadByte(addr);
        }

        /// <summary>
        /// Reads storage item stat2 using old-bot offsets.
        /// UNVERIFIED.
        /// </summary>
        public int TryGetStorageItemStat2(int slotIndex)
        {
            ulong storageSlotBase = TryGetStorageSlotBase();
            if (storageSlotBase == 0) return 0;
            ulong addr = storageSlotBase + (ulong)(slotIndex * BotConstants.GameMagicValues.InventorySlotSize) - 1;
            return ReadByte(addr);
        }

        /// <summary>
        /// Gets the base address for storage slots using old-bot offsets.
        /// UNVERIFIED.
        /// </summary>
        private ulong TryGetStorageSlotBase()
        {
            ulong storageWindow = TryGetStorageWindowAddress();
            if (storageWindow == 0) return 0;
            return storageWindow + (ulong)BotConstants.MemoryOffsets.SlotFirstStorageValue;
        }

        /// <summary>
        /// Gets the storage-specific window address through the UI root.
        /// </summary>
        private ulong TryGetStorageWindowAddress()
        {
            ulong uiWindow = GetUiWindowAddress();
            if (uiWindow == 0) return 0;
            return ReadPointer(uiWindow + (ulong)StorageWindow2MOffset);
        }

        /// <summary>
        /// Returns the current inventory tab (0 = first tab, 1 = second tab).
        /// Pointer chain provided by user: [[Ares.exe + 0x4CDEE8] - 0x9] - 0x36B
        /// </summary>
        public int TryGetCurrentInventoryTab()
        {
            return TryGetCurrentInventoryTab(out int tab) ? tab : 0;
        }

        internal bool TryGetCurrentInventoryTab(out int tab)
        {
            if (TryReadPointer(_moduleBase + BotConstants.MemoryOffsets.InventoryTabSelectedPtr, out ulong ptr1) &&
                ptr1 > (ulong)BotConstants.MemoryOffsets.InventoryTabSelectedSub1 &&
                TryReadPointer(ptr1 - (ulong)BotConstants.MemoryOffsets.InventoryTabSelectedSub1, out ulong ptr2) &&
                ptr2 > (ulong)BotConstants.MemoryOffsets.InventoryTabSelectedSub2 &&
                TryReadByte(ptr2 - (ulong)BotConstants.MemoryOffsets.InventoryTabSelectedSub2, out byte selectedTab) &&
                selectedTab is 0 or 1)
            {
                tab = selectedTab;
                return true;
            }

            // Alternate inventory tab path rooted at the shared UI window.
            if (TryReadPointer(_moduleBase + BotConstants.MemoryOffsets.UiWindowM, out ulong uiRoot) &&
                uiRoot != 0 &&
                TryReadPointer(uiRoot + 0x60, out ulong inventoryWindow) &&
                inventoryWindow != 0 &&
                TryReadByte(inventoryWindow + 0x128, out byte fallbackTab) &&
                fallbackTab is 0 or 1)
            {
                tab = fallbackTab;
                return true;
            }

            tab = -1;
            return false;
        }

        /// <summary>
        /// Checks the visibility flags on the storage-specific window.
        /// </summary>
        public bool IsStorageOpen()
        {
            ulong storageWindow = TryGetStorageWindowAddress();
            if (storageWindow == 0) return false;
            return IsStorageFlagSet(storageWindow, StorageWindowOffset1) ||
                   IsStorageFlagSet(storageWindow, StorageWindowOffset2) ||
                   IsStorageFlagSet(storageWindow, StorageWindowOffset3);
        }

        private bool IsStorageFlagSet(ulong storageWindow, int offset)
            => TryReadByte(storageWindow + (ulong)offset, out byte value) && value == 1;

        internal string DescribeStorageWindowState()
        {
            ulong uiWindow = GetUiWindowAddress();
            ulong storageWindow = uiWindow == 0 ? 0 : ReadPointer(uiWindow + (ulong)StorageWindow2MOffset);
            if (storageWindow == 0)
                return $"uiRoot=0x{uiWindow:X}, storageWindow=unresolved, npcDialog={IsDialogOpen()}";

            string ReadFlag(int offset) =>
                TryReadByte(storageWindow + (ulong)offset, out byte value) ? value.ToString() : "unreadable";

            return $"uiRoot=0x{uiWindow:X}, storageWindow=0x{storageWindow:X}, " +
                $"primary+0x{StorageWindowOffset1:X}={ReadFlag(StorageWindowOffset1)}, " +
                $"secondary+0x{StorageWindowOffset2:X}={ReadFlag(StorageWindowOffset2)}, " +
                $"third+0x{StorageWindowOffset3:X}={ReadFlag(StorageWindowOffset3)}, " +
                $"npcDialog={IsDialogOpen()}, inventoryOpen={IsInventoryOpen()}";
        }

        /// <summary>
        /// Checks whether the SELL CONFIRMATION dialog is open (popup after right-clicking an item).
        /// Pointer: [Ares.exe + 0x489BD8] + 0xE8
        /// </summary>
        public bool IsSellConfirmWindowOpen()
        {
            ulong confirmWindow = ReadPointer(_moduleBase + BotConstants.MemoryOffsets.SellConfirmWindowPtr);
            if (confirmWindow == 0) return false;
            return ReadByte(confirmWindow + 0xE8) == 1;
        }

        /// <summary>
        /// Reads max weight from player structure.
        /// </summary>
        public int GetMaxWeight()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;
            return ReadShort(playerBase + MaxWeightOffset);
        }

        /// <summary>
        /// Reads current weight from player structure.
        /// </summary>
        public int GetCurrentWeight()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;
            return ReadShort(playerBase + CurrentWeightOffset);
        }

        #endregion

        #region Loot System Data

        public int GetCurrentItemHighlightedType()
        {
            ulong address = _moduleBase + CurrentItemHighlightedTypeOffset;
            return ReadShort(address);
        }

        public int GetLootPositionX()
        {
             ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
             if (playerBase == 0) return 0;

             return ReadShort(playerBase + XOffset);
        }

        #endregion

        #region HealMana System Data

        public (short? value1, short? value2) GetHealManaValues()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return (null, null);

            bool hpRead = TryReadShort(playerBase + HpOffset, out short hp);
            bool manaRead = TryReadShort(playerBase + ManaOffset, out short mana);

            // Preserve real zero values (dead / empty mana), but don't turn a failed
            // memory read into a false zero — especially important for death detection.
            return (hpRead ? hp : null, manaRead ? mana : null);
        }

        internal short? ReadHpForPlayer(ulong expectedPlayerBase)
            => expectedPlayerBase != 0 && TryGetPlayerAddress(out ulong playerBase) &&
               playerBase == expectedPlayerBase && TryReadShort(playerBase + HpOffset, out short hp)
                ? hp
                : null;

        /// <summary>
        /// Attempts to read the player's current mana. Returns false when the pointer
        /// chain is broken OR the memory read itself fails — so callers can tell a real
        /// mana value of 0 apart from a failed read (ReadShort would silently return 0).
        /// </summary>
        public bool TryGetMana(out short mana)
        {
            mana = 0;
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return false;

            byte[] buf = new byte[2];
            if (_read(_pid, playerBase + ManaOffset, buf, out uint bytesRead) && bytesRead == 2)
            {
                mana = BitConverter.ToInt16(buf, 0);
                return true;
            }
            return false;
        }

        public int GetAnimation1()
        {
            ulong playerBase = ReadPointer(_moduleBase + PlayerPtrOffset);
            if (playerBase == 0) return 0;
            return ReadInt(playerBase + Animation1Offset);
        }
        #endregion

        #region Snapshot

        /// <summary>
        /// Returns a single snapshot of the player's current game state.
        /// All decision-making should use this snapshot rather than querying memory ad-hoc.
        /// </summary>
        public GameSnapshot GetSnapshot()
        {
            var (x, y, posSuccess) = GetPlayerPosition();
            int mapNumber = GetMapNumber();
            int currentMap = GetCurrentMap();
            bool isInCity = GetIsInCity();
            var (hp, mana, hpManaSuccess) = GetHpMana();
            int hpPotions = GetHpPotionCount();
            int manaPotions = GetManaPotionCount();
            int whitePotions = GetWhitePotionCount();
            int redPotions = GetRedPotionCount();
            var (currentWeight, maxWeight) = GetWeight();

            return new GameSnapshot(
                x: posSuccess ? x : 0f,
                y: posSuccess ? y : 0f,
                mapNumber: mapNumber,
                currentMap: currentMap,
                isInCity: isInCity,
                hp: hpManaSuccess ? hp : 0,
                mana: hpManaSuccess ? mana : 0,
                hpPotions: hpPotions,
                manaPotions: manaPotions,
                currentWeight: currentWeight,
                maxWeight: maxWeight,
                whitePotions: whitePotions,
                redPotions: redPotions
            );
        }

        #endregion
    }

    /// <summary>
    /// Full mouseover value dump captured at <c>[Ares.exe + 0x4883E8] + 0xA..+0xF</c>
    /// plus the NPC-highlight flag (<c>[Ares.exe + 0x489BC4] + 0x7C</c>).
    /// Read via <see cref="GameMemoryService.ReadMouseOverDump"/>. Used to compare
    /// NPC vs item hovers across sessions (see MouseOverValues_Log.txt) so detection
    /// can be automated structurally.
    /// </summary>
    public sealed class MouseOverDumpData
    {
        /// <summary>False when the pointer chain [Ares.exe + 0x4883E8] failed (no buffer).</summary>
        public bool Success;

        /// <summary>Address of the buffer ([Ares.exe + 0x4883E8] value).</summary>
        public ulong BufferAddress;

        /// <summary>Byte at +0xA.</summary>
        public byte A;

        /// <summary>Byte at +0xB (observed 0x00 consistently).</summary>
        public byte B;

        /// <summary>Byte at +0xC (cb).</summary>
        public byte C;

        /// <summary>Byte at +0xD (db).</summary>
        public byte D;

        /// <summary>Byte at +0xE (5th byte of the 48-bit pointer at +0xA..+0xF).</summary>
        public byte E;

        /// <summary>Byte at +0xF (6th byte of the 48-bit pointer at +0xA..+0xF).</summary>
        public byte F;

        /// <summary>Short at +0xA (as).</summary>
        public short As;

        /// <summary>Short at +0xB (bs).</summary>
        public short Bs;

        /// <summary>Short at +0xC (cs).</summary>
        public short Cs;

        /// <summary>Short at +0xD (ds).</summary>
        public short Ds;

        /// <summary>Int at +0xA (al).</summary>
        public int Al;

        /// <summary>Int at +0xB (bl).</summary>
        public int Bl;

        /// <summary>Int at +0xC (cl) — low 32 bits of the hovered object's address/ID (48-bit pointer in bytes +0xA..+0xF).</summary>
        public int Cl;

        /// <summary>Int at +0xD (dl).</summary>
        public int Dl;

        /// <summary>NPC-highlight flag ([Ares.exe + 0x489BC4] + 0x7C == 1).</summary>
        public bool NpcFlag;

        /// <summary>
        /// The 48-bit pointer stored at +0xA..+0xF (hovered object address/ID).
        /// Little-endian: byte +0xA is the least significant byte, +0xF the most significant.
        /// </summary>
        public ulong Pointer48 => A | ((ulong)B << 8) | ((ulong)C << 16) | ((ulong)D << 24) | ((ulong)E << 32) | ((ulong)F << 40);

        /// <summary>
        /// Formats the dump as multi-line report (dec + hex), same layout as the manual
        /// Cheat-Engine dumps in MouseOverValues_Log.txt.
        /// </summary>
        public string FormatDump(string hoverType)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"--- Mouseover dump ({hoverType}) ---");
            sb.AppendLine($"  buffer  [Ares.exe + 0x4883E8] = 0x{BufferAddress:X8}    IsNpcMousePointed = {NpcFlag}");
            sb.AppendLine($"  cb      [Ares.exe + 0x4883E8] + 0xC  0x{BufferAddress + 0xC:X8}  {C} (0x{C:X2})");
            sb.AppendLine($"  db      [Ares.exe + 0x4883E8] + 0xD  0x{BufferAddress + 0xD:X8}  {D} (0x{D:X2})");
            sb.AppendLine($"  eb      [Ares.exe + 0x4883E8] + 0xE  0x{BufferAddress + 0xE:X8}  {E} (0x{E:X2})");
            sb.AppendLine($"  fb      [Ares.exe + 0x4883E8] + 0xF  0x{BufferAddress + 0xF:X8}  {F} (0x{F:X2})");
            sb.AppendLine($"  bs      [Ares.exe + 0x4883E8] + 0xB  0x{BufferAddress + 0xB:X8}  {Bs} (0x{(ushort)Bs:X4})");
            sb.AppendLine($"  cs      [Ares.exe + 0x4883E8] + 0xC  0x{BufferAddress + 0xC:X8}  {Cs} (0x{(ushort)Cs:X4})");
            sb.AppendLine($"  ds      [Ares.exe + 0x4883E8] + 0xD  0x{BufferAddress + 0xD:X8}  {Ds} (0x{(ushort)Ds:X4})");
            sb.AppendLine($"  al      [Ares.exe + 0x4883E8] + 0xA  0x{BufferAddress + 0xA:X8}  {Al} (0x{(uint)Al:X8})");
            sb.AppendLine($"  bl      [Ares.exe + 0x4883E8] + 0xB  0x{BufferAddress + 0xB:X8}  {Bl} (0x{(uint)Bl:X8})");
            sb.AppendLine($"  cl      [Ares.exe + 0x4883E8] + 0xC  0x{BufferAddress + 0xC:X8}  {Cl} (0x{(uint)Cl:X8})");
            sb.AppendLine($"  dl      [Ares.exe + 0x4883E8] + 0xD  0x{BufferAddress + 0xD:X8}  {Dl} (0x{(uint)Dl:X8})");
            sb.AppendLine($"  ptr48   bytes +0xA..+0xF = 0x{Pointer48:X12} (hovered object address/ID)");
            return sb.ToString();
        }

        /// <summary>
        /// Single-line summary for easy per-session diffing (pipe-separated).
        /// </summary>
        public string FormatSummary(string hoverType, string timestamp)
        {
            return $"SUMMARY|{hoverType}|{timestamp}|cb={C}|db={D}|eb={E}|fb={F}|bs={Bs}|cs={Cs}|ds={Ds}|al={Al}|bl={Bl}|cl={Cl}|dl={Dl}|npcFlag={NpcFlag}|ptr48=0x{Pointer48:X12}";
        }
    }
}
