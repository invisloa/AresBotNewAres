using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DriverScanTester.Services
{
    public readonly record struct PlayerMarkerCandidate(
        string Faction,
        Rectangle Bounds,
        int PixelCount,
        float FillRatio,
        float AspectRatio,
        PointF Center);

    internal readonly record struct PlayerMarkerCandidates(
        PlayerMarkerCandidate? First,
        PlayerMarkerCandidate? OtherFaction)
    {
        public PlayerMarkerCandidate? FirstNotIgnored(Func<PlayerMarkerCandidate, bool> shouldIgnore)
        {
            if (First is { } first && !shouldIgnore(first))
                return first;
            if (OtherFaction is { } other && !shouldIgnore(other))
                return other;
            return null;
        }
    }

    /// <summary>
    /// Detects Empire yellow and Alliance green player faction markers from their colored
    /// components. The silhouette checks tolerate rotation and perspective projection so
    /// ground markers remain detectable when the camera is tilted. Components overlapping
    /// the local-player exclusion or known HUD regions are ignored, and faction-specific
    /// shape checks reject compact UI glyphs. This exclusion applies only to marker
    /// detection; the loot pixel scan covers the whole scan region.
    /// </summary>
    internal sealed class PlayerMarkerPixelDetector
    {
        private const byte NoMarker = 0;
        private const byte EmpireMarker = 1;
        private const byte AllianceMarker = 2;

        // The installed markers use emissive pure RGB. Allow a little rasterization
        // variation while still rejecting most terrain and UI colors.
        private const int MarkerChannelMin = 205;
        private const int OtherChannelMax = 55;
        private const int MinimumComponentDimensionAbsolutePx = 10;
        private const float MinimumComponentDimensionAtReferenceHeightPx = 12f;
        private const int MinimumComponentPixelsAbsolute = 60;
        private const float MinimumComponentPixelsAtReferenceHeight = 80f;
        private const float MaximumComponentDimensionAtReferenceHeight = 72f;
        private const float EmpireMaximumAspectRatio = 1.7f;
        private const float AllianceMaximumAspectRatio = 2.2f;
        private const float EmpireMinimumFillRatio = 0.30f;
        private const float AllianceMinimumFillRatio = 0.28f;

        private byte[] _pixelKinds = Array.Empty<byte>();
        private int[] _queue = Array.Empty<int>();
        private byte[] _rowBytes = Array.Empty<byte>();

        /// <summary>
        /// Returns true if the client frame contains a shape-valid faction marker outside
        /// the local-character exclusion and known HUD regions.
        /// </summary>
        public bool ContainsOtherPlayerMarker(Bitmap bitmap, Rectangle lootCharacterExclusionArea)
            => TryFindOtherPlayerMarker(bitmap, lootCharacterExclusionArea, out _);

        public bool TryFindOtherPlayerMarker(
            Bitmap bitmap,
            Rectangle lootCharacterExclusionArea,
            out PlayerMarkerCandidate candidate)
            => TryFindOtherPlayerMarker(
                bitmap, lootCharacterExclusionArea,
                localCharacterAnchor: null, localCharacterExclusionRadius: 0f,
                allowClassEmblems: false,
                out candidate);

        /// <summary>
        /// Returns true when a shape-valid faction marker is present outside the configured
        /// loot exclusion rectangle, the known HUD regions and the LOCAL player's own marker
        /// radius.
        ///
        /// The extra anchor/radius parameters exist because the legacy loot exclusion rectangle
        /// is deliberately large (160x170 px): it hides the faction marker of another player
        /// standing next to the character, which is exactly how the bot attacked a player on
        /// 2026-10-29. Combat-time safety checks pass a compact radius around the character
        /// instead of the whole loot rectangle, so a nearby other player is still detected while
        /// the local player's own marker stays ignored.
        /// </summary>
        public bool TryFindOtherPlayerMarker(
            Bitmap bitmap,
            Rectangle lootCharacterExclusionArea,
            PointF? localCharacterAnchor,
            float localCharacterExclusionRadius,
            bool allowClassEmblems,
            out PlayerMarkerCandidate candidate)
            => TryScanMarkers(bitmap, lootCharacterExclusionArea, localCharacterAnchor,
                localCharacterExclusionRadius, allowClassEmblems, findBothFactions: false,
                out candidate, out _);

        internal PlayerMarkerCandidates FindCombatOtherPlayerMarkers(Bitmap frame) =>
            FindOtherPlayerMarkers(
                frame,
                Rectangle.Empty,
                GetCombatLocalCharacterAnchor(frame.Width, frame.Height),
                GetCombatLocalCharacterExclusionRadius(frame.Height),
                allowClassEmblems: true);

        public PlayerMarkerCandidates FindOtherPlayerMarkers(
            Bitmap bitmap,
            Rectangle lootCharacterExclusionArea,
            PointF? localCharacterAnchor = null,
            float localCharacterExclusionRadius = 0f,
            bool allowClassEmblems = false)
        {
            bool found = TryScanMarkers(bitmap, lootCharacterExclusionArea, localCharacterAnchor,
                localCharacterExclusionRadius, allowClassEmblems, findBothFactions: true,
                out var first, out var otherFaction);
            return found ? new PlayerMarkerCandidates(first, otherFaction) : default;
        }

        private bool TryScanMarkers(
            Bitmap bitmap,
            Rectangle lootCharacterExclusionArea,
            PointF? localCharacterAnchor,
            float localCharacterExclusionRadius,
            bool allowClassEmblems,
            bool findBothFactions,
            out PlayerMarkerCandidate candidate,
            out PlayerMarkerCandidate? otherFaction)
        {
            candidate = default;
            otherFaction = null;
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
                return false;

            int pixelCount = checked(bitmap.Width * bitmap.Height);
            EnsureCapacity(pixelCount, bitmap.Width * 4);
            Array.Clear(_pixelKinds, 0, pixelCount);

            Bitmap? converted = null;
            Bitmap scanBitmap = bitmap;
            BitmapData? data = null;
            try
            {
                if (Image.GetPixelFormatSize(bitmap.PixelFormat) != 32)
                {
                    converted = new Bitmap(bitmap.Width, bitmap.Height, PixelFormat.Format32bppArgb);
                    using (Graphics graphics = Graphics.FromImage(converted))
                        graphics.DrawImageUnscaled(bitmap, 0, 0);
                    scanBitmap = converted;
                }

                data = scanBitmap.LockBits(
                    new Rectangle(0, 0, scanBitmap.Width, scanBitmap.Height),
                    ImageLockMode.ReadOnly,
                    scanBitmap.PixelFormat);

                int width = scanBitmap.Width;
                int height = scanBitmap.Height;
                int stride = data.Stride;
                for (int y = 0; y < height; y++)
                {
                    IntPtr row = IntPtr.Add(data.Scan0, y * stride);
                    Marshal.Copy(row, _rowBytes, 0, width * 4);
                    int pixelIndex = y * width;
                    for (int x = 0, byteIndex = 0; x < width; x++, byteIndex += 4)
                    {
                        // Windows 32bpp ARGB memory is stored as BGRA.
                        byte b = _rowBytes[byteIndex];
                        byte g = _rowBytes[byteIndex + 1];
                        byte r = _rowBytes[byteIndex + 2];
                        _pixelKinds[pixelIndex + x] = ClassifyPlayerMarkerPixel(r, g, b);
                    }
                }

                return TryFindOtherMarkerComponents(
                    width, height, lootCharacterExclusionArea,
                    localCharacterAnchor, localCharacterExclusionRadius,
                    allowClassEmblems, findBothFactions,
                    out candidate, out otherFaction);
            }
            finally
            {
                if (data != null)
                {
                    try { scanBitmap.UnlockBits(data); }
                    catch { /* Detection cleanup must not affect the loot bot. */ }
                }
                converted?.Dispose();
            }
        }

        /// <summary>
        /// Local character screen anchor used by the combat-time marker scan: horizontal
        /// centre, slightly below the vertical centre (the same centre the legacy loot
        /// exclusion rectangle uses).
        /// </summary>
        internal static PointF GetCombatLocalCharacterAnchor(int clientWidth, int clientHeight)
            => new(
                clientWidth * BotConstants.CombatSafety.LocalCharacterAnchorRatioX,
                clientHeight * BotConstants.CombatSafety.LocalCharacterAnchorRatioY);

        /// <summary>
        /// Radius (px) around the local character that is treated as the local player's own
        /// faction marker, scaled from the 840 px reference client height.
        /// </summary>
        internal static float GetCombatLocalCharacterExclusionRadius(int clientHeight)
        {
            if (clientHeight <= 0)
                return 0f;
            float scale = clientHeight / (float)BotConstants.MobGrouping.ReferenceClientHeightPx;
            return BotConstants.CombatSafety.LocalCharacterMarkerExclusionRadiusPx * scale;
        }

        internal static byte ClassifyPlayerMarkerPixel(int r, int g, int b)
        {
            if (r >= MarkerChannelMin && g >= MarkerChannelMin && b <= OtherChannelMax)
                return EmpireMarker;
            if (g >= MarkerChannelMin && r <= OtherChannelMax && b <= OtherChannelMax)
                return AllianceMarker;
            return NoMarker;
        }

        internal static Rectangle GetLootCharacterExclusionArea(
            int clientWidth,
            int clientHeight,
            int referenceClientOriginX,
            int referenceClientOriginY)
        {
            if (clientWidth <= 0 || clientHeight <= 0)
                return Rectangle.Empty;

            Rectangle clientBounds = new(0, 0, clientWidth, clientHeight);
            Rectangle configuredArea = Rectangle.FromLTRB(
                BotConstants.Loot.ExcludeXMin - referenceClientOriginX,
                BotConstants.Loot.ExcludeYMin - referenceClientOriginY,
                BotConstants.Loot.ExcludeXMax - referenceClientOriginX + 1,
                BotConstants.Loot.ExcludeYMax - referenceClientOriginY + 1);
            return Rectangle.Intersect(clientBounds, configuredArea);
        }

        /// <summary>
        /// Known fixed HUD panels are not part of the world-marker search. These are
        /// scaled from the game's 840px reference client height and clipped to the
        /// actual client. The separate lower-left region covers the bright-green Q
        /// button that caused the 2026-10-08 false positive.
        /// </summary>
        internal static Rectangle[] GetHudExclusionAreas(int clientWidth, int clientHeight)
        {
            if (clientWidth <= 0 || clientHeight <= 0)
                return Array.Empty<Rectangle>();

            float scale = clientHeight / BotConstants.MobGrouping.ReferenceClientHeightPx;
            int Scale(float value) => Math.Max(1, (int)Math.Round(value * scale));
            Rectangle clientBounds = new(0, 0, clientWidth, clientHeight);
            int leftWidth = Scale(340);
            int leftHeight = Scale(175);
            int rightWidth = Scale(155);
            int rightHeight = Scale(280);
            int topCenterWidth = Scale(170);
            int topCenterHeight = Scale(48);
            int bottomHeight = Scale(112);
            int qButtonWidth = Scale(60);
            int qButtonTopOffset = Scale(210);
            int qButtonBottomOffset = Scale(115);

            Rectangle[] configuredAreas =
            {
                new(0, 0, leftWidth, leftHeight),
                new(clientWidth - rightWidth, 0, rightWidth, rightHeight),
                new((clientWidth - topCenterWidth) / 2, 0, topCenterWidth, topCenterHeight),
                new(0, clientHeight - bottomHeight, clientWidth, bottomHeight),
                new(0, clientHeight - qButtonTopOffset, qButtonWidth,
                    qButtonTopOffset - qButtonBottomOffset)
            };

            for (int i = 0; i < configuredAreas.Length; i++)
                configuredAreas[i] = Rectangle.Intersect(clientBounds, configuredAreas[i]);
            return configuredAreas;
        }

        private bool TryFindOtherMarkerComponents(
            int width,
            int height,
            Rectangle lootCharacterExclusionArea,
            PointF? localCharacterAnchor,
            float localCharacterExclusionRadius,
            bool allowClassEmblems,
            bool findBothFactions,
            out PlayerMarkerCandidate candidate,
            out PlayerMarkerCandidate? otherFaction)
        {
            candidate = default;
            otherFaction = null;
            float scale = height / BotConstants.MobGrouping.ReferenceClientHeightPx;
            float minDimension = Math.Max(
                MinimumComponentDimensionAbsolutePx,
                MinimumComponentDimensionAtReferenceHeightPx * scale);
            int minPixels = Math.Max(
                MinimumComponentPixelsAbsolute,
                (int)Math.Round(MinimumComponentPixelsAtReferenceHeight * scale * scale));
            float maxDimension = Math.Max(
                MinimumComponentDimensionAbsolutePx,
                MaximumComponentDimensionAtReferenceHeight * scale);
            Rectangle clientBounds = new(0, 0, width, height);
            Rectangle exclusionArea = Rectangle.Intersect(clientBounds, lootCharacterExclusionArea);
            Rectangle[] hudExclusionAreas = GetHudExclusionAreas(width, height);
            int pixelCount = width * height;
            byte firstMarkerKind = NoMarker;

            for (int start = 0; start < pixelCount; start++)
            {
                byte markerKind = _pixelKinds[start];
                if (markerKind == NoMarker || markerKind == firstMarkerKind)
                    continue;

                int head = 0;
                int tail = 0;
                _queue[tail++] = start;
                _pixelKinds[start] = NoMarker;

                int count = 0;
                long sumX = 0;
                long sumY = 0;
                int minX = width;
                int maxX = -1;
                int minY = height;
                int maxY = -1;

                while (head < tail)
                {
                    int index = _queue[head++];
                    int x = index % width;
                    int y = index / width;
                    count++;
                    sumX += x;
                    sumY += y;
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y);
                    maxY = Math.Max(maxY, y);

                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int nextY = y + dy;
                        if ((uint)nextY >= (uint)height)
                            continue;

                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0)
                                continue;
                            int nextX = x + dx;
                            if ((uint)nextX >= (uint)width)
                                continue;

                            int next = nextY * width + nextX;
                            if (_pixelKinds[next] != markerKind)
                                continue;

                            _pixelKinds[next] = NoMarker;
                            _queue[tail++] = next;
                        }
                    }
                }

                Rectangle componentBounds = Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
                if (componentBounds.IntersectsWith(exclusionArea) ||
                    IntersectsAny(componentBounds, hudExclusionAreas))
                    continue;

                float centerX = sumX / (float)count;
                float centerY = sumY / (float)count;

                // The compact combat-time radius ignores the local player's own marker while
                // keeping another player's marker visible right next to the character.
                if (localCharacterAnchor.HasValue && localCharacterExclusionRadius > 0f)
                {
                    PointF anchor = localCharacterAnchor.Value;
                    float dx = centerX - anchor.X;
                    float dy = centerY - anchor.Y;
                    if ((dx * dx) + (dy * dy) <= localCharacterExclusionRadius * localCharacterExclusionRadius)
                        continue;
                }

                int componentWidth = componentBounds.Width;
                int componentHeight = componentBounds.Height;
                int largestDimension = Math.Max(componentWidth, componentHeight);
                int smallestDimension = Math.Min(componentWidth, componentHeight);
                if (count < minPixels || smallestDimension < minDimension || largestDimension > maxDimension)
                    continue;

                float aspectRatio = largestDimension / (float)Math.Max(smallestDimension, 1);
                float fillRatio = count / (float)(componentWidth * componentHeight);
                float maxAspectRatio = markerKind == EmpireMarker
                    ? EmpireMaximumAspectRatio
                    : AllianceMaximumAspectRatio;
                float minimumFillRatio = markerKind == EmpireMarker
                    ? EmpireMinimumFillRatio
                    : AllianceMinimumFillRatio;
                if (aspectRatio > maxAspectRatio || fillRatio < minimumFillRatio)
                    continue;

                // Keep square-like Empire components spatially supported in both axes;
                // Alliance markers must have a triangular, widening silhouette. This
                // rejects compact colored UI glyphs that pass color/size tests alone.
                //
                // Combat-time safety (allowClassEmblems) additionally accepts the verified
                // player CLASS EMBLEM: a large, solid, faction-colored shield/flag silhouette
                // rendered above another player's character. The 2026-10-29 incident player
                // was rendered exactly like that, and the plain ground-marker shape checks
                // rejected it. The loot scan does not enable this, so its behavior is unchanged.
                bool passesStrictShape =
                    (markerKind == EmpireMarker && HasDenseProjection(_queue, tail, width, componentBounds)) ||
                    (markerKind == AllianceMarker && HasTriangleProfile(_queue, tail, width, componentBounds));
                if (!passesStrictShape &&
                    !(allowClassEmblems &&
                      IsClassEmblemProfile(
                          _queue, tail, width,
                          componentBounds, count, fillRatio, aspectRatio, height)))
                    continue;

                var match = new PlayerMarkerCandidate(
                    markerKind == EmpireMarker ? "Empire/yellow" : "Alliance/green",
                    componentBounds,
                    count,
                    fillRatio,
                    aspectRatio,
                    new PointF(centerX, centerY));
                if (firstMarkerKind != NoMarker)
                {
                    otherFaction = match;
                    return true;
                }

                candidate = match;
                if (!findBothFactions)
                    return true;

                firstMarkerKind = markerKind;
            }

            return firstMarkerKind != NoMarker;
        }

        /// <summary>
        /// Verified player class-emblem silhouette check used ONLY by the combat-time safety
        /// scan. Accepts a large, solid, faction-colored emblem (wide upper body with a solid
        /// tapering lower half) while still rejecting hollow glyphs and thin UI noise.
        /// </summary>
        private static bool IsClassEmblemProfile(
            int[] componentPixels,
            int componentPixelCount,
            int frameWidth,
            Rectangle bounds,
            int pixelCount,
            float fillRatio,
            float aspectRatio,
            int frameHeight)
        {
            float scale = frameHeight / BotConstants.MobGrouping.ReferenceClientHeightPx;
            float minimumHeight = BotConstants.CombatSafety.EmblemMinimumHeightPx * scale;
            float minimumWidth = BotConstants.CombatSafety.EmblemMinimumWidthPx * scale;
            float minimumPixels = BotConstants.CombatSafety.EmblemMinimumPixels * scale * scale;

            if (bounds.Height < minimumHeight || bounds.Width < minimumWidth)
                return false;
            if (pixelCount < minimumPixels)
                return false;
            if (fillRatio < BotConstants.CombatSafety.EmblemMinimumFillRatio)
                return false;
            if (aspectRatio > BotConstants.CombatSafety.EmblemMaximumAspectRatio)
                return false;

            int lowerHalfTop = bounds.Top + (bounds.Height / 2);
            int lowerHalfHeight = bounds.Bottom - lowerHalfTop;
            if (lowerHalfHeight <= 0)
                return false;

            int lowerHalfPixels = 0;
            for (int i = 0; i < componentPixelCount; i++)
            {
                int y = (componentPixels[i] / frameWidth) - lowerHalfTop;
                if (y >= 0)
                    lowerHalfPixels++;
            }

            float lowerHalfFill = lowerHalfPixels / (float)(bounds.Width * lowerHalfHeight);
            return lowerHalfFill >= BotConstants.CombatSafety.EmblemMinimumLowerHalfFillRatio;
        }

        private static bool IntersectsAny(Rectangle bounds, Rectangle[] exclusionAreas)
        {
            foreach (Rectangle area in exclusionAreas)
            {
                if (bounds.IntersectsWith(area))
                    return true;
            }
            return false;
        }

        private static bool HasDenseProjection(
            int[] componentPixels,
            int componentPixelCount,
            int frameWidth,
            Rectangle bounds)
        {
            int[] rowCounts = new int[bounds.Height];
            int[] columnCounts = new int[bounds.Width];
            for (int i = 0; i < componentPixelCount; i++)
            {
                int index = componentPixels[i];
                int x = index % frameWidth - bounds.Left;
                int y = index / frameWidth - bounds.Top;
                rowCounts[y]++;
                columnCounts[x]++;
            }

            int occupiedRows = 0;
            foreach (int count in rowCounts)
            {
                if (count > 0)
                    occupiedRows++;
            }
            int occupiedColumns = 0;
            foreach (int count in columnCounts)
            {
                if (count > 0)
                    occupiedColumns++;
            }

            return occupiedRows >= Math.Ceiling(bounds.Height * 0.75) &&
                   occupiedColumns >= Math.Ceiling(bounds.Width * 0.75);
        }

        private static bool HasTriangleProfile(
            int[] componentPixels,
            int componentPixelCount,
            int frameWidth,
            Rectangle bounds)
        {
            return HasTriangleProfileAlongAxis(
                       componentPixels, componentPixelCount, frameWidth, bounds, horizontalAxis: false) ||
                   HasTriangleProfileAlongAxis(
                       componentPixels, componentPixelCount, frameWidth, bounds, horizontalAxis: true) ||
                   HasTriangleProfileAlongPrincipalAxis(componentPixels, componentPixelCount, frameWidth, bounds);
        }

        /// <summary>
        /// Tests the taper along the component's principal axis. The old row/column-only
        /// test rejects a valid faction triangle as soon as an oblique camera projects it
        /// diagonally across the screen. PCA gives a rotation-independent axis; coarse
        /// slices avoid requiring a pixel-perfect edge after rasterization/occlusion.
        /// </summary>
        private static bool HasTriangleProfileAlongPrincipalAxis(
            int[] componentPixels,
            int componentPixelCount,
            int frameWidth,
            Rectangle bounds)
        {
            double meanX = 0;
            double meanY = 0;
            for (int i = 0; i < componentPixelCount; i++)
            {
                int index = componentPixels[i];
                meanX += index % frameWidth;
                meanY += index / frameWidth;
            }
            meanX /= componentPixelCount;
            meanY /= componentPixelCount;

            double varianceX = 0;
            double varianceY = 0;
            double covariance = 0;
            for (int i = 0; i < componentPixelCount; i++)
            {
                int index = componentPixels[i];
                double dx = index % frameWidth - meanX;
                double dy = index / frameWidth - meanY;
                varianceX += dx * dx;
                varianceY += dy * dy;
                covariance += dx * dy;
            }

            double angle = 0.5 * Math.Atan2(2 * covariance, varianceX - varianceY);
            double axisX = Math.Cos(angle);
            double axisY = Math.Sin(angle);
            double crossX = -axisY;
            double crossY = axisX;
            double minProjection = double.PositiveInfinity;
            double maxProjection = double.NegativeInfinity;
            for (int i = 0; i < componentPixelCount; i++)
            {
                int index = componentPixels[i];
                double dx = index % frameWidth - meanX;
                double dy = index / frameWidth - meanY;
                double projection = dx * axisX + dy * axisY;
                minProjection = Math.Min(minProjection, projection);
                maxProjection = Math.Max(maxProjection, projection);
            }

            double span = maxProjection - minProjection;
            if (span < 6)
                return false;

            const int binCount = 12;
            var minimumCross = new double[binCount];
            var maximumCross = new double[binCount];
            Array.Fill(minimumCross, double.PositiveInfinity);
            Array.Fill(maximumCross, double.NegativeInfinity);
            for (int i = 0; i < componentPixelCount; i++)
            {
                int index = componentPixels[i];
                double dx = index % frameWidth - meanX;
                double dy = index / frameWidth - meanY;
                double projection = dx * axisX + dy * axisY;
                int bin = Math.Clamp((int)((projection - minProjection) / span * binCount), 0, binCount - 1);
                double crossProjection = dx * crossX + dy * crossY;
                minimumCross[bin] = Math.Min(minimumCross[bin], crossProjection);
                maximumCross[bin] = Math.Max(maximumCross[bin], crossProjection);
            }

            var widths = new double[binCount];
            int occupiedBins = 0;
            double maximumWidth = 0;
            for (int i = 0; i < binCount; i++)
            {
                if (double.IsPositiveInfinity(minimumCross[i]))
                    continue;
                widths[i] = maximumCross[i] - minimumCross[i] + 1;
                maximumWidth = Math.Max(maximumWidth, widths[i]);
                occupiedBins++;
            }

            if (occupiedBins < 9 || maximumWidth <= 1)
                return false;

            int endBinCount = binCount / 4;
            double firstEndWidth = 0;
            double lastEndWidth = 0;
            int firstOccupied = 0;
            int lastOccupied = 0;
            for (int i = 0; i < endBinCount; i++)
            {
                if (widths[i] > 0)
                {
                    firstEndWidth += widths[i];
                    firstOccupied++;
                }
                int reverseIndex = binCount - 1 - i;
                if (widths[reverseIndex] > 0)
                {
                    lastEndWidth += widths[reverseIndex];
                    lastOccupied++;
                }
            }

            if (firstOccupied == 0 || lastOccupied == 0)
                return false;

            firstEndWidth /= firstOccupied;
            lastEndWidth /= lastOccupied;
            return (firstEndWidth <= maximumWidth * 0.70 && lastEndWidth >= maximumWidth * 0.70) ||
                   (lastEndWidth <= maximumWidth * 0.70 && firstEndWidth >= maximumWidth * 0.70);
        }

        private static bool HasTriangleProfileAlongAxis(
            int[] componentPixels,
            int componentPixelCount,
            int frameWidth,
            Rectangle bounds,
            bool horizontalAxis)
        {
            int profileLength = horizontalAxis ? bounds.Width : bounds.Height;
            int[] minimumCrossCoordinate = new int[profileLength];
            int[] maximumCrossCoordinate = new int[profileLength];
            Array.Fill(minimumCrossCoordinate, int.MaxValue);
            Array.Fill(maximumCrossCoordinate, -1);

            for (int i = 0; i < componentPixelCount; i++)
            {
                int index = componentPixels[i];
                int x = index % frameWidth;
                int y = index / frameWidth;
                int profileIndex = horizontalAxis ? x - bounds.Left : y - bounds.Top;
                int crossCoordinate = horizontalAxis ? y - bounds.Top : x - bounds.Left;
                minimumCrossCoordinate[profileIndex] = Math.Min(
                    minimumCrossCoordinate[profileIndex], crossCoordinate);
                maximumCrossCoordinate[profileIndex] = Math.Max(
                    maximumCrossCoordinate[profileIndex], crossCoordinate);
            }

            int[] profileWidths = new int[profileLength];
            int occupiedProfiles = 0;
            int maximumWidth = 0;
            for (int i = 0; i < profileLength; i++)
            {
                if (maximumCrossCoordinate[i] < 0)
                    continue;
                profileWidths[i] = maximumCrossCoordinate[i] - minimumCrossCoordinate[i] + 1;
                maximumWidth = Math.Max(maximumWidth, profileWidths[i]);
                occupiedProfiles++;
            }

            if (occupiedProfiles < Math.Ceiling(profileLength * 0.75) || maximumWidth <= 1)
                return false;

            return WidensTowardEnd(profileWidths, maximumWidth, reverse: false) ||
                   WidensTowardEnd(profileWidths, maximumWidth, reverse: true);
        }

        private static bool WidensTowardEnd(int[] profileWidths, int maximumWidth, bool reverse)
        {
            int first = reverse ? profileWidths[^1] : profileWidths[0];
            int last = reverse ? profileWidths[0] : profileWidths[^1];
            if (first > maximumWidth * 0.65f || last < maximumWidth * 0.70f)
                return false;

            int widening = 0;
            int narrowing = 0;
            for (int i = 1; i < profileWidths.Length; i++)
            {
                int previous = reverse ? profileWidths[profileWidths.Length - i] : profileWidths[i - 1];
                int current = reverse ? profileWidths[profileWidths.Length - i - 1] : profileWidths[i];
                int delta = current - previous;
                if (delta > 1)
                    widening += delta;
                else if (delta < -1)
                    narrowing -= delta;
            }

            return widening >= Math.Max(2, maximumWidth / 3) &&
                   narrowing <= Math.Max(2, (int)Math.Round(widening * 0.40));
        }

        private void EnsureCapacity(int pixelCount, int rowByteCount)
        {
            if (_pixelKinds.Length < pixelCount)
                _pixelKinds = new byte[pixelCount];
            if (_queue.Length < pixelCount)
                _queue = new int[pixelCount];
            if (_rowBytes.Length < rowByteCount)
                _rowBytes = new byte[rowByteCount];
        }
    }
}
