using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PresentationListMarkerTests
{
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly SlideBulletAppearance Marker = new(new(new("#A24D35")), new(Ratio: .85), new("Arial"));

    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task AllDrawingMlNumberingSchemesAndIndependentMarkerFieldsRoundTrip(WorksFormat format)
    {
        var schemes = Enum.GetValues<SlideNumberingScheme>();
        var text = new SlideRichText(schemes.Select((scheme, index) => Numbered($"Row {index}", scheme, index % 9, index + 1)
            with { BulletAppearance = Marker }).ToImmutableArray());
        await using var session = Create(text);
        using var buffer = new MemoryStream();
        await session.SaveCopyAsync(buffer, format);
        if (format == WorksFormat.Pptx)
        {
            buffer.Position = 0;
            using (var package = Pptx.Open(buffer, false))
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2021).Validate(package).Select(error => error.Description));
            buffer.Position = 0;
            using var zip = new ZipArchive(buffer, ZipArchiveMode.Read, leaveOpen: true);
            using var part = zip.GetEntry("ppt/slides/slide1.xml")!.Open();
            var native = XDocument.Load(part).Descendants(A + "buAutoNum").Select(node => (string?)node.Attribute("type")).ToArray();
            Assert.Equal(41, native.Distinct().Count());
            Assert.Contains("romanUcParenBoth", native);
            Assert.Contains("thaiNumParenBoth", native);
            Assert.Contains("ea1JpnChsDbPeriod", native);
        }
        buffer.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(buffer, new("lists" + DocumentStore.Extension(format)));
        var actual = Assert.Single(PowerPointSdk.GetDocument(reopened).Slides[0].Objects).RichText!.Paragraphs;
        Assert.Equal(schemes, actual.Select(paragraph => paragraph.Numbering));
        Assert.Equal(Enumerable.Range(0, 41).Select(index => index % 9), actual.Select(paragraph => paragraph.ListLevel));
        for (int index = 0; index < actual.Length; index++)
        {
            Assert.Equal($"Row {index}", actual[index].PlainText);
            Assert.Equal(index + 1, actual[index].StartAt);
            Assert.Equal(Marker, actual[index].BulletAppearance);
        }
    }

    [Fact]
    public async Task NativeShapeListStyleRestartsOnceAndRetainsItsNestedLevel()
    {
        await using var session = Create(SlideRichText.FromPlainText("First\nChild\nNext\nLast"));
        using var buffer = new MemoryStream();
        await session.SaveCopyAsync(buffer, WorksFormat.Pptx);
        buffer.Position = 0;
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true))
        {
            const string path = "ppt/slides/slide1.xml";
            var part = zip.GetEntry(path)!;
            XDocument file;
            using (var original = part.Open()) file = XDocument.Load(original);
            var body = Assert.Single(file.Descendants(P + "txBody"));
            var list = body.Element(A + "lstStyle")!;
            list.Add(new XElement(A + "lvl1pPr",
                    new XElement(A + "buAutoNum", new XAttribute("type", "alphaLcParenR"), new XAttribute("startAt", 3))),
                new XElement(A + "lvl2pPr",
                    new XElement(A + "buAutoNum", new XAttribute("type", "romanLcPeriod"), new XAttribute("startAt", 4))));
            var paragraphs = body.Elements(A + "p").ToArray();
            paragraphs[1].Element(A + "pPr")!.SetAttributeValue("lvl", 1);
            part.Delete();
            using var updated = zip.CreateEntry(path).Open();
            file.Save(updated);
        }
        buffer.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(buffer, new("inherited-sequence.pptx"));
        var item = Assert.Single(PowerPointSdk.GetDocument(reopened).Slides[0].Objects);
        var markers = Measure(item);
        Assert.Equal(["c)", "iv.", "d)", "e)"], markers.Select(entry => entry.Text));
        Assert.Equal(1, item.RichText!.Paragraphs[1].ListLevel);
        Assert.Null(item.RichText.Paragraphs[2].StartAt);
    }

    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task MarkerFieldsFollowDifferentLayersAndLocalFollowTextSurvivesMasterEdits(WorksFormat format)
    {
        await using var source = PowerPointSdk.Create();
        var catalog = PowerPointSdk.CreateDesign(source);
        var master = catalog.Masters[0];
        var layout = catalog.Layouts[1];
        var inherited = new SlideParagraphFormatting(Bullet: new(SlideBulletKind.ArabicPeriod, StartAt: 4)
        {
            Numbering = SlideNumberingScheme.UpperRomanPeriod
        })
        {
            BulletAppearance = new(new(new("#A24D35")), new(Ratio: .75), new("Arial"))
        };
        var styles = ImmutableDictionary<int, SlideParagraphFormatting>.Empty.Add(0, inherited);
        master = master with { BodyStyle = new() { Paragraphs = styles } };
        var definition = layout.Placeholders.Single(value => value.Index == 1);
        layout = layout with { Placeholders = layout.Placeholders.Replace(definition, definition with
        {
            Formatting = definition.Formatting with { Paragraphs = styles.SetItem(0,
                new SlideParagraphFormatting { BulletAppearance = new(Font: new("Courier New")) }) }
        }) };
        PowerPointSdk.SetDesign(source, catalog with { Masters = [master], Layouts = [layout] }, layout.Id);
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(40, 70, 480, 360), PointSize: 24)
        {
            Design = new(1, "obj", SlideInheritedFormatting.All) { TextBody = new() }
        };
        var first = new SlideRichParagraph([new("First", new(24, "#214A65"))]) { Placeholder = new(0) };
        var local = first with
        {
            Runs = [new("Second", new(24, "#214A65"))],
            Placeholder = new(0, new SlideParagraphFormatting { BulletAppearance = new(Color: new(), Size: new(Points: 13)) })
        };
        shape = shape.WithRichText(new([first, local]));
        Apply(source, new SetSlides([new Slide(Guid.NewGuid(), null, [shape]) { Design = new(layout.Id) }]));
        using var buffer = new MemoryStream();
        await source.SaveCopyAsync(buffer, format);
        buffer.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(buffer, new("list-master" + DocumentStore.Extension(format)));
        var prior = Measure(PowerPointSdk.GetDocument(reopened).Slides[0].Objects[0]);
        Assert.Equal(["IV.", "V."], prior.Select(entry => entry.Text));
        Assert.Equal(18, prior[0].Style!.PointSize);
        Assert.Equal("#A24D35", prior[0].Style!.Color);
        Assert.Equal("#214A65", prior[1].Style!.Color);
        Assert.Equal(13, prior[1].Style!.PointSize);
        Assert.All(prior, entry => Assert.Equal("Courier New", entry.Style!.LatinFont));

        var design = PowerPointSdk.GetDesign(reopened)!;
        var originalMaster = Assert.Single(design.Masters);
        var amended = originalMaster with { BodyStyle = originalMaster.BodyStyle! with
        {
            Paragraphs = styles.SetItem(0, inherited with
            {
                Bullet = inherited.Bullet! with { StartAt = 6 },
                BulletAppearance = new(new(new("#12759C")), new(Points: 20), new("Calibri"))
            })
        } };
        Assert.True(PowerPointSdk.SetDesign(reopened, design with { Masters = [amended] }).Changed);
        var after = Measure(PowerPointSdk.GetDocument(reopened).Slides[0].Objects[0]);
        Assert.Equal(["VI.", "VII."], after.Select(entry => entry.Text));
        Assert.Equal("#12759C", after[0].Style!.Color);
        Assert.Equal(20, after[0].Style!.PointSize);
        Assert.Equal(13, after[1].Style!.PointSize);
        Assert.Equal("#214A65", after[1].Style!.Color);
        Assert.All(after, entry => Assert.Equal("Courier New", entry.Style!.LatinFont));
    }

    [Fact]
    public async Task OpenDocumentKeepsRepresentableNumberingAndMarkerAppearance()
    {
        var paragraph = Numbered("Planning", SlideNumberingScheme.UpperRomanParentheses, start: 4)
            with { BulletAppearance = Marker };
        await using var session = Create(new([paragraph]));
        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, WorksFormat.Odp);
        saved.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(saved, new("styled-list.odp"));
        var first = Assert.Single(Assert.Single(PowerPointSdk.GetDocument(opened).Slides[0].Objects).RichText!.Paragraphs);
        Assert.Equal(paragraph.Numbering, first.Numbering);
        Assert.Equal(4, first.StartAt);
        Assert.Equal(Marker, first.BulletAppearance);
    }

    private static SlideRichParagraph Numbered(string content, SlideNumberingScheme scheme, int level = 0, int? start = null) =>
        new([new(content)], Bullet: SlideBulletKind.ArabicPeriod, StartAt: start) { Numbering = scheme, ListLevel = level };

    private static WorksSession Create(SlideRichText text)
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(15, 25, 780, 480)).WithRichText(text);
        return PowerPointSdk.FromDocument(new(Guid.NewGuid(), [new Slide(Guid.NewGuid(), null, [shape])]));
    }

    private static (string Text, SlideRunStyle? Style)[] Measure(SlideObject shape)
    {
        var layout = SlideRichTextLayout.Layout(shape, shape.TextBox ?? SlideTextBox.DefaultFor(shape.Kind), shape.RichText!,
            (runs, _) => new SlideTextMeasurement<(string, SlideRunStyle?)>((string.Concat(runs.Select(run => run.Text)),
                runs.FirstOrDefault()?.Style), 20, 10, 16));
        return layout.Lines.Where((_, index) => index % 2 == 0).Select(line => line.Measure.Content).ToArray();
    }

    private static EditResult Apply(WorksSession session, DocumentEdit edit) => session.ApplyCommands(new(session.DocumentId,
        session.GetSnapshot().Revision, Guid.NewGuid(), "test", [edit]));
}
