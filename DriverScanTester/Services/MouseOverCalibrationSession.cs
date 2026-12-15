using System;

namespace DriverScanTester.Services
{
    /// <summary>
    /// Session-scoped MouseOver calibration markers shared by the NPC scan and the loot
    /// system.
    ///
    /// The NPC and item MouseOver values change together when the game is launched. The
    /// NPC scan can prove its value (right-click + dialogue), so a successful automatic
    /// NPC calibration can request discovery while the item value is unverified.
    /// A confirmed item value remains fixed for the lifetime of the game client.
    ///
    /// The markers are keyed by the attached game process (pid + module base), so a game
    /// restart within the same application session never inherits another session's state.
    /// Confirmed item values also use process start time for reuse across bot restarts.
    /// </summary>
    public sealed class MouseOverCalibrationSession
    {
        /// <summary>Process-wide markers used by the running bot.</summary>
        public static MouseOverCalibrationSession Current { get; } = new();

        private readonly object _gate = new();
        private (uint ProcessId, ulong ModuleBase) _identity;
        private bool _hasIdentity;
        private bool _npcValueDiscovered;
        private bool _itemValueDiscovered;
        private int _npcCalibrationGeneration;
        private (uint ProcessId, ulong ModuleBase, long StartTicks)? _itemLaunch;
        private int _confirmedItem;

        // A saved default is only a candidate. The first verified value wins for this launch.
        internal int ResolveItemValue((uint ProcessId, ulong ModuleBase, long StartTicks) launch,
            int confirmedValue, Action<string> log)
        {
            lock (_gate)
            {
                var identity = (launch.ProcessId, launch.ModuleBase);
                EnsureIdentityLocked(identity);
                if (_itemLaunch != launch)
                {
                    _itemLaunch = launch;
                    _confirmedItem = MouseCalibrationStore.LoadVerifiedItem(launch);
                    _itemValueDiscovered = _confirmedItem != 0;
                    if (_itemValueDiscovered)
                        log($"[Item Calibration] Restored verified MouseOver {_confirmedItem} for this game launch.");
                }
                if (_confirmedItem == 0 && confirmedValue != 0)
                {
                    _confirmedItem = confirmedValue;
                    if (!MouseCalibrationStore.SaveVerifiedItem(launch, confirmedValue) || launch.StartTicks == 0)
                        log("[Item Calibration] Game launch confirmation available in memory only.");
                    log($"[Item Calibration] Locked MouseOver {_confirmedItem} until the game exits.");
                }
                if (_confirmedItem != 0)
                {
                    _itemValueDiscovered = true;
                    BotConstants.GameMagicValues.LootMouseOverValue = _confirmedItem;
                }
                return _confirmedItem;
            }
        }

        /// <summary>
        /// Marks that the NPC MouseOver value was discovered automatically in this game
        /// session (validated by a real right-click + NPC dialogue). Every successful
        /// calibration starts a new generation, so the loot system can discard item-value
        /// observations that were collected before the NPC (and therefore possibly the item)
        /// value changed.
        /// </summary>
        public void MarkNpcValueDiscovered((uint ProcessId, ulong ModuleBase) identity)
        {
            lock (_gate)
            {
                EnsureIdentityLocked(identity);
                _npcValueDiscovered = true;
                _npcCalibrationGeneration++;
            }
        }

        /// <summary>
        /// Marks that the item MouseOver value is known for this game session — either
        /// auto-discovered, confirmed by an actual item pickup, or captured manually with
        /// the Bot window's 'Mouseover Item' button.
        /// </summary>
        public void MarkItemValueDiscovered((uint ProcessId, ulong ModuleBase) identity)
        {
            lock (_gate)
            {
                EnsureIdentityLocked(identity);
                _itemValueDiscovered = true;
            }
        }

        /// <summary>True when the NPC value was auto-calibrated in this game session.</summary>
        public bool WasNpcValueDiscovered((uint ProcessId, ulong ModuleBase) identity)
        {
            lock (_gate)
            {
                EnsureIdentityLocked(identity);
                return _npcValueDiscovered;
            }
        }

        /// <summary>
        /// Monotonic counter of successful NPC auto-calibrations in this game session. It lets
        /// the loot system reset saved item observations after the NPC value (which changes
        /// together with the item value) was re-discovered.
        /// </summary>
        public int NpcCalibrationGeneration((uint ProcessId, ulong ModuleBase) identity)
        {
            lock (_gate)
            {
                EnsureIdentityLocked(identity);
                return _npcCalibrationGeneration;
            }
        }

        /// <summary>True when the item value is already known in this game session.</summary>
        public bool WasItemValueDiscovered((uint ProcessId, ulong ModuleBase) identity)
        {
            lock (_gate)
            {
                EnsureIdentityLocked(identity);
                return _itemValueDiscovered;
            }
        }

        /// <summary>
        /// True when the NPC value was re-discovered in this session but the item value was
        /// not: both values change with the game launch, so the item value is stale too.
        /// </summary>
        public bool NeedsItemValueDiscovery((uint ProcessId, ulong ModuleBase) identity)
        {
            lock (_gate)
            {
                EnsureIdentityLocked(identity);
                return _npcValueDiscovered && !_itemValueDiscovered;
            }
        }

        /// <summary>Forgets the markers when a different game process/launch is observed.</summary>
        private void EnsureIdentityLocked((uint ProcessId, ulong ModuleBase) identity)
        {
            if (_hasIdentity && _identity == identity)
                return;

            _identity = identity;
            _hasIdentity = true;
            _npcValueDiscovered = false;
            _itemValueDiscovered = false;
            _npcCalibrationGeneration = 0;
        }
    }
}
