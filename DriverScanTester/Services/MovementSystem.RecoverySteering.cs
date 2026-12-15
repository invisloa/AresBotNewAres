using System.Numerics;

namespace DriverScanTester.Services;

public partial class MovementSystem
{
    private sealed class RecoverySteering
    {
        public bool Started;
        public float Bearing;
        public bool DriftLogged;
    }

    // Keep a heading if it will still pass inside the reach radius. Integer player
    // coordinates otherwise alternate between e.g. 45 and 90 degrees on a shallow line.
    internal static bool RecoveryHeadingReaches(float bearing, Vector2 offset)
    {
        var forward = new Vector2(GeometryUtils.BearingToDeltaX(bearing), GeometryUtils.BearingToDeltaY(bearing));
        float along = Vector2.Dot(forward, offset);
        return along > 0 && (offset - along * forward).LengthSquared() <= 0.8f * 0.8f;
    }

    private bool TrySteerRecovery(RecoverySteering steering, float bearing, Vector2 position,
        Vector2 target, Vector2 aim)
    {
        if (!_isWaypointSpecialRecoveryActive || Volatile.Read(ref _stopRequested) != 0)
            return false;

        if (steering.Started)
        {
            bool drift = false;
            if (_memoryService.TryGetCameraAngleBits(out int actual))
            {
                float yaw = BitConverter.Int32BitsToSingle(actual);
                float expected = GeometryUtils.ConvertBearingToRadians(steering.Bearing);
                drift = float.IsFinite(yaw) &&
                    MathF.Abs(MathF.IEEERemainder(yaw - expected, MathF.Tau)) > GeometryUtils.DegToRad(5f);
                if (drift && !steering.DriftLogged)
                {
                    steering.DriftLogged = true;
                    _log($"[WaypointRecovery] Camera yaw changed between recovery updates at {position}: expected={expected:F3}, actual={yaw:F3} rad. Correcting.");
                }
            }

            if (RecoveryHeadingReaches(steering.Bearing, target - position) &&
                RecoveryHeadingReaches(steering.Bearing, aim - position))
            {
                if (!drift)
                    return true;
                bearing = steering.Bearing;
            }
        }

        int angle = BitConverter.SingleToInt32Bits(GeometryUtils.ConvertBearingToRadians(bearing));
        if (!TryApplyRecoveryAngle(angle) ||
            (!steering.Started && !TryStartMovingCore(requireExclusive: true)))
            return false;
        steering.Started = true;
        steering.Bearing = bearing;
        return true;
    }
}
