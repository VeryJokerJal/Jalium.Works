using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideObjectSelectionTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace Draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";

    [Fact]
    public async Task PptxAndJworkRetainNamesMorphKeysAndIndependentVisibilityInAGroupsHierarchy()
    {
        var title = Text("Overview", 28, 30) with { Name = "Rectangle 1", MorphKey = "start" };
        var back = Text("Costs", 54, 111) with { Name = "成本预测" };
        var front = Text("Risks", 55, 176) with { Name = "Risk notes", Hidden = true };
        var group = Group("Operating plan", back, front) with { Hidden = true };
        var automatic = Text("Prepared for the planning team", 28, 267);
        var slide = Page(title, group, automatic);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        var expected = PowerPointSdk.GetSelectionObjects(session, slide.Id);
        Assert.Equal(new[] { automatic.Id, group.Id, front.Id, back.Id, title.Id }, expected.Select(row => row.Id));
        Assert.True(expected[3].HiddenByAncestor);
        Assert.False(expected[3].Hidden);

        foreach (var format in new[] { Format.Pptx, Format.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            bytes.Position = 0;
            if (format == Format.Pptx)
            {
                using (var native = Pptx.Open(bytes, false))
                    Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(native).Select(error => error.Description));
                bytes.Position = 0;
                using var zip = new ZipArchive(bytes, ZipArchiveMode.Read, leaveOpen: true);
                var names = Entry(zip, "ppt/slides/slide1.xml").Descendants(P + "cNvPr").ToArray();
                Assert.Contains(names, node => (string?)node.Attribute("name") == "!!start");
                Assert.Equal(new[] { "Operating plan", "Risk notes" }, names
                    .Where(node => (string?)node.Attribute("hidden") == "1").Select(node => node.Attribute("name")!.Value));
            }
            bytes.Position = 0;
            await using var loaded = await PowerPointSdk.OpenAsync(bytes, new("selection" + DocumentStore.Extension(format)));
            var objects = PowerPointSdk.GetDocument(loaded).Slides[0].Objects;
            Assert.Equal("Rectangle 1", objects[0].Name);
            Assert.Equal("start", objects[0].MorphKey);
            Assert.Null(objects[2].Name);
            Assert.Equal<SlideSelectionObject>(expected, PowerPointSdk.GetSelectionObjects(loaded, slide.Id));
        }
    }

    [Fact]
    public async Task GroupMemberEditsAreAtomicAndLayerMovesStayWithinEachGroup()
    {
        var background = Text("Backdrop", 33, 17);
        var left = Text("Budget", 54, 94);
        var right = Text("Forecast", 54, 172);
        var group = Group("Quarterly plan", left, right);
        var slide = Page(background, group);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        var initial = session.GetSnapshot();
        Assert.Throws<WorksSdkException>(() =>
            PowerPointSdk.SetObjectProperties(session, slide.Id, left.Id, name: "Invalid move", hidden: true, layerIndex: 2));
        Assert.Equal(initial.Revision, session.GetSnapshot().Revision);

        PowerPointSdk.SetObjectProperties(session, slide.Id, left.Id, "FY28 budget", hidden: true, layerIndex: 1);
        var edited = PowerPointSdk.GetSelectionObjects(session, slide.Id);
        Assert.Equal(new[] { group.Id, left.Id, right.Id, background.Id }, edited.Select(entry => entry.Id));
        Assert.Equal(new SlideSelectionObject(left.Id, group.Id, "FY28 budget", SlideObjectKind.Text, 1, 1, true, false), edited[1]);
        Assert.True(session.Undo());
        Assert.Equal(initial.Document, session.GetSnapshot().Document);
        Assert.True(session.Redo());
        Assert.Equal<SlideSelectionObject>(edited, PowerPointSdk.GetSelectionObjects(session, slide.Id));

        PowerPointSdk.SetObjectProperties(session, slide.Id, group.Id, hidden: true);
        var suppressed = PowerPointSdk.GetSelectionObjects(session, slide.Id);
        Assert.True(suppressed[2].HiddenByAncestor);
        Assert.False(suppressed[2].Hidden);
        PowerPointSdk.SetObjectProperties(session, slide.Id, group.Id, hidden: false);
        var restored = PowerPointSdk.GetSelectionObjects(session, slide.Id);
        Assert.False(restored[2].HiddenByAncestor);
        Assert.True(restored[1].Hidden);
    }

    [Fact]
    public async Task HiddenShapesAndGroupMembersAreExcludedFromHitTestingAndPrintedPdf()
    {
        var visible = Text("Public summary", 30, 25);
        var invisible = Text("Hidden duplicate", 30, 25) with { Hidden = true };
        var member = Text("Internal detail", 32, 140);
        var group = Group("Internal", member) with { Hidden = true };
        var slide = Page(visible, invisible, group);
        var hit = SlideActionHitTest.Find(slide, 75, 54, 4);
        Assert.Equal(visible.Id, hit?.Object.Id);
        Assert.Null(SlideActionHitTest.Find(slide, 75, 160, 4));
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        var pdf = await PowerPointSdk.PreparePrint(session, new()).RenderPdfAsync("Public page");
        using var read = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
        string text = read.GetPage(1).Text;
        Assert.Contains("Public summary", text);
        Assert.DoesNotContain("Hidden duplicate", text);
        Assert.DoesNotContain("Internal detail", text);
        PowerPointSdk.SetObjectProperties(session, slide.Id, group.Id, hidden: false);
        var restored = PowerPointSdk.GetDocument(session).Slides[0];
        Assert.Equal(member.Id, SlideActionHitTest.Find(restored, 75, 160, 4)?.Object.Id);
    }

    [Fact]
    public async Task OdpRetainsTheLabelAndHiddenDisplayLayerOfOrdinaryObjects()
    {
        var visible = Text("Plan", 26, 20) with { Name = "Leadership plan" };
        var hidden = Text("Alternative", 28, 120) with { Name = "Scenario B", Hidden = true };
        var slide = Page(visible, hidden);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, Format.Odp);
        bytes.Position = 0;
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Read, leaveOpen: true))
        {
            var drawing = Assert.Single(Entry(zip, "content.xml").Descendants(Draw + "frame"),
                node => (string?)node.Attribute(Draw + "name") == "Scenario B");
            string? layer = (string?)drawing.Attribute(Draw + "layer");
            Assert.NotNull(layer);
            Assert.Contains(Entry(zip, "styles.xml").Descendants(Draw + "layer"),
                node => (string?)node.Attribute(Draw + "name") == layer && (string?)node.Attribute(Draw + "display") == "none");
        }
        bytes.Position = 0;
        await using var reloaded = await PowerPointSdk.OpenAsync(bytes, new("selection.odp"));
        Assert.Equal<SlideSelectionObject>(PowerPointSdk.GetSelectionObjects(session, slide.Id),
            PowerPointSdk.GetSelectionObjects(reloaded, slide.Id));
    }

    private static Slide Page(params SlideObject[] objects) => new(Guid.NewGuid(), "#FFFFFF", [.. objects]);

    private static SlideObject Text(string content, double x, double y) =>
        new(Guid.NewGuid(), SlideObjectKind.Text, new(x, y, 330, 48), content);

    private static SlideObject Group(string name, params SlideObject[] members)
    {
        var bounds = SlideObjectTree.Frame([.. members]);
        return new(Guid.NewGuid(), SlideObjectKind.Group, bounds) { Group = new(name, bounds, [.. members]) };
    }

    private static XElement Entry(ZipArchive zip, string path)
    {
        using var input = zip.GetEntry(path)!.Open();
        return XElement.Load(input);
    }
}
