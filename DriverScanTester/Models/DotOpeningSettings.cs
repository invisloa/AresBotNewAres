using System.Text.Json.Serialization;

namespace DriverScanTester.Models
{
    /// <summary>Per-class opening skill and duration for combat waypoints.</summary>
    public class DotOpeningSettings
    {
        public const int MinAttackDurationMs = 500;
        public const int MaxAttackDurationMs = 3000;
        public const int DefaultAttackDurationMs = 1000;

        public bool Enabled { get; set; }
        public int SkillKey { get; set; } = 4;

        // Preserve the setting in existing saved profiles.
        [JsonPropertyName("AttackIntervalMs")]
        public int AttackDurationMs { get; set; } = DefaultAttackDurationMs;

        public bool IsValid => SkillKey is 3 or 4 &&
            AttackDurationMs is >= MinAttackDurationMs and <= MaxAttackDurationMs;
    }
}
