using System.Globalization;
using System.Net;

namespace Jalium.Works.Engine;

internal sealed partial class TextHtmlProjection
{
    private int _listDepth;
    private WordListSeries? _wordList;

    private Guid NewId(string kind) => document?.Id(kind) ?? Guid.NewGuid();

    private TextHtmlStyle ApplyStyle(TextHtmlStyle inherited, HtmlNode node)
    {
        var style = inherited.Apply(node, ref _styleLoss, document?.Css);
        if (document is not null && node.Name == "body" && style.Fill is { } background) document.Background = background;
        return style;
    }

    private void ReadDocumentList(HtmlDocumentInput input, HtmlNode node, TextHtmlStyle style, ParagraphWriter target, string? href)
    {
        int level = Math.Min(_listDepth, TextNumbering.LevelLimit - 1);
        _styleLoss |= _listDepth != level;
        int start = ReadStart(node.Attribute("start"), 1);
        bool reversed = node.Attribute("reversed") is not null;
        var (format, pattern) = ListFormat(node, style, level);
        if (reversed && node.Attribute("start") is null) start = node.Children.Count(child => child.Name == "li");
        TextListAssignment? assignment = null;
        _listDepth++;
        try
        {
            foreach (var child in node.Children)
            {
                if (child.Name != "li") { Visit(child, style, target, href); continue; }
                var item = ApplyStyle(style, child);
                if (item.Hidden) { _hidden = true; continue; }
                target.Flush();
                if (child.Attribute("value") is { } value)
                {
                    start = ReadStart(value, start);
                    assignment = null;
                }
                target.NextNumbering = assignment ??= input.NewList(level, format, pattern, start);
                if (input.Anchor(child.Attribute("id")) is { } anchor) target.Bookmark(anchor, item);
                foreach (var part in child.Children)
                {
                    if (target.NextNumbering is not null && part.Name is "ul" or "ol" or "table")
                    {
                        target.Flush();
                        if (target.NextNumbering is not null)
                        {
                            target.Begin(item, ParagraphRole.Body, preserveEmpty: true);
                            target.Flush();
                        }
                    }
                    Visit(part, item, target, href);
                }
                target.Flush();
                if (target.NextNumbering is not null)
                {
                    target.Begin(item, ParagraphRole.Body, preserveEmpty: true);
                    target.Flush();
                }
                if (reversed) assignment = null;
                start = Math.Clamp(start + (reversed ? -1 : 1), 0, TextNumbering.StartLimit);
            }
        }
        finally { _listDepth--; }
    }

    private int ReadStart(string? raw, int fallback)
    {
        if (raw is null) return fallback;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && TextNumbering.ValidStart(value))
            return value;
        _styleLoss = true;
        return fallback;
    }

    private (TextListFormat Format, string Pattern) ListFormat(HtmlNode node, TextHtmlStyle style, int level)
    {
        string? type = style.ListStyle ?? node.Attribute("type");
        if (node.Name == "ul")
        {
            _styleLoss |= type is not (null or "disc" or "circle" or "square" or "none");
            return type switch
            {
                "none" => (TextListFormat.None, ""),
                "circle" => (TextListFormat.Bullet, "○"),
                "square" => (TextListFormat.Bullet, "▪"),
                _ => (TextListFormat.Bullet, "•")
            };
        }
        var format = type switch
        {
            "1" or "decimal" or null => TextListFormat.Decimal,
            "decimal-leading-zero" => TextListFormat.DecimalZero,
            "A" or "upper-alpha" or "upper-latin" => TextListFormat.UpperLetter,
            "a" or "lower-alpha" or "lower-latin" => TextListFormat.LowerLetter,
            "I" or "upper-roman" => TextListFormat.UpperRoman,
            "i" or "lower-roman" => TextListFormat.LowerRoman,
            "none" => TextListFormat.None,
            _ => (TextListFormat)(-1)
        };
        if (!Enum.IsDefined(format)) { _styleLoss = true; format = TextListFormat.Decimal; }
        return (format, format == TextListFormat.None ? "" : $"%{level + 1}.");
    }

    private int? HeadingLevel(HtmlNode node)
    {
        if (node.Name.Length == 2 && node.Name[0] == 'h' && node.Name[1] is >= '1' and <= '6')
            return node.Name[1] - '0';
        if (document?.FromWord == true && node.Name == "p" && node.Attribute("class") is { } classes)
            foreach (var value in classes.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (value.Length == 8 && value.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) && value[^1] is >= '1' and <= '9')
                    return value[^1] - '0';
            }
        return null;
    }

    private bool TryReadWordList(HtmlNode node, TextHtmlStyle style, ParagraphWriter target, string? href, string? anchor)
    {
        // Word's filtered HTML sometimes writes a list marker followed by a dedicated nonbreaking-space span.
        if (node.Name != "p" || style.Layout is not { LeftIndent: { } indent, FirstLineIndent: { } firstLine } ||
            indent <= 0 || firstLine >= 0)
            return false;
        int index = node.Children.FindIndex(part => part.Text is null || !string.IsNullOrWhiteSpace(part.Text));
        if (index < 0 || index >= node.Children.Count - 1 || node.Children[index] is not { Name: "span" } lead ||
            lead.Children is not [{ Text: { } raw }, { Name: "span" } spacer] ||
            spacer.Children.Count == 0 || spacer.Children.Any(part => part.Text is null || !string.IsNullOrWhiteSpace(WebUtility.HtmlDecode(part.Text))) ||
            !spacer.Children.Any(part => part.Text is { } spaces && WebUtility.HtmlDecode(spaces).Contains('\u00A0')))
            return false;

        string label = WebUtility.HtmlDecode(raw).Trim();
        TextListFormat format;
        string pattern;
        int number;
        if (label is "•" or "○" or "▪") (format, pattern, number) = (TextListFormat.Bullet, label, 1);
        else if (label.EndsWith('.') && int.TryParse(label.AsSpan(0, label.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
            TextNumbering.ValidStart(number))
            (format, pattern) = (TextListFormat.Decimal, "%1.");
        else return false;
        bool continuous = _wordList is { } series && series.Format == format && series.Pattern == pattern && series.Indent == indent &&
            series.FirstLine == firstLine && (format == TextListFormat.Bullet || series.Next == number);
        var numbering = continuous ? _wordList!.Assignment : document!.NewList(0, format, pattern, number);
        _wordList = new(numbering, format, pattern, indent, firstLine, number + 1);
        target.Flush();
        target.NextNumbering = numbering;
        target.Begin(style, ParagraphRole.Body, preserveEmpty: true);
        if (anchor is not null) target.Bookmark(anchor, style);
        for (int part = index + 1; part < node.Children.Count; part++)
            Visit(node.Children[part], style, target, href);
        target.Flush();
        return true;
    }

    private sealed record WordListSeries(TextListAssignment Assignment, TextListFormat Format, string Pattern,
        double Indent, double FirstLine, int Next);
}
