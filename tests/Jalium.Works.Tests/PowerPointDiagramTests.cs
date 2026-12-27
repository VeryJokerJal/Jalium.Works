using System.Collections.Immutable;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using NativePresentation = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class PowerPointDiagramTests
{
    private static readonly LogicalBounds Frame = new(20, 16, 650, 336);
    private static Slide Page() => new(Guid.NewGuid(), "#FFFFFF", []);

    private static SlideDiagram Example(SlideDiagramLayout layout = SlideDiagramLayout.Hierarchy)
    {
        var root = new SlideDiagramNode(Guid.NewGuid(), "产品发布");
        var first = new SlideDiagramNode(Guid.NewGuid(), "研究", root.Id);
        var next = new SlideDiagramNode(Guid.NewGuid(), "设计", root.Id);
        return new(layout, [root, first, new(Guid.NewGuid(), "用户走访", first.Id),
            new(Guid.NewGuid(), "概念验证", first.Id), next, new(Guid.NewGuid(), "研发", root.Id)]);
    }

    [Fact]
    public async Task EditsPromoteChildrenReflowAndUndoAsOneRevision()
    {
        var page = Page();
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [page]));
        var diagram = Example();
        var nodes = diagram.Nodes;
        Guid shape = PowerPointSdk.CreateDiagram(session, page.Id, Frame, diagram, expectedRevision: 0);
        var initial = PowerPointSdk.GetDocument(session).Slides[0].Objects.Single();
        var before = initial.Group!.Children.Single(n => n.Id == nodes[4].Id);
        var inserted = new SlideDiagramNode(Guid.NewGuid(), "市场", nodes[0].Id);
        var revised = diagram.Rename(nodes[0].Id, "季度计划").Remove(nodes[1].Id).Insert(inserted, nodes[4].Id);
        Assert.True(PowerPointSdk.SetDiagram(session, page.Id, shape, revised, 1).Changed);
        Assert.Equal(2, session.GetSnapshot().Revision);
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetDiagram(session, page.Id, shape, diagram, 1));
        var changed = PowerPointSdk.GetDocument(session).Slides[0].Objects.Single();
        Assert.Equal(Frame, changed.Bounds);
        Assert.NotEqual(before.Bounds, changed.Group!.Children.Single(n => n.Id == nodes[4].Id).Bounds);
        Assert.Equal(nodes[0].Id, revised.Nodes[1].ParentId);
        Assert.Equal(nodes[0].Id, revised.Nodes[2].ParentId);
        Assert.Equal("市场", revised.Nodes[^2].Text);
        Assert.Equal(5, changed.Group.Children.Count(child => child.Connector is not null));
        Assert.DoesNotContain(changed.Group.Children, child => child.Id == nodes[1].Id || child.Connector?.Start?.ShapeId == nodes[1].Id);
        Assert.True(session.Undo());
        Assert.Equal(nodes.ToArray(), PowerPointSdk.GetDiagram(session, page.Id, shape).Nodes.ToArray());
        Assert.True(session.Redo());
        Assert.Equal(revised.Nodes.ToArray(), PowerPointSdk.GetDiagram(session, page.Id, shape).Nodes.ToArray());
        Assert.False(PowerPointSdk.SetDiagram(session, page.Id, shape, revised).Changed);
    }

    [Fact]
    public void SubtreesTravelTogetherAndInvalidOutlinesCannotBecomeDrawings()
    {
        var diagram = Example();
        var n = diagram.Nodes;
        var moved = diagram.Move(n[1].Id, n[4].Id);
        Assert.Equal(3, moved.DepthOf(n[2].Id));
        Assert.Equal(new[] { n[0].Id, n[4].Id, n[1].Id, n[2].Id, n[3].Id, n[5].Id }, moved.Nodes.Select(node => node.Id));
        Assert.Equal(2, moved.Remove(n[4].Id, includeDescendants: true).Nodes.Length);
        Assert.Throws<InvalidDataException>(() => diagram.Move(n[1].Id, n[2].Id));
        Assert.Throws<InvalidDataException>(() => diagram.Insert(n[0]));
        Assert.Throws<InvalidDataException>(() => diagram.Remove(n[0].Id, true));
        Assert.Throws<InvalidDataException>(() => diagram.Rename(n[0].Id, "\0invalid"));
        Assert.Throws<InvalidDataException>(() => diagram.Insert(new(Guid.NewGuid(), new string('X', 4097))));
        Assert.Throws<InvalidDataException>(() => (diagram with { Nodes = [n[2], n[1]] }).Validate());
        Assert.Throws<InvalidDataException>(() => (diagram with { Layout = (SlideDiagramLayout)999 }).Validate());
        Assert.Throws<InvalidDataException>(() => diagram.ToShape(n[0].Id, Frame));
    }

    [Theory]
    [InlineData(SlideDiagramLayout.Hierarchy, 5)]
    [InlineData(SlideDiagramLayout.HorizontalTree, 5)]
    [InlineData(SlideDiagramLayout.Process, 5)]
    [InlineData(SlideDiagramLayout.Cycle, 6)]
    [InlineData(SlideDiagramLayout.Grid, 0)]
    public async Task LayoutAndAnchorsSurviveBothFormatsAndDuplicateSlides(SlideDiagramLayout layout, int edgeCount)
    {
        var page = Page();
        var diagram = Example(layout);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [page]));
        Guid groupId = PowerPointSdk.CreateDiagram(session, page.Id, Frame, diagram, "发布流程");
        PowerPointSdk.DuplicateSlide(session, page.Id, Guid.NewGuid());
        foreach (var format in new[] { Engine.DocumentFormat.Pptx, Engine.DocumentFormat.Works })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format);
            if (format == Engine.DocumentFormat.Pptx) Validate(output);
            output.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(output, new("diagram" + DocumentStore.Extension(format)));
            var pages = PowerPointSdk.GetDocument(reopened).Slides;
            Assert.Equal(2, pages.Length);
            Assert.Equal(diagram.Nodes.ToArray(), PowerPointSdk.GetDiagram(reopened, page.Id, groupId).Nodes.ToArray());
            var allIds = new HashSet<Guid>();
            foreach (var copy in pages)
            {
                var item = Assert.Single(copy.Objects);
                var model = SlideDiagram.FromShape(item);
                Assert.Equal(layout, model.Layout);
                Assert.Equal(diagram.Nodes.Select(node => node.Text), model.Nodes.Select(node => node.Text));
                Assert.Equal(model.Nodes[1].Id, model.Nodes[3].ParentId);
                var members = item.Group!.Children;
                Assert.All(members, member => Assert.True(allIds.Add(member.Id)));
                var anchors = members.Where(node => node.Connector is null).ToDictionary(node => node.Id);
                Assert.Equal(edgeCount, members.Length - anchors.Count);
                foreach (var line in members.Where(node => node.Connector is not null))
                {
                    var connection = line.Connector!;
                    var (a, b) = SlideConnectorGeometry.GetEndpoints(line);
                    Check(a, connection.Start!);
                    Check(b, connection.End!);
                    void Check(SlideConnectorPoint point, SlideConnectorAnchor anchor)
                    {
                        var site = SlideConnectorGeometry.GetConnectionSites(anchors[anchor.ShapeId])[anchor.Site];
                        Assert.InRange(Math.Abs(site.X - point.X), 0, .001);
                        Assert.InRange(Math.Abs(site.Y - point.Y), 0, .001);
                    }
                }
            }
        }
    }

    [Fact]
    public void EveryLayoutKeepsDenseAndSingleNodeOutlinesInsideTheFrameWithoutOverlap()
    {
        foreach (var layout in Enum.GetValues<SlideDiagramLayout>())
        foreach (int size in new[] { 1, 2, 3, 5, 13, 64, 256 })
        foreach (var frame in new[] { Frame, new LogicalBounds(8, 5, 218, 466) })
        {
            var nodes = Enumerable.Range(1, size).Select(value => new SlideDiagramNode(Guid.NewGuid(), value.ToString())).ToImmutableArray();
            var shape = new SlideDiagram(layout, nodes).ToShape(Guid.NewGuid(), frame);
            var boxes = shape.Group!.Children.Where(child => child.Connector is null).Select(child => child.Bounds).ToArray();
            for (int i = 0; i < boxes.Length; i++)
            {
                var a = boxes[i];
                Assert.InRange(a.X, 0, frame.Width - a.Width + 1e-7);
                Assert.InRange(a.Y, 0, frame.Height - a.Height + 1e-7);
                for (int j = 0; j < i; j++)
                {
                    var b = boxes[j];
                    Assert.True(a.X + a.Width <= b.X || b.X + b.Width <= a.X ||
                        a.Y + a.Height <= b.Y || b.Y + b.Height <= a.Y, $"{layout} {size} overlaps {i} and {j}");
                }
            }
        }
    }

    [Fact]
    public async Task RenamingPreservesGeometryAndCustomStylesAndRendersNewText()
    {
        var d = Example();
        var first = d.Nodes[1];
        var shape = d.ToShape(Guid.NewGuid(), Frame);
        var styled = SlideObjectTree.Map([shape], member => member.Id == first.Id
            ? member with { Fill = "#2E4851", Bold = false } : member);
        var slide = Page() with { Objects = styled };
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide], 690, 380));
        PowerPointSdk.SetDiagram(session, slide.Id, shape.Id, d.Rename(first.Id, "Research"));
        var updated = PowerPointSdk.GetDocument(session).Slides[0].Objects.Single();
        Assert.Equal(styled[0].Group!.Children.Select(child => child.Bounds), updated.Group!.Children.Select(child => child.Bounds));
        Assert.Equal("#2E4851", updated.Group.Children.Single(child => child.Id == first.Id).Fill);
        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Diagram");
        using var file = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
        Assert.Contains("Research", file.GetPage(1).Text);
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new(Dpi: 72));
        Assert.True(png.Length > 1200);
    }

    private static void Validate(MemoryStream output)
    {
        using var package = NativePresentation.Open(new MemoryStream(output.ToArray()), false);
        var errors = new OpenXmlValidator(global::DocumentFormat.OpenXml.FileFormatVersions.Office2021).Validate(package);
        Assert.Empty(errors.Select(e => e.Part?.Uri + " " + e.Description));
    }
}
