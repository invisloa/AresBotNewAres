using System.Numerics;

namespace DriverScanTester.Services;

internal enum ExpReturnStep { Walk, Unstuck, Arrived, Blocked, TimedOut }

/// <summary>Progress along a frozen, newest-first trail. Times are relative to departure.</summary>
internal sealed class ExpTrailReturn
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(5);
    private const int LocalUnstuckLimit = 2;
    private const float Reach = 1f;
    private const float MaxSkipDistance = 3f;
    private readonly IReadOnlyList<Vector2> _points;
    private float _bestDistance = float.PositiveInfinity;
    private TimeSpan _lastProgress;
    private int _unstuckAttempts;
    private bool _previousSkipped;

    public ExpTrailReturn(IReadOnlyList<Vector2> snapshot)
    {
        if (snapshot.Count < 2)
            throw new ArgumentException("A return needs a trail and its origin.", nameof(snapshot));
        _points = snapshot;
    }

    public int Index { get; private set; }
    public Vector2 Target => _points[Index];
    internal int UnstuckAttempt => _unstuckAttempts;

    // Aim farther along a straight run of rounded coordinates. Update still requires
    // arrival at each sample in order, including corners and the actual origin.
    internal Vector2 SteeringTarget(Vector2 position)
    {
        const float lookAhead = 6f;
        Vector2 aim = Target;
        for (int end = Index + 1; end < _points.Count; end++)
        {
            Vector2 delta = _points[end] - position;
            float length = delta.Length();
            if (length <= Reach || length > lookAhead)
                break;
            Vector2 direction = delta / length;
            float previous = 0;
            for (int i = Index; i < end; i++)
            {
                Vector2 offset = _points[i] - position;
                float along = Vector2.Dot(offset, direction);
                if (along <= previous || along >= length ||
                    (offset - along * direction).LengthSquared() > 0.75f * 0.75f)
                    return aim;
                previous = along;
            }
            aim = _points[end];
        }
        return aim;
    }

    public ExpReturnStep Update(Vector2 position, TimeSpan elapsed)
    {
        if (elapsed >= Limit)
            return ExpReturnStep.TimedOut;

        while (true)
        {
            float distance = Vector2.Distance(position, Target);
            if (distance <= Reach)
            {
                if (Index == _points.Count - 1)
                    return ExpReturnStep.Arrived;
                Advance(skipped: false);
                continue;
            }

            if (distance <= _bestDistance - 0.25f)
            {
                _bestDistance = distance;
                _lastProgress = elapsed;
            }
            if (elapsed - _lastProgress < StallLimit)
                return ExpReturnStep.Walk;
            if (_unstuckAttempts < LocalUnstuckLimit)
            {
                _unstuckAttempts++;
                return ExpReturnStep.Unstuck;
            }
            if (!CanSkip(position))
                return ExpReturnStep.Blocked;
            Advance(skipped: true);
        }
    }

    // Give the same point a fresh progress window while keeping its maneuver count.
    public void ResumeAfterUnstuck() => _bestDistance = float.PositiveInfinity;

    private void Advance(bool skipped)
    {
        Index++;
        _bestDistance = float.PositiveInfinity;
        _unstuckAttempts = 0;
        _previousSkipped = skipped;
    }

    private bool CanSkip(Vector2 position)
    {
        if (_previousSkipped || Index == 0 || Index == _points.Count - 1)
            return false;
        var next = _points[Index + 1];
        var incoming = Target - _points[Index - 1];
        var outgoing = next - Target;
        // Only bypass an intermediate sample on a straight segment, never a bend
        // or reversal. The character must also be on that line after the maneuver.
        return Vector2.Distance(position, next) <= MaxSkipDistance &&
               Vector2.Dot(incoming, outgoing) > 0 &&
               incoming.X * outgoing.Y == incoming.Y * outgoing.X &&
               Vector2.Distance(position, Target) + outgoing.Length() <=
                   Vector2.Distance(position, next) + 0.01f;
    }
}
