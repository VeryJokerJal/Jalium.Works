using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideAccessibilityExample
{
    internal const string Verified = "Reopened PPTX reading order and decorative objects without changing slide layering.";

    internal static async Task VerifyAsync(CancellationToken token)
    {
        var title = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(60, 40, 360, 90), "Delivery plan");
        var figure = new SlideObject(Guid.NewGuid(), SlideObjectKind.Ellipse, new(140, 90, 100, 100), Fill: "#52A795");
        var background = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(80, 185, 370, 5), Fill: "#347861");
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [title, figure, background]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        PowerPointSdk.SetReadingOrder(session, slide.Id, [figure.Id, title.Id, background.Id]);
        PowerPointSdk.SetObjectAccessibility(session, slide.Id, figure.Id, "A green marker identifies the launch date", false);
        PowerPointSdk.SetObjectAccessibility(session, slide.Id, background.Id, "", true);
        using var pptx = new MemoryStream();
        await session.SaveCopyAsync(pptx, DocumentFormat.Pptx, cancellationToken: token);
        pptx.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(pptx, new WorksOpenOptions("ordered.pptx"), token);
        var layout = await reopened.LayoutAsync(cancellationToken: token);
        var tree = WorksLayout.GetAccessibilityTree(layout, 1, layout.Pages[0].Bounds);
        if (!tree.Children.Select(item => item.Id).SequenceEqual([figure.Id, title.Id]) ||
            tree.Children[0].Name != "A green marker identifies the launch date" ||
            !PowerPointSdk.GetDocument(reopened).Slides[0].Objects.Select(item => item.Id).SequenceEqual([title.Id, figure.Id, background.Id]) ||
            PowerPointSdk.GetReadingOrder(reopened, slide.Id, includeDecorative: true)[2].IsDecorative != true)
            throw new InvalidDataException("The presentation's accessible order or paint order changed on reopen.");
        Console.WriteLine(Verified);
    }
}
