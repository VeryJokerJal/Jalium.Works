using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentPresentation
{
    private sealed partial class Writer
    {
        private IEnumerable<XElement> Paragraphs(SlideObject item, StyleWriter styles)
        {
            if (item.RichText is null && item.Text.Length == 0) yield break;
            var box = item.TextBox ?? SlideTextBox.DefaultFor(item.Kind);
            var paragraphs = item.RichText?.Paragraphs ?? [SlideRichParagraph.FromPlainText(item.Text.ReplaceLineEndings("\n"))];
            var fallback = new SlideRunStyle(item.PointSize, item.Color, item.Bold, LatinFont: box.LatinFont, EastAsianFont: box.EastAsianFont);
            foreach (var paragraph in Paragraphs(paragraphs, box, fallback, item.Alignment, styles))
                yield return paragraph;
        }

        private IEnumerable<XElement> Paragraphs(ImmutableArray<SlideRichParagraph> paragraphs, SlideTextBox box,
            SlideRunStyle fallback, ParagraphAlignment alignment, StyleWriter styles)
        {
            var list = new SlideListCounter();
            foreach (var paragraph in paragraphs)
            {
                var style = new XElement(Style + "paragraph-properties",
                    new XAttribute(Fo + "text-align", AlignmentValue(paragraph.Alignment ?? alignment)),
                    Space("margin-left", paragraph.LeftIndent), Space("margin-right", paragraph.RightIndent),
                    Space("text-indent", paragraph.FirstLineIndent), Space("margin-top", paragraph.SpaceBefore),
                    Space("margin-bottom", paragraph.SpaceAfter),
                    (paragraph.LineSpacingPoints ?? box.LineSpacingPoints) is { } points
                        ? new XAttribute(Fo + "line-height", Point(points))
                        : (paragraph.LineSpacingRatio ?? box.LineSpacingRatio) is { } ratio
                            ? new XAttribute(Fo + "line-height", Decimal(ratio * 100) + "%") : null);
                var element = new XElement(Text + "p",
                    new XAttribute(Text + "style-name", styles.Register("paragraph", style, FontProperties(fallback))),
                    paragraph.Runs.Select(run => WriteRun(run, fallback, styles)));
                var (number, _) = list.Next(paragraph);
                if (paragraph.Bullet == SlideBulletKind.None) { yield return element; continue; }
                XElement? picture = null;
                if (paragraph.PictureBullet is { } bullet)
                {
                    double height = SlidePictureBullet.Height(paragraph, fallback.PointSize ?? 24) * box.FontScale;
                    picture = new(Text + "list-level-style-image", Reference(RegisterPicture(document.Assets[bullet.AssetId])),
                        new XElement(Style + "list-level-properties",
                            new XAttribute(Fo + "width", Point(height * bullet.AspectRatio)),
                            new XAttribute(Fo + "height", Point(height))));
                }
                yield return new XElement(Text + "list", new XAttribute(Text + "style-name", styles.List(paragraph, picture)),
                    new XElement(Text + "list-item", number == 0 ? null : new XAttribute(Text + "start-value", Math.Min(32_767, number)), element));
            }
        }

        private static object WriteRun(SlideTextRun run, SlideRunStyle fallback, StyleWriter styles)
        {
            var content = Inline(run.Equation is { } equation ? LinearMath.Format(equation) : run.Text);
            if (run.Style is not { } style) return content;
            var effective = style with
            {
                PointSize = style.PointSize ?? fallback.PointSize, Color = style.Color ?? fallback.Color, Bold = style.Bold ?? fallback.Bold,
                LatinFont = style.LatinFont ?? fallback.LatinFont, EastAsianFont = style.EastAsianFont ?? fallback.EastAsianFont
            };
            return new XElement(Text + "span", new XAttribute(Text + "style-name", styles.Register("text", FontProperties(effective))), content);
        }

        private XElement WriteTable(SlideTable table, LogicalBounds frame, StyleWriter styles)
        {
            var merges = new Dictionary<(int Row, int Column), SlideTableRange>();
            foreach (var range in table.Merges)
                for (int row = range.Top; row <= range.Bottom; row++)
                    for (int column = range.Left; column <= range.Right; column++)
                        merges.Add((row, column), range);
            double horizontal = frame.Width / table.Width, vertical = frame.Height / table.Height;
            return new(Table + "table",
                table.ColumnWidths.Select(width => new XElement(Table + "table-column",
                    new XAttribute(Table + "style-name", styles.Register("table-column",
                        new XElement(Style + "table-column-properties", new XAttribute(Style + "column-width", Point(width * horizontal))))))),
                table.Rows.Select((row, index) => new XElement(Table + "table-row",
                    new XAttribute(Table + "style-name", styles.Register("table-row",
                        new XElement(Style + "table-row-properties", new XAttribute(Style + "row-height", Point(row.Height * vertical))))),
                    row.Cells.Select((cell, column) => Cell(cell, index, column)))));

            XElement Cell(SlideTableCell cell, int row, int column)
            {
                bool merged = merges.TryGetValue((row, column), out var range);
                if (merged && (row != range.Top || column != range.Left))
                    return new XElement(Table + "covered-table-cell");
                var padding = cell.Margins ?? new SlideTableMargins();
                var properties = new XElement(Style + "table-cell-properties",
                    Inset("left", padding.Left), Inset("right", padding.Right), Inset("top", padding.Top), Inset("bottom", padding.Bottom),
                    Edge("left", cell.Borders?.Left), Edge("right", cell.Borders?.Right), Edge("top", cell.Borders?.Top), Edge("bottom", cell.Borders?.Bottom),
                    cell.Fill is { } fill ? new XAttribute(Fo + "background-color", fill) : null,
                    new XAttribute(Style + "vertical-align", cell.Anchor switch
                    {
                        SlideCellAnchor.Center => "middle", SlideCellAnchor.Bottom => "bottom", _ => "top"
                    }),
                    cell.Direction == SlideCellDirection.Horizontal ? null : new XAttribute(Style + "rotation-angle",
                        cell.Direction == SlideCellDirection.Vertical ? 270 : 90));
                string style = styles.Register("table-cell", properties,
                    new XElement(Style + "paragraph-properties", new XAttribute(Fo + "text-align", AlignmentValue(cell.Alignment))),
                    FontProperties(cell.DefaultRunStyle));
                return new XElement(Table + "table-cell", new XAttribute(Table + "style-name", style),
                    merged && range.Bottom > range.Top ? new XAttribute(Table + "number-rows-spanned", range.Bottom - range.Top + 1) : null,
                    merged && range.Right > range.Left ? new XAttribute(Table + "number-columns-spanned", range.Right - range.Left + 1) : null,
                    new XAttribute(Office + "value-type", "string"),
                    cell.RichText is { } rich
                        ? Paragraphs(rich.Paragraphs, SlideTextBox.DefaultFor(SlideObjectKind.Text), cell.DefaultRunStyle, cell.Alignment, styles)
                        : cell.Text.ReplaceLineEndings("\n").Split('\n').Select(line => new XElement(Text + "p", Inline(line))));
            }
        }
    }

    private static XElement FontProperties(SlideRunStyle font) => new(Style + "text-properties",
        font.PointSize is { } size ? new XAttribute(Fo + "font-size", Point(size)) : null,
        font.Color is { } color ? new XAttribute(Fo + "color", color) : null,
        font.Bold is { } bold ? new XAttribute(Fo + "font-weight", bold ? "bold" : "normal") : null,
        new XAttribute(Fo + "font-style", font.Italic ? "italic" : "normal"),
        new XAttribute(Style + "text-underline-style", font.Underline ? "solid" : "none"),
        font.LatinFont is { } latin ? new XAttribute(Fo + "font-family", latin) : null,
        font.EastAsianFont is { } asian ? new XAttribute(Style + "font-family-asian", asian) : null);

    private static XAttribute Edge(string name, SlideTableBorder? edge) => new(Fo + ("border-" + name),
        edge is null ? "none" : $"{Point(edge.Width)} solid {edge.Color}");

    private static XAttribute? Space(string name, double value) => value == 0 ? null : new(Fo + name, Point(value));

    private static IEnumerable<object> Inline(string raw)
    {
        var value = raw.ReplaceLineEndings("\n");
        int start = 0;
        for (int index = 0; index < value.Length; index++)
        {
            if (value[index] is not (' ' or '\t' or '\n')) continue;
            if (index > start) yield return new XText(value[start..index]);
            if (value[index] == ' ')
            {
                int end = index + 1;
                while (end < value.Length && value[end] == ' ') end++;
                yield return new XElement(Text + "s", end - index == 1 ? null : new XAttribute(Text + "c", end - index));
                index = end - 1;
            }
            else yield return new XElement(Text + (value[index] == '\t' ? "tab" : "line-break"));
            start = index + 1;
        }
        if (start < value.Length) yield return new XText(value[start..]);
    }
}
