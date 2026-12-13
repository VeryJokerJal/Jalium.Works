#if WORKS_VERIFY_EDITOR_LIFETIME
using System.Text;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private async Task VerifyCompatibilityReviewAsync(string profile)
    {
        var opener = DocumentFactory.CreateSlide() with
        {
            Objects = [new(Guid.NewGuid(), SlideObjectKind.Text, new(110, 180, 660, 65), "展览筹备纪要", PointSize: 40, Bold: true)]
        };
        var detail = DocumentFactory.CreateSlide() with
        {
            Background = "#F7F8FC",
            Objects =
            [
                new(Guid.NewGuid(), SlideObjectKind.Text, new(82, 59, 700, 61), "展台设计 · 品牌物料", PointSize: 36, Bold: true),
                new(Guid.NewGuid(), SlideObjectKind.Text, new(82, 426, 700, 38),
                    "展示图用于预览物料配色与比例。", PointSize: 20, Color: "#494863")
            ]
        };
        var artwork = DocumentFactory.CreateSlide() with
        {
            Background = "#242047",
            Objects =
            [
                new(Guid.NewGuid(), SlideObjectKind.Ellipse, new(162, 31, 121, 121), Fill: "#B7A5FF"),
                new(Guid.NewGuid(), SlideObjectKind.Ellipse, new(208, 51, 94, 94), Fill: "#8061EB"),
                new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(40, 50, 87, 4), Fill: "#CCBDFF"),
                new(Guid.NewGuid(), SlideObjectKind.Text, new(39, 66, 124, 60), "展览品牌", PointSize: 23, Color: "#FFFFFF", Bold: true)
            ]
        };

        using var raster = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(new(0, new PresentationDocument(Guid.NewGuid(), [artwork], 340, 182)),
            raster, new(Dpi: 96));
        var poster = RasterAsset.Read(raster.ToArray());
        const string svg = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 340 182"><style>.panel{fill:#242047}</style><rect class="panel" width="340" height="182"/></svg>""";
        var asset = SlideVisualAsset.ReadSvg(Encoding.UTF8.GetBytes(svg));
        string path = Path.Combine(profile, "展台设计.pptx");
        await using (var draft = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [opener, detail])))
        {
            PowerPointSdk.InsertVisual(draft, detail.Id, asset, poster, new(82, 141, 480, 257), "展览品牌");
            await draft.SaveAsync(path);
        }
        await _model.OpenPathAsync(path, remember: false, autoShow: true);
        await WaitAsync(() => _model.ActiveTab is { Editor: PowerPointEditor } tab && tab.Session.Path == path &&
            LifetimePart<WorkButton>(tab.Frame, "PART_CompatibilityReport") is { IsVisible: true }, "compatibility banner");
        var tab = _model.ActiveTab!;
        var editor = (PowerPointEditor)tab.Editor;
        var saved = (PresentationDocument)tab.Session.Snapshot.Document;
        var picture = saved.Slides.Single(slide => slide.Id == detail.Id).Objects.Single(item => item.Visual is not null);
        long revision = tab.Session.Snapshot.Revision;

        _model.HelpCommand.Execute(null);
        await WaitAsync(() => Find<WorkspaceHelpPane>(this, pane =>
            LifetimePart<WorkItemsControl>(pane, "PART_HelpCapabilities") is { Items.Count: > 0 }) is not null,
            "offline help with session capabilities");
        Console.WriteLine("WORKS_COMPATIBILITY_HELP_READY");
        var help = Find<ContentDialog>(this, dialog => dialog.Content is WorkspaceHelpPane)!;
        LifetimePart<Button>(help, "PART_SecondaryButton")!.PerformClick();
        await WaitAsync(() => tab.CompatibilityPane is { IsVisible: true } pane &&
            Find<WorkButton>(pane, button => button.AccessibleName?.StartsWith("第 2 张幻灯片", StringComparison.Ordinal) == true) is not null,
            "location link in compatibility report");

        var review = tab.CompatibilityPane!;
        Find<WorkButton>(review, button => button.AccessibleName?.StartsWith("第 2 张幻灯片", StringComparison.Ordinal) == true)!.PerformClick();
        await WaitAsync(() => editor.CapturePresenceLocation() is RemoteSlidePresence { ObjectIds: [var selected] } location &&
            location.SlideId == detail.Id && selected == picture.Id, "select the affected image on the second slide");
        Console.WriteLine("WORKS_COMPATIBILITY_REPORT_READY");
        var convert = LifetimePart<WorkButton>(review, "PART_ConvertPoster")
            ?? throw new InvalidOperationException("Missing conversion action.");

        var preview = await ShowPreviewAsync();
        Console.WriteLine("WORKS_COMPATIBILITY_PREVIEW_READY");
        LifetimePart<Button>(preview, "PART_SecondaryButton")!.PerformClick();
        await WaitAsync(() => Find<ContentDialog>(this, dialog => dialog.Content is PosterConversionPane) is null,
            "retain the visual without editing");
        if (tab.Session.Snapshot.Revision != revision)
            throw new InvalidOperationException("Retaining the original object wrote a revision.");

        preview = await ShowPreviewAsync();
        LifetimePart<Button>(preview, "PART_CloseButton")!.PerformClick();
        await WaitAsync(() => Find<ContentDialog>(this, dialog => dialog.Content is PosterConversionPane) is null, "cancel conversion");
        if (tab.Session.Snapshot.Revision != revision)
            throw new InvalidOperationException("Canceling conversion wrote a revision.");

        preview = await ShowPreviewAsync();
        LifetimePart<Button>(preview, "PART_PrimaryButton")!.PerformClick();
        await WaitAsync(() => tab.Session.Snapshot.Revision > revision &&
            CurrentPicture().Visual is null && !convert.IsVisible,
            "replace the visual and refresh the report");
        var converted = CurrentPicture();
        var preflight = DocumentStore.PreflightSave(tab.Session, path);
        if (converted.Bounds != picture.Bounds || converted.AssetId != poster.Id ||
            preflight.State != SavePreflightState.RequiresNewDestination ||
            !preflight.Notices.Any(notice => notice.Code == "PPT-POSTER-CONVERSION"))
            throw new InvalidOperationException("Conversion changed the layout, or preflight lost protection for the original.");
        tab.UndoCommand.Execute(null);
        if (CurrentPicture().Visual?.AssetId != asset.Id)
            throw new InvalidOperationException("Undo did not restore the original SVG.");
        Console.WriteLine("WORKS_COMPATIBILITY_REVIEW_DESKTOP_OK");

        SlideObject CurrentPicture() => ((PresentationDocument)tab.Session.Snapshot.Document).Slides
            .Single(slide => slide.Id == detail.Id).Objects.Single(item => item.Id == picture.Id);

        async Task<ContentDialog> ShowPreviewAsync()
        {
            convert.PerformClick();
            await WaitAsync(() => Find<PosterConversionPane>(this, pane =>
                LifetimePart<Image>(pane, "PART_PosterPreview") is { Source: not null }) is not null, "raster preview before confirmation");
            return Find<ContentDialog>(this, dialog => dialog.Content is PosterConversionPane)!;
        }
    }
}
#endif
