using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    internal sealed record DefaultProfileRule(
        [property: JsonRequired, JsonConverter(typeof(JsonStringEnumConverter<PlayerClass>))] PlayerClass Class,
        int MapId,
        string ProfileName);

    internal sealed class DefaultProfileSettings(string filePath)
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private readonly object _writeGate = new();

        public static DefaultProfileSettings Shared { get; } = new(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DriverScanTester", "DefaultProfiles.json"));

        public List<DefaultProfileRule> Read()
        {
            try
            {
                using var stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var rules = JsonSerializer.Deserialize<List<DefaultProfileRule>>(stream);
                if (rules == null || rules.Any(rule => rule == null || !IsValid(rule)) ||
                    rules.Select(rule => (rule.Class, rule.MapId)).Distinct().Count() != rules.Count)
                    throw new JsonException("Each default profile needs a unique class and map ID, and a profile name.");

                return rules;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return new();
            }
        }

        public List<DefaultProfileRule> Update(DefaultProfileRule rule, bool remove = false)
        {
            if (!IsValid(rule))
                throw new ArgumentException("Choose a class, a positive map ID, and a profile.", nameof(rule));

            lock (_writeGate)
            {
                var rules = Read();
                rules.RemoveAll(entry => entry.Class == rule.Class && entry.MapId == rule.MapId);
                if (!remove)
                    rules.Add(rule);

                rules = rules.OrderBy(entry => entry.Class).ThenBy(entry => entry.MapId).ToList();
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
                string temporaryPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(temporaryPath, JsonSerializer.Serialize(rules, JsonOptions) + Environment.NewLine);
                    File.Move(temporaryPath, filePath, overwrite: true);
                }
                finally
                {
                    File.Delete(temporaryPath);
                }

                return rules;
            }
        }

        private static bool IsValid(DefaultProfileRule rule) =>
            Enum.IsDefined(rule.Class) && rule.Class != PlayerClass.Unknown &&
            rule.MapId > 0 && !string.IsNullOrWhiteSpace(rule.ProfileName);
    }
}
