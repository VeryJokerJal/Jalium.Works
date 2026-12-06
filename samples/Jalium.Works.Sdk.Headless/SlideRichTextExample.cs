using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideRichTextExample
{
    internal const string Verified = "Reopened editable rich slide text and verified fitted fixed-page output.";

    internal static async Task VerifyAsync(CancellationToken token)
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(32, 30, 185, 30), PointSize: 20);
        var slide = DocumentFactory.CreateSlide() with { Objects = [shape] };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 260, 160));
        var text = new SlideRichText([
            new([new("Milestone "), new("review", new(Bold: true, Color: "#315F8B"))], SpaceAfter: 4),
            new([new("Approval recorded", new(Italic: true))], LeftIndent: 16, FirstLineIndent: -10, Bullet: SlideBulletKind.Character)
        ]);
        var box = new SlideTextBox(4, 3, 4, 3, Fit: SlideTextFit.GrowShape);
        var preview = PowerPointSdk.PreviewTextFit(session, slide.Id, shape.Id, text, box);
        if (preview.HasOverflow || preview.Bounds.Height <= shape.Bounds.Height)
            throw new InvalidDataException("The expanded text frame could not be previewed.");
        PowerPointSdk.SetRichText(session, slide.Id, shape.Id, text, box);
        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format, cancellationToken: token);
            stream.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(stream, new WorksOpenOptions("rich" + DocumentStore.Extension(format)), token);
            var loaded = PowerPointSdk.GetRichText(reopened, slide.Id, shape.Id);
            var frame = PowerPointSdk.GetDocument(reopened).Slides[0].Objects[0];
            if (!reopened.Compatibility.IsEmpty || loaded.PlainText != text.PlainText || loaded.Paragraphs[0].Runs[1].Style?.Bold != true ||
                loaded.Paragraphs[1].Bullet != SlideBulletKind.Character || frame.TextBox != box ||
                Math.Abs(frame.Bounds.Height - preview.Bounds.Height) > .001)
                throw new InvalidDataException("Rich slide text changed on reopen.");
            var layout = await reopened.LayoutAsync(cancellationToken: token);
            if ((await DocumentOutput.FindPdfAsync(layout.FixedPagePdf, "Approval recorded", token)).IsEmpty)
                throw new InvalidDataException("Fitted slide text did not reach the fixed page.");
            using var png = new MemoryStream();
            await reopened.RenderPagePngAsync(png, new PngPageOptions(Dpi: 72), cancellationToken: token);
            if (png.Length < 100) throw new InvalidDataException("Rich slide PNG rendering did not produce a usable image.");
        }
        Console.WriteLine(Verified);
    }
}
