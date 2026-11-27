using System;
using System.Collections.Generic;

namespace Jalium.Works.Verification
{
    public static class VisualRegionDiff
    {
        public sealed record Bounds(int Left, int Top, int Right, int Bottom);
        public sealed record Measurement(Bounds ReferenceBounds, Bounds ActualBounds, Bounds[] ReferenceLines,
            Bounds[] ActualLines, int EdgeDelta, int DifferingInkPixels, int PixelsBeyondEdgeNoise,
            double ReferenceCoverage, double ActualCoverage, string Outcome);

        public static Measurement Compare(byte[] reference, byte[] actual, int canvasWidth, int canvasHeight,
            int[] region, int rgb, int channelDelta, int maxEdgeDelta, int edgeNoiseRadius, int expectedLines, double maxCoverageDelta)
        {
            if (region.Length != 4 || region[0] < 0 || region[1] < 0 || region[2] <= 0 || region[3] <= 0 ||
                region[0] > canvasWidth - region[2] || region[1] > canvasHeight - region[3] || edgeNoiseRadius is < 0 or > 4)
                throw new ArgumentException("Invalid comparison region or edge noise radius.");
            int x = region[0], y = region[1], width = region[2], height = region[3];
            var baseline = InkMask(reference);
            var candidate = InkMask(actual);
            var referenceBounds = Extent(baseline, 0, height);
            var actualBounds = Extent(candidate, 0, height);
            var referenceLines = expectedLines == 0 ? Array.Empty<Bounds>() : Lines(baseline);
            var actualLines = expectedLines == 0 ? Array.Empty<Bounds>() : Lines(candidate);
            if (referenceBounds == null || expectedLines != referenceLines.Length)
                throw new InvalidOperationException("Frozen pixels do not match the declared reference region.");
            double referenceCoverage = Coverage(baseline, referenceBounds);
            if (actualBounds == null)
                return new Measurement(referenceBounds, null, referenceLines, actualLines, -1, 0, 0, referenceCoverage, 0, "missing-ink");
            double actualCoverage = Coverage(candidate, actualBounds);

            int edgeDelta = EdgeDelta(referenceBounds, actualBounds);
            int differing = 0, outside = 0;
            if (referenceLines.Length == actualLines.Length)
                for (int index = 0; index < referenceLines.Length; index++)
                    edgeDelta = Math.Max(edgeDelta, EdgeDelta(referenceLines[index], actualLines[index]));
            if (expectedLines != 0)
            {
                for (int row = 0; row < height; row++)
                for (int column = 0; column < width; column++)
                {
                    int index = row * width + column;
                    if (baseline[index] == candidate[index]) continue;
                    differing++;
                    if (!Nearby(baseline[index] ? candidate : baseline, column, row)) outside++;
                }
            }
            string outcome = expectedLines != actualLines.Length ? "line-count"
                : edgeDelta > maxEdgeDelta ? "layout-drift"
                : expectedLines == 0 ? Math.Abs(referenceCoverage - actualCoverage) > maxCoverageDelta ? "fill-coverage" : "matched-bounds"
                : outside != 0 ? "ink-drift" : differing != 0 ? "edge-noise" : "matched-ink";
            return new Measurement(referenceBounds, actualBounds, referenceLines, actualLines, edgeDelta, differing, outside,
                referenceCoverage, actualCoverage, outcome);

            bool[] InkMask(byte[] image)
            {
                var ink = new bool[width * height];
                int blue = rgb & 255, green = rgb >> 8 & 255, red = rgb >> 16 & 255;
                for (int row = 0; row < height; row++)
                for (int column = 0; column < width; column++)
                {
                    int offset = ((y + row) * canvasWidth + x + column) * 4;
                    ink[row * width + column] = image[offset + 3] > 127 && Math.Abs(image[offset] - blue) <= channelDelta
                        && Math.Abs(image[offset + 1] - green) <= channelDelta && Math.Abs(image[offset + 2] - red) <= channelDelta;
                }
                return ink;
            }

            Bounds Extent(bool[] ink, int firstRow, int endRow)
            {
                int left = width, top = height, right = -1, bottom = -1;
                for (int row = firstRow; row < endRow; row++)
                for (int column = 0; column < width; column++)
                {
                    if (!ink[row * width + column]) continue;
                    left = Math.Min(left, column);
                    right = Math.Max(right, column);
                    top = Math.Min(top, row);
                    bottom = row;
                }
                return right < 0 ? null : new Bounds(x + left, y + top, x + right, y + bottom);
            }

            Bounds[] Lines(bool[] ink)
            {
                var lines = new List<Bounds>();
                int first = -1, last = -1;
                for (int row = 0; row < height; row++)
                {
                    int count = 0;
                    for (int column = 0; column < width; column++)
                        if (ink[row * width + column]) count++;
                    if (count < 3) continue;
                    if (first != -1 && row - last > 3)
                    {
                        lines.Add(Extent(ink, first, last + 1));
                        first = -1;
                    }
                    if (first == -1) first = row;
                    last = row;
                }
                if (first != -1) lines.Add(Extent(ink, first, last + 1));
                return lines.ToArray();
            }

            bool Nearby(bool[] ink, int column, int row)
            {
                for (int dy = Math.Max(0, row - edgeNoiseRadius); dy <= Math.Min(height - 1, row + edgeNoiseRadius); dy++)
                for (int dx = Math.Max(0, column - edgeNoiseRadius); dx <= Math.Min(width - 1, column + edgeNoiseRadius); dx++)
                    if (ink[dy * width + dx]) return true;
                return false;
            }
        }

        private static int EdgeDelta(Bounds a, Bounds b) => Math.Max(Math.Max(Math.Abs(a.Left - b.Left), Math.Abs(a.Right - b.Right)),
            Math.Max(Math.Abs(a.Top - b.Top), Math.Abs(a.Bottom - b.Bottom)));

        private static double Coverage(bool[] mask, Bounds bounds)
        {
            int count = 0;
            foreach (bool covered in mask)
                if (covered) count++;
            return (double)count / ((bounds.Right - bounds.Left + 1) * (bounds.Bottom - bounds.Top + 1));
        }
    }
}
