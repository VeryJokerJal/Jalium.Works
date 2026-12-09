using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideAnimationBuildExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var agenda = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(46, 52, 240, 140), "Discover\nDesign\nDeliver");
        var chart = new SlideObject(Guid.NewGuid(), SlideObjectKind.Chart, new(308, 45, 390, 280))
        {
            Chart = new(WorksheetChartKind.Column, "Projects", ["Spring", "Summer"], [new("Proposed", [8, 11]), new("Completed", [6, 9])])
        };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [agenda, chart]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));

        var fade = new SlideAnimation(Guid.NewGuid(), agenda.Id, SlideAnimationKind.FadeIn, SlideAnimationTrigger.OnClick, 500);
        PowerPointSdk.AddAnimationBuild(session, slide.Id, fade, SlideAnimationPartKind.Paragraph);
        PowerPointSdk.AddAnimationBuild(session, slide.Id, fade with { ObjectId = chart.Id }, SlideAnimationPartKind.ChartSeries);
        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format, cancellationToken: token);
            data.Position = 0;
            await using var restored = await PowerPointSdk.OpenAsync(data, new("agenda" + DocumentStore.Extension(format)), token);
            var frame = PowerPointSdk.EvaluateAnimations(restored, slide.Id, 1970, [100, 640, 1200, 1720]);
            if (frame.Parts[agenda.Id][new(SlideAnimationPartKind.Paragraph, 2)].Opacity != 1 ||
                frame.Parts[chart.Id][new(SlideAnimationPartKind.ChartSeries, 0)].Opacity != .5 ||
                frame.Parts[chart.Id][new(SlideAnimationPartKind.ChartSeries, 1)].Opacity != 0)
                throw new InvalidDataException("The paragraph or chart series build changed during round-trip.");
        }
        Console.WriteLine("Verified editable PPTX and JWORK paragraph and chart series builds.");
    }
}
