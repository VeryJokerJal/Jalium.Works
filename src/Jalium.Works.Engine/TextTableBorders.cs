using System.Globalization;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum TextTableBorderStyle
{
    Nil = -1, None = 0, Single = 1, Thick = 2, Double = 3, Dotted = 4, Dashed = 5,
    DotDash = 8, DotDotDash, Triple,
    ThinThickSmallGap, ThickThinSmallGap, ThinThickThinSmallGap,
    ThinThickMediumGap, ThickThinMediumGap, ThinThickThinMediumGap,
    ThinThickLargeGap, ThickThinLargeGap, ThinThickThinLargeGap,
    Wave, DoubleWave, DashSmallGap, DashDotStroked, ThreeDEmboss, ThreeDEngrave, Outset, Inset
}

[Flags]
public enum TextTableBorderEdges
{
    None = 0, Top = 1, Left = 2, Bottom = 4, Right = 8,
    InsideHorizontal = 16, InsideVertical = 32, DiagonalDown = 64, DiagonalUp = 128,
    Outline = Top | Left | Bottom | Right, Inside = InsideHorizontal | InsideVertical,
    Grid = Outline | Inside, All = Grid | DiagonalDown | DiagonalUp
}

/// <summary>A Word border. Size is measured in eighths of a point. A null color uses automatic ink.</summary>
public sealed record TextTableBorder(TextTableBorderStyle Style = TextTableBorderStyle.Single, int Size = 4, string? Color = null)
{
    public static TextTableBorder Nil { get; } = new(TextTableBorderStyle.Nil, 0);
    public static TextTableBorder None { get; } = new(TextTableBorderStyle.None, 0);

    [JsonIgnore]
    public float Width => Size / 8f;
    internal uint Rgb => Color is { } color
        ? uint.Parse(color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture) : 0;
    internal bool Visible => Style > TextTableBorderStyle.None;
    internal bool IsValid => Enum.IsDefined(Style) && (Visible ? Size is >= 2 and <= 96 : Size is >= 0 and <= 96) &&
        Color != TextTableStyleResolver.AutoFill && TextTableStyleResolver.ValidFill(Color);
}

/// <summary>Border overrides for a table, a style region, or a cell. A null edge inherits.</summary>
public sealed record TextTableBorders(
    TextTableBorder? Top = null, TextTableBorder? Left = null, TextTableBorder? Bottom = null, TextTableBorder? Right = null,
    TextTableBorder? InsideHorizontal = null, TextTableBorder? InsideVertical = null,
    TextTableBorder? DiagonalDown = null, TextTableBorder? DiagonalUp = null)
{
    private static readonly TextTableBorder GridLine = new(Color: "#C7D6CB");
    internal static TextTableBorders DefaultGrid { get; } = new(GridLine, GridLine, GridLine, GridLine, GridLine, GridLine);
    internal static readonly TextTableBorderEdges[] EdgeOrder =
    [
        TextTableBorderEdges.Top, TextTableBorderEdges.Left, TextTableBorderEdges.Bottom, TextTableBorderEdges.Right,
        TextTableBorderEdges.InsideHorizontal, TextTableBorderEdges.InsideVertical,
        TextTableBorderEdges.DiagonalDown, TextTableBorderEdges.DiagonalUp
    ];

    internal bool IsEmpty => Top is null && Left is null && Bottom is null && Right is null && InsideHorizontal is null &&
        InsideVertical is null && DiagonalDown is null && DiagonalUp is null;
    internal bool IsValid(bool cell) => EdgeOrder.All(edge => this[edge]?.IsValid != false) &&
        (cell || DiagonalDown is null && DiagonalUp is null);

    internal TextTableBorder? this[TextTableBorderEdges edge] => edge switch
    {
        TextTableBorderEdges.Top => Top,
        TextTableBorderEdges.Left => Left,
        TextTableBorderEdges.Bottom => Bottom,
        TextTableBorderEdges.Right => Right,
        TextTableBorderEdges.InsideHorizontal => InsideHorizontal,
        TextTableBorderEdges.InsideVertical => InsideVertical,
        TextTableBorderEdges.DiagonalDown => DiagonalDown,
        TextTableBorderEdges.DiagonalUp => DiagonalUp,
        _ => null
    };

    internal TextTableBorders With(TextTableBorderEdges edges, TextTableBorder? border)
    {
        return new(Update(TextTableBorderEdges.Top, Top), Update(TextTableBorderEdges.Left, Left),
            Update(TextTableBorderEdges.Bottom, Bottom), Update(TextTableBorderEdges.Right, Right),
            Update(TextTableBorderEdges.InsideHorizontal, InsideHorizontal), Update(TextTableBorderEdges.InsideVertical, InsideVertical),
            Update(TextTableBorderEdges.DiagonalDown, DiagonalDown), Update(TextTableBorderEdges.DiagonalUp, DiagonalUp));

        TextTableBorder? Update(TextTableBorderEdges edge, TextTableBorder? prior) => (edges & edge) != 0 ? border : prior;
    }

    internal static TextTableBorders? Cascade(TextTableBorders? inherited, TextTableBorders? direct)
    {
        if (inherited is null) return direct;
        if (direct is null) return inherited;
        return new(direct.Top ?? inherited.Top, direct.Left ?? inherited.Left, direct.Bottom ?? inherited.Bottom,
            direct.Right ?? inherited.Right, direct.InsideHorizontal ?? inherited.InsideHorizontal,
            direct.InsideVertical ?? inherited.InsideVertical, direct.DiagonalDown ?? inherited.DiagonalDown,
            direct.DiagonalUp ?? inherited.DiagonalUp);
    }
}

/// <summary>A visible edge segment. Horizontal offsets are column boundaries. Vertical offsets are row boundaries.</summary>
public readonly record struct TextTableBorderSegment(TextTableBorderEdges Edge, int Start, int End, TextTableBorder Border);
