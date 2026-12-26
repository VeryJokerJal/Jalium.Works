using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class TextHtmlFormat
{
    internal static byte[] Write(TextDocument document, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        using var output = new StreamWriter(buffer, StrictUtf8, bufferSize: 8192, leaveOpen: true);
        new HtmlWriter(document, output, token).Write();
        output.Flush();
        if (buffer.Length > MaximumCharacters)
            throw new InvalidDataException("HTML 输出超出文档读写容量。");
        return buffer.ToArray();
    }

    private sealed partial class HtmlWriter(TextDocument document, TextWriter output, CancellationToken token)
    {
        private readonly TextStyleResolver _styles = new(document.Styles);
        private readonly TextListDefinitions _definitions = new(document);
        private readonly ImmutableDictionary<Guid, TextListMarker> _markers = TextNumbering.Resolve(document);
        private readonly TextTableHierarchy _tables = new(document.Tables);
        private int _images, _imageBytes;

        internal void Write()
        {
            output.Write("<!doctype html>\n<html>\n<head><meta charset=\"utf-8\"><title>");
            Escape(document.Paragraphs.FirstOrDefault(paragraph => paragraph.Role is ParagraphRole.Title or ParagraphRole.Heading
                && !string.IsNullOrWhiteSpace(paragraph.Text))?.Text ?? "");
            output.Write("</title></head>\n<body");
            string bodyStyle = "margin:32pt 44pt;";
            if (document.PageBackgroundColor is { } color) bodyStyle += $"background-color:{color};";
            Attribute("style", bodyStyle);
            output.Write(">");
            Flow(null, document.Paragraphs);
            output.Write("\n</body>\n</html>\n");
        }

        private void Flow(Guid? owner, ImmutableArray<TextParagraph> paragraphs)
        {
            List<(TextParagraph? Paragraph, TextTable? Table)> entries = [];
            foreach (var table in _tables.At(owner, null)) entries.Add((null, table));
            foreach (var paragraph in paragraphs)
            {
                entries.Add((paragraph, null));
                foreach (var table in _tables.At(owner, paragraph.Id)) entries.Add((null, table));
            }
            int index = 0;
            while (index < entries.Count)
            {
                token.ThrowIfCancellationRequested();
                var entry = entries[index];
                if (entry.Paragraph is { } paragraph && ListFor(paragraph) is { } list)
                    WriteList(entries, ref index, list);
                else
                {
                    if (entry.Paragraph is { } plain) Paragraph(plain);
                    else if (entry.Table is { } table) Table(table);
                    index++;
                }
            }
        }

        private void WriteList(List<(TextParagraph? Paragraph, TextTable? Table)> entries, ref int index, HtmlList list)
        {
            string tag = list.Ordered ? "ol" : "ul";
            output.Write("<" + tag);
            if (list.Ordered && list.Ordinal != 1) Attribute("start", list.Ordinal.ToString(CultureInfo.InvariantCulture));
            Attribute("style", "list-style-type:" + list.Type);
            output.Write(">");
            int expected = list.Ordinal;
            while (index < entries.Count && entries[index].Paragraph is { } paragraph &&
                ListFor(paragraph) is { } next && next.Id == list.Id && next.Level == list.Level)
            {
                token.ThrowIfCancellationRequested();
                output.Write("<li");
                if (list.Ordered && next.Ordinal != expected) Attribute("value", next.Ordinal.ToString(CultureInfo.InvariantCulture));
                output.Write(">");
                Paragraph(paragraph, next.Literal);
                expected = next.Ordinal + 1;
                index++;
                while (index < entries.Count && entries[index].Paragraph is { } child &&
                    ListFor(child) is { } nested && nested.Level > list.Level)
                    WriteList(entries, ref index, nested);
                output.Write("</li>");
            }
            output.Write("</" + tag + ">\n");
        }

        private HtmlList? ListFor(TextParagraph paragraph)
        {
            if (paragraph.Numbering is not { } number || _definitions.ForList(number.ListId)?[number.Level] is not { } level ||
                !_markers.TryGetValue(paragraph.Id, out var marker)) return null;
            if (level.PictureBullet is not null) return new(number.ListId, number.Level, false, "none", 1, marker.PlainText);
            if (level.Format == TextListFormat.Bullet)
            {
                string? type = level.Pattern switch { "•" => "disc", "○" => "circle", "▪" => "square", _ => null };
                return new(number.ListId, number.Level, false, type ?? "none", 1, type is null ? marker.PlainText : null);
            }
            if (level.Format == TextListFormat.None) return new(number.ListId, number.Level, false, "none", 1);
            if (level.Pattern != $"%{number.Level + 1}." || DecodeOrdinal(marker.Text.TrimEnd('.'), level.Format) is not { } ordinal ||
                !TextNumbering.ValidStart(ordinal))
                return new(number.ListId, number.Level, false, "none", 1, marker.PlainText);
            var style = level.Format switch
            {
                TextListFormat.DecimalZero => "decimal-leading-zero",
                TextListFormat.UpperLetter => "upper-alpha",
                TextListFormat.LowerLetter => "lower-alpha",
                TextListFormat.UpperRoman => "upper-roman",
                TextListFormat.LowerRoman => "lower-roman",
                _ => "decimal"
            };
            return new(number.ListId, number.Level, true, style, ordinal);
        }

        private static int? DecodeOrdinal(string value, TextListFormat format)
        {
            if (format is TextListFormat.Decimal or TextListFormat.DecimalZero)
                return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : null;
            if (format is TextListFormat.UpperLetter or TextListFormat.LowerLetter)
            {
                if (value.Length is < 1 or > 5 || !value.All(char.IsAsciiLetter)) return null;
                int ordinal = 0;
                foreach (char letter in value.ToUpperInvariant()) ordinal = ordinal * 26 + letter - 'A' + 1;
                return ordinal;
            }
            int result = 0, right = 0;
            for (int index = value.Length - 1; index >= 0; index--)
            {
                int current = char.ToUpperInvariant(value[index]) switch
                {
                    'I' => 1, 'V' => 5, 'X' => 10, 'L' => 50, 'C' => 100, 'D' => 500, 'M' => 1000, _ => 0
                };
                if (current == 0) return null;
                result += current < right ? -current : current;
                right = Math.Max(right, current);
            }
            return result > 0 ? result : null;
        }

        private void Paragraph(TextParagraph paragraph, string? marker = null)
        {
            token.ThrowIfCancellationRequested();
            var style = _styles.ForParagraph(paragraph);
            var layout = TextStyleResolver.Layout(paragraph, style);
            bool? direction = paragraph.Layout?.RightToLeft ?? _markers.GetValueOrDefault(paragraph.Id)?.Layout?.RightToLeft ??
                style.ParagraphLayout?.RightToLeft;
            var pagination = TextStyleResolver.Pagination(paragraph, style);
            int outline = Math.Clamp(paragraph.OutlineLevel ?? style.OutlineLevel ??
                (paragraph.Role == ParagraphRole.Heading ? 1 : paragraph.Role == ParagraphRole.Subheading ? 2 : 0), 0, 6);
            string tag = paragraph.Role switch
            {
                ParagraphRole.Title => "h1",
                ParagraphRole.Caption => "p",
                _ when outline > 0 => "h" + outline.ToString(CultureInfo.InvariantCulture),
                _ => "p"
            };
            output.Write("<" + tag);
            if (direction is { } rtl) Attribute("dir", rtl ? "rtl" : "ltr");
            if (paragraph.Role == ParagraphRole.Title) Attribute("data-works-role", "title");
            if (paragraph.Role == ParagraphRole.Caption) Attribute("data-works-role", "caption");
            var css = new StringBuilder("white-space:pre-wrap;");
            var alignment = paragraph.ExplicitAlignment || paragraph.Alignment != ParagraphAlignment.Left
                ? paragraph.Alignment : style.Alignment ?? ParagraphAlignment.Left;
            if (alignment != ParagraphAlignment.Left || paragraph.ExplicitAlignment || style.Alignment is not null)
                css.Append("text-align:").Append(alignment.ToString().ToLowerInvariant()).Append(';');
            SetLength(css, "margin-top", layout.SpaceBefore);
            SetLength(css, "margin-bottom", layout.SpaceAfter);
            SetLength(css, "margin-left", direction == true ? layout.RightIndent : layout.LeftIndent);
            SetLength(css, "margin-right", direction == true ? layout.LeftIndent : layout.RightIndent);
            SetLength(css, "text-indent", layout.FirstLineIndent);
            if (layout.LineSpacing is { } spacing)
                css.Append("line-height:").Append(Number(spacing.Value)).Append(spacing.Rule == TextLineSpacingRule.Multiple ? ";" : "pt;");
            if (pagination.PageBreakBefore == true) css.Append("break-before:page;");
            Attribute("style", css.ToString());
            output.Write(">");
            if (marker is not null) Escape(marker);
            var anchors = paragraph.Bookmarks.ToLookup(bookmark => bookmark.Start);
            var emitted = new HashSet<int>();
            var guides = VisibleGuides(paragraph, style);
            int guideIndex = 0;
            TextPhoneticGuide? currentGuide = null;
            foreach (var (offset, run, link) in TextNavigation.Segments(paragraph, anchors.Select(item => item.Key)))
            {
                PublishAnchors(offset);
                if (run.Picture is null && currentGuide is null && guideIndex < guides.Length && guides[guideIndex].Start == offset)
                {
                    currentGuide = guides[guideIndex++];
                    BeginGuide(currentGuide);
                }
                var href = link is null ? null : Link(link);
                if (href is not null)
                {
                    output.Write("<a");
                    Attribute("href", href);
                    output.Write(">");
                }
                if (run.Picture is { } picture) Picture(picture);
                else
                {
                    var font = _styles.EffectiveRun(run.Format, style);
                    string text = run.Equation is { } equation ? LinearMath.Format(equation.Expression) :
                        run.ContentControl is { } control ? control.DisplayText() : run.Text;
                    if (font.Hidden != true) Run(text, font);
                }
                if (href is not null) output.Write("</a>");
                if (currentGuide is not null && offset + run.Text.Length == currentGuide.Start + currentGuide.Length)
                {
                    EndGuide(currentGuide);
                    currentGuide = null;
                }
            }
            foreach (var group in anchors) PublishAnchors(group.Key);
            output.Write("</" + tag + ">\n");

            void PublishAnchors(int offset)
            {
                if (!emitted.Add(offset)) return;
                foreach (var anchor in anchors[offset])
                {
                    output.Write("<span");
                    Attribute("id", anchor.Name);
                    output.Write("></span>");
                }
            }
        }

        private void Run(string value, TextFormat font)
        {
            if (value.Length == 0) return;
            var css = new StringBuilder();
            if (font.Font is { } family && CanUseFamily(family))
                css.Append("font-family:'").Append(family).Append("';");
            SetLength(css, "font-size", font.PointSize);
            SetLength(css, "letter-spacing", font.CharacterSpacing);
            if (font.Emphasis is { } mark)
            {
                css.Append("text-emphasis-style:").Append(mark switch
                {
                    TextEmphasisMark.Dot or TextEmphasisMark.UnderDot => "filled dot",
                    TextEmphasisMark.Comma => "filled sesame",
                    TextEmphasisMark.Circle => "open circle",
                    _ => "none"
                }).Append(';');
                if (mark != TextEmphasisMark.None)
                    css.Append("text-emphasis-position:").Append(mark == TextEmphasisMark.UnderDot ? "under right;" : "over right;");
            }
            if (font.Color is { } color) css.Append("color:").Append(color).Append(';');
            if (TextCharacterEffects.Color(font.Highlight) is { } highlight)
                css.Append("background-color:").Append(highlight).Append(';');
            if (font.Bold) css.Append("font-weight:bold;");
            if (font.Italic) css.Append("font-style:italic;");
            if (font.Underline) css.Append("text-decoration:underline;");
            if (font.Baseline is TextBaseline.Superscript or TextBaseline.Subscript)
                css.Append("vertical-align:").Append(font.Baseline == TextBaseline.Superscript ? "super;" : "sub;");
            if (css.Length != 0) { output.Write("<span"); Attribute("style", css.ToString()); output.Write(">"); }
            var lines = value.ReplaceLineEndings("\n").Replace(TextParagraphPagination.PageBreak, '\n').Replace(TextColumnLayout.Break, '\n').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i != 0) output.Write("<br>");
                Escape(lines[i]);
            }
            if (css.Length != 0) output.Write("</span>");
        }

        private void Picture(TextPicture picture)
        {
            if (!document.Assets.TryGetValue(picture.AssetId, out var asset)) { Escape(picture.AlternateText); return; }
            if (++_images > 256 || (_imageBytes += asset.Bytes.Length) > MaximumImageBytes)
                throw new InvalidDataException("HTML 输出的图片超出容量。");
            output.Write("<img");
            Attribute("alt", picture.AlternateText);
            Attribute("style", $"width:{Number(picture.Width)}pt;height:{Number(picture.Height)}pt");
            output.Write(asset.Format == RasterFormat.Png ? " src=\"data:image/png;base64," : " src=\"data:image/jpeg;base64,");
            output.Write(Convert.ToBase64String(asset.Bytes.AsSpan()));
            output.Write("\">");
        }

        private void Table(TextTable table)
        {
            output.Write("<table border=\"1\" cellpadding=\"5\" style=\"border-collapse:collapse\"><colgroup>");
            foreach (double width in table.ColumnWidths)
            {
                output.Write("<col");
                Attribute("style", $"width:{Number(width)}pt");
                output.Write(">");
            }
            output.Write("</colgroup><tbody>");
            var grid = new TextTableGrid(table);
            for (int row = 0; row < table.Rows.Length; row++)
            {
                token.ThrowIfCancellationRequested();
                output.Write("<tr>");
                var item = table.Rows[row];
                string tag = item.Header ? "th" : "td";
                foreach (var slot in grid.Row(row))
                {
                    if (!slot.IsOwner) continue;
                    var cell = slot.Cell;
                    output.Write("<" + tag);
                    if (item.Header) Attribute("align", "left");
                    int across = slot.Range.Right - slot.Range.Left + 1, down = slot.Range.Bottom - slot.Range.Top + 1;
                    if (across > 1) Attribute("colspan", across.ToString(CultureInfo.InvariantCulture));
                    if (down > 1) Attribute("rowspan", down.ToString(CultureInfo.InvariantCulture));
                    if (cell.Fill is { } color) Attribute("style", $"background-color:{color}");
                    output.Write(">");
                    Flow(cell.Id, cell.Paragraphs);
                    output.Write("</" + tag + ">");
                }
                output.Write("</tr>\n");
            }
            output.Write("</tbody></table>\n");
        }

        private static string? Link(ParagraphLink link) => link.Kind == TextLinkKind.Bookmark ? "#" + Uri.EscapeDataString(link.Target) :
            CanUseExternalLink(link.Target) ? link.Target + (link.TargetAnchor is { Length: > 0 } anchor && !link.Target.Contains('#')
                ? "#" + Uri.EscapeDataString(anchor) : "") : null;

        private void Attribute(string name, string value)
        {
            output.Write(" " + name + "=\"");
            Escape(value);
            output.Write('"');
        }

        private void Escape(string value) => WebUtility.HtmlEncode(value, output);

        private sealed record HtmlList(Guid Id, int Level, bool Ordered, string Type, int Ordinal, string? Literal = null);
    }

    private static bool CanUseFamily(string name) => name.Length is > 0 and <= 127 &&
        !name.Any(character => char.IsControl(character) || character is '\'' or '"' or '\\' or ';' or ',' or '{' or '}' or '<' or '>');

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static void SetLength(StringBuilder css, string property, double? value)
    {
        if (value is { } points) css.Append(property).Append(':').Append(Number(points)).Append("pt;");
    }
}
