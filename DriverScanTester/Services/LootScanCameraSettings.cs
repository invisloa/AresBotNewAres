using System.IO;
using System.Text.Json;

namespace DriverScanTester.Services
{
    internal sealed class LootScanCameraSettings(string filePath)
    {
        private const string FileName = "LootScanCameraDistances.json";
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private readonly object _writeGate = new();

        public static LootScanCameraSettings Shared { get; } = new(ResolveFilePath());

        public string FilePath { get; } = filePath;

        public short GetDistance(int mapId, Action<string> log)
        {
            try
            {
                return Read().GetValueOrDefault(mapId, BotConstants.Camera.LootScanDistance);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                log($"[LootCamera] Could not read {FilePath}: {ex.Message}. Using {BotConstants.Camera.LootScanDistance}.");
                return BotConstants.Camera.LootScanDistance;
            }
        }

        public SortedDictionary<int, short> Read()
        {
            string json;
            try
            {
                // Allow an in-progress read to complete while a save replaces the file.
                using var stream = File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var reader = new StreamReader(stream);
                json = reader.ReadToEnd();
            }
            catch (FileNotFoundException)
            {
                return new();
            }

            var distances = JsonSerializer.Deserialize<SortedDictionary<int, short>>(json);
            if (distances == null || distances.Any(entry => entry.Key <= 0 || entry.Value <= 0))
                throw new JsonException("Use positive map IDs and camera distances between 1 and 32767.");

            return distances;
        }

        public SortedDictionary<int, short> Update(int mapId, short? distance)
        {
            if (mapId <= 0)
                throw new ArgumentOutOfRangeException(nameof(mapId));
            if (distance is <= 0)
                throw new ArgumentOutOfRangeException(nameof(distance));

            lock (_writeGate)
            {
                var distances = Read();
                if (distance.HasValue)
                    distances[mapId] = distance.Value;
                else
                    distances.Remove(mapId);

                string temporaryPath = $"{FilePath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(temporaryPath, JsonSerializer.Serialize(distances, JsonOptions) + Environment.NewLine);
                    File.Move(temporaryPath, FilePath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temporaryPath))
                        File.Delete(temporaryPath);
                }

                return distances;
            }
        }

        private static string ResolveFilePath()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "DriverScanTester.csproj")))
                    return Path.Combine(directory.FullName, FileName);
            }

            return Path.Combine(AppContext.BaseDirectory, FileName);
        }
    }
}
