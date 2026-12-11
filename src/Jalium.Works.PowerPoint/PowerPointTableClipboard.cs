using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Copies a slide table, including editable text, merges and supported formatting, from a fixed revision.</summary>
    public static WorksTableClipboard CopyTable(WorksSession session, Guid slideId, Guid objectId, long? revision = null) =>
        CopyTable(GetDocument(session, revision), slideId, objectId);

    internal static WorksTableClipboard CopyTable(PresentationDocument document, Guid slideId, Guid objectId)
    {
        var (_, slide) = SlideObjectTree.RequireSlide(document, slideId);
        var item = SlideObjectTree.Find(slide.Objects, objectId)?.Projected;
        var table = item?.Table
            ?? throw new ArgumentException("找不到要复制的幻灯片表格。", nameof(objectId));
        if ((long)table.RowCount * table.ColumnCount > WorksClipboard.MaximumTableCells)
            throw new InvalidDataException("一次最多可复制 20,000 个表格单元格。");

        var (theme, colorMap) = ClipboardTableTheme(document.Design, slide.Design);
        bool paragraphLayout = false, typography = false, borderWidth = false;
        if (theme is not null)
            table = ResolveTableTheme(table, theme, colorMap);
        var merges = table.MergeMap();
        var rows = ImmutableArray.CreateBuilder<WorksTableClipboardRow>(table.RowCount);
        var widths = table.ColumnWidths.Select(width => Math.Max(width, 1)).ToImmutableArray();
        int characters = 0;
        for (int row = 0; row < table.RowCount; row++)
        {
            var cells = ImmutableArray.CreateBuilder<WorksTableClipboardCell>();
            for (int column = 0; column < table.ColumnCount;)
            {
                var merge = merges[row, column];
                int span = merge is { } region ? region.Right - region.Left + 1 : 1;
                if (merge is { } continued && row != continued.Top)
                    cells.Add(new("", span, null, []));
                else
                {
                    var cell = table.Rows[row].Cells[column];
                    characters += cell.Text.Length;
                    if (cell.Text.Length > WorksheetRichText.MaximumCharacters ||
                        characters > WorksClipboard.MaximumTableCharacters)
                        throw new InvalidDataException("表格文字超出剪贴板单元格或整表文字预算。");
                    cells.Add(CopyCell(cell, span));
                }
                column += span;
            }
            rows.Add(new(cells.ToImmutable(), Header: false));
        }

        var notices = ImmutableArray.CreateBuilder<WorksPasteNotice>();
        notices.Add(new("PRESENTATION-TABLE-LAYOUT", paragraphLayout
            ? "行高、段落间距、列表标记和单元格内边距按目标应用处理。"
            : "行高和幻灯片中的表格位置按目标应用处理。"));
        if (table.ColumnWidths.Any(width => width < 1))
            notices.Add(new("PRESENTATION-TABLE-WIDTH", "小于 1 磅的列宽调整为 1 磅。"));
        if (typography)
            notices.Add(new("PRESENTATION-TABLE-TYPOGRAPHY", "部分字符的主题颜色、双语字体或复杂混排样式已作适配。"));
        if (borderWidth)
            notices.Add(new("PRESENTATION-TABLE-BORDER", "边框线宽已映射到最接近的工作表线宽。"));

        var assets = SlidePictureAssets.Bullets(table).Select(bullet => bullet.AssetId).Distinct()
            .ToImmutableDictionary(id => id, id => document.Assets[id]);
        var result = new WorksTableClipboard(widths, rows.MoveToImmutable(), assets, notices.ToImmutable())
        {
            Presentation = new(table, item.Bounds.Width, item.Bounds.Height, item.AlternateText, item.Rotation % 360),
            VerticalMerges = [.. table.Merges.Where(merge => merge.Bottom > merge.Top)
                .Select(merge => new CellRange(new(merge.Top, merge.Left), new(merge.Bottom, merge.Right)))]
        };
        if (assets.Count > WorksClipboard.MaximumPictureCount ||
            assets.Values.Sum(asset => (long)asset.Bytes.Length) > WorksClipboard.MaximumTableAssetBytes)
            result = WorksClipboard.PortableTable(result);
        WorksClipboard.Validate(result);
        return result;

        WorksTableClipboardCell CopyCell(SlideTableCell cell, int columnSpan)
        {
            paragraphLayout |= cell.Margins is not null;
            var alignment = cell.Alignment;
            WorksheetCharacterStyle? firstStyle = null;
            WorksheetRichText? worksheetText = null;
            if (cell.RichText is { } rich)
            {
                var runs = ImmutableArray.CreateBuilder<WorksheetCharacterRun>();
                bool mixed = false;
                for (int index = 0; index < rich.Paragraphs.Length; index++)
                {
                    var paragraph = rich.Paragraphs[index];
                    var paragraphAlignment = paragraph.Alignment ?? cell.Alignment;
                    if (firstStyle is null) alignment = paragraphAlignment;
                    paragraphLayout |= paragraphAlignment != alignment || paragraph.Bullet != SlideBulletKind.None ||
                        paragraph.Numbering != default || paragraph.LeftIndent != 0 || paragraph.RightIndent != 0 ||
                        paragraph.FirstLineIndent != 0 || paragraph.SpaceBefore != 0 || paragraph.SpaceAfter != 0 ||
                        paragraph.LineSpacingPoints is not null || paragraph.LineSpacingRatio is not null;
                    if (index != 0) runs.Add(new("\n"));
                    foreach (var run in paragraph.Runs)
                    {
                        if (run.Text.Length == 0) continue;
                        var style = CharacterStyle(cell, run.Style);
                        firstStyle ??= style;
                        mixed |= style != firstStyle;
                        runs.Add(new(run.Text, style));
                    }
                }
                if (mixed)
                {
                    if (runs.Count <= WorksheetRichText.MaximumRuns)
                        worksheetText = new(runs.ToImmutable());
                    else typography = true;
                }
            }
            var effective = firstStyle ?? CharacterStyle(cell, null);
            var styleForCell = new CellStyle(effective.Bold == true, effective.Color?.Rgb, cell.Fill, Italic: effective.Italic == true)
            {
                HorizontalAlignment = alignment switch
                {
                    ParagraphAlignment.Center => CellHorizontalAlignment.Center,
                    ParagraphAlignment.Right => CellHorizontalAlignment.Right,
                    ParagraphAlignment.Justify => CellHorizontalAlignment.Justify,
                    _ => CellHorizontalAlignment.Left
                },
                VerticalAlignment = cell.Anchor switch
                {
                    SlideCellAnchor.Center => CellVerticalAlignment.Center,
                    SlideCellAnchor.Bottom => CellVerticalAlignment.Bottom,
                    _ => CellVerticalAlignment.Top
                },
                TextRotation = cell.Direction switch
                {
                    SlideCellDirection.Vertical => -90,
                    SlideCellDirection.VerticalReversed => 90,
                    _ => 0
                },
                WrapText = true,
                FontFamily = effective.FontFamily,
                PointSize = effective.PointSize,
                FontDetails = effective.Underline == WorksheetUnderline.Single ? new(WorksheetUnderline.Single) : null,
                Borders = cell.Borders is { } edges
                    ? new(Border(edges.Left), Border(edges.Top), Border(edges.Right), Border(edges.Bottom))
                    : null
            };
            return new(cell.Text, columnSpan, styleForCell, []) { RichText = worksheetText };
        }

        WorksheetCharacterStyle CharacterStyle(SlideTableCell cell, SlideRunStyle? run)
        {
            string? color = run?.Color;
            string? latin = run?.LatinFont;
            string? eastAsian = run?.EastAsianFont;
            typography |= run?.Theme is not null;
            if (!WorksClipboard.ValidColor(color))
            {
                typography = true;
                color = null;
            }
            typography |= latin is not null && eastAsian is not null &&
                !string.Equals(latin, eastAsian, StringComparison.OrdinalIgnoreCase);
            string? font = latin ?? eastAsian ?? cell.Font;
            if (!string.IsNullOrWhiteSpace(font) && !WorksheetThemeFontFamily.ValidFamily(font))
            {
                typography = true;
                font = null;
            }
            return new(string.IsNullOrWhiteSpace(font) ? null : font, run?.PointSize ?? cell.PointSize,
                run?.Bold ?? cell.Bold, run?.Italic ?? cell.Italic,
                run?.Underline == true ? WorksheetUnderline.Single : WorksheetUnderline.None,
                Color: new(WorksheetColorSource.Rgb, color ?? cell.Color));
        }

        WorksheetCellBorder? Border(SlideTableBorder? edge)
        {
            if (edge is null) return null;
            var (line, width) = edge.Width switch
            {
                < .405 => (WorksheetBorderLine.Hair, .26),
                < .8 => (WorksheetBorderLine.Thin, .55),
                < 1.35 => (WorksheetBorderLine.Medium, 1.05),
                _ => (WorksheetBorderLine.Thick, 1.65)
            };
            borderWidth |= Math.Abs(edge.Width - width) > .001;
            return new(line, new(WorksheetColorSource.Rgb, edge.Color));
        }
    }

    private static SlideTable ResolveTableTheme(SlideTable table, SlideThemeDesign theme, ImmutableDictionary<string, string>? map)
    {
        // Bind theme references to this deck before moving the table to a different master.
        return table with
        {
            Rows = table.Rows.Select(row => row with
            {
                Cells = row.Cells.Select(cell => cell.RichText is { } rich
                    ? cell with { RichText = new(rich.Paragraphs.Select(ResolveParagraph).ToImmutableArray()) }
                    : cell).ToImmutableArray()
            }).ToImmutableArray()
        };

        SlideRichParagraph ResolveParagraph(SlideRichParagraph paragraph)
        {
            var appearance = paragraph.BulletAppearance;
            if (appearance?.Color?.Paint is { FromTheme: true } paint &&
                SlideDesignProjection.ResolveColor(paint, theme, map) is { } color)
                appearance = appearance with { Color = new(new SlidePaint(color)) };
            if (appearance?.Font?.Family is { } name)
                appearance = appearance with { Font = new(SlideDesignProjection.ResolveFont(name, theme) ?? name) };
            return paragraph with
            {
                BulletAppearance = appearance,
                Runs = paragraph.Runs.Select(run =>
                {
                    if (run.Style is not { Theme: { } source } style) return run;
                    return run with
                    {
                        Style = style with
                        {
                            Color = SlideDesignProjection.ResolveColor(source.Color, theme, map) ?? style.Color,
                            LatinFont = SlideDesignProjection.ResolveFont(source.LatinFont, theme) ?? style.LatinFont,
                            EastAsianFont = SlideDesignProjection.ResolveFont(source.EastAsianFont, theme) ?? style.EastAsianFont,
                            Theme = null
                        }
                    };
                }).ToImmutableArray()
            };
        }
    }

    private static (SlideThemeDesign? Theme, ImmutableDictionary<string, string>? ColorMap) ClipboardTableTheme(
        PresentationDesign? design, SlideDesignBinding? binding)
    {
        if (design is null || binding is null ||
            design.Layouts.FirstOrDefault(candidate => candidate.Id == binding.LayoutId) is not { } layout ||
            design.Masters.FirstOrDefault(candidate => candidate.Id == layout.MasterId) is not { } master)
            return default;
        var theme = design.Themes.FirstOrDefault(candidate => candidate.Id == master.ThemeId);
        var map = binding.UseMasterColorMap ? master.ColorMap : binding.ColorMap ?? layout.ColorMap ?? master.ColorMap;
        return (theme, map);
    }
}
