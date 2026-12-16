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

        internal static Queue<Waypoint>? Create(IReadOnlyList<Waypoint> path, int entry, int exit,
            bool closedLoop, bool inCity, int x, int y)
        {
            if ((uint)entry >= (uint)path.Count || (uint)exit >= (uint)path.Count)
                return null;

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
            return route.Points;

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
