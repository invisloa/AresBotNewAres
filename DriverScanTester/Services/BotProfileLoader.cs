using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using DriverScanTester.Models;

namespace DriverScanTester.Services
{
    /// <summary>
    /// Loads, saves, lists and validates BotProfiles stored as JSON files
    /// in the SavedBotProfiles/ directory. This is the single persistence
    /// service for profiles: listing, loading, saving and validating.
    /// </summary>
    public class BotProfileLoader
    {
        internal static readonly string ProfileDirectory = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "SavedBotProfiles"));
        private static readonly string SAVE_DIR = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "SavedPaths"));
        private readonly Action<string> _log;

        public BotProfileLoader(Action<string> log)
        {
            _log = log;
            if (!Directory.Exists(ProfileDirectory))
                Directory.CreateDirectory(ProfileDirectory);
        }

        internal static string GetProfilePath(string profileName)
        {
            if (!profileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                profileName += ".json";

            return Path.GetFullPath(Path.Combine(ProfileDirectory, profileName));
        }

        /// <summary>
        /// Returns file names (without extension) of all profiles in the profile directory.
        /// </summary>
        public List<string> ListProfiles()
        {
            var result = new List<string>();
            if (!Directory.Exists(ProfileDirectory))
                return result;

            foreach (var f in Directory.GetFiles(ProfileDirectory, "*.json"))
            {
                result.Add(Path.GetFileNameWithoutExtension(f));
            }
            return result;
        }

        /// <summary>
        /// Loads a profile by name (with or without .json extension).
        /// Only the current flow schema (BotProfile.FlowSteps) is supported: a profile
        /// without flow steps is rejected with an explicit diagnostic instead of being
        /// guessed at. Saving the profile writes the same flow schema.
        /// </summary>
        public BotProfile? LoadProfile(string profileName)
        {
            string path = GetProfilePath(profileName);
            if (!File.Exists(path))
            {
                _log($"[BotProfileLoader] Profile not found: {path}");
                return null;
            }

            try
            {
                string json = File.ReadAllText(path);
                var profile = JsonSerializer.Deserialize<BotProfile>(json);
                if (profile == null)
                {
                    _log($"[BotProfileLoader] Failed to deserialize profile: {path}");
                    return null;
                }

                if (profile.FlowSteps == null || profile.FlowSteps.Count == 0)
                {
                    _log($"[BotProfileLoader] Profile '{profile.Name}' has no flow steps and cannot be used. " +
                         "Saving a profile always writes the flow schema, so this file is not a supported profile.");
                    return null;
                }

                profile.SavedProfilePath = path;
                _log($"[BotProfileLoader] Loaded profile '{profile.Name}' with {profile.FlowSteps.Count} flow steps.");
                return profile;
            }
            catch (Exception ex)
            {
                _log($"[BotProfileLoader] Error loading profile '{profileName}': {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Saves a profile to disk. The file name is derived from profile.Name.
        /// Returns true when the profile was written successfully, false otherwise.
        /// Saving always writes the new flow schema.
        /// </summary>
        public bool SaveProfile(BotProfile profile)
        {
            if (string.IsNullOrWhiteSpace(profile.Name))
            {
                _log("[BotProfileLoader] Cannot save profile without a Name.");
                return false;
            }

            try
            {
                string path = GetProfilePath(profile.Name.Trim());
                var options = new JsonSerializerOptions { WriteIndented = true };
                string json = JsonSerializer.Serialize(profile, options);
                File.WriteAllText(path, json);
                profile.SavedProfilePath = path;
                _log($"[BotProfileLoader] Saved profile '{profile.Name}' to {path}");
                return true;
            }
            catch (Exception ex)
            {
                _log($"[BotProfileLoader] Error saving profile: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Validates a profile and returns a list of error messages.
        /// Returns an empty list if the profile is valid.
        /// Every detected error is reported in one pass rather than stopping
        /// at the first error.
        /// </summary>
        public List<string> ValidateProfile(BotProfile profile)
        {
            var errors = new List<string>();

            if (profile == null)
            {
                errors.Add("Profile is null.");
                return errors;
            }

            // --- General ---
            if (string.IsNullOrWhiteSpace(profile.Name))
                errors.Add("Profile name is empty.");

            if (profile.StorageHouseEnabled &&
                profile.FlowSteps?.Any(step => step?.Type == BotFlowStepType.Repot) != true)
            {
                errors.Add("Storage House: add a Repot step to use Storage House.");
            }

            // --- Flow ---
            if (profile.FlowSteps == null || profile.FlowSteps.Count == 0)
            {
                errors.Add("Flow: no steps configured. Add at least one step.");
            }
            else
            {
                for (int s = 0; s < profile.FlowSteps.Count; s++)
                {
                    var step = profile.FlowSteps[s];
                    string stepLabel = $"Flow step {s + 1}";

                    if (step == null)
                    {
                        errors.Add($"{stepLabel}: step is missing.");
                        continue;
                    }

                    if (!Enum.IsDefined(typeof(BotFlowStepType), step.Type))
                        errors.Add($"{stepLabel}: type '{step.Type}' is not a defined value.");

                    switch (step.Type)
                    {
                        case BotFlowStepType.Path:
                            if (step.Routes != null && step.Routes.Count > 0)
                            {
                                for (int r = 0; r < step.Routes.Count; r++)
                                {
                                    var route = step.Routes[r];
                                    string routeLabel = $"{stepLabel} route {r + 1}";
                                    ValidatePathStep(errors, route, routeLabel);
                                }
                            }
                            else
                            {
                                ValidatePathReference(errors, step.PathFile, step.StartDelayMs, stepLabel);
                            }
                            switch (step.CompletionMode)
                            {
                                case TravelRouteCompletionMode.FinalWaypoint:
                                    if (step.ExpectedDestinationMapNumber != 0)
                                        errors.Add($"{stepLabel}: destination map must be 0 when finishing at the last waypoint.");
                                    break;
                                case TravelRouteCompletionMode.ExpectedMapReached:
                                    if (step.ExpectedDestinationMapNumber <= 0)
                                        errors.Add($"{stepLabel}: expected destination map must be greater than 0.");
                                    break;
                                default:
                                    errors.Add($"{stepLabel}: completion mode '{step.CompletionMode}' is not a defined value.");
                                    break;
                            }
                            break;

                        case BotFlowStepType.ExpLoop:
                            if (step.Routes != null && step.Routes.Count > 0)
                            {
                                for (int r = 0; r < step.Routes.Count; r++)
                                {
                                    var route = step.Routes[r];
                                    string routeLabel = $"{stepLabel} route {r + 1}";
                                    ValidatePathStep(errors, route, routeLabel);
                                }
                            }
                            else
                            {
                                ValidatePathReference(errors, step.PathFile, step.StartDelayMs, stepLabel);
                            }
                            break;

                        case BotFlowStepType.Operation:
                            if (string.IsNullOrWhiteSpace(step.OperationName))
                            {
                                errors.Add($"{stepLabel}: operation name is empty.");
                            }
                            else if (!BotOperations.IsKnown(step.OperationName))
                            {
                                errors.Add($"{stepLabel}: operation '{step.OperationName}' is not a known operation.");
                            }
                            break;

                        case BotFlowStepType.Repot:
                            if (profile.StorageHouseEnabled)
                            {
                                ValidateStorageRoute(errors, step.GoToStorageHouse, $"{stepLabel} Go to storage house");
                                ValidateStorageRoute(errors, step.GoOutFromStorageHouse, $"{stepLabel} Go out from storage house");
                            }
                            if (step.RepotPaths == null || step.RepotPaths.Count == 0)
                            {
                                errors.Add($"{stepLabel}: repot step has no paths to the repot location. Add at least one.");
                            }
                            else
                            {
                                for (int r = 0; r < step.RepotPaths.Count; r++)
                                {
                                    var repotStep = step.RepotPaths[r];
                                    string repotLabel = $"{stepLabel} repot path {r + 1}";
                                    if (repotStep == null)
                                    {
                                        errors.Add($"{repotLabel}: path is missing.");
                                        continue;
                                    }
                                    ValidatePathStep(errors, repotStep, repotLabel);
                                    if (step.SelectRepotRouteByStartPosition)
                                    {
                                        if (BotStartupActionSelector.ResolveStartMap(repotStep.StartMapNumber, step.StartMapNumber) == 0)
                                            errors.Add($"{repotLabel}: set the starting map on the route or step for position-based selection.");
                                        if (repotStep.StartPositionX == 0 && repotStep.StartPositionY == 0)
                                            errors.Add($"{repotLabel}: set Start X and Start Y for position-based selection.");
                                        if (repotStep.StartPositionTolerance < 0 && !repotStep.StartCheckEnabled)
                                            errors.Add($"{repotLabel}: start position tolerance cannot be negative.");
                                    }
                                }
                            }
                            break;
                    }
                }

                // Guard: the ExpLoop is the looping hunting route. Reusing one of the
                // flow Path steps here makes the bot run the travel route forever
                // instead of hunting the camp. Route groups are checked too.
                var expLoopStep = profile.FlowSteps.FirstOrDefault(s => s != null && s.Type == BotFlowStepType.ExpLoop);
                if (expLoopStep != null)
                {
                    var expLoopFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (!string.IsNullOrWhiteSpace(expLoopStep.PathFile))
                        expLoopFiles.Add(NormalizePathFileName(expLoopStep.PathFile));
                    foreach (var r in expLoopStep.Routes ?? new List<BotRouteStep>())
                    {
                        if (r != null && !string.IsNullOrWhiteSpace(r.PathFile))
                            expLoopFiles.Add(NormalizePathFileName(r.PathFile));
                    }

                    if (expLoopFiles.Count > 0)
                    {
                        foreach (var step in profile.FlowSteps)
                        {
                            if (step == null || step.Type != BotFlowStepType.Path)
                                continue;

                            var pathFiles = new List<string>();
                            if (!string.IsNullOrWhiteSpace(step.PathFile))
                                pathFiles.Add(step.PathFile);
                            foreach (var r in step.Routes ?? new List<BotRouteStep>())
                            {
                                if (r != null && !string.IsNullOrWhiteSpace(r.PathFile))
                                    pathFiles.Add(r.PathFile);
                            }

                            foreach (var pathFile in pathFiles)
                            {
                                if (expLoopFiles.Contains(NormalizePathFileName(pathFile)))
                                {
                                    errors.Add($"Flow: ExpLoop path '{pathFile}' is also used as a Path step. The ExpLoop must be the looping hunting path, not a travel route.");
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            // --- Repot thresholds / weight / retries ---
            if (profile.MinHpPotions < 0)
                errors.Add("MinHpPotions is negative.");
            if (profile.MinManaPotions < 0)
                errors.Add("MinManaPotions is negative.");
            if (profile.MinMana < 0)
                errors.Add("MinMana is negative.");
            if (!float.IsFinite(profile.MaxWeightRatio) || profile.MaxWeightRatio <= 0 || profile.MaxWeightRatio > 1f)
                errors.Add("MaxWeightRatio should be between 0 and 1.");
            if (profile.MaxTeleportRetries < 0)
                errors.Add("MaxTeleportRetries is negative.");

            if (profile.HpBuyTarget < 0 || profile.ManaBuyTarget < 0 || profile.RedBuyTarget < 0 || profile.WhiteBuyTarget < 0)
                errors.Add("Shared repot settings: potion buy targets cannot be negative.");
            if (profile.RepotSettingsByClass != null)
            {
                foreach (var entry in profile.RepotSettingsByClass)
                {
                    if (!BotProfile.IsRepotClass(entry.Key))
                        errors.Add($"Repot settings: unsupported class {entry.Key}.");
                    if (entry.Value == null)
                        errors.Add($"{entry.Key} repot settings are missing.");
                    else
                        ValidateRepotSettings(errors, entry.Value, $"{entry.Key} repot settings");
                }
            }

            // --- DoT opening attack (Sorcerer/Archer/Spearman) ---
            if (profile.DotOpeningByClass != null)
            {
                foreach (var entry in profile.DotOpeningByClass)
                {
                    if (!BotProfile.IsDotOpeningClass(entry.Key))
                        errors.Add($"DoT opening: unsupported class {entry.Key}.");
                    if (entry.Value == null)
                        errors.Add($"{entry.Key} DoT opening settings are missing.");
                    else
                        ValidateDotOpeningSettings(errors, entry.Value, $"{entry.Key} DoT opening settings");
                }
            }

            if (profile.HpPotionPercent is < 0 or > 100 || profile.ManaPotionPercent is < 0 or > 100)
                errors.Add("Shared potion use percentages must be between 0 and 100.");
            if (profile.PotionUseByClass != null)
            {
                foreach (var (playerClass, settings) in profile.PotionUseByClass)
                {
                    if (!BotProfile.IsRepotClass(playerClass) || settings == null)
                        errors.Add($"Invalid potion use settings for {playerClass}.");
                    else if (settings.HpPotionPercent is < 0 or > 100 || settings.ManaPotionPercent is < 0 or > 100)
                        errors.Add($"{playerClass} potion use percentages must be between 0 and 100.");
                }
            }

            ValidateAutoBuffSettings(profile, errors);

            // --- Start position check / protection ---
            if (profile.EnableStartPositionCheck && profile.ProtectionMapNumber <= 0)
                errors.Add("Start position check: protected map number must be greater than 0. Set the map the player must be on after the start teleport.");
            if (profile.StartPositionTolerance < 0)
                errors.Add("Start position check: start position tolerance cannot be negative.");

            // Per-step starting maps (map-based startup detection). 0 = unspecified and valid;
            // a negative value is always a configuration error.
            if (profile.FlowSteps != null)
            {
                for (int s = 0; s < profile.FlowSteps.Count; s++)
                {
                    var step = profile.FlowSteps[s];
                    if (step == null) continue;
                    if (step.StartMapNumber < 0)
                        errors.Add($"Flow step {s + 1}: starting map number cannot be negative (0 means unspecified).");
                }
            }

            // Per-route start checks: every route with the start check enabled must
            // carry its own protected map and a nonnegative tolerance.
            if (profile.FlowSteps != null)
            {
                for (int s = 0; s < profile.FlowSteps.Count; s++)
                {
                    var step = profile.FlowSteps[s];
                    if (step == null) continue;

                    var routes = step.Type == BotFlowStepType.Repot
                        ? step.RepotPaths ?? new List<BotRouteStep>()
                        : step.Routes ?? new List<BotRouteStep>();

                    for (int r = 0; r < routes.Count; r++)
                    {
                        var route = routes[r];
                        if (route == null) continue;

                        string routeLabel = $"Flow step {s + 1} route '{route.PathFile}'";
                        ValidateRouteStartCheck(errors, route, routeLabel);
                    }
                }
            }

            return errors;
        }

        private static void ValidateRepotSettings(List<string> errors, ClassRepotSettings settings, string label)
        {
            if (settings.MinHpPotions < 0 || settings.MinManaPotions < 0 || settings.MinMana < 0)
                errors.Add($"{label}: repot thresholds cannot be negative.");
            if (!float.IsFinite(settings.MaxWeightRatio) || settings.MaxWeightRatio <= 0 || settings.MaxWeightRatio > 1f)
                errors.Add($"{label}: MaxWeightRatio should be between 0 and 1.");
            // Exact weight limit is class-only and optional: 0 = use the percentage above.
            // The game reports weights as Int16, so anything above short.MaxValue is unreadable.
            if (settings.MaxWeightValue < 0 || settings.MaxWeightValue > short.MaxValue)
                errors.Add($"{label}: exact max weight should be between 0 and {short.MaxValue} (0 uses the percentage instead).");
            if (settings.HpBuyTarget < 0 || settings.ManaBuyTarget < 0 || settings.RedBuyTarget < 0 || settings.WhiteBuyTarget < 0)
                errors.Add($"{label}: potion buy targets cannot be negative.");
        }

        private static readonly int[] AutoBuffKeys = [0x30, GameInput.VK_4, 0x35, GameInput.VK_6, 0x39];

        internal static bool IsAutoBuffKeySupported(int key) => Array.IndexOf(AutoBuffKeys, key) >= 0;

        internal static bool IsAutoBuffKeyAvailable(BotProfile profile, PlayerClass playerClass, int key) =>
            IsAutoBuffKeySupported(key) && key != profile.TeleportKey &&
            (key != GameInput.VK_6 || (playerClass == PlayerClass.Mage && !profile.EnableManaRegen)) &&
            (key != GameInput.VK_4 || profile.GetDotOpeningSettings(playerClass) is not { Enabled: true, SkillKey: 4 });

        internal static IReadOnlyList<int> GetAvailableAutoBuffKeys(BotProfile profile, PlayerClass playerClass) =>
            AutoBuffKeys.Where(key => IsAutoBuffKeyAvailable(profile, playerClass, key)).ToArray();

        internal static IEnumerable<string> GetAutoBuffKeyErrors(
            BotProfile profile, PlayerClass playerClass, AutoBuffSettings settings, bool activeOnly = false)
        {
            var activeKeys = new HashSet<int>();
            int activeCount = 0;
            foreach (var buff in settings.Buffs)
            {
                if (buff == null || (activeOnly && !buff.Enabled))
                    continue;

                string key = GameInput.FormatVirtualKey(buff.VirtualKey);
                if (!IsAutoBuffKeyAvailable(profile, playerClass, buff.VirtualKey))
                    yield return $"key {key} is unavailable for '{buff.Name}'.";
                if (buff.Enabled)
                {
                    activeCount++;
                    if (!activeKeys.Add(buff.VirtualKey))
                        yield return $"more than one enabled buff uses key {key}.";
                }
            }

            int capacity = GetAvailableAutoBuffKeys(profile, playerClass).Count;
            if (activeCount > capacity)
                yield return $"enable at most {capacity} buffs with the available keys.";
        }

        private static void ValidateAutoBuffSettings(BotProfile profile, List<string> errors)
        {
            if (profile.AutoBuffByClass == null)
                return;

            foreach (var (playerClass, settings) in profile.AutoBuffByClass)
            {
                string label = $"{playerClass} Automatic Buffs";
                if (!BotProfile.IsRepotClass(playerClass))
                    errors.Add($"{label}: unsupported class.");
                if (settings?.Buffs == null)
                {
                    errors.Add($"{label}: buff settings are missing.");
                    continue;
                }

                var ids = new HashSet<Guid>();
                foreach (var buff in settings.Buffs)
                {
                    if (buff == null || buff.Id == Guid.Empty || !ids.Add(buff.Id))
                        errors.Add($"{label}: each buff must have a unique, non-empty ID.");
                }
                errors.AddRange(GetAutoBuffKeyErrors(profile, playerClass, settings).Select(error => $"{label}: {error}"));
            }
        }

        private static void ValidateDotOpeningSettings(List<string> errors, DotOpeningSettings settings, string label)
        {
            if (settings.SkillKey is not (3 or 4))
                errors.Add($"{label}: skill key must be 3 or 4.");
            if (settings.AttackDurationMs is < DotOpeningSettings.MinAttackDurationMs or > DotOpeningSettings.MaxAttackDurationMs)
                errors.Add($"{label}: attack duration must be between {DotOpeningSettings.MinAttackDurationMs} and {DotOpeningSettings.MaxAttackDurationMs} ms.");
        }

        /// <summary>
        /// Validates a path reference for a flow step: non-empty PathFile that exists in
        /// SavedPaths, and a nonnegative delay.
        /// </summary>
        private void ValidatePathReference(List<string> errors, string pathFile, int startDelayMs, string displayName)
        {
            if (string.IsNullOrWhiteSpace(pathFile))
            {
                errors.Add($"{displayName}: path is empty.");
            }
            else if (!SegmentFileExists(pathFile))
            {
                errors.Add($"{displayName}: path '{pathFile}' was not found in SavedPaths.");
            }

            if (startDelayMs < 0)
                errors.Add($"{displayName}: wait time cannot be negative.");
        }

        /// <summary>
        /// Validates one BotRouteStep: non-null step, non-empty PathFile, the referenced
        /// path existing in SavedPaths (with or without .json), and a nonnegative delay.
        /// </summary>
        private void ValidatePathStep(List<string> errors, BotRouteStep? step, string displayName)
        {
            if (step == null)
            {
                errors.Add($"{displayName}: path is missing.");
                return;
            }

            if (string.IsNullOrWhiteSpace(step.PathFile))
            {
                errors.Add($"{displayName}: path is empty.");
            }
            else if (!SegmentFileExists(step.PathFile))
            {
                errors.Add($"{displayName}: path '{step.PathFile}' was not found in SavedPaths.");
            }

            if (step.StartDelayMs < 0)
                errors.Add($"{displayName}: wait time cannot be negative.");

            // Optional map-based startup metadata: 0 = unspecified (valid), negative
            // values are invalid.
            if (step.StartMapNumber < 0)
                errors.Add($"{displayName}: starting map number cannot be negative (0 means unspecified).");
        }

        private void ValidateStorageRoute(List<string> errors, BotRouteStep? route, string displayName)
        {
            if (route?.PathFile?.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                errors.Add($"{displayName}: enter a file name from SavedPaths.");
                return;
            }

            ValidatePathStep(errors, route, displayName);
            if (route != null)
                ValidateRouteStartCheck(errors, route, displayName);
        }

        private static void ValidateRouteStartCheck(List<string> errors, BotRouteStep route, string displayName)
        {
            if (!route.StartCheckEnabled)
                return;

            if (route.ProtectionMapNumber <= 0)
                errors.Add($"{displayName}: start check enabled but protected map is 0. Set the map the player must be on after the start teleport (own per-route data).");
            if (route.StartPositionTolerance < 0)
                errors.Add($"{displayName}: start position tolerance cannot be negative.");
        }

        /// <summary>
        /// Returns true when a path file exists in SavedPaths.
        /// Path names may be stored with or without the .json extension.
        /// </summary>
        private static bool SegmentFileExists(string segmentFileName)
        {
            string fileName = segmentFileName;
            if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                fileName += ".json";
            return File.Exists(Path.Combine(SAVE_DIR, fileName));
        }

        /// <summary>
        /// Normalizes a saved-path reference to a comparable form (file name
        /// without the .json extension) so two references can be compared even
        /// when one was stored with the extension and the other without.
        /// </summary>
        private static string NormalizePathFileName(string pathFileName)
        {
            string name = pathFileName.Trim();
            if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - ".json".Length);
            return name;
        }
    }
}
