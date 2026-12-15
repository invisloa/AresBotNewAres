using System.Numerics;

namespace DriverScanTester.Services;

internal readonly record struct ExpRouteLeg(string RouteId, int MapId, Vector2 Base, Vector2 Target);

internal enum TrailEvent { Movement, AttackStarted, CombatEnded }

/// <summary>One EXP leg, starting at an actually reached waypoint.</summary>
internal sealed class ExpBreadcrumbTrail
{
    internal const int Capacity = 200;
    private const float SampleDistance = 6f;
    private const float MinTurnDistance = 3f;
    private const float Jitter = 0.1f;
    private static readonly float TurnCosine = MathF.Cos(50f * MathF.PI / 180f);

    private readonly List<Vector2> _points = new(Capacity);
    private readonly float _maxObservationStep;
    private Vector2 _lastObserved;

    public ExpRouteLeg Leg { get; private set; }
    public int AttackCount { get; private set; }
    public int Count => _points.Count;
    public bool IsContinuous { get; private set; } = true;

    // The caller supplies the largest plausible displacement between consecutive reads.
    public ExpBreadcrumbTrail(ExpRouteLeg leg, Vector2 reachedAt, float maxObservationStep)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leg.RouteId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leg.MapId);
        if (!IsFinite(leg.Base) || !IsFinite(leg.Target))
            throw new ArgumentException("Waypoint coordinates must be finite.", nameof(leg));
        if (!IsFinite(reachedAt))
            throw new ArgumentOutOfRangeException(nameof(reachedAt));
        if (!float.IsFinite(maxObservationStep) || maxObservationStep <= Jitter)
            throw new ArgumentOutOfRangeException(nameof(maxObservationStep));

        Leg = leg;
        _maxObservationStep = maxObservationStep;
        _lastObserved = reachedAt;
        _points.Add(reachedAt);
    }

    public void Observe(Vector2 position, TrailEvent kind = TrailEvent.Movement)
    {
        if (!IsContinuous || !IsFinite(position))
            return;

        var outgoing = position - _lastObserved;
        float distance = outgoing.Length();
        if (distance > _maxObservationStep)
        {
            Invalidate();
            return;
        }

        if (kind == TrailEvent.AttackStarted)
            AttackCount++;

        if (distance >= Jitter)
        {
            // A turn becomes visible one observation after its vertex.
            var incoming = _lastObserved - _points[^1];
            // Ignore grid jitter near the last sample. Combat events below always
            // keep their own positions, even when the fight covers less than one step.
            float approach = incoming.Length();
            if (approach >= MinTurnDistance &&
                Vector2.Dot(incoming, outgoing) <= TurnCosine * approach * distance &&
                !TryAppend(_points, _lastObserved))
            {
                Invalidate();
                return;
            }
            _lastObserved = position;
        }

        if ((kind != TrailEvent.Movement || Vector2.Distance(_points[^1], _lastObserved) >= SampleDistance)
            && !TryAppend(_points, _lastObserved))
            Invalidate();
    }

    public void Invalidate() => IsContinuous = false;

    public void FinishCombat() => Observe(_lastObserved, TrailEvent.CombatEnded);

    // Resync can change the destination without the player reaching another waypoint.
    public void Retarget(Vector2 target)
    {
        if (IsFinite(target))
            Leg = Leg with { Target = target };
        else
            Invalidate();
    }

    // The last destination is the actual arrival position inside the base waypoint radius.
    public IReadOnlyList<Vector2> SnapshotForReturn(ExpRouteLeg currentLeg)
    {
        if (currentLeg != Leg || !IsContinuous || AttackCount == 0)
            return Array.Empty<Vector2>();

        var copy = new List<Vector2>(_points);
        if (!TryAppend(copy, _lastObserved) || copy.Count < 2)
            return Array.Empty<Vector2>();

        copy.Reverse();
        return copy.AsReadOnly();
    }

    private static bool TryAppend(List<Vector2> points, Vector2 next)
    {
        if (points[^1] == next)
            return true;

        if (points.Count == Capacity)
        {
            // Only merge straight, forward segments. Keep the anchor, turns and U-turns.
            // Prefer the shortest merge so long runs remain evenly sampled.
            int remove = -1;
            float shortest = float.PositiveInfinity;
            for (int i = 1; i < points.Count; i++)
            {
                Vector2 end = i + 1 == points.Count ? next : points[i + 1];
                var a = points[i] - points[i - 1];
                var b = end - points[i];
                if (Vector2.Dot(a, b) <= 0 || a.X * b.Y != a.Y * b.X)
                    continue;

                float length = Vector2.DistanceSquared(points[i - 1], end);
                if (length < shortest)
                {
                    shortest = length;
                    remove = i;
                }
            }
            if (remove < 0)
                return false;
            points.RemoveAt(remove);
        }
        points.Add(next);
        return true;
    }

    private static bool IsFinite(Vector2 point) => float.IsFinite(point.X) && float.IsFinite(point.Y);
}
