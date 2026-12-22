namespace DriverScanTester.Services
{
    internal static class MovementDesyncRoute
    {
        internal static int FindNearest(IReadOnlyList<Waypoint> path, float x, float y, bool inCity, int preferredIndex)
        {
            int best = -1;
            float bestDistance = float.PositiveInfinity;
            for (int i = 0; i < path.Count; i++)
            {
                var point = path[i];
                if (point.IsOperationStep || !AllowsZone(point, inCity))
                    continue;

                float distance = GeometryUtils.Distance(x, y, point.X, point.Y);
                if (distance < bestDistance || (best >= 0 && distance == bestDistance
                    && Math.Abs(i - preferredIndex) < Math.Abs(best - preferredIndex)))
                {
                    best = i;
                    bestDistance = distance;
                }
            }

            return best;
        }

        internal static (Queue<Waypoint>? Points, int Entry, int Exit, float Distance) Create(
            IReadOnlyList<Waypoint> path, float playerX, float playerY, int preferredIndex,
            bool closedLoop, bool inCity, int x, int y)
        {
            int nearest = FindNearest(path, playerX, playerY, inCity, preferredIndex);
            int exit = FindNearest(path, x, y, inCity, nearest);
            if (nearest < 0 || exit < 0)
                return (null, -1, -1, 0);

            var nearestPoint = path[nearest];
            var exitPoint = path[exit];
            float nearestDistance = GeometryUtils.Distance(playerX, playerY, nearestPoint.X, nearestPoint.Y);
            float entryRadius = Math.Max(nearestDistance, GeometryUtils.GetWaypointReachThreshold(MovementPrecision.Medium));
            float finalLeg = GeometryUtils.Distance(exitPoint.X, exitPoint.Y, x, y);
            Queue<Waypoint>? bestRoute = null;
            int bestEntry = -1;
            float bestDistance = float.PositiveInfinity;
            for (int entry = 0; entry < path.Count; entry++)
            {
                var point = path[entry];
                if (point.IsOperationStep || !AllowsZone(point, inCity))
                    continue;

                float approach = GeometryUtils.Distance(playerX, playerY, point.X, point.Y);
                if (!float.IsFinite(approach) || approach > entryRadius)
                    continue;

                var route = CreateFromEntry(path, entry, exit, closedLoop, inCity, x, y);
                float distance = approach + route.Distance + finalLeg;
                if (route.Points != null && (distance < bestDistance || (distance == bestDistance
                    && Math.Abs(entry - preferredIndex) < Math.Abs(bestEntry - preferredIndex))))
                {
                    bestRoute = route.Points;
                    bestEntry = entry;
                    bestDistance = distance;
                }
            }

            return (bestRoute, bestEntry, exit, bestDistance);
        }

        private static (Queue<Waypoint>? Points, float Distance) CreateFromEntry(
            IReadOnlyList<Waypoint> path, int entry, int exit,
            bool closedLoop, bool inCity, int x, int y)
        {
            int direct = entry <= exit ? 1 : -1;
            var route = Follow(direct);
            if (closedLoop && entry != exit)
            {
                var around = Follow(-direct);
                if (around.Points != null && (route.Points == null || around.Distance < route.Distance))
                    route = around;
            }

            route.Points?.Enqueue(new Waypoint(x, y, MovementPrecision.Exact, BotMode.OnlyMove,
                zoneRestriction: path[exit].ZoneRestriction, steeringMode: path[exit].SteeringMode,
                disableAllLoot: true));
            return route;

            (Queue<Waypoint>? Points, float Distance) Follow(int step)
            {
                var points = new Queue<Waypoint>();
                Waypoint previous = path[entry];
                float distance = 0;
                for (int index = entry; ; index = (index + step + path.Count) % path.Count)
                {
                    var point = path[index];
                    if (!point.IsOperationStep)
                    {
                        if (!AllowsZone(point, inCity) || !float.IsFinite(point.X) || !float.IsFinite(point.Y))
                            return (null, 0);

                        distance += GeometryUtils.Distance(previous.X, previous.Y, point.X, point.Y);
                        previous = point;
                        point.Mode = BotMode.OnlyMove;
                        point.Precision = MovementPrecision.Exact;
                        point.DisableAllLoot = true;
                        point.OnArrivalOperation = string.Empty;
                        point.StartCameraAngleBits = null;
                        points.Enqueue(point);
                    }

                    if (index == exit)
                        return (points, distance);
                }
            }
        }

        internal static bool AllowsZone(Waypoint point, bool inCity) =>
            inCity ? point.ZoneRestriction != ZoneRestriction.OutsideOnly
                   : point.ZoneRestriction != ZoneRestriction.InCityOnly;
    }
}
