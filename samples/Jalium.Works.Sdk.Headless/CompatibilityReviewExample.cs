using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class CompatibilityReviewExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        const string svg = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 20 20"><style>.x{fill:#246449}</style><rect class="x" width="20" height="20"/></svg>""";
        var asset = SlideVisualAsset.ReadSvg(System.Text.Encoding.UTF8.GetBytes(svg));
        var poster = RasterAsset.Read(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5ioAAAAASUVORK5CYII="));
        var slide = DocumentFactory.CreateSlide();
        await using var draft = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        PowerPointSdk.InsertVisual(draft, slide.Id, asset, poster, new(24, 36, 100, 100), "品牌图标");
        using var source = new MemoryStream();
        await draft.SaveCopyAsync(source, Format.Pptx, cancellationToken: token);
        source.Position = 0;
        await using var document = await PowerPointSdk.OpenAsync(source, new("brand.pptx"), token);
        var report = document.GetCompatibilityReport();
        var location = report.Items.Single(item => item.Notice.Code == "PPT-SVG-PREVIEW").Locations.Single();
        if (!location.CanLocate || location.Target.ContainerId != slide.Id || report.Revision != document.GetSnapshot().Revision)
            throw new InvalidDataException("The SVG warning lost its source location.");
        Guid objectId = location.Target.ObjectId ?? throw new InvalidDataException("Missing SVG ID.");
        var conversion = PowerPointSdk.PreviewPosterConversion(document, slide.Id, objectId)
            ?? throw new InvalidDataException("Missing raster fallback.");
        PowerPointSdk.ConvertToPoster(document, conversion);
        var converted = PowerPointSdk.GetDocument(document).Slides[0].Objects.Single();
        if (converted.Id != objectId || converted.AssetId != poster.Id || converted.Visual is not null)
            throw new InvalidDataException("The conversion changed the object identity or poster.");
        var preflight = document.PreflightSave(Format.Pptx);
        if (preflight.State != SavePreflightState.RequiresConfirmation ||
            !preflight.Notices.Any(notice => notice.Code == "PPT-POSTER-CONVERSION"))
            throw new InvalidDataException("Missing format-loss confirmation for the picture.");
        using var copy = new MemoryStream();
        await document.SaveCopyWithPreflightAsync(copy, preflight, allowLoss: true, cancellationToken: token);
        copy.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(copy, new("brand-compatible.pptx"), token);
        if (PowerPointSdk.GetDocument(reopened).Slides[0].Objects.Single().Visual is not null ||
            !document.Undo() || PowerPointSdk.GetDocument(document).Slides[0].Objects.Single().Visual?.AssetId != asset.Id)
            throw new InvalidDataException("The exported poster or the original vector did not round trip.");
        Console.WriteLine("WORKS_COMPATIBILITY_REVIEW_SDK_OK");
    }
}
