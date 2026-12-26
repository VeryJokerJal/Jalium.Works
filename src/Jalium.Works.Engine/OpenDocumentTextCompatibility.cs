using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    internal static void Preview(TextDocument document, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (!document.NumberingStyles.IsEmpty || document.Styles?.ParagraphStyles.Any(style => style.NumberingListId.HasValue) == true)
            Loss("EXPORT-ODT-NUMBERING-STYLE", "编号", "ODT 副本将命名模板和段落样式中的编号绑定展开为列表格式。");
        var layouts = document.GetSectionLayouts();
        if (layouts.Any(layout => layout.Decorations is not null || layout.DocumentGrid is not null || layout.LineNumbering is not null))
            Loss("EXPORT-ODT-PAGE-LAYOUT", "版面", "页面装饰、文字网格和行号随原件保留。");
        if (layouts.Any(layout => layout.Page.Gutter > 0))
            Loss("EXPORT-ODT-GUTTER", "版面", "ODT 将装订线折算为生效的页面边距。");
        if (layouts.Zip(layouts.Skip(1)).Any(pair =>
            pair.Second.Start is TextSectionStart.Continuous or TextSectionStart.NextColumn &&
            pair.First.Page == pair.Second.Page &&
            (pair.Second.Start == TextSectionStart.Continuous || SameColumns(pair.First.Columns, pair.Second.Columns)) &&
            NeedsPageStyle(pair.First, pair.Second)))
            Loss("EXPORT-ODT-INPAGE-STYLE", "分节", "同页或同栏分节同时更换页眉页脚或重启页码时，ODT 使用换页连接对应的页样式。Works 中会恢复原分节方式。");
        var declaredBands = document.SectionBreaks.Select(section => section.HeaderFooter).Prepend(document.HeaderFooter);
        if (declaredBands.Any(bands => bands is not null &&
            (!bands.DifferentFirstPage && (bands.FirstHeader is not null || bands.FirstFooter is not null) ||
             !bands.DifferentEvenPages && (bands.EvenHeader is not null || bands.EvenFooter is not null))))
            Loss("EXPORT-ODT-INACTIVE-BANDS", "页眉页脚", "当前停用的备用首页和偶数页内容随原件保留。");
        if (declaredBands.SelectMany(bands => bands?.Bands() ?? [])
            .SelectMany(band => band.ParagraphsForEditing()).Any(paragraph =>
            paragraph.Layout?.Tabs.Any(tab => tab.Alignment is TextTabAlignment.Clear or TextTabAlignment.Number or TextTabAlignment.Bar) == true ||
            paragraph.Parts.Any(part => part.Format is { } format &&
                (format.SnapToGrid is not null || format.Highlight is not null || format.CharacterSpacing is not null ||
                    format.Emphasis is not null || format.Baseline is not null || format.Hidden is not null))))
            Loss("EXPORT-ODT-BAND-FORMAT", "页眉页脚", "ODT 副本会简化部分制表位、字符间距、突出显示、着重号、基线偏移、隐藏和网格对齐。");
        if (document.EditingProtection is { IsActive: true } || !document.EditableRanges.IsEmpty || document.TrackTextRevisions ||
            !document.Revisions.IsEmpty || !document.StructureRevisions.IsEmpty || !document.CommentThreads.IsEmpty)
            Loss("EXPORT-ODT-REVIEW", "审阅", "修订、批注和编辑权限会随源文件保留，ODT 副本写入可编辑文字。");
        if (!document.Figures.IsEmpty || !document.CustomXmlItems.IsEmpty || document.NativeGlossaryXml is not null)
            Loss("EXPORT-ODT-ATTACHMENTS", "附属内容", "浮动图形、自定义数据和原生词汇表需要源文件保留。");
        var noteSettings = document.NoteSettings;
        if (!document.SectionBreaks.IsEmpty && document.Notes.Any(note => (note.Kind == TextNoteKind.Footnote
                ? noteSettings?.FootnoteNumbering : noteSettings?.EndnoteNumbering)?.Restart == TextNoteRestart.EachSection))
            notices.Add(new("EXPORT-ODT-NOTE-RESTART", "脚注与尾注", CompatibilityImpact.Limited,
                "ODT 在其他编辑器中使用连续注释编号。Works 重开时恢复分节编号。"));
        if (noteSettings?.ShowFootnoteSeparator == false && document.Notes.Any(note => note.Kind == TextNoteKind.Footnote))
            notices.Add(new("EXPORT-ODT-NOTE-SEPARATOR", "脚注分隔线", CompatibilityImpact.Limited,
                "ODT 保存隐藏设置。Microsoft Word 重存时可能恢复默认分隔线。"));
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

        bool emphasis = TextCharacterEffects.UsesEmphasis(document.Styles);
        if (emphasis) Loss("EXPORT-ODT-EMPHASIS", "样式", "ODT 副本不保留样式中的文字着重号。");
        foreach (var paragraph in TextNavigation.Story(document))
        {
            if (!emphasis && paragraph.Runs.Any(run => run.Format.Emphasis is not null and not TextEmphasisMark.None))
            {
                emphasis = true;
                Loss("EXPORT-ODT-EMPHASIS", "正文", "ODT 副本保留正文，省略文字着重号。");
            }
            if (paragraph.Runs.Any(run => run.Picture is { Svg: null, AssetId: var asset, Crop: not null } && asset == Guid.Empty))
                Loss("EXPORT-ODT-PICTURE-CROP", "图片", "缺少原图尺寸，百分比裁剪无法写入 ODT。更新图片预览后可保留裁剪。");
            if (!paragraph.Fields.IsEmpty || paragraph.Runs.Any(run => run.Equation is not null || run.ContentControl is not null) ||
                paragraph.Bookmarks.Any(bookmark => bookmark.End is not null && bookmark.TableColumns is null))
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
