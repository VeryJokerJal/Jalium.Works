using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

internal readonly record struct ClipboardHtmlStyle(TextFormat Text, ParagraphAlignment Alignment = ParagraphAlignment.Left,
    bool ExplicitAlignment = false, string? Fill = null, bool Preformatted = false, bool Hidden = false,
    double? Width = null, double? Height = null)
{
    internal static readonly ClipboardHtmlStyle Default = new(new());

    internal ClipboardHtmlStyle Apply(HtmlNode node, ref bool incomplete)
    {
        double points = Text.PointSize ?? 11;
        var style = this with
        {
            Width = Dimension(node.Attribute("width"), points, ref incomplete),
            Height = Dimension(node.Attribute("height"), points, ref incomplete)
        };
        style = node.Name switch
        {
            "strong" or "b" or "th" => style with { Text = style.Text with { Bold = true } },
            "em" or "i" => style with { Text = style.Text with { Italic = true } },
            "u" => style with { Text = style.Text with { Underline = true } },
            "pre" => style with { Preformatted = true },
            "code" or "samp" or "kbd" => style with { Text = style.Text with { Font = "Consolas" } },
            _ => style
        };
        if (node.Attribute("align") is { } alignment)
            style = style.SetAlignment(alignment.ToLowerInvariant(), ref incomplete);
        if (node.Attribute("bgcolor") is { } background)
            style = style with { Fill = Color(background, ref incomplete) };
        if (node.Attribute("color") is { } color)
            style = style with { Text = style.Text with { Color = Color(color, ref incomplete) } };
        if (node.Name == "font" && node.Attribute("face") is { } face)
            style = style with { Text = style.Text with { Font = Font(face, ref incomplete) } };
        if (node.Attribute("hidden") is not null)
            style = style with { Hidden = true };
        if (node.Attribute("style") is not { } declarations) return style;

        foreach (var entry in declarations.AsSpan().Split(';'))
        {
            var declaration = declarations.AsSpan(entry.Start.Value, entry.End.Value - entry.Start.Value);
            int colon = declaration.IndexOf(':');
            if (colon < 0) continue;
            string key = declaration[..colon].Trim().ToString().ToLowerInvariant();
            string value = declaration[(colon + 1)..].Trim().ToString();
            int priority = value.IndexOf("!important", StringComparison.OrdinalIgnoreCase);
            if (priority >= 0) value = value[..priority].TrimEnd();
            string lower = value.ToLowerInvariant();
            double baseSize = style.Text.PointSize ?? 11;
            switch (key)
            {
                case "font-weight":
                    if (lower is "normal" or "bold" or "bolder" or "lighter" ||
                        int.TryParse(lower, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                        style = style with { Text = style.Text with
                        {
                            Bold = lower is "bold" or "bolder" || int.TryParse(lower, NumberStyles.None, CultureInfo.InvariantCulture, out int weight) && weight >= 600
                        } };
                    else incomplete = true;
                    break;
                case "font-style":
                    style = style with { Text = style.Text with { Italic = lower is "italic" or "oblique" } };
                    incomplete |= lower is not ("italic" or "oblique" or "normal");
                    break;
                case "text-decoration":
                case "text-decoration-line":
                    var lines = lower.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    style = style with { Text = style.Text with { Underline = lines.Contains("underline") } };
                    incomplete |= lines.Any(line => line is not ("none" or "underline"));
                    break;
                case "font-family":
                    style = style with { Text = style.Text with { Font = Font(value, ref incomplete) } };
                    break;
                case "font-size":
                    if (Size(lower, baseSize) is >= 1 and <= 400 and var size)
                        style = style with { Text = style.Text with { PointSize = size } };
                    else incomplete = true;
                    break;
                case "color":
                    style = style with { Text = style.Text with { Color = Color(value, ref incomplete) } };
                    break;
                case "background":
                case "background-color":
                    style = style with { Fill = Color(value, ref incomplete) };
                    break;
                case "width":
                    style = style with { Width = Dimension(lower, baseSize, ref incomplete) ?? style.Width };
                    break;
                case "height":
                    style = style with { Height = Dimension(lower, baseSize, ref incomplete) ?? style.Height };
                    break;
                case "text-align":
                    style = style.SetAlignment(lower, ref incomplete);
                    break;
                case "white-space":
                    style = style with { Preformatted = lower is "pre" or "pre-wrap" or "break-spaces" };
                    incomplete |= lower is not ("normal" or "nowrap" or "pre" or "pre-wrap" or "break-spaces");
                    break;
                case "visibility":
                case "display":
                    if (lower is "hidden" or "none" or "collapse") style = style with { Hidden = true };
                    break;
                default:
                    incomplete = true;
                    break;
            }
        }
        return style;
    }

    private ClipboardHtmlStyle SetAlignment(string value, ref bool incomplete)
    {
        if (value is "left" or "start" or "center" or "right" or "end" or "justify")
            return this with { ExplicitAlignment = true, Alignment = value switch
            {
                "center" => ParagraphAlignment.Center,
                "right" or "end" => ParagraphAlignment.Right,
                "justify" => ParagraphAlignment.Justify,
                _ => ParagraphAlignment.Left
            } };
        incomplete = true;
        return this;
    }

    private static string? Font(string value, ref bool incomplete)
    {
        string font = value.Split(',', 2)[0].Trim().Trim('"', '\'');
        if (font is { Length: > 0 and <= 127 } && !font.Any(char.IsControl)) return font;
        incomplete = true;
        return null;
    }

    private static double? Size(string? source, double baseSize)
    {
        if (source is null) return null;
        var value = source.Trim().ToLowerInvariant().AsSpan();
        double unit = .75;
        if (value.EndsWith("pt")) { value = value[..^2]; unit = 1; }
        else if (value.EndsWith("px")) value = value[..^2];
        else if (value.EndsWith("em")) { value = value[..^2]; unit = baseSize; }
        else if (value.EndsWith("%")) { value = value[..^1]; unit = baseSize / 100; }
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount) &&
            double.IsFinite(amount * unit) && amount * unit > 0 ? Math.Min(14_400, amount * unit) : null;
    }

    private static double? Dimension(string? value, double points, ref bool incomplete)
    {
        if (value is null or "auto") return null;
        var size = value.AsSpan().TrimEnd().EndsWith('%') ? null : Size(value, points);
        incomplete |= size is null;
        return size;
    }

    private static string? Color(string value, ref bool incomplete)
    {
        value = value.Trim();
        if (value is { Length: 4 } && value[0] == '#' && value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0)
            return string.Concat("#", new string(value[1], 2), new string(value[2], 2), new string(value[3], 2)).ToUpperInvariant();
        if (WorksClipboard.ValidColor(value)) return value.ToUpperInvariant();
        string lower = value.ToLowerInvariant();
        if (lower is "transparent" or "inherit" or "initial") return null;
        if (lower.StartsWith("rgb(", StringComparison.Ordinal) && lower.EndsWith(')'))
        {
            var parts = lower[4..^1].Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 3 && byte.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out byte red) &&
                byte.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out byte green) &&
                byte.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out byte blue))
                return $"#{red:X2}{green:X2}{blue:X2}";
        }
        var named = lower switch
        {
            "black" => "#000000", "white" => "#FFFFFF", "red" => "#FF0000", "green" => "#008000", "blue" => "#0000FF",
            "gray" or "grey" => "#808080", "silver" => "#C0C0C0", "navy" => "#000080", "teal" => "#008080", "yellow" => "#FFFF00",
            "orange" => "#FFA500", "purple" => "#800080", "olive" => "#808000", "maroon" => "#800000", "cyan" or "aqua" => "#00FFFF",
            "magenta" or "fuchsia" => "#FF00FF", "lime" => "#00FF00", _ => null
        };
        incomplete |= named is null;
        return named;
    }
}
