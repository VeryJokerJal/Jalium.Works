using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorkFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SlideAccessibilityTests
{
    [Fact]
    public async Task AuthoredOrderAndDecorativeSemanticsDoNotChangePaintingOrHitTesting()
    {
        var slide = CreateSlide();
        var (title, chart, decoration) = (slide.Objects[0], slide.Objects[1], slide.Objects[2]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        using var before = new MemoryStream();
        await session.RenderPagePngAsync(before, new PngPageOptions(Dpi: 72));

        var order = PowerPointSdk.SetReadingOrder(session, slide.Id, [chart.Id, decoration.Id, title.Id]);
        Assert.True(order.Changed);
        var alt = PowerPointSdk.SetObjectAccessibility(session, slide.Id, chart.Id, "Quarterly totals", false, order.Revision);
        var hide = PowerPointSdk.SetObjectAccessibility(session, slide.Id, decoration.Id, "", true, alt.Revision);
        var layout = await session.LayoutAsync(hide.Revision);
        var tree = WorksLayout.GetAccessibilityTree(layout, 1, layout.Pages[0].Bounds, chart.Id);
        Assert.Equal(new[] { chart.Id, title.Id }, tree.Children.Select(child => child.Id).ToArray());
        Assert.True(tree.Children[0].IsFocused);
        Assert.Equal("Quarterly totals", tree.Children[0].Name);
        Assert.Contains(layout.Pages[0].Content, node => node.Role == LayoutRole.Text && node.Label == "Private-decorative");
        Assert.DoesNotContain(tree.Children, node => node.Name.Contains("Private-decorative", StringComparison.Ordinal));
        Assert.Equal(decoration.Id, WorksLayout.HitTest(layout, 1, new LayoutPoint(93, 85))[0].ObjectId);
        Assert.Equal(new[] { title.Id, chart.Id, decoration.Id }, PowerPointSdk.GetDocument(session).Slides[0].Objects.Select(item => item.Id).ToArray());

        using var after = new MemoryStream();
        await session.RenderPagePngAsync(after, new PngPageOptions(Dpi: 72), hide.Revision);
        Assert.Equal(before.ToArray(), after.ToArray());

        var differences = PowerPointSdk.CompareRevisions(session, 0, hide.Revision);
        Assert.Contains(differences.Objects, change => change.Id == chart.Id && change.Before!.Layer == change.After!.Layer &&
            change.Before.ReadingIndex != change.After.ReadingIndex);
        session.Undo();
        Assert.Contains(PowerPointSdk.GetReadingOrder(session, slide.Id), item => item.Id == decoration.Id);
    }

    [Theory]
    [InlineData(WorkFormat.Pptx)]
    [InlineData(WorkFormat.Works)]
    public async Task NativeAndJworkKeepDescriptionsDecorationAndIndependentOrder(WorkFormat format)
    {
        var slide = CreateSlide();
        var (title, chart, decoration) = (slide.Objects[0], slide.Objects[1], slide.Objects[2]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        PowerPointSdk.SetReadingOrder(session, slide.Id, [chart.Id, title.Id, decoration.Id]);
        PowerPointSdk.SetObjectAccessibility(session, slide.Id, chart.Id, "Quarterly totals", false);
        PowerPointSdk.SetObjectAccessibility(session, slide.Id, decoration.Id, "", true);
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, format);
        if (format == WorkFormat.Pptx)
        {
            bytes.Position = 0;
            using (var native = Pptx.Open(bytes, false))
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native).Select(issue => issue.Description));
            bytes.Position = 0;
            using var zip = new ZipArchive(bytes, ZipArchiveMode.Read, leaveOpen: true);
            using var xml = zip.GetEntry("ppt/slides/slide1.xml")!.Open();
            var marked = XDocument.Load(xml);
            XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
            XNamespace adec = "http://schemas.microsoft.com/office/drawing/2017/decorative";
            var shapes = marked.Descendants(p + "cNvPr").Where(node => (string?)node.Attribute("id") is "2" or "3" or "4").ToArray();
            Assert.Equal(new[] { "2", "3", "4" }, shapes.Select(node => (string?)node.Attribute("id")).ToArray());
            Assert.Equal("Quarterly totals", (string?)shapes[1].Attribute("descr"));
            Assert.Equal("1", (string?)shapes[2].Descendants(adec + "decorative").Single().Attribute("val"));
            var extension = marked.Descendants().Single(node => node.Name.LocalName == "readingOrder");
            Assert.Equal(new[] { "3", "2", "4" }, extension.Elements().Select(node => (string?)node.Attribute("spid")).ToArray());
        }
        bytes.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(bytes, new(format == WorkFormat.Pptx ? "test.pptx" : "test.jwork"));
        var objects = PowerPointSdk.GetReadingOrder(reopened, slide.Id, includeDecorative: true);
        Assert.Equal(new[] { chart.Id, title.Id, decoration.Id }, objects.Select(item => item.Id).ToArray());
        Assert.True(objects[2].IsDecorative);
        Assert.Equal("Quarterly totals", objects[0].AlternateText);
        Assert.Equal(new[] { title.Id, chart.Id, decoration.Id }, PowerPointSdk.GetDocument(reopened).Slides[0].Objects.Select(item => item.Id).ToArray());
    }

    [Fact]
    public async Task InvalidOrderAndDuplicateIdsCannotChangeTheRevision()
    {
        var slide = CreateSlide();
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        var objects = slide.Objects;
        Assert.Throws<ArgumentException>(() => PowerPointSdk.SetReadingOrder(session, slide.Id,
            [objects[0].Id, objects[0].Id, objects[2].Id]));
        Assert.Throws<ArgumentException>(() => PowerPointSdk.SetObjectAccessibility(session, slide.Id, objects[1].Id, "unwritable\u0001", false));
        Assert.Equal(0, session.GetSnapshot().Revision);
    }

    private static Slide CreateSlide()
    {
        var title = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(40, 30, 400, 60), "Project title");
        var chart = new SlideObject(Guid.NewGuid(), SlideObjectKind.Chart, new(135, 130, 520, 285))
        {
            Chart = new(WorksheetChartKind.Column, "Delivery", ["One", "Two"], [new("Total", [25, 80])])
        };
        // Leave room for the marker at both Segoe UI and the wider Linux fallback metrics.
        var decorative = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(81, 70, 220, 50), "Private-decorative",
            PointSize: 18, Fill: "#BFD7B3");
        return new(Guid.NewGuid(), "#FFFFFF", [title, chart, decorative]);
    }
}
