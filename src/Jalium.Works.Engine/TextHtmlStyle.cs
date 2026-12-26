using System.Globalization;

namespace Jalium.Works.Engine;

internal readonly record struct TextHtmlStyle(TextFormat Text, ParagraphAlignment Alignment = ParagraphAlignment.Left,
    bool ExplicitAlignment = false, string? Fill = null, bool Preformatted = false, bool Hidden = false,
    double? Width = null, double? Height = null, TextParagraphLayout? Layout = null,
    bool? BreakBefore = null, string? ListStyle = null)
{
    internal static readonly TextHtmlStyle Default = new(new());
    private bool EmphasisBelow { get; init; }
    internal TextPhoneticAlignment GuideAlignment { get; private init; }
    internal string? Language { get; private init; }

    internal TextHtmlStyle Apply(HtmlNode node, ref bool incomplete, TextHtmlCss? documentCss = null)
    {
        double points = Text.PointSize ?? 11;
        var style = this with
        {
            Width = Dimension(node.Attribute("width"), points, ref incomplete),
            Language = node.Attribute("lang") ?? Language,
            Height = Dimension(node.Attribute("height"), points, ref incomplete),
            Layout = Layout?.LineSpacing is not null || Layout?.RightToLeft is not null
                ? new(LineSpacing: Layout.LineSpacing) { RightToLeft = Layout.RightToLeft } : null,
            BreakBefore = null
        };
        style = node.Name switch
        {
            "strong" or "b" or "th" => style with { Text = style.Text with { Bold = true } },
            "em" or "i" => style with { Text = style.Text with { Italic = true } },
            "u" => style with { Text = style.Text with { Underline = true } },
            "sup" when documentCss is not null => style with { Text = style.Text with { Baseline = TextBaseline.Superscript } },
            "sub" when documentCss is not null => style with { Text = style.Text with { Baseline = TextBaseline.Subscript } },
            "mark" when documentCss is not null => style with { Text = style.Text with { Highlight = TextHighlightColor.Yellow } },
            "pre" => style with { Preformatted = true },
            "code" or "samp" or "kbd" => style with { Text = style.Text with { Font = "Consolas" } },
            _ => style
        };
        if (node.Attribute("align") is { } alignment)
            style = style.SetAlignment(alignment.ToLowerInvariant(), ref incomplete);
        if (node.Attribute("dir") is { } direction)
            style = style.SetDirection(direction.Trim().ToLowerInvariant(), ref incomplete);
        if (node.Attribute("bgcolor") is { } background)
            style = style with { Fill = Color(background, ref incomplete) };
        if (node.Attribute("color") is { } color)
            style = style with { Text = style.Text with { Color = Color(color, ref incomplete) } };
        if (node.Name == "font" && node.Attribute("face") is { } face)
            style = style with { Text = style.Text with { Font = Font(face, ref incomplete) } };
        if (node.Attribute("hidden") is not null)
            style = style with { Hidden = true };
        if ((documentCss is null ? node.Attribute("style") : documentCss.ForNode(node, ref incomplete)) is not { } declarations)
            return style;

        foreach (var entry in declarations.AsSpan().Split(';'))
        {
            var declaration = declarations.AsSpan(entry.Start.Value, entry.End.Value - entry.Start.Value);
            int colon = declaration.IndexOf(':');
            if (colon < 0) continue;
            string key = declaration[..colon].Trim().ToString().ToLowerInvariant();
            string value = declaration[(colon + 1)..].Trim().ToString();
            int priority = value.IndexOf("!important", StringComparison.OrdinalIgnoreCase);
            if (priority >= 0)
            {
                incomplete |= documentCss is not null;
                value = value[..priority].TrimEnd();
            }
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
                    string? fill = Color(value, ref incomplete);
                    style = style with { Fill = fill };
                    if (documentCss is not null && node.Name is "span" or "mark")
                    {
                        if (fill is null) style = style with { Text = style.Text with { Highlight = TextHighlightColor.None } };
                        else
                        {
                            var highlight = Enum.GetValues<TextHighlightColor>().FirstOrDefault(color => TextCharacterEffects.Color(color) == fill);
                            if (highlight == TextHighlightColor.None) incomplete = true;
                            else style = style with { Text = style.Text with { Highlight = highlight } };
                        }
                    }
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
                case "direction":
                    style = style.SetDirection(lower, ref incomplete);
                    break;
                case "white-space":
                    style = style with { Preformatted = lower is "pre" or "pre-wrap" or "break-spaces" };
                    incomplete |= lower is not ("normal" or "nowrap" or "pre" or "pre-wrap" or "break-spaces");
                    break;
                case "visibility":
                case "display":
                    if (lower is "hidden" or "none" or "collapse") style = style with { Hidden = true };
                    break;
                case "list-style-type" when documentCss is not null:
                    style = style with { ListStyle = lower };
                    break;
                case "margin" when documentCss is not null:
                    style = style.ReadMargins(lower, baseSize, ref incomplete);
                    break;
                case "margin-left" or "margin-right" or "margin-top" or "margin-bottom" or "text-indent" when documentCss is not null:
                    style = style.ReadParagraphLength(key, lower, baseSize, ref incomplete);
                    break;
                case "line-height" when documentCss is not null:
                    if (lower == "normal") break;
                    var leading = Leading(lower, baseSize);
                    if (leading is not null && TextParagraphLayout.ValidLeading(leading))
                        style = style with { Layout = (style.Layout ?? new()) with { LineSpacing = leading } };
                    else incomplete = true;
                    break;
                case "page-break-before" or "break-before" when documentCss is not null:
                    style = style with { BreakBefore = lower is "page" or "always" };
                    incomplete |= lower is not ("page" or "always" or "auto");
                    break;
                case "ruby-align":
                    TextPhoneticAlignment? guideAlignment = lower switch
                    {
                        "center" => TextPhoneticAlignment.Center,
                        "start" => TextPhoneticAlignment.Left,
                        "space-between" => TextPhoneticAlignment.DistributeLetter,
                        "space-around" => TextPhoneticAlignment.DistributeSpace,
                        _ => null
                    };
                    if (guideAlignment is null) incomplete = true;
                    else style = style with { GuideAlignment = guideAlignment.Value };
                    break;
                case "ruby-position":
                    incomplete |= lower != "over";
                    break;
                case "text-emphasis-style" when documentCss is not null:
                    TextEmphasisMark? mark = lower switch
                    {
                        "none" => TextEmphasisMark.None,
                        "dot" or "filled dot" or "dot filled" => TextEmphasisMark.Dot,
                        "sesame" or "filled sesame" or "sesame filled" => TextEmphasisMark.Comma,
                        "open circle" or "circle open" => TextEmphasisMark.Circle,
                        _ => null
                    };
                    if (mark is null) incomplete = true;
                    else style = style with { Text = style.Text with { Emphasis = mark } };
                    break;
                case "text-emphasis-position" when documentCss is not null:
                    if (lower is "under" or "under right" or "over" or "over right")
                        style = style with { EmphasisBelow = lower.StartsWith("under", StringComparison.Ordinal) };
                    else incomplete = true;
                    break;
                case "letter-spacing" when documentCss is not null:
                    if (lower == "normal" || Size(lower, baseSize, signed: true) is { })
                        style = style with { Text = style.Text with { CharacterSpacing = lower == "normal" ? null : Size(lower, baseSize, signed: true) } };
                    else incomplete = true;
                    break;
                case "vertical-align" when documentCss is not null && node.Name is "span" or "sup" or "sub":
                    if (lower is "super" or "sub" or "baseline")
                        style = style with { Text = style.Text with { Baseline = lower == "super" ? TextBaseline.Superscript :
                            lower == "sub" ? TextBaseline.Subscript : TextBaseline.Normal } };
                    else incomplete = true;
                    break;
                case "border-collapse" when documentCss is not null && node.Name == "table":
                    incomplete |= lower is not ("collapse" or "separate");
                    break;
                default:
                    incomplete = true;
                    break;
            }
        }
        if (style.Text.Emphasis is TextEmphasisMark.Dot or TextEmphasisMark.UnderDot)
            style = style with { Text = style.Text with { Emphasis = style.EmphasisBelow ? TextEmphasisMark.UnderDot : TextEmphasisMark.Dot } };
        else if (style.EmphasisBelow && style.Text.Emphasis is TextEmphasisMark.Circle or TextEmphasisMark.Comma) incomplete = true;
        // CSS margins are physical. Resolve them once after the winning direction,
        // including declarations that follow a margin shorthand.
        if (style.Layout is { RightToLeft: true } layout)
            style = style with { Layout = layout with { LeftIndent = layout.RightIndent, RightIndent = layout.LeftIndent } };
        return style;
    }

    private TextHtmlStyle SetDirection(string value, ref bool incomplete)
    {
        if (value is not ("rtl" or "ltr" or "auto"))
        {
            incomplete = true;
            return this;
        }
        var layout = (Layout ?? TextParagraphLayout.Empty) with { RightToLeft = value == "auto" ? null : value == "rtl" };
        return this with { Layout = layout == TextParagraphLayout.Empty ? null : layout };
    }

    private TextHtmlStyle ReadMargins(string value, double points, ref bool incomplete)
    {
        var parts = value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 4) { incomplete = true; return this; }
        var style = ReadParagraphLength("margin-top", parts[0], points, ref incomplete);
        style = style.ReadParagraphLength("margin-right", parts.Length >= 2 ? parts[1] : parts[0], points, ref incomplete);
        style = style.ReadParagraphLength("margin-bottom", parts.Length >= 3 ? parts[2] : parts[0], points, ref incomplete);
        return style.ReadParagraphLength("margin-left", parts.Length == 4 ? parts[3] : parts.Length >= 2 ? parts[1] : parts[0], points, ref incomplete);
    }

    private TextHtmlStyle ReadParagraphLength(string key, string value, double points, ref bool incomplete)
    {
        if (value.EndsWith('%') || Size(value, points, signed: true) is not { } size ||
            !(key is "margin-top" or "margin-bottom" ? TextParagraphLayout.ValidSpace(size) : TextParagraphLayout.ValidIndent(size)))
        { incomplete = true; return this; }
        var layout = Layout ?? new();
        return this with { Layout = key switch
        {
            "margin-top" => layout with { SpaceBefore = size },
            "margin-bottom" => layout with { SpaceAfter = size },
            "margin-left" => layout with { LeftIndent = size },
            "margin-right" => layout with { RightIndent = size },
            _ => layout with { FirstLineIndent = size }
        } };
    }

    private static TextLineSpacing? Leading(string value, double points)
    {
        bool percentage = value.EndsWith('%');
        if (double.TryParse(percentage ? value.AsSpan(0, value.Length - 1) : value, NumberStyles.Float,
            CultureInfo.InvariantCulture, out double scale))
            return new(TextLineSpacingRule.Multiple, percentage ? scale / 100 : scale);
        return Size(value, points) is { } size ? new(TextLineSpacingRule.Exact, size) : null;
    }

    private TextHtmlStyle SetAlignment(string value, ref bool incomplete)
    {
        if (value is "left" or "start" or "center" or "right" or "end" or "justify")
            return this with { ExplicitAlignment = true, Alignment = value switch
            {
                "center" => ParagraphAlignment.Center,
                "right" => ParagraphAlignment.Right,
                "start" => ParagraphAlignment.Start,
                "end" => ParagraphAlignment.End,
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

    private static double? Size(string? source, double baseSize, bool signed = false)
    {
        if (source is null) return null;
        var value = source.Trim().ToLowerInvariant().AsSpan();
        double unit = .75;
        if (value.EndsWith("pt")) { value = value[..^2]; unit = 1; }
        else if (value.EndsWith("px")) value = value[..^2];
        else if (value.EndsWith("in")) { value = value[..^2]; unit = 72; }
        else if (value.EndsWith("cm")) { value = value[..^2]; unit = 72 / 2.54; }
        else if (value.EndsWith("mm")) { value = value[..^2]; unit = 72 / 25.4; }
        else if (value.EndsWith("rem")) { value = value[..^3]; unit = 11; }
        else if (value.EndsWith("em")) { value = value[..^2]; unit = baseSize; }
        else if (value.EndsWith("%")) { value = value[..^1]; unit = baseSize / 100; }
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount) &&
            double.IsFinite(amount * unit) && (signed || amount > 0) ? Math.Clamp(amount * unit, -14_400, 14_400) : null;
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
        if (value is { Length: 7 } && value[0] == '#' && value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0) return value.ToUpperInvariant();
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
