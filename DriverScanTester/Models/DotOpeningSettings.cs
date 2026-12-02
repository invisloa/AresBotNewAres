using System.Text.Json.Serialization;

namespace DriverScanTester.Models
{
    /// <summary>Per-class skill-4 opening duration for combat waypoints.</summary>
    public class DotOpeningSettings
    {
        public const int MinAttackDurationMs = 500;
        public const int MaxAttackDurationMs = 3000;
        public const int DefaultAttackDurationMs = 1000;

        public bool Enabled { get; set; }

        // Preserve the setting in existing saved profiles.
        [JsonPropertyName("AttackIntervalMs")]
        public int AttackDurationMs { get; set; } = DefaultAttackDurationMs;

        public bool IsValid => AttackDurationMs is >= MinAttackDurationMs and <= MaxAttackDurationMs;
    }
}
