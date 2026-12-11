using DriverScanTester.Models;
using DriverScanTester.Services;

namespace DriverScanTester.ViewModels
{
    public static class EnumSources
    {
        public static System.Array LockValueTypes { get; } =
            System.Enum.GetValues(typeof(LockValueType));

        public static System.Array MovementPrecisions { get; } =
            System.Enum.GetValues(typeof(MovementPrecision));

        public static WaypointCoordinateMode[] PathCoordinateModes { get; } =
            [WaypointCoordinateMode.Legacy, WaypointCoordinateMode.Precise];

        public static System.Array WaypointCoordinateModes { get; } =
            System.Enum.GetValues(typeof(WaypointCoordinateMode));

        public static System.Array BotModes { get; } =
            System.Enum.GetValues(typeof(BotMode));

        public static System.Array SteeringModes { get; } =
            System.Enum.GetValues(typeof(MovementSteeringMode));

        public static System.Array WaypointStuckRecoveryTypes { get; } =
            System.Enum.GetValues(typeof(WaypointStuckRecoveryType));

        public static System.Array LockPriorities { get; } =
            System.Enum.GetValues(typeof(LockPriority));

        public static System.Array LockGroups { get; } =
            System.Enum.GetValues(typeof(LockGroup));

        public static System.Array ZoneRestrictions { get; } =
            System.Enum.GetValues(typeof(ZoneRestriction));

        public static System.Array TravelRouteCompletionModes { get; } =
            System.Enum.GetValues(typeof(TravelRouteCompletionMode));

        public static System.Array BotFlowStepTypes { get; } =
            System.Enum.GetValues(typeof(BotFlowStepType));
    }
}
