using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public static partial class WorksClipboard
{
    internal static WorksTableClipboard ProjectTable(TextTable table, IReadOnlyDictionary<Guid, RasterAsset> sourceAssets,
        TextStyleSheet? sourceStyles = null, TextTableHierarchy? hierarchy = null, TextTableStyleSheet? sourceTableStyles = null)
    {
        if ((long)table.Rows.Length * table.ColumnWidths.Length > WorksClipboard.MaximumTableCells)
            throw new InvalidDataException("一次最多可复制 20,000 个表格单元格。");

        var notices = ImmutableArray.CreateBuilder<WorksPasteNotice>();
        var assets = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
        var styles = new TextStyleResolver(sourceStyles);
        var appearance = table.Design is { StyleId: not null } or { Fill: not null } || sourceTableStyles?.DefaultStyleId is not null
            ? new TextTableStyleResolver(sourceTableStyles).ForTable(table) : null;
        var grid = new TextTableGrid(table);
        bool mixed = false, typography = false, special = false, floating = false, colors = false, nested = false;
        var rows = ImmutableArray.CreateBuilder<WorksTableClipboardRow>(table.Rows.Length);
        for (int rowIndex = 0; rowIndex < table.Rows.Length; rowIndex++)
        {
            var row = table.Rows[rowIndex];
            var cells = ImmutableArray.CreateBuilder<WorksTableClipboardCell>();
            int used = 0;
            foreach (var slot in grid.Row(rowIndex))
            {
                cells.Add(CopyCell(slot.Cell, row.Header, appearance?.Resolve(slot)));
                used += slot.Cell.ColumnSpan;
            }
            for (; used < table.ColumnWidths.Length; used++)
                cells.Add(new("", 1, null, []));
            rows.Add(new(cells.ToImmutable(), row.Header));
        }
        if (mixed) notices.Add(new("TABLE-MIXED-STYLE", "同一单元格中的不同字样会采用首段文字的单元格样式。"));
        if (typography) notices.Add(new("TABLE-TYPOGRAPHY", "单元格字号、字体、下划线或两端对齐将转换为目标应用可用的样式。"));
        if (special) notices.Add(new("TABLE-TEXT-OBJECTS", "公式、内容控件、域和链接保留文字。书签、链接目标及自动编号会被省略。"));
        if (floating) notices.Add(new("TABLE-FLOATING-PICTURES", "浮动图片会保留图像、裁剪和旋转，位置会锚定到目标单元格。"));
        if (colors) notices.Add(new("TABLE-COLOR", "带透明度或非 RGB 的文字颜色和填充使用目标应用颜色。"));
        if (nested) notices.Add(new("TABLE-NESTED", "嵌套表格的文字和图片按所属单元格的内容顺序合并到目标单元格。"));
        var result = new WorksTableClipboard(table.ColumnWidths, rows.MoveToImmutable(), assets.ToImmutable(), notices.ToImmutable())
        {
            VerticalMerges = table.VerticalMerges
        };
        WorksClipboard.Validate(result);
        return result;

        WorksTableClipboardCell CopyCell(TextTableCell cell, bool header, TextTableCellAppearance? tableStyle)
        {
            var text = new StringBuilder();
            var pictures = ImmutableArray.CreateBuilder<TextPicture>();
            CellStyle? chosen = null;
            string? shading = tableStyle?.Fill ?? cell.Fill;
            string? fill = shading == TextTableStyleResolver.AutoFill ? null : ReadColor(shading);
            bool containsTables = hierarchy?.Children(cell.Id).Any() == true;
            nested |= containsTables;
            bool first = true;
            foreach (var paragraph in containsTables ? hierarchy!.CellParagraphs(cell) : cell.Paragraphs)
            {
                if (!first) text.Append('\n');
                first = false;
                var style = styles.ForParagraph(paragraph, cell.Paragraphs.Contains(paragraph) ? tableStyle?.Text : null);
                if (tableStyle is not null) style = style with { Bold = style.Bold ?? header };
                var alignment = TextStyleResolver.Alignment(paragraph, style);
                var horizontal = alignment switch
                {
                    ParagraphAlignment.Center => CellHorizontalAlignment.Center,
                    ParagraphAlignment.Right => CellHorizontalAlignment.Right,
                    _ => CellHorizontalAlignment.Left
                };
                typography |= alignment == ParagraphAlignment.Justify;
                special |= !paragraph.Fields.IsEmpty || !paragraph.Links.IsEmpty ||
                    !paragraph.Bookmarks.IsEmpty || paragraph.Numbering is not null;
                foreach (var run in paragraph.Runs)
                {
                    if (run.ContentControl is not null || run.Equation is not null) special = true;
                    if ((run.Picture ?? run.ContentControl?.Picture) is { } picture)
                    {
                        if (!sourceAssets.TryGetValue(picture.AssetId, out var asset))
                            throw new InvalidDataException("表格的图片资产无法读取。");
                        assets.TryAdd(asset.Id, asset);
                        floating |= picture.Anchor is not null;
                        pictures.Add(picture with { Anchor = null, Rotation = picture.Rotation % 360 });
                        continue;
                    }
                    string literal = run.Equation is { } equation ? LinearMath.Format(equation.Expression) :
                        run.ContentControl?.DisplayText() ?? run.Text;
                    text.Append(literal);
                    if (literal.Length == 0) continue;
                    var effective = TextStyleResolver.EffectiveRun(run.Format, style);
                    typography |= effective.Font is not null || effective.PointSize.HasValue || effective.Underline;
                    var next = new CellStyle(effective.Bold || tableStyle is null && header, ReadColor(effective.Color), fill, Italic: effective.Italic)
                        { HorizontalAlignment = horizontal };
                    if (chosen is null) chosen = next;
                    else mixed |= chosen != next;
                }
            }
            chosen ??= new CellStyle(Bold: header, Fill: fill);
            return new(text.ToString(), cell.ColumnSpan, chosen, pictures.ToImmutable());
        }

        string? ReadColor(string? color)
        {
            if (WorksClipboard.ValidColor(color)) return color;
            if (color is { Length: 9 } && color.StartsWith("#FF", StringComparison.OrdinalIgnoreCase) &&
                WorksClipboard.ValidColor("#" + color[3..]))
                return "#" + color[3..];
            colors = true;
            return null;
        }
    }
}
