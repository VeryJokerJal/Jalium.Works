using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static partial class TextHtmlFormat
{
    internal static void Preview(TextDocument document, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var paragraphs = TextNavigation.Story(document).ToArray();

        if (document.Page != new PageSetup() || document.HeaderFooter is not null || !document.SectionBreaks.IsEmpty ||
            document.PageBinding != TextPageBinding.Standard || document.PageDecorations is not null || !document.PagePictures.IsEmpty ||
            document.Columns is not null || document.DocumentGrid is not null || document.LineNumbering is not null ||
            document.FirstPageNumber is not null || document.DefaultTabWidth is not null || document.PunctuationCompression is not null)
            Loss("PAGE", "页面", "HTML 采用连续网页排版。分节、纸张、页眉页脚、水印及物理页图片不会写入。");

        if (paragraphs.Any(paragraph => paragraph.PhoneticGuides.Any(guide =>
            guide.Raise is not null || guide.BasePointSize is not null || guide.Alignment == TextPhoneticAlignment.Right)))
            Loss("RUBY", "拼音指南", "网页按浏览器的排版规则确定注音高度和右对齐效果，Works 会保留右对齐设置。");

        if (document.Styles is not null || !document.NumberingStyles.IsEmpty || document.TableStyles is not null)
            Loss("STYLE", "样式", "支持的格式会转换成网页属性，样式模板、继承关系和主题定义不会写入。");

        if (!document.CommentThreads.IsEmpty || !document.Revisions.IsEmpty || !document.StructureRevisions.IsEmpty || document.TrackTextRevisions)
            Loss("REVIEW", "审阅", "HTML 使用当前正文。批注、待审阅修订和跟踪设置不会写入。");

        if (document.EditingProtection is not null || !document.EditableRanges.IsEmpty)
            Loss("PROTECTION", "编辑限制", "HTML 无法保留 Word 编辑限制及授权区域。");

        if (!document.Notes.IsEmpty || !document.Figures.IsEmpty)
            Loss("OBJECT", "文档对象", "脚注尾注和浮动图形会省略。嵌套表格与可读取的行内图片继续可见。");

        if (document.CustomXmlItems.Length != 0 || document.NativeGlossaryXml is not null)
            Loss("METADATA", "附加数据", "自定义 XML 及快速部件的数据不会写入 HTML。");

        if (!document.FieldSpans.IsEmpty || paragraphs.Any(paragraph => !paragraph.Fields.IsEmpty ||
            paragraph.Runs.Any(run => run.ContentControl is not null || run.Equation is not null)))
            Loss("FIELD", "域、控件与公式", "域、内容控件和公式会写为当前显示文字，原编辑结构与数据绑定会省略。");

        if (paragraphs.Any(paragraph => paragraph.Bookmarks.Any(bookmark =>
                bookmark.TableColumns is null && (bookmark.Length != 0 || bookmark.End is not null)) ||
            paragraph.Links.Any(link => link.ScreenTip is not null || link.TargetAnchor is not null ||
                link.Kind == TextLinkKind.External && !CanUseExternalLink(link.Target))))
            Loss("NAVIGATION", "书签与链接", "书签范围将转换为网页定位点。超链接的专用提示及无法写入网页的地址会省略。");

        if (paragraphs.Any(paragraph => paragraph.OutlineLevel > 6 || paragraph.Proofing is not null ||
            paragraph.Typography is not null || paragraph.Layout is { Tabs.IsEmpty: false } ||
            paragraph.Layout?.LineSpacing?.Rule == TextLineSpacingRule.AtLeast ||
            paragraph.Pagination is { } pagination && (pagination.WidowControl.HasValue || pagination.KeepTogether.HasValue || pagination.KeepWithNext.HasValue) ||
            paragraph.Text.IndexOfAny([TextParagraphPagination.PageBreak, TextColumnLayout.Break]) >= 0 ||
            paragraph.Runs.Any(run => run.Format.Hidden == true || run.Format.Fonts is not null ||
                run.Format.Font is { } font && !CanUseFamily(font))))
            Loss("TEXT", "正文排版", "隐文、校对标记、高级分页、制表位和部分字体声明会省略。行内分页符及分栏符会显示为换行。");

        if (paragraphs.SelectMany(paragraph => paragraph.Runs).Any(run => run.Picture is { } image &&
            (!document.Assets.ContainsKey(image.AssetId) || image.LinkTarget is not null || image.Svg is not null ||
                image.Crop is not null || image.Rotation != 0 || image.Opacity is not null || image.ColorAdjustments is not null ||
                image.Anchor is not null)))
            Loss("IMAGE", "图片", "图片采用已有栅格内容或替代文字。裁剪、旋转、环绕、图像调整及原图链接会省略。");

        if (document.Tables.Any(table => table.FloatingPosition is not null || table.Design is not null ||
            table.CellMargins is not null || table.PreferredWidth is not null ||
            table.ColumnWidths.Any(width => width > 1200) || table.Rows.Any(row => row.Borders is not null ||
                row.KeepTogether is not null || row.CellMargins is not null || row.Cells.Any(cell => cell.Borders is not null ||
                    cell.VerticalAlignment != TextTableVerticalAlignment.Top || cell.Margins is not null || cell.PreferredWidth is not null))))
            Loss("TABLE", "表格", "表格保留单元格、宽度、合并和嵌套位置。自定义边线、浮动位置及部分单元格属性会转换。");

        if (document.ListStyles.SelectMany(style => style.Levels).Concat(document.Lists.SelectMany(list =>
                list.Overrides.Where(level => level.Definition is not null).Select(level => level.Definition!))).Any(level =>
            level.PictureBullet is not null || level.Format == TextListFormat.Bullet && level.Pattern is not ("•" or "○" or "▪") ||
            level.Format is not (TextListFormat.None or TextListFormat.Bullet) && level.Pattern != $"%{level.Level + 1}."))
            Loss("LIST", "列表", "自定义图形和编号样式使用可见的文字标签。普通网页列表保留可编辑编号。");

        void Loss(string suffix, string location, string message) =>
            notices.Add(new("EXPORT-HTML-" + suffix, location, CompatibilityImpact.PotentialLoss, message));
    }
}
