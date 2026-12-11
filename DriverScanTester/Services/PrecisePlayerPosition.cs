using System;

namespace DriverScanTester.Services
{
    internal static class PrecisePlayerPosition
    {
        internal const ulong XOffset = 0x134;
        internal const ulong YOffset = 0x13C;
        private const int YIndex = (int)(YOffset - XOffset);
        internal const int ReadLength = YIndex + sizeof(float);

        internal static (float X, float Y)? Decode(byte[] position, float tileX, float tileY)
        {
            if (position.Length != ReadLength || tileX == -1 || tileY == -1)
                return null;

            float x = BitConverter.ToSingle(position, 0);
            float y = BitConverter.ToSingle(position, YIndex);
            // The tile and Float32 fields can update between reads. Reject stale or
            // unrelated values while allowing a tile boundary to be crossed.
            const float maxTileDifference = 2f;
            return float.IsFinite(x) && float.IsFinite(y) &&
                Math.Abs(x - tileX) <= maxTileDifference &&
                Math.Abs(y - tileY) <= maxTileDifference
                ? (x, y)
                : null;
        }
    }
}
