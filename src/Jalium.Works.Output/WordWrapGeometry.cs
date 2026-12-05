using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private readonly record struct WordWrapInterval(float Start, float End);

        private sealed class WordWrapGeometry(WordObjectBounds bounds, WordWrapGeometry.Edge[] edges, float[] boundaries)
        {
            internal WordObjectBounds Bounds => bounds;

            internal readonly record struct Edge(Vector2 Top, Vector2 Bottom)
            {
                internal float X(float y) => Top.X + (Bottom.X - Top.X) * ((y - Top.Y) / (Bottom.Y - Top.Y));
            }

            internal readonly record struct Crossing(float Start, float End)
            {
                internal float Midpoint => (Start + End) * .5f;
            }

            internal static WordWrapGeometry? Create(WordFloatingObject item)
            {
                if (item.Anchor.Contour is not { } contour) return null;
                const float size = TextPictureContour.CoordinateSize;
                Matrix3x2 transform;
                if (item.Picture is { } picture)
                {
                    float width = (float)picture.Frame.ImageWidth, height = (float)picture.Frame.ImageHeight;
                    float radians = (float)(picture.Model.Rotation % 360 * Math.PI / 180);
                    var center = new Vector2((item.Bounds.Left + item.Bounds.Right) / 2, (item.Bounds.Top + item.Bounds.Bottom) / 2);
                    transform = Matrix3x2.CreateScale(width / size, height / size) *
                        Matrix3x2.CreateTranslation(-width / 2, -height / 2) *
                        Matrix3x2.CreateRotation(radians) * Matrix3x2.CreateTranslation(center);
                }
                else if (item.Figure is { } figure)
                {
                    var root = figure.Figure.Root;
                    transform = Matrix3x2.CreateScale((float)root.Frame.Width / size, (float)root.Frame.Height / size) *
                        TextFigureGeometry.NodeTransform(root, Matrix3x2.CreateTranslation((float)figure.X, (float)figure.Y));
                }
                else return null;

                var edges = new List<Edge>();
                var levels = new HashSet<float>();
                float left = float.PositiveInfinity, right = float.NegativeInfinity;
                float top = float.PositiveInfinity, bottom = float.NegativeInfinity;
                foreach (var path in contour.Flatten(transform))
                {
                    var previous = Vector2.Transform(path.Points[^1], transform);
                    foreach (var local in path.Points)
                    {
                        var point = Vector2.Transform(local, transform);
                        left = Math.Min(left, point.X);
                        right = Math.Max(right, point.X);
                        top = Math.Min(top, point.Y);
                        bottom = Math.Max(bottom, point.Y);
                        levels.Add(point.Y);
                        if (point.Y != previous.Y)
                            edges.Add(point.Y > previous.Y ? new(previous, point) : new(point, previous));
                        previous = point;
                    }
                }
                return float.IsFinite(top) ? new(new(left, top, right, bottom), edges.ToArray(), levels.Order().ToArray()) : null;
            }

            internal void Project(float top, float bottom, List<WordWrapInterval> intervals, List<Crossing> crossings)
            {
                intervals.Clear();
                top = Math.Max(top, bounds.Top);
                bottom = Math.Min(bottom, bounds.Bottom);
                if (top >= bottom) return;

                int next = Array.BinarySearch(boundaries, top);
                next = next < 0 ? ~next : next + 1;
                // Between vertex heights, each edge is linear. Keep the union over the whole line band.
                while (top < bottom)
                {
                    float end = next < boundaries.Length ? Math.Min(bottom, boundaries[next++]) : bottom;
                    crossings.Clear();
                    foreach (var edge in edges)
                        if (edge.Top.Y <= top && edge.Bottom.Y >= end)
                            crossings.Add(new(edge.X(top), edge.X(end)));
                    crossings.Sort(static (a, b) => a.Midpoint.CompareTo(b.Midpoint));
                    for (int i = 0; i + 1 < crossings.Count; i += 2)
                    {
                        var left = crossings[i];
                        var right = crossings[i + 1];
                        if (left == right) continue;
                        intervals.Add(new(
                            Math.Min(Math.Min(left.Start, left.End), Math.Min(right.Start, right.End)),
                            Math.Max(Math.Max(left.Start, left.End), Math.Max(right.Start, right.End))));
                    }
                    top = end;
                }
            }
        }
    }
}
