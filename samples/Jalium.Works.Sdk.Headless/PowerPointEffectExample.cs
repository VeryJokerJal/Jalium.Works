using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;

internal static class PowerPointEffectExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Ellipse, new(44, 26, 102, 70), Fill: "#315AA6");
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [item]);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide], 200, 174));
        var style = SlideShapeEffects.Create(new(Blur: 9, Distance: 6), new("#6476E8", .38, 14),
            new(5, .4, .6), softEdge: 2, depth: new(4));
        var edit = PowerPointSdk.SetShapeEffects(session, slide.Id, item.Id, style, session.GetSnapshot().Revision);
        if (!edit.Changed || !session.Undo() || !session.Redo()) throw new InvalidDataException("Effect undo failed.");
        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var package = new MemoryStream();
            await session.SaveCopyAsync(package, format, cancellationToken: token);
            package.Position = 0;
            await using var copy = await PowerPointSdk.OpenAsync(package, new("shape" + DocumentStore.Extension(format)), token);
            var restored = PowerPointSdk.GetDocument(copy).Slides.Single().Objects.Single();
            if (restored.Effects != style || restored.Effects.Capabilities(restored).PreservedOnly != SlideEffectKind.None)
                throw new InvalidDataException("Shape parameters were not preserved.");
        }
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new PngPageOptions(Dpi: 72, Background: PngBackground.Transparent), cancellationToken: token);
        using var pdf = new MemoryStream();
        await session.ExportWithEnvironmentAsync(pdf, "Shape effects", FixedPageSettings.Capture(), cancellationToken: token);
        if (png.Length < 100 || pdf.Length < 100) throw new InvalidDataException("Shape output is empty.");
        const string original = "<effects xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main'>" +
            "<a:effectLst><a:innerShdw><a:srgbClr val='224466'/></a:innerShdw></a:effectLst></effects>";
        var imported = item with { Effects = new(original) };
        await using var reviewed = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide with { Objects = [imported] }], 200, 174));
        var revision = reviewed.GetSnapshot().Revision;
        var appearance = SlideShapeEffects.Create(shadow: new());
        PowerPointSdk.SetStaticEffectPreview(reviewed, slide.Id, item.Id, appearance, revision);
        using var approved = new MemoryStream();
        await reviewed.SaveCopyAsync(approved, DocumentFormat.Pptx, cancellationToken: token);
        approved.Position = 0;
        await using var restoredPackage = await PowerPointSdk.OpenAsync(approved, new("approved.pptx"), token);
        var effects = PowerPointSdk.GetDocument(restoredPackage).Slides[0].Objects[0].Effects;
        if (effects?.ApprovedPreview != appearance || effects.DrawingXml != imported.Effects.DrawingXml)
            throw new InvalidDataException("The preview must preserve the original DrawingML.");
        Console.WriteLine("WORKS_PPT_EFFECTS_OK");
    }
}
