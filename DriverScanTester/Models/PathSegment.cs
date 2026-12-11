using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using DriverScanTester.Services;

namespace DriverScanTester.Models
{
    public class PathSegment : IJsonOnDeserialized
    {
        public string Name { get; set; } = "NewSegment";
        public MovementPrecision Precision { get; set; } = MovementPrecision.Medium;
        public BotMode Mode { get; set; } = BotMode.OnlyMove;
        public WaypointCoordinateMode CoordinateMode { get; set; } = WaypointCoordinateMode.Legacy;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public WaypointCoordinateMode NewPointCoordinateMode { get; set; }
        public bool SeparateCoordinatePairs { private get; set; }
        public bool LoopRoute { get; set; } = false;

        /// <summary>
        /// When true, every waypoint of this saved path runs without automatic looting:
        /// no normal loot scans, SOD/SOP scans, loot camera changes, loot screenshots or
        /// item collection. Applies both to a standalone editor run and to a path loaded
        /// by a bot profile. Only automatic loot is disabled; combat/movement continue.
        /// </summary>
        public bool DisableAllLoot { get; set; } = false;

        /// <summary>
        /// When true, an Alliance (green) faction marker seen while this path runs no longer
        /// stops the bot, returns it to the city or blocks an attack. Saved in the path file
        /// together with the other path-level options. Player-id targets stay blocked.
        /// </summary>
        public bool IgnoreAlliancePlayers { get; set; } = false;

        /// <summary>
        /// When true, an Empire (yellow) faction marker seen while this path runs no longer
        /// stops the bot, returns it to the city or blocks an attack. Saved in the path file
        /// together with the other path-level options. Player-id targets stay blocked.
        /// </summary>
        public bool IgnoreEmpirePlayers { get; set; } = false;

        public ZoneRestriction ZoneRestriction { get; set; } = ZoneRestriction.OutsideOnly;
        public List<PathPoint> Points { get; set; } = new List<PathPoint>();

        public PathSegment() { }

        void IJsonOnDeserialized.OnDeserialized()
        {
            if (!SeparateCoordinatePairs || Points == null)
                return;

            foreach (var point in Points)
            {
                if (!point.IsOperationStep && GetCoordinateMode(point) == WaypointCoordinateMode.Precise)
                    point.UseSavedPreciseCoordinates();
            }
        }

        internal List<Waypoint> CreateWaypoints()
        {
            var waypoints = new List<Waypoint>(Points.Count);
            foreach (var point in Points)
            {
                var mode = GetCoordinateMode(point);
                var (x, y) = (point.StoredX, point.StoredY);
                if (!point.IsOperationStep &&
                    (x is not float targetX || !float.IsFinite(targetX) ||
                     y is not float targetY || !float.IsFinite(targetY)))
                    throw new InvalidDataException($"Waypoint {waypoints.Count + 1} needs both {mode} coordinates. Fill in X/Y or capture the point in Path Editor.");

                waypoints.Add(new Waypoint(
                    x.GetValueOrDefault(),
                    y.GetValueOrDefault(),
                    point.Precision,
                    point.Mode,
                    point.CameraDistanceLock,
                    point.AttackDisengageDistance,
                    point.ZoneRestriction,
                    point.StuckRecoveryType,
                    point.StuckRecoveryOperation,
                    point.StuckRecoveryPath,
                    point.StuckRecoveryMobCameraDistance,
                    point.OnArrivalOperation ?? "",
                    point.IsOperationStep,
                    point.SteeringMode,
                    DisableAllLoot,
                    ignoreAlliancePlayers: IgnoreAlliancePlayers || point.IgnoreAlliancePlayers,
                    ignoreEmpirePlayers: IgnoreEmpirePlayers || point.IgnoreEmpirePlayers,
                    startCameraAngleBits: point.StartCameraAngleBits,
                    coordinateMode: mode));
            }
            return waypoints;
        }

        private WaypointCoordinateMode GetCoordinateMode(PathPoint point)
            => point.CoordinateMode == WaypointCoordinateMode.UsePathDefault ? CoordinateMode : point.CoordinateMode;
    }
}
