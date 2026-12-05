using System.Collections.Immutable;
using System.Xml.Linq;
using static Jalium.Works.Engine.OpenDocumentStyles;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentSpreadsheet
{
    private sealed partial class Reader
    {
        private Cell? ReadCellCharacterStyles(XElement element, Cell? source, string location, CancellationToken cancellationToken)
        {
            var paragraphs = element.Elements(Text + "p").ToArray();
            if (!paragraphs.Any(paragraph => paragraph.Attribute(Text + "style-name") is not null ||
                paragraph.Descendants().Any(node => node.Name != Text + "s" && node.Name != Text + "tab" && node.Name != Text + "line-break")))
                return source;
            if (source is not { ValueKind: CellValueKind.Text } || element.Attribute(Table + "formula") is not null)
            {
                Report();
                return source;
            }

            var runs = ImmutableArray.CreateBuilder<WorksheetCharacterRun>();
            var formats = new Dictionary<(string Family, string Name, WorksheetCharacterStyle? Parent), WorksheetCharacterStyle?>();
            int characters = 0;
            bool limited = false;
            for (int index = 0; index < paragraphs.Length; index++)
            {
                if (index != 0) Append("\n", null);
                var paragraph = paragraphs[index];
                Walk(paragraph, Inherit(paragraph, "paragraph", null), 0);
            }
            var result = WorksheetRichText.Join(runs);
            if (result.Runs.All(run => run.Style is null))
            {
                if (limited) Report();
                return source;
            }
            if (limited || result.Runs.Length > WorksheetRichText.MaximumRuns || result.PlainText != source.Input) Report();
            return result.Runs.Length <= WorksheetRichText.MaximumRuns && result.PlainText == source.Input
                ? source with { RichText = result } : source;

            void Report() => Loss("ODS-RICH-TEXT", location, "部分内嵌字段、链接或字符效果随源工作簿保留。");

            void Append(string text, WorksheetCharacterStyle? style)
            {
                if ((characters += text.Length) > WorksheetRichText.MaximumCharacters)
                    throw new InvalidDataException("ODS 的单元格文字超出容量。");
                if (text.Length == 0) return;
                runs.Add(new(text, style));
            }

            void Walk(XElement owner, WorksheetCharacterStyle? style, int depth)
            {
                if (depth > 32) throw new InvalidDataException("ODS 的单元格文字超出嵌套层级。");
                foreach (var node in owner.Nodes())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (node is XText text) Append(text.Value, style);
                    else if (node is XElement item)
                    {
                        if (item.Name == Text + "s") Append(new(' ', Repeat(item, Text + "c", WorksheetRichText.MaximumCharacters - characters)), style);
                        else if (item.Name == Text + "tab") Append("\t", style);
                        else if (item.Name == Text + "line-break") Append("\n", style);
                        else if (item.Name == Text + "span") Walk(item, Inherit(item, "text", style), depth + 1);
                        else { limited = true; Walk(item, style, depth + 1); }
                    }
                }
            }

            WorksheetCharacterStyle? Inherit(XElement node, string family, WorksheetCharacterStyle? parent)
            {
                if (Attr(node, Text + "style-name") is not { } name) return parent;
                var key = (family, name, parent);
                if (formats.TryGetValue(key, out var cached)) return cached;
                var properties = _styles.Get(family, name, defaults: false);
                var basis = parent ?? WorksheetCharacterStyle.Default;
                string? font = _styles.Font(properties[Fo + "font-family"], properties[Style + "font-name"]);
                double size = Length(properties[Fo + "font-size"]);
                string? rawColor = properties[Fo + "color"];
                string? color = Color(rawColor);
                string? underline = properties[Style + "text-underline-style"], position = properties[Style + "text-position"];
                string? strike = properties[Style + "text-line-through-style"];
                limited |= _styles.Definition(family, name) is null || properties[Fo + "font-size"] is not null && size is not (>= 1 and <= 409) ||
                    rawColor is not null && color is null || underline is not (null or "none" or "solid") || strike is not (null or "none" or "solid") ||
                    properties[Style + "text-outline"] == "true" || properties[Fo + "text-shadow"] is not (null or "none");
                var style = basis with
                {
                    FontFamily = font ?? basis.FontFamily, PointSize = size is >= 1 and <= 409 ? size : basis.PointSize,
                    Color = color is not null ? new(WorksheetColorSource.Rgb, color) : basis.Color,
                    Bold = properties[Fo + "font-weight"] is { } weight ? weight is "bold" or "700" or "800" or "900" : basis.Bold,
                    Italic = properties[Fo + "font-style"] is { } slant ? slant is "italic" or "oblique" : basis.Italic,
                    Underline = underline switch
                    {
                        null => basis.Underline, "none" => WorksheetUnderline.None,
                        _ when properties[Style + "text-underline-type"] == "double" => WorksheetUnderline.Double,
                        _ => WorksheetUnderline.Single
                    },
                    StrikeThrough = strike is null ? basis.StrikeThrough : strike != "none",
                    Baseline = position switch
                    {
                        null => basis.Baseline,
                        _ when position.StartsWith("super", StringComparison.Ordinal) => WorksheetFontBaseline.Superscript,
                        _ when position.StartsWith("sub", StringComparison.Ordinal) => WorksheetFontBaseline.Subscript,
                        _ => WorksheetFontBaseline.Baseline
                    }
                };
                return formats[key] = style == WorksheetCharacterStyle.Default ? null : style;
            }
        }
    }

    private sealed partial class Writer
    {
        private readonly Dictionary<WorksheetCharacterStyle, string> _characterFormats = [];

        private XElement RichParagraph(WorksheetRichText text) => new(Text + "p", text.Runs.Select(run =>
            run.Style is { } style
                ? (object)new XElement(Text + "span", Attribute(Text + "style-name", CharacterFormat(style)), TextNodes(SafeText(run.Text)))
                : TextNodes(SafeText(run.Text))));

        private string CharacterFormat(WorksheetCharacterStyle style)
        {
            if (_characterFormats.TryGetValue(style, out var existing)) return existing;
            string name = $"Character{_characterFormats.Count + 1}";
            _characterFormats.Add(style, name);
            var book = _calculation.SourceWorkbook;
            string? color = style.Color is null ? null : (book.CellPalette ?? WorkbookCellPalette.Default).Resolve(style.Color);
            string? font = style.Theme is { } role && role != WorksheetThemeFontRole.None
                ? (book.FontTheme ?? WorkbookFontTheme.Default).Resolve(role) ?? style.FontFamily : style.FontFamily;
            _styles.Add(new XElement(Style + "style", Attribute(Style + "name", name), Attribute(Style + "family", "text"),
                new XElement(Style + "text-properties",
                    Attribute(Fo + "color", color), Attribute(Fo + "font-family", font),
                    Attribute(Fo + "font-size", style.PointSize is { } points ? Point(points) : null),
                    Attribute(Fo + "font-weight", style.Bold is { } bold ? bold ? "bold" : "normal" : null),
                    Attribute(Fo + "font-style", style.Italic is { } italic ? italic ? "italic" : "normal" : null),
                    Attribute(Style + "text-underline-style", style.Underline is { } line ? line == WorksheetUnderline.None ? "none" : "solid" : null),
                    Attribute(Style + "text-underline-type", style.Underline switch
                    {
                        WorksheetUnderline.Double or WorksheetUnderline.DoubleAccounting => "double",
                        WorksheetUnderline.Single or WorksheetUnderline.SingleAccounting => "single", _ => null
                    }),
                    Attribute(Style + "text-line-through-style", style.StrikeThrough is { } strike ? strike ? "solid" : "none" : null),
                    Attribute(Style + "text-position", style.Baseline switch
                    {
                        WorksheetFontBaseline.Superscript => "super 70%", WorksheetFontBaseline.Subscript => "sub 70%",
                        WorksheetFontBaseline.Baseline => "0% 100%", _ => null
                    }))));
            return name;
        }
    }
}
