using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideAnimationBuildTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";

    [Fact]
    public async Task BatchBuildsKeepNativeParagraphAndChartTargetsAcrossPptxAndJwork()
    {
        var text = TextBox("Plan\n\nDeliver");
        var chart = Chart();
        var slide = Page(text, chart);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        PowerPointSdk.AddAnimationBuild(session, slide.Id, Fade(text, SlideAnimationTrigger.WithPrevious),
            SlideAnimationPartKind.Paragraph, animateBackground: true);
        PowerPointSdk.AddAnimationBuild(session, slide.Id, Fade(chart), SlideAnimationPartKind.ChartSeries, animateBackground: true);
        var effects = PowerPointSdk.GetAnimations(session, slide.Id);
        Assert.Equal(new SlideAnimationPart?[]
        {
            new(SlideAnimationPartKind.ShapeBackground), new(SlideAnimationPartKind.Paragraph), new(SlideAnimationPartKind.Paragraph, 2),
            new(SlideAnimationPartKind.ChartBackground), new(SlideAnimationPartKind.ChartSeries), new(SlideAnimationPartKind.ChartSeries, 1)
        }, effects.Select(effect => effect.Part));
        Assert.True(session.Undo());
        Assert.Equal(effects.Take(3), PowerPointSdk.GetAnimations(session, slide.Id));
        Assert.True(session.Redo());

        foreach (var format in new[] { Engine.DocumentFormat.Pptx, Engine.DocumentFormat.Works })
        {
            using var payload = new MemoryStream();
            await session.SaveCopyAsync(payload, format);
            payload.Position = 0;
            if (format == Engine.DocumentFormat.Pptx)
            {
                using (var native = Pptx.Open(payload, false))
                    Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2010).Validate(native).Select(issue => issue.Description));
                payload.Position = 0;
                using var zip = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true);
                var timing = ReadTiming(zip);
                Assert.Equal("p", (string?)timing.Descendants(P + "bldP").Single().Attribute("build"));
                Assert.Equal("series", (string?)timing.Descendants(A + "bldChart").Single().Attribute("bld"));
                Assert.Equal(["0", "2"], timing.Descendants(P + "pRg").Select(range => (string?)range.Attribute("st")).Distinct());
                Assert.Equal(["0", "1"], timing.Descendants(A + "chart").Select(series => (string?)series.Attribute("seriesIdx")).OfType<string>().Distinct());
                Assert.Contains(timing.Descendants(A + "chart"), target => (string?)target.Attribute("bldStep") == "gridLegend");
                Assert.Contains(timing.Descendants(P + "cond"), condition => (string?)condition.Attribute("evt") == "onBegin");
            }
            payload.Position = 0;
            await using var loaded = await PowerPointSdk.OpenAsync(payload, new("build" + DocumentStore.Extension(format)));
            Assert.Empty(loaded.Compatibility);
            Assert.Equal<SlideAnimation>(effects, PowerPointSdk.GetAnimations(loaded, slide.Id));
            var objects = PowerPointSdk.GetDocument(loaded).Slides[0].Objects;
            Assert.Equal(text.Text, objects[0].Text);
            Assert.Equal(chart.Bounds, objects[1].Bounds);
            Assert.True(chart.Chart!.HasSameData(objects[1].Chart));
        }
    }

    [Fact]
    public async Task AbsoluteFramesBlendIndependentPartsWithoutChangingTheirOwners()
    {
        var text = TextBox("One\nTwo\nThree");
        var chart = Chart();
        SlideAnimationPart first = new(SlideAnimationPartKind.Paragraph);
        SlideAnimationPart second = new(SlideAnimationPartKind.Paragraph, 1);
        SlideAnimationPart series = new(SlideAnimationPartKind.ChartSeries, 1);
        var slide = Page(text, chart) with
        {
            Animations = [
                Fade(text) with { Part = first },
                Fade(chart, SlideAnimationTrigger.WithPrevious) with { Part = series },
                Fade(text, SlideAnimationTrigger.AfterPrevious) with
                {
                    Kind = SlideAnimationKind.Spin, Part = second, RotationDegrees = 120
                }
            ]
        };
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));

        SlideAnimationFrame Frame(long time) => PowerPointSdk.EvaluateAnimations(session, slide.Id, time, [250]);
        var before = Frame(249);
        Assert.Equal(1, before.RemainingClicks);
        Assert.Equal(0, before.Parts[text.Id][first].Opacity);
        Assert.Equal(0, before.Parts[chart.Id][series].Opacity);
        Assert.Empty(before.Opacities);
        var halfway = Frame(450);
        Assert.Equal(.5, halfway.Parts[text.Id][first].Opacity);
        Assert.Equal(.5, halfway.Parts[chart.Id][series].Opacity);
        Assert.Equal(60, Frame(850).Parts[text.Id][second].Transform.RotationDegrees);
        var end = Frame(1050);
        Assert.Equal(0, end.RemainingClicks);
        Assert.Equal(1050, end.CompletionTime);
        Assert.Equal(1, end.Parts[chart.Id][series].Opacity);
        Assert.Empty(end.Transforms);
        Assert.Equal(halfway.Parts[text.Id][first], Frame(450).Parts[text.Id][first]);
        Assert.Same(text, PowerPointSdk.GetDocument(session).Slides[0].Objects[0]);
        Assert.Same(chart, PowerPointSdk.GetDocument(session).Slides[0].Objects[1]);
    }

    [Fact]
    public async Task EditingParagraphsAndSeriesPreservesStableTargetsAndRemainingClickGroup()
    {
        var paragraphs = SlideRichText.FromPlainText("Draft\nReview\nShare");
        var text = TextBox(paragraphs.PlainText) with { RichText = paragraphs };
        var chart = Chart();
        SlideAnimationPart first = new(SlideAnimationPartKind.Paragraph);
        SlideAnimationPart third = new(SlideAnimationPartKind.Paragraph, 2);
        SlideAnimationPart series = new(SlideAnimationPartKind.ChartSeries, 1);
        var slide = Page(text, chart) with
        {
            Animations = [
                Fade(text) with { Part = first },
                Fade(text, SlideAnimationTrigger.WithPrevious) with { Part = third },
                Fade(chart) with { Part = series }
            ]
        };
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        var revisedText = paragraphs with { Paragraphs = paragraphs.Paragraphs.RemoveAt(0) };
        var originalChart = chart.Chart!;
        var revised = slide with
        {
            Objects = [
                text with { Text = revisedText.PlainText, RichText = revisedText },
                chart with { Chart = originalChart with { Series = [originalChart.Series[1], originalChart.Series[0]] } }
            ]
        };
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "change-build-parts", [new SetSlides([revised])]));

        var remaining = PowerPointSdk.GetAnimations(session, slide.Id);
        Assert.Equal(new[] {
            slide.Animations[1] with { Trigger = SlideAnimationTrigger.OnClick, Part = third with { Index = 1 } },
            slide.Animations[2] with { Part = series with { Index = 0 } }
        }, remaining);
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetAnimations(session, slide.Id, [remaining[0] with { Part = third }]));
        Assert.True(session.Undo());
        Assert.Equal(slide.Animations, PowerPointSdk.GetAnimations(session, slide.Id));
    }

    [Fact]
    public void IncomingMorphCarriesHiddenParagraphsThroughoutTheTransition()
    {
        var text = TextBox("First\nSecond");
        var before = Page(text);
        var after = Page(text with { Bounds = text.Bounds with { X = 250 } }) with
        {
            Animations = [Fade(text) with { Part = new(SlideAnimationPartKind.Paragraph, 1) }]
        };
        var incoming = new SlideAnimationPlan(after, 800, 450).Evaluate(0, []);
        var transition = new SlideMorphPlan(before, after);
        foreach (double progress in new[] { .5, 1 })
        {
            var result = transition.Frame(progress, null, incoming.Opacities, nextParts: incoming.Parts);
            var layer = Assert.Single(result.Layers, item => item.Object.Bounds.X == 250);
            Assert.Equal(0, layer.AnimationParts![text.Id][after.Animations[0].Part!.Value].Opacity);
        }
    }

    private static Slide Page(params SlideObject[] shapes) => new(Guid.NewGuid(), "#FFFFFF", [.. shapes]);

    private static SlideObject TextBox(string text) =>
        new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(30, 40, 225, 130), text, Fill: "#DAE7F4");

    private static SlideObject Chart() => new(Guid.NewGuid(), SlideObjectKind.Chart, new(278, 45, 350, 250))
    {
        Chart = new(WorksheetChartKind.Column, "Milestones", ["Plan", "Ship"],
            [new("Budget", [25, 40]), new("Actual", [19, 46])])
    };

    private static SlideAnimation Fade(SlideObject shape, SlideAnimationTrigger trigger = SlideAnimationTrigger.OnClick) =>
        new(Guid.NewGuid(), shape.Id, SlideAnimationKind.FadeIn, trigger, 400);

    private static XElement ReadTiming(ZipArchive zip)
    {
        using var stream = zip.GetEntry("ppt/slides/slide1.xml")!.Open();
        return XElement.Load(stream).Element(P + "timing")!;
    }
}
