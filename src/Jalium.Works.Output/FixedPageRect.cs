namespace Jalium.Works.Output;

internal readonly record struct FixedPageRect(float Left, float Top, float Right, float Bottom)
{
    internal float Width => Right - Left;
    internal float Height => Bottom - Top;
    internal float MidX => (Left + Right) / 2;
    internal float MidY => (Top + Bottom) / 2;

    internal static FixedPageRect Create(float left, float top, float width, float height) =>
        new(left, top, left + width, top + height);
    internal static FixedPageRect Create(float width, float height) => new(0, 0, width, height);
}
