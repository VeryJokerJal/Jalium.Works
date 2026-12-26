using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    internal static void Preview(TextDocument document, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (!document.NumberingStyles.IsEmpty || document.Styles?.ParagraphStyles.Any(style => style.NumberingListId.HasValue) == true)
            Loss("EXPORT-RTF-NUMBERING-STYLE", "编号", "RTF 副本将命名模板和段落样式中的编号绑定展开为列表格式。");
        var sections = document.GetSectionLayouts();
        if (sections.Any(section => section.Decorations is not null || section.DocumentGrid is not null) ||
            document.PageBackgroundColor is not null)
            Loss("EXPORT-RTF-PAGE", "版面", "页面装饰、文字网格与页面底色随原件保留。");
        if (sections.Any(section => section.Page.GutterOnRight != document.Page.GutterOnRight))
            Loss("EXPORT-RTF-GUTTER-SIDE", "版面", "RTF 的装订线方向采用首节设置，各节仍可保留各自的装订线宽度。");
        if (sections.Any(section => section.LineNumbering?.Distance == 0))
            Loss("EXPORT-RTF-LINE-DISTANCE", "行号", "零距离在 RTF 中使用自动行号间距。");
        var localBands = document.SectionBreaks.Select(section => section.HeaderFooter).Prepend(document.HeaderFooter);
        if (localBands.SelectMany(bands => bands?.Bands() ?? []).SelectMany(band => band.ParagraphsForEditing()).Any(paragraph =>
            paragraph.Layout?.Tabs.Any(tab => tab.Alignment == TextTabAlignment.Clear) == true ||
            paragraph.Parts.Any(part => part.Format is { } format &&
                (format.Fonts is not null || format.SnapToGrid is not null || format.Highlight is not null ||
                    format.CharacterSpacing is not null || format.Emphasis is not null || format.Baseline is not null))))
            Loss("EXPORT-RTF-BAND-FORMAT", "页眉页脚", "RTF 副本会简化清除制表位、分文字系统字体、字符间距、突出显示、着重号、基线偏移与网格对齐。");
        if (document.EditingProtection is { IsActive: true } || !document.EditableRanges.IsEmpty || document.TrackTextRevisions ||
            !document.Revisions.IsEmpty || !document.StructureRevisions.IsEmpty || !document.CommentThreads.IsEmpty)
            Loss("EXPORT-RTF-REVIEW", "审阅", "RTF 副本写入可编辑文字。修订记录、批注与编辑权限随源文件保留。");
        if (!document.Notes.IsEmpty || !document.Figures.IsEmpty || !document.CustomXmlItems.IsEmpty ||
            document.NativeGlossaryXml is not null)
            Loss("EXPORT-RTF-OBJECTS", "附属内容", "脚注、尾注、浮动对象、数据绑定和构建基块需要随源文件保留。");
        if (document.TableStyles is not null || document.Tables.Any(table => table.Design is not null))
            Loss("EXPORT-RTF-TABLE-STYLE", "表格", "RTF 副本保留表格结构和直接格式。命名表格样式和条件区域会简化。");
        if (document.Lists.Length > MaximumNativeLists || document.ListStyles.Any(style =>
            style.Levels.Any(level => level.RestartAfterLevel is >= 0)) ||
            document.Lists.Any(list => list.Overrides.Any(level => level.Definition?.RestartAfterLevel is >= 0)))
            Loss("EXPORT-RTF-LIST", "编号", "部分编号层级重启规则和超出 RTF 容量的列表会简化。");
        if (document.Styles is { } styles &&
            (styles.Theme is not null || styles.DefaultCharacterStyleId is not null ||
                styles.Defaults?.Fonts is not null || styles.ParagraphStyles.Any(style => style.Properties?.Fonts is not null) ||
                styles.CharacterStyles.Any(style => style.Properties?.Fonts is not null)))
            Loss("EXPORT-RTF-STYLES", "样式", "RTF 保留基本命名样式和直接格式。主题、分文字系统字体及默认字符样式会简化。");
        bool emphasis = TextCharacterEffects.UsesEmphasis(document.Styles);
        if (emphasis) Loss("EXPORT-RTF-EMPHASIS", "样式", "RTF 副本不保留样式中的文字着重号。");
        foreach (var paragraph in TextNavigation.Story(document))
        {
            if (!paragraph.PhoneticGuides.IsEmpty)
                Loss("EXPORT-RTF-RUBY", "拼音指南", "RTF 副本保留正文，省略上方的注音。");
            if (!emphasis && paragraph.Runs.Any(run => run.Format.Emphasis is not null and not TextEmphasisMark.None))
            {
                emphasis = true;
                Loss("EXPORT-RTF-EMPHASIS", "正文", "RTF 副本保留正文，省略文字着重号。");
            }
            if (paragraph.Fields.Any(field => !CanWriteField(field, paragraph.Links)) ||
                paragraph.Runs.Any(run => run.Equation is not null || run.ContentControl is not null))
                Loss("EXPORT-RTF-INLINE", "正文", "无法映射的域、公式和内容控件写入可读内容。完整对象保存在源文件。");
            if (paragraph.Typography is not null || paragraph.Proofing is not null ||
                paragraph.Layout?.Tabs.Any(tab => tab.Alignment == TextTabAlignment.Clear) == true ||
                paragraph.Runs.Any(run => run.Format.Fonts is not null || run.Format.SnapToGrid is not null))
                Loss("EXPORT-RTF-PARAGRAPH", "段落", "部分文字系统字体、制表位、校对和排版设置需要随源文件保留。");
            if (paragraph.Runs.Any(run => (run.Picture ?? run.ContentControl?.Picture)?.LinkTarget is not null))
                Loss("EXPORT-RTF-PICTURE-LINK", "图片", "RTF 保留已有的图片预览。外部来源随原文件保留。");
            if (paragraph.Runs.Any(run => (run.Picture ?? run.ContentControl?.Picture) is
                { Svg: not null } or { Opacity: < 1 } or { ColorAdjustments.IsIdentity: false }))
                Loss("EXPORT-RTF-PICTURE-APPEARANCE", "图片", "RTF 保留可用的位图预览。SVG 原件、不透明度和色彩设置随源文件保留。");
            if (paragraph.Runs.Any(run => run.Picture is { } picture &&
                (picture.Anchor is not null || picture.Crop is not null || picture.Rotation != 0)))
                Loss("EXPORT-RTF-PICTURE", "图片", "带定位、裁剪或旋转的图片按原始图像行内显示。");
        }

        void Loss(string code, string location, string message)
        {
            if (!notices.Any(item => item.Code == code)) notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, message));
        }
    }
}
