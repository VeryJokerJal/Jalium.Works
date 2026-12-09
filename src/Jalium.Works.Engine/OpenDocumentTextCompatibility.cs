using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    internal static void Preview(TextDocument document, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (!document.NumberingStyles.IsEmpty || document.Styles?.ParagraphStyles.Any(style => style.NumberingListId.HasValue) == true)
            Loss("EXPORT-ODT-NUMBERING-STYLE", "编号", "ODT 副本将命名模板和段落样式中的编号绑定展开为列表格式。");
        if (!document.SectionBreaks.IsEmpty || document.PageBinding != TextPageBinding.Standard || document.Page.Gutter > 0 ||
            document.Columns is not null || document.FirstPageNumber is not null || document.PageDecorations is not null ||
            document.DocumentGrid is not null || document.LineNumbering is not null)
            Loss("EXPORT-ODT-PAGE-LAYOUT", "版面", "ODT 导出采用首节的页幅、边距和页眉页脚。独立分节、栏和页面装饰会简化。");
        if (document.HeaderFooter?.Bands().SelectMany(band => band.ParagraphsForEditing()).Any(paragraph =>
            paragraph.Layout?.Tabs.Any(tab => tab.Alignment is TextTabAlignment.Clear or TextTabAlignment.Number or TextTabAlignment.Bar) == true ||
            paragraph.Parts.Any(part => part.Format is { } format &&
                (format.SnapToGrid is not null || format.Highlight is not null || format.CharacterSpacing is not null ||
                    format.Baseline is not null || format.Hidden is not null))) == true)
            Loss("EXPORT-ODT-BAND-FORMAT", "页眉页脚", "ODT 副本会简化部分制表位、字符间距、突出显示、基线偏移、隐藏和网格对齐。");
        if (document.EditingProtection is { IsActive: true } || !document.EditableRanges.IsEmpty || document.TrackTextRevisions ||
            !document.Revisions.IsEmpty || !document.StructureRevisions.IsEmpty || !document.CommentThreads.IsEmpty)
            Loss("EXPORT-ODT-REVIEW", "审阅", "修订、批注和编辑权限会随源文件保留，ODT 副本写入可编辑文字。");
        if (!document.Notes.IsEmpty || !document.Figures.IsEmpty || !document.CustomXmlItems.IsEmpty || document.NativeGlossaryXml is not null)
            Loss("EXPORT-ODT-ATTACHMENTS", "附属内容", "脚注、浮动图形、自定义数据和原生词汇表需要源文件保留。");
        if (document.Tables.Any(table => table.Design is not null || table.Layout == TextTableLayout.AutoFit ||
            table.Rows.Skip(table.RepeatingHeaderRowCount).Any(row => row.Header || row.Borders is not null) ||
            table.Rows.SelectMany(row => row.Cells).Any(cell => cell.PreferredWidth is not null ||
                cell.Borders is { } border && (border.DiagonalDown is not null || border.DiagonalUp is not null ||
                    TextTableBorders.EdgeOrder.Any(edge => border[edge] is { Visible: true } line &&
                        line.Style is not (TextTableBorderStyle.Single or TextTableBorderStyle.Double or TextTableBorderStyle.Dotted or TextTableBorderStyle.Dashed))))))
            Loss("EXPORT-ODT-TABLE-STYLE", "表格", "表格保留数据、合并、嵌套和列宽。部分 Word 表格样式、宽度规则或边框会简化。");
        if (document.Lists.Any(list => list.Overrides.Any(item => item.Definition is not null)) ||
            document.ListStyles.Any(style => style.Levels.Any(level => level.UseLegalNumbers || level.RestartAfterLevel is not null ||
                level.Format == TextListFormat.Bullet && level.Pattern.Length > 1 &&
                level.Pattern.Length > (char.IsSurrogatePair(level.Pattern, 0) ? 2 : 1) || !NativeNumberPattern(level))))
            Loss("EXPORT-ODT-LIST", "编号", "部分重启规则、层级覆盖和编号格式会映射为 ODF 列表。");

        if (TextNumbering.Pictures(document).Any(picture => !string.IsNullOrEmpty(picture.AlternateText)))
            Loss("EXPORT-ODT-BULLET-ALT", "编号", "ODT 保留列表图片。图片项目符号的替代文字随源文件保留。");

        foreach (var paragraph in TextNavigation.Story(document))
        {
            if (paragraph.Runs.Any(run => run.Picture is { Svg: null, AssetId: var asset, Crop: not null } && asset == Guid.Empty))
                Loss("EXPORT-ODT-PICTURE-CROP", "图片", "缺少原图尺寸，百分比裁剪无法写入 ODT。更新图片预览后可保留裁剪。");
            if (!paragraph.Fields.IsEmpty || paragraph.Runs.Any(run => run.Equation is not null || run.ContentControl is not null) ||
                paragraph.Bookmarks.Any(bookmark => bookmark.End is not null))
                Loss("EXPORT-ODT-INLINE", "正文", "域、公式、内容控件和跨段书签需要源文件保留其完整语义。");
            if (paragraph.Runs.Any(run => run.Text.Contains(TextParagraphPagination.PageBreak) || run.Text.Contains(TextColumnLayout.Break)) ||
                paragraph.Typography is not null || paragraph.SuppressLineNumbering ||
                paragraph.Layout?.Tabs.Any(tab => tab.Alignment is TextTabAlignment.Clear or TextTabAlignment.Number or TextTabAlignment.Bar) == true)
                Loss("EXPORT-ODT-PARAGRAPH", "段落", "行内分页分栏符和部分制表或排版规则会简化。");
        }

        void Loss(string code, string location, string message)
        {
            if (!notices.Any(item => item.Code == code)) notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, message));
        }

        static bool NativeNumberPattern(TextListLevel level)
        {
            if (level.Format is TextListFormat.Bullet or TextListFormat.None) return true;
            var (prefix, suffix, display) = ListPattern(level);
            return level.Pattern == prefix + string.Join(".", Enumerable.Range(level.Level + 2 - display, display)
                .Select(i => $"%{i}")) + suffix;
        }
    }
}
