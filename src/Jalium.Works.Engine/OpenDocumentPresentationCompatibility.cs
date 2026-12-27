using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentPresentation
{
    internal static void Preview(PresentationDocument document, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (document.VbaProject is not null) Loss("EXPORT-PPT-VBA", "VBA 项目", "ODP 文件会省略 VBA 项目。");
        if (!document.CommentThreads.IsEmpty) Loss("EXPORT-ODP-COMMENTS", "审阅", "ODP 文件会省略 Works 的线程批注和审阅信息。");
        if (!document.Sections.IsEmpty) Loss("EXPORT-ODP-SECTIONS", "章节", "ODP 文件会保留幻灯片顺序，章节结构仅随源文件保留。");
        if (document.Design is { } design &&
            (design.Masters.Any(master => !master.Placeholders.IsEmpty) || design.Layouts.Any(layout => !layout.Placeholders.IsEmpty) ||
                design.Themes.Any(theme => theme.Colors.Any(color => SlideDesignProjection.DefaultColors.GetValueOrDefault(color.Key) != color.Value))))
            Loss("EXPORT-ODP-DESIGN", "母版与主题", "ODP 将保存解析后的图形和颜色。PowerPoint 的占位符和主题联动关系会简化。");
        if (document.Design?.Themes.Any(theme => !theme.ColorSchemes.IsEmpty) == true)
            Loss("EXPORT-ODP-COLOR-SCHEMES", "主题配色", "ODP 将保存当前应用的颜色。备用配色方案可随 PPTX 或 JWORK 保存。");
        if (document.Design is { } catalog && catalog.Layouts.Length + document.Slides.Where(slide => slide.Design is { ShowMasterArtwork: false })
            .Select(slide => slide.Design!.LayoutId).Distinct().Count() >= MaximumMasters)
            Loss("EXPORT-ODP-MASTER-LIMIT", "母版与主题", "超出 ODP 写入预算的母版图形会作为普通幻灯片对象保存。超出预算的未用母版会省略。");
        if (SlideShapeEffects.MasterArtwork(document).Any(item => item.Effects is { Present: not SlideEffectKind.None }))
            Loss("EXPORT-ODP-MASTER-EFFECTS", "母版与版式", "ODP 会省略母版图形的效果和替代预览。请保留原始文件。");
        if ((document.NotesMaster?.Artwork ?? []).Concat(document.HandoutMaster?.Artwork ?? [])
            .Any(item => item.Crop is not null || item.HasPictureOutline || item.OriginalPictureAssetId is not null))
            Loss("EXPORT-ODP-PRINT-ARTWORK", "打印母版", "母版图片将按原始画幅写入，裁剪、轮廓和附带的原图可能简化。");
        for (int index = 0; index < document.Slides.Length; index++)
        {
            var slide = document.Slides[index];
            string location = $"幻灯片 {index + 1}";
            if (!slide.Animations.IsEmpty || slide.Rehearsal is not null || slide.Transition is { Kind: SlideTransitionKind.Morph } or
                { AdvanceOnClick: true, AdvanceAfterMilliseconds: not null } or { AdvanceOnClick: false, AdvanceAfterMilliseconds: null })
                Loss("EXPORT-ODP-ANIMATION", location, "部分对象动画、平滑切换、排练或点击与计时组合会简化。");
            if (!slide.ReadingOrder.IsEmpty)
                Loss("EXPORT-ODP-READING-ORDER", location, "ODP 文件将按绘制顺序组织对象，自定义阅读顺序会省略。");
            var objects = SlideObjectTree.All(slide.Objects).Concat(slide.InheritedArtwork).ToArray();
            var affected = objects.Where(item => item.Effects is { Present: not SlideEffectKind.None }).ToArray();
            if (affected.Length != 0)
                notices.Add(new("EXPORT-ODP-EFFECTS", location, CompatibilityImpact.PotentialLoss,
                    "ODP 将省略形状效果和替代预览。请保留原始 PPTX 或 JWORK。")
                    { Targets = [.. affected.Select(item => new CompatibilityTarget(slide.Id, item.Id))] });
            if (objects.Any(item => item.Connector is { Start: not null } or { End: not null }))
                Loss("EXPORT-ODP-CONNECTOR-ANCHORS", location, "ODP 副本会解除连接线端点与形状的绑定。");
            if (objects.Any(item => item.Connector is { Kind: not SlideConnectorKind.Straight }))
                Loss("EXPORT-ODP-CONNECTOR-GEOMETRY", location, "ODP 副本将连接线的转折写为端点之间的直线。");
            if (objects.Any(item => item.Kind == SlideObjectKind.Chart || item.Visual?.Kind == SlideVisualKind.Model3D ||
                item.RichText is { EquationCount: > 0 }))
                Loss("EXPORT-ODP-EDITABILITY", location, "图表、三维模型或数学公式将使用可用的标题、预览图或普通文字。");
            var paragraphs = objects.SelectMany(item => (item.RichText?.Paragraphs ?? []).Concat(
                item.Table?.Rows.SelectMany(row => row.Cells).SelectMany(cell => cell.RichText?.Paragraphs ?? []) ?? []));
            if (paragraphs.Any(paragraph => paragraph.Bullet != SlideBulletKind.None &&
                (paragraph.EffectiveListLevel != 0 || paragraph.Bullet == SlideBulletKind.ArabicPeriod && SlideNumbering.OpenDocument(paragraph.Numbering) is null)))
                Loss("EXPORT-ODP-LIST", location, "部分编号样式或嵌套列表将以独立列表保存，保留正文与适用的编号值。");
            if (objects.Any(item => item.Media is { } media && (media.EmbeddedAssetId is null || media.TrimStartMilliseconds != 0 ||
                media.TrimEndMilliseconds != 0 || media.Volume != 1 || media.Loop || media.ShowCaptions)))
                Loss("EXPORT-ODP-MEDIA", location, "外部媒体、裁剪、音量、循环或字幕不能等价保存。符合条件的嵌入媒体仍会写入。");
            if (objects.Any(item => item.Crop is not null || item.HasPictureOutline || item.OriginalPictureAssetId is not null))
                Loss("EXPORT-ODP-PICTURE", location, "图片将按原始画幅写入，裁剪轮廓或附带的压缩前原图仅随源文件保留。");
            if (objects.Any(item => item.ClickAction?.Zoom is not null))
                Loss("EXPORT-ODP-ZOOM", location, "缩放对象将保留为缩略图，可用的目标将保存为普通页链接。过渡与返回设置将省略。");
            if (objects.Any(item => item.ClickAction is { Zoom: null } action && (action.ScreenTip is not null ||
                action.Kind != SlideActionKind.Slide && NavigationAction(action.Kind) is null && !action.TryBrowserTarget(out _))))
                Loss("EXPORT-ODP-ACTION", location, "部分跳转动作、链接地址或屏幕提示无法写入。");
            if (objects.Any(item => item.Hidden && item.Group is not null))
                Loss("EXPORT-ODP-HIDDEN-GROUP", location, "ODP 将组合的隐藏状态应用到各成员的图层。");
            if (objects.Any(item => item.IsDecorative || item.MorphKey is not null))
                Loss("EXPORT-ODP-OBJECT-METADATA", location, "装饰对象标记或平滑切换配对名称将省略。");
            if (objects.Any(item => item.TextBox is { } box && (box.FontScale != 1 || box.LineSpaceReduction != 0 ||
                box.LeftInset < 0 || box.RightInset < 0 || box.TopInset < 0 || box.BottomInset < 0 ||
                box.Direction is not (SlideTextDirection.Horizontal or SlideTextDirection.EastAsianVertical or SlideTextDirection.MongolianVertical) ||
                box.RightToLeftColumns)))
                Loss("EXPORT-ODP-TEXT", location, "部分文字方向、反向分栏、精确缩放、行距压缩或负边距会简化。");
        }

        void Loss(string code, string location, string message) =>
            notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, message));
    }
}
