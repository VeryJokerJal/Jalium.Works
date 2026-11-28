using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly string[] WorkbookThemeKeys = ["lt1", "dk1", "lt2", "dk2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink"];
    private static readonly string[] WorkbookDefaultTheme = ["FFFFFF", "000000", "E7E6E6", "44546A", "4472C4", "ED7D31", "A5A5A5", "FFC000", "5B9BD5", "70AD47", "0563C1", "954F72"];
    internal static string DefaultIndexedWorkbookColor(int index) => "#" + WorkbookColors.DefaultIndexed[index];

    private sealed class WorkbookColors
    {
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
        private readonly string[] _theme;
        private readonly string?[] _indexed;

        public WorkbookColors(XElement? theme, XElement? styles)
        {
            var scheme = ChildrenDeep(theme, "clrScheme").FirstOrDefault();
            _theme = WorkbookThemeKeys.Select((name, index) =>
            {
                var node = Child(scheme, name)?.Elements().FirstOrDefault();
                return Attr(node, "lastClr") ?? Attr(node, "val") ?? WorkbookDefaultTheme[index];
            }).ToArray();
            _indexed = Items(Child(Child(styles, "colors"), "indexedColors"), "rgbColor").Take(64)
                .Select(node => Attr(node, "rgb")).ToArray();
        }

        public static bool IsAutomatic(XElement? node) =>
            node is not null && (Flag(node, "auto") || Attr(node, "indexed") == "64");

        public string? Resolve(XElement? node)
        {
            if (node is null || IsAutomatic(node) || !HasOnlyAttributes(node, "auto", "rgb", "theme", "indexed", "tint")) return null;
            string? rgb = Attr(node, "rgb");
            int theme = Integer(Attr(node, "theme"), -1);
            int index = Integer(Attr(node, "indexed"), -1);
            if (rgb is null && theme >= 0 && theme < _theme.Length) rgb = _theme[theme];
            if (rgb is null && index >= 0 && index < DefaultIndexed.Length)
                rgb = index < _indexed.Length ? _indexed[index] : DefaultIndexed[index];
            if (HexColor(rgb) is not { } color) return null;
            if (Attr(node, "tint") is not { } text) return color;
            double tint = Number(text, double.NaN);
            return tint is >= -1 and <= 1 ? tint == 0 ? color : Tint(color, tint) : null;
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
    }
}
