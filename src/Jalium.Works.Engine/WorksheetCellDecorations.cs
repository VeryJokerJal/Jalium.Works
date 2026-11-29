using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorksheetColorSource { Rgb, Theme, Indexed, Automatic }

/// <summary>A workbook color reference, with the native lightening or darkening value.</summary>
public sealed record WorksheetCellColor(WorksheetColorSource Source, string? Rgb = null, int Index = 0, double Tint = 0)
{
    internal bool IsValid => Tint is >= -1 and <= 1 && Source switch
    {
        WorksheetColorSource.Rgb => Index == 0 && Normalize(Rgb) is not null,
        WorksheetColorSource.Theme => Rgb is null && Index is >= 0 and < 12,
        WorksheetColorSource.Indexed => Rgb is null && Index is >= 0 and <= 65,
        WorksheetColorSource.Automatic => Rgb is null && Index == 0,
        _ => false
    };

    internal static string? Normalize(string? value)
    {
        var hex = value?.TrimStart('#');
        return hex is { Length: 6 or 8 } && hex.All(Uri.IsHexDigit) ? "#" + hex[^6..].ToUpperInvariant() : null;
    }
}

/// <summary>The workbook's theme and indexed colors. Empty tables use the default colors.</summary>
public sealed record WorkbookCellPalette(ImmutableArray<string> ThemeColors, ImmutableArray<string> IndexedColors)
{
    internal static readonly ImmutableArray<string> DefaultTheme =
        ["#FFFFFF", "#000000", "#E7E6E6", "#44546A", "#4472C4", "#ED7D31", "#A5A5A5", "#FFC000", "#5B9BD5", "#70AD47", "#0563C1", "#954F72"];

    internal static readonly string[] DefaultIndexed =
    [
        "000000", "FFFFFF", "FF0000", "00FF00", "0000FF", "FFFF00", "FF00FF", "00FFFF",
        "000000", "FFFFFF", "FF0000", "00FF00", "0000FF", "FFFF00", "FF00FF", "00FFFF",
        "800000", "008000", "000080", "808000", "800080", "008080", "C0C0C0", "808080",
        "9999FF", "993366", "FFFFCC", "CCFFFF", "660066", "FF8080", "0066CC", "CCCCFF",
        "000080", "FF00FF", "FFFF00", "00FFFF", "800080", "800000", "008080", "0000FF",
        "00CCFF", "CCFFFF", "CCFFCC", "FFFF99", "99CCFF", "FF99CC", "CC99FF", "FFCC99",
        "3366FF", "33CCCC", "99CC00", "FFCC00", "FF9900", "FF6600", "666699", "969696",
        "003366", "339966", "003300", "333300", "993300", "993366", "333399", "333333"
    ];

    public static WorkbookCellPalette Default { get; } = new(DefaultTheme, []);

    internal bool IsValid => (ThemeColors.IsDefaultOrEmpty || ThemeColors.Length == 12 && ThemeColors.All(IsColor)) &&
        (IndexedColors.IsDefaultOrEmpty || IndexedColors.Length <= DefaultIndexed.Length && IndexedColors.All(IsColor));

    public string Resolve(WorksheetCellColor? color, string automatic = "#000000")
    {
        if (color is not { IsValid: true }) return automatic;
        string rgb = color.Source switch
        {
            WorksheetColorSource.Rgb => WorksheetCellColor.Normalize(color.Rgb)!,
            WorksheetColorSource.Theme => WorksheetCellColor.Normalize((ThemeColors.IsDefaultOrEmpty ? DefaultTheme : ThemeColors)[color.Index])!,
            WorksheetColorSource.Indexed when color.Index < DefaultIndexed.Length =>
                !IndexedColors.IsDefaultOrEmpty && color.Index < IndexedColors.Length
                    ? WorksheetCellColor.Normalize(IndexedColors[color.Index])! : "#" + DefaultIndexed[color.Index],
            WorksheetColorSource.Indexed when color.Index == 65 => "#FFFFFF",
            _ => automatic
        };
        return color.Tint == 0 ? rgb : Tint(rgb, color.Tint);
    }

    private static string Tint(string color, double tint)
    {
        const int hlsMax = 240;
        const int rgbMax = 255;
        ReadOnlySpan<char> hex = color.AsSpan(1);
        int red = byte.Parse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        int green = byte.Parse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        int blue = byte.Parse(hex[4..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        int high = Math.Max(red, Math.Max(green, blue)), low = Math.Min(red, Math.Min(green, blue));
        int delta = high - low, sum = high + low;
        int lightness = RoundedDivision(sum * hlsMax, 2 * rgbMax);
        int saturation = delta == 0 ? 0 : RoundedDivision(delta * hlsMax, Math.Min(sum, 2 * rgbMax - sum));
        int hue = 0;
        if (delta != 0)
        {
            int r = Difference(red), g = Difference(green), b = Difference(blue);
            hue = high == red ? b - g : high == green ? hlsMax / 3 + r - b : 2 * hlsMax / 3 + g - r;
        }
        double tinted = tint < 0 ? lightness * (1 + tint) : lightness + (hlsMax - lightness) * tint;
        lightness = (int)Math.Round(tinted, MidpointRounding.AwayFromZero);
        int upper = lightness <= hlsMax / 2 ? RoundedDivision(lightness * (hlsMax + saturation), hlsMax)
            : lightness + saturation - RoundedDivision(lightness * saturation, hlsMax);
        int lower = 2 * lightness - upper;
        return $"#{Channel(hue + hlsMax / 3):X2}{Channel(hue):X2}{Channel(hue - hlsMax / 3):X2}";

        int Difference(int value) => RoundedDivision((high - value) * (hlsMax / 6), delta);
        int Channel(int angle)
        {
            angle = (angle + hlsMax) % hlsMax;
            int value = angle switch
            {
                < hlsMax / 6 => lower + RoundedDivision((upper - lower) * angle, hlsMax / 6),
                < hlsMax / 2 => upper,
                < 2 * hlsMax / 3 => lower + RoundedDivision((upper - lower) * (2 * hlsMax / 3 - angle), hlsMax / 6),
                _ => lower
            };
            return RoundedDivision(value * rgbMax, hlsMax);
        }
        static int RoundedDivision(int numerator, int denominator) => (numerator + denominator / 2) / denominator;
    }

    private static bool IsColor(string value) => WorksheetCellColor.Normalize(value) is not null;
}

public enum WorksheetFillPattern
{
    None, Solid, MediumGray, DarkGray, LightGray, DarkHorizontal, DarkVertical, DarkDown, DarkUp, DarkGrid, DarkTrellis,
    LightHorizontal, LightVertical, LightDown, LightUp, LightGrid, LightTrellis, Gray125, Gray0625
}

public sealed record WorksheetPatternFill(WorksheetFillPattern Pattern, WorksheetCellColor? Foreground = null, WorksheetCellColor? Background = null)
{
    internal bool IsValid => Enum.IsDefined(Pattern) && Pattern != WorksheetFillPattern.None &&
        Foreground?.IsValid != false && Background?.IsValid != false;

    internal string BaseColor(WorkbookCellPalette palette) => Pattern == WorksheetFillPattern.Solid
        ? palette.Resolve(Foreground) : palette.Resolve(Background, "#FFFFFF");
}

public enum WorksheetBorderLine
{
    Thin, Medium, Dashed, Dotted, Thick, Double, Hair, MediumDashed, DashDot, MediumDashDot, DashDotDot, MediumDashDotDot, SlantDashDot
}

public sealed record WorksheetCellBorder(WorksheetBorderLine Line, WorksheetCellColor? Color = null)
{
    internal bool IsValid => Enum.IsDefined(Line) && Color?.IsValid != false;
}

public sealed record WorksheetCellBorders(WorksheetCellBorder? Left = null, WorksheetCellBorder? Top = null,
    WorksheetCellBorder? Right = null, WorksheetCellBorder? Bottom = null, WorksheetCellBorder? Diagonal = null,
    bool DiagonalUp = false, bool DiagonalDown = false)
{
    [JsonIgnore]
    public bool IsEmpty => Left is null && Top is null && Right is null && Bottom is null && Diagonal is null;

    internal bool IsValid => Left?.IsValid != false && Top?.IsValid != false && Right?.IsValid != false &&
        Bottom?.IsValid != false && Diagonal?.IsValid != false && (Diagonal is not null) == (DiagonalUp || DiagonalDown);
}

public sealed record SetWorkbookCellPalette(WorkbookCellPalette? Palette) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        if (Palette is { IsValid: false }) throw new ArgumentException("工作簿配色无效。", nameof(Palette));
        return workbook.CellPalette == Palette ? workbook : workbook with { CellPalette = Palette };
    }
}
