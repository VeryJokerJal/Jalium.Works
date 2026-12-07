namespace Jalium.Works.Engine;

/// <summary>An explicit marker color. A null paint follows the paragraph text color.</summary>
public sealed record SlideBulletColor(SlidePaint? Paint = null);

/// <summary>A marker size in points or relative to the first character. Unset values follow text size.</summary>
public sealed record SlideBulletSize(double? Points = null, double? Ratio = null);

/// <summary>An explicit marker font. A null family follows the paragraph text font.</summary>
public sealed record SlideBulletFont(string? Family = null);

/// <summary>Independent bullet styling declarations. Omitted fields inherit the corresponding parent field.</summary>
public sealed record SlideBulletAppearance(SlideBulletColor? Color = null, SlideBulletSize? Size = null, SlideBulletFont? Font = null)
{
    internal static readonly SlideBulletAppearance Empty = new();

    internal SlideBulletAppearance Over(SlideBulletAppearance? parent) => parent is null ? this :
        new(Color ?? parent.Color, Size ?? parent.Size, Font ?? parent.Font);

    internal static SlideBulletAppearance? Track(SlideBulletAppearance? current, SlideBulletAppearance? previous, SlideBulletAppearance? declared)
    {
        var next = new SlideBulletAppearance(
            current?.Color == previous?.Color ? declared?.Color : current?.Color,
            current?.Size == previous?.Size ? declared?.Size : current?.Size,
            current?.Font == previous?.Font ? declared?.Font : current?.Font);
        return next == Empty ? null : next;
    }

    internal SlideBulletAppearance Scale(double factor) => Size?.Points is { } points
        ? this with { Size = new(Points: Math.Clamp(points * factor, 1, 4_000)) } : this;

    internal void Validate()
    {
        if (Color?.Paint is { } paint && (paint.Value is null || !SlideDesignProjection.ValidPaint(paint)) ||
            Size is { Points: { } points } && (!double.IsFinite(points) || points is < 1 or > 4_000 || Size.Ratio is not null) ||
            Size?.Ratio is { } ratio && (!double.IsFinite(ratio) || ratio is < .25 or > 4) ||
            Font?.Family is { } name && (name.Length is < 1 or > 127 || name.Any(char.IsControl)))
            throw new InvalidDataException("项目符号颜色、字号或字体设置无效。");
    }
}
