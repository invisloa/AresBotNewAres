namespace DriverScanTester.Services
{
    public partial class MovementSystem
    {
        private bool _routeHasPreciseWaypoints;
        private (float X, float Y)? _preciseRoutePosition;
        private System.TimeSpan? _preciseRoutePositionMissingSince;
        internal bool IsRoutePositionUnavailable { get; private set; }
        private bool _resampleRoutePositionAfterOperation;

        private (float X, float Y) PositionForWaypoint(Waypoint waypoint, float legacyX, float legacyY)
            => waypoint.UsesPrecisePosition && _preciseRoutePosition is { } precise
                ? precise
                : (legacyX, legacyY);

        private bool CanNavigateToWaypoint(Waypoint waypoint)
        {
            if (!waypoint.UsesPrecisePosition || _preciseRoutePosition.HasValue)
            {
                _preciseRoutePositionMissingSince = null;
                return true;
            }

            StopMoving();
            System.TimeSpan? now = PauseController is { } pause
                ? pause.GetActiveElapsedTime()
                : System.TimeSpan.FromMilliseconds(System.Environment.TickCount64);
            if (_preciseRoutePositionMissingSince is not { } missingSince)
            {
                _preciseRoutePositionMissingSince = now;
                _log($"[Path] Waiting for valid Precise X/Y before moving to ({waypoint.X}, {waypoint.Y}).");
            }
            else if ((now - missingSince)?.TotalMilliseconds >= BotConstants.Delays.PreciseRoutePositionTimeoutMs)
                IsRoutePositionUnavailable = true;

            return false;
        }

        private (float X, float Y, bool Success) ReadPositionForWaypoint(Waypoint waypoint)
        {
            if (!waypoint.UsesPrecisePosition)
                return _memoryService.GetPlayerPosition();

            var player = _memoryService.GetPlayerStateSnapshot();
            return _memoryService.ReadPrecisePlayerPosition(player, _currentMapId) is { } precise
                ? (precise.X, precise.Y, true)
                : (0, 0, false);
        }
    }
}
