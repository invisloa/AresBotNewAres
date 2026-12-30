using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace DriverScanTester.Services
{
    internal sealed class SellIgnoreList(string path)
    {
        internal static SellIgnoreList Shared { get; } =
            new(Path.Combine(AppContext.BaseDirectory, "SellIgnoreList.json"));

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, SellIgnoreList> MapLists = new();

        internal static SellIgnoreList ForMap(int map) =>
            MapLists.GetOrAdd(map, id => new SellIgnoreList(
                Path.Combine(AppContext.BaseDirectory, $"SellIgnoreList.{id}.json")));

        private readonly object _gate = new();
        private HashSet<int>? _types;

        internal bool Contains(int itemType)
        {
            lock (_gate)
            {
                if (_types == null)
                {
                    try { _types = Read(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                    {
                        _types = new HashSet<int>();
                    }
                }

                return _types.Contains(itemType);
            }
        }

        internal void Add(IEnumerable<int> itemTypes, Action<string> log)
        {
            lock (_gate)
            {
                _types ??= new HashSet<int>();
                _types.UnionWith(itemTypes);

                string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    _types.UnionWith(Read());
                    File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_types.OrderBy(type => type)));
                    File.Move(temporaryPath, path, overwrite: true);
                    log($"ItemSeller: Saved sell ignore list to {path}.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    log($"ItemSeller: Using the updated sell ignore list in memory. Could not save {path}: {ex.Message}");
                }
                finally
                {
                    try { File.Delete(temporaryPath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        private HashSet<int> Read()
        {
            try
            {
                return JsonSerializer.Deserialize<HashSet<int>>(File.ReadAllText(path)) ?? new HashSet<int>();
            }
            catch (FileNotFoundException)
            {
                return new HashSet<int>();
            }
        }
    }
}
