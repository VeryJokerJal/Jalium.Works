using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum SlideTextAnchor { Top, Center, Bottom }
public enum SlideTextFit { Default, None, ShrinkText, GrowShape }

/// <summary>Direction of editable text within a slide shape, independent of the shape's rotation.</summary>
public enum SlideTextDirection
{
    Horizontal,
    Rotate90,
    Rotate270,
    EastAsianVertical,
    MongolianVertical,
    Stacked,
    StackedRightToLeft
}

/// <summary>DrawingML text-box formatting for the shape's uniform text style. Insets and fixed line spacing use points.</summary>
public sealed record SlideTextBox(
    double LeftInset = 0, double TopInset = 0, double RightInset = 0, double BottomInset = 0,
    SlideTextAnchor Anchor = SlideTextAnchor.Top, bool Wrap = true, SlideTextFit Fit = SlideTextFit.Default,
    double FontScale = 1, double LineSpaceReduction = 0, double? LineSpacingPoints = null, double? LineSpacingRatio = null,
    string? LatinFont = null, string? EastAsianFont = null, int Columns = 1, double ColumnGap = 0)
{
    public const string DefaultLatinFont = "Aptos";
    public const string DefaultEastAsianFont = "Microsoft YaHei";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public SlideTextDirection Direction { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RightToLeftColumns { get; init; }

    internal static readonly SlideTextBox DrawingMlDefault = new(7.2, 3.6, 7.2, 3.6);
    private static readonly SlideTextBox TextDefaults = new();
    private static readonly SlideTextBox ShapeDefaults = new(6, 6, 6, 6);

    public static SlideTextBox DefaultFor(SlideObjectKind kind) => kind == SlideObjectKind.Text ? TextDefaults : ShapeDefaults;

    public LogicalBounds ContentBounds(LogicalBounds shape) => new(
        shape.X + LeftInset, shape.Y + TopInset,
        Math.Max(0, shape.Width - LeftInset - RightInset), Math.Max(0, shape.Height - TopInset - BottomInset));

    public double Offset(double contentHeight, double textHeight)
    {
        double free = Math.Max(0, contentHeight - textHeight);
        return Anchor switch { SlideTextAnchor.Center => free / 2, SlideTextAnchor.Bottom => free, _ => 0 };
    }

    public double LineAdvance(double naturalHeight) =>
        (LineSpacingPoints ?? naturalHeight * (LineSpacingRatio ?? 1)) * Math.Max(0, 1 - LineSpaceReduction);

    public (double Ascent, double Height) LineMetrics(double points, double fontAscent, double fontHeight) =>
        (LatinFont ?? DefaultLatinFont).Equals(DefaultLatinFont, StringComparison.OrdinalIgnoreCase)
            // Aptos is often loaded as an Office cloud font. Preserve its OpenType line metrics across font substitutes.
            ? (points * 1923 / 2048, points * 2500 / 2048)
            : (fontAscent, fontHeight);

    public static bool UsesEastAsianFont(int rune) =>
        rune is >= 0x2E80 and <= 0xD7FF or >= 0xF900 and <= 0xFAFF or >= 0xFE10 and <= 0xFE1F
            or >= 0xFE30 and <= 0xFE6F or >= 0xFF01 and <= 0xFFEF or >= 0x1B000 and <= 0x1B16F
            or >= 0x20000 and <= 0x323AF;

    internal void Validate()
    {
        if (!Inset(LeftInset) || !Inset(TopInset) || !Inset(RightInset) || !Inset(BottomInset) ||
            !Enum.IsDefined(Anchor) || !Enum.IsDefined(Fit) || !Enum.IsDefined(Direction) ||
            !double.IsFinite(FontScale) || FontScale is < 0.01 or > 1 ||
            !double.IsFinite(LineSpaceReduction) || LineSpaceReduction is < 0 or > 132 ||
            (Fit != SlideTextFit.ShrinkText && (FontScale != 1 || LineSpaceReduction != 0)) ||
            (LineSpacingPoints is { } points && (!double.IsFinite(points) || points is < 0 or > 1_584)) ||
            (LineSpacingRatio is { } ratio && (!double.IsFinite(ratio) || ratio is < 0 or > 132 || LineSpacingPoints is not null)) ||
            LatinFont is { Length: > 127 } || EastAsianFont is { Length: > 127 } ||
            Columns is < 1 or > 16 || !double.IsFinite(ColumnGap) || ColumnGap is < 0 or > 4_032)
            throw new InvalidDataException("幻灯片文本框的边距或文字排版设置无效。");

        static bool Inset(double value) => double.IsFinite(value) && value is >= (int.MinValue / 12_700d) and <= (int.MaxValue / 12_700d);
    }
}
