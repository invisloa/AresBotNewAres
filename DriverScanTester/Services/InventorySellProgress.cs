using System.Collections.Generic;
using System.Linq;
using Snapshot = DriverScanTester.Services.GameMemoryService.InventorySnapshot;

namespace DriverScanTester.Services
{
    internal sealed class InventorySellProgress
    {
        internal const int PassLimit = 5;

        private readonly HashSet<int> _soldTypes = new();
        private Snapshot? _lastUnchangedInventory;
        private int[] _lastConfirmedSlots = [];
        private int _unchangedPasses;

        internal bool RecordPass(Snapshot? before, Snapshot? after, IReadOnlyCollection<int> confirmedSlots,
            int attemptedSlots)
        {
            if (before is not Snapshot start || after is not Snapshot end)
            {
                _lastUnchangedInventory = null;
                _unchangedPasses = 0;
                return false;
            }

            bool sold = false;
            foreach (int slot in confirmedSlots)
            {
                int type = start.ItemTypes[slot];
                if (type != 0 && start.ItemCounts[slot] > 0 && Quantity(start, type) > Quantity(end, type))
                {
                    _soldTypes.Add(type);
                    sold = true;
                }
            }

            if (confirmedSlots.Count == attemptedSlots && SameInventory(start, end))
            {
                if (_lastUnchangedInventory is not Snapshot previous || !SameInventory(previous, start) ||
                    !_lastConfirmedSlots.SequenceEqual(confirmedSlots))
                    _unchangedPasses = 0;

                _lastUnchangedInventory = end;
                _lastConfirmedSlots = confirmedSlots.ToArray();
                _unchangedPasses++;
            }
            else
            {
                _lastUnchangedInventory = null;
                _unchangedPasses = 0;
            }

            return sold;
        }

        internal int[] GetStalledTypes(IEnumerable<int> remainingSlots)
        {
            if (_unchangedPasses < PassLimit || _lastUnchangedInventory is not Snapshot inventory)
                return [];

            return remainingSlots.Intersect(_lastConfirmedSlots).Select(slot => inventory.ItemTypes[slot])
                .Where(type => type != 0 && _soldTypes.Any(soldType => soldType != type))
                .Distinct()
                .ToArray();
        }

        private static bool SameInventory(Snapshot first, Snapshot second) =>
            first.ItemTypes.SequenceEqual(second.ItemTypes) && first.ItemCounts.SequenceEqual(second.ItemCounts);

        private static int Quantity(Snapshot inventory, int type)
        {
            int quantity = 0;
            for (int slot = 0; slot < inventory.ItemTypes.Length; slot++)
            {
                if (inventory.ItemTypes[slot] == type)
                    quantity += inventory.ItemCounts[slot];
            }
            return quantity;
        }
    }
}
