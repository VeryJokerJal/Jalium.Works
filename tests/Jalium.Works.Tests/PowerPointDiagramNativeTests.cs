using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using NativePresentation = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class PowerPointDiagramNativeTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace D = "http://schemas.openxmlformats.org/drawingml/2006/diagram";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Drawing = "http://schemas.microsoft.com/office/drawing/2008/diagram";
    private const string Page = "ppt/slides/slide1.xml";
    private const string Data = "ppt/diagrams/data1.xml";
    private const string Cache = "ppt/diagrams/drawing1.xml";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadsSemanticOrderAndPatchesOnlyThePointAndItsCachedLabel(bool cache)
    {
        using var source = await Fixture(cache: cache);
        await using var session = await PowerPointSdk.OpenAsync(source, new("组织结构.pptx"));
        var page = PowerPointSdk.GetDocument(session).Slides.Single();
        var item = Assert.Single(page.Objects);
        var diagram = SlideDiagram.FromShape(item);
        Assert.Equal("工作组", item.Group!.Name);
        Assert.Equal(new[] { "产品", "设计", "开发" }, diagram.Nodes.Select(node => node.Text));
        Assert.Equal(diagram.Nodes[0].Id, diagram.Nodes[1].ParentId);
        Assert.True(diagram.Nodes[2].Assistant);
        Assert.False(diagram.UsesFallback);
        var design = diagram.Nodes[1];
        PowerPointSdk.SetDiagram(session, page.Id, item.Id, diagram.Rename(design.Id, "体验设计"));
        var preview = session.PreviewSave(Engine.DocumentFormat.Pptx);
        Assert.Contains(preview.Notices, n => n.Code == "PPT-PACKAGE-PRESERVED");
        Assert.False(preview.RequiresConfirmation);
        using var result = new MemoryStream();
        await session.SaveCopyAsync(result, Engine.DocumentFormat.Pptx);
        Assert.Equal(Part(source, Page).ToString(), Part(result, Page).ToString());
        Assert.Equal(Part(source, "ppt/diagrams/layout1.xml").ToString(), Part(result, "ppt/diagrams/layout1.xml").ToString());
        var label = Part(result, Data).Descendants(D + "pt").Single(p => (string?)p.Attribute("modelId") == "3");
        Assert.Equal("体验设计", label.Descendants(A + "t").Single().Value);
        Assert.Equal("1", (string?)label.Descendants(A + "rPr").Single().Attribute("b"));
        if (cache) Assert.Equal("体验设计", Part(result, Cache).Descendants(A + "t").Single().Value);
        result.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(result, new("重开.pptx"));
        var restored = PowerPointSdk.GetDiagram(reopened, page.Id, item.Id);
        Assert.Equal("体验设计", restored.Nodes[1].Text);
        Assert.Equal(design.Id, restored.Nodes[1].Id);
    }

    [Fact]
    public async Task SimpleDataModelRewritesParentOrderAndIdentifiersWithoutConvertingToShapes()
    {
        using var source = await Fixture();
        await using var session = await PowerPointSdk.OpenAsync(source, new("simple.pptx"));
        var slide = PowerPointSdk.GetDocument(session).Slides.Single();
        var item = slide.Objects.Single();
        var diagram = SlideDiagram.FromShape(item);
        Guid key = Guid.NewGuid();
        var updated = diagram.Remove(diagram.Nodes[2].Id).Insert(new(key, "调研", diagram.Nodes[1].Id));
        PowerPointSdk.SetDiagram(session, slide.Id, item.Id, updated);
        using var result = new MemoryStream();
        await session.SaveCopyAsync(result, Engine.DocumentFormat.Pptx);
        Assert.NotEmpty(Part(result, Page).Descendants(D + "relIds"));
        var xml = Part(result, Data);
        var added = xml.Descendants(D + "pt").Single(p => p.Descendants(A + "t").Any(t => t.Value == "调研"));
        Assert.DoesNotContain(xml.Descendants(D + "pt"), n => (string?)n.Attribute("modelId") == "4");
        var parent = xml.Descendants(D + "cxn").Single(c => (string?)c.Attribute("destId") == (string?)added.Attribute("modelId"));
        Assert.Equal("3", (string?)parent.Attribute("srcId"));
        using (var native = NativePresentation.Open(new MemoryStream(result.ToArray()), false))
        {
            var errors = new OpenXmlValidator(global::DocumentFormat.OpenXml.FileFormatVersions.Office2021)
                .Validate(native).Select(e => e.Part?.Uri + " " + e.Description).ToArray();
            Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors));
        }
        result.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(result, new("simple.pptx"));
        var restored = PowerPointSdk.GetDiagram(reopened, slide.Id, item.Id);
        Assert.Equal(key, restored.Nodes[^1].Id);
        Assert.Equal(diagram.Nodes[1].Id, restored.Nodes[^1].ParentId);
        Assert.Equal(2, restored.DepthOf(key));
    }

    [Fact]
    public async Task UnknownLayoutRetainsItsIdentifierAndWarnsBeforeRebuildingCachedDiagrams()
    {
        using var source = await Fixture(unknown: true, cache: true);
        await using var session = await PowerPointSdk.OpenAsync(source, new("custom.pptx"));
        var slide = PowerPointSdk.GetDocument(session).Slides.Single();
        var group = slide.Objects.Single();
        var diagram = SlideDiagram.FromShape(group);
        Assert.True(diagram.UsesFallback);
        Assert.Equal("urn:custom:constellation", diagram.SourceLayout);
        Assert.Contains(session.Compatibility, n => n.Code == "PPT-DIAGRAM-LAYOUT");
        PowerPointSdk.SetDiagram(session, slide.Id, group.Id, diagram.Insert(new(Guid.NewGuid(), "质量", diagram.Nodes[0].Id)));
        Assert.Contains(session.PreviewSave(Engine.DocumentFormat.Pptx).Notices, n => n.Code == "PPT-PACKAGE-DIAGRAM");
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, Engine.DocumentFormat.Pptx, allowLoss: true);
        copy.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(copy, new("copy.pptx"));
        var result = PowerPointSdk.GetDiagram(reopened, slide.Id, group.Id);
        Assert.True(result.UsesFallback);
        Assert.Equal(diagram.SourceLayout, result.SourceLayout);
        Assert.Equal("质量", result.Nodes[^1].Text);
        Assert.Contains(reopened.PreviewSave(Engine.DocumentFormat.Odp).Notices, n => n.Code == "EXPORT-ODP-DIAGRAM");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidRelationshipsAndExternalSourcesProduceVisibleFallbacks(bool external)
    {
        using var source = await Fixture(broken: true, external: external);
        await using var session = await PowerPointSdk.OpenAsync(source, new("damaged.pptx"));
        var shape = Assert.Single(PowerPointSdk.GetDocument(session).Slides.Single().Objects);
        Assert.Equal(SlideObjectKind.Rectangle, shape.Kind);
        Assert.Contains(external ? "无法读取" : "设计", shape.Text);
        Assert.Contains(session.Compatibility, notice => notice.Code == "PPT-DIAGRAM-PREVIEW");
    }

    private static async Task<MemoryStream> Fixture(bool unknown = false, bool cache = false, bool broken = false, bool external = false)
    {
        var page = new Slide(Guid.NewGuid(), "#FFFFFF", []);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [page]));
        var output = new MemoryStream();
        await session.SaveCopyAsync(output, Engine.DocumentFormat.Pptx);
        using (var zip = new ZipArchive(output, ZipArchiveMode.Update, true))
        {
            var main = Read(zip, "_rels/.rels");
            var identity = main.Elements().Single(e => ((string)e.Attribute("Type")!).EndsWith("/identity", StringComparison.Ordinal));
            string path = ((string)identity.Attribute("Target")!).TrimStart('/');
            identity.Remove();
            zip.GetEntry(path)!.Delete();
            Put(zip, "_rels/.rels", main);
            var types = Read(zip, "[Content_Types].xml");
            types.Elements().Where(e => (string?)e.Attribute("PartName") == "/" + path).Remove();
            var slide = Read(zip, Page);
            slide.Descendants(P + "spTree").Single().Add(new XElement(P + "graphicFrame",
                new XElement(P + "nvGraphicFramePr", new XElement(P + "cNvPr", new XAttribute("id", 42), new XAttribute("name", "工作组")),
                    new XElement(P + "cNvGraphicFramePr"), new XElement(P + "nvPr")),
                new XElement(P + "xfrm", new XElement(A + "off", new XAttribute("x", 127000), new XAttribute("y", 127000)),
                    new XElement(A + "ext", new XAttribute("cx", 6604000), new XAttribute("cy", 3810000))),
                new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", D.NamespaceName),
                    new XElement(D + "relIds", new XAttribute(R + "dm", "data"), new XAttribute(R + "lo", "layout"),
                        new XAttribute(R + "qs", "style"), new XAttribute(R + "cs", "colors"))))));
            Put(zip, Page, slide);
            string rels = "ppt/slides/_rels/slide1.xml.rels";
            var relationships = Read(zip, rels);
            XNamespace rel = relationships.Name.Namespace;
            foreach (var (id, type, content) in new[] { ("data", "diagramData", "data"), ("layout", "diagramLayout", "layout"),
                         ("style", "diagramQuickStyle", "style"), ("colors", "diagramColors", "colors") })
            {
                bool remote = external && id == "data";
                relationships.Add(new XElement(rel + "Relationship", new XAttribute("Id", id), new XAttribute("Type", R.NamespaceName + "/" + type),
                    new XAttribute("Target", remote ? "https://invalid.example/data.xml" : $"../diagrams/{id}1.xml"),
                    remote ? new XAttribute("TargetMode", "External") : null));
                AddType($"ppt/diagrams/{id}1.xml", $"application/vnd.openxmlformats-officedocument.drawingml.diagram{char.ToUpperInvariant(content[0]) + content[1..]}+xml");
            }
            Put(zip, rels, relationships);
            var data = new XElement(D + "dataModel", new XElement(D + "ptLst", Point(1, "doc"), Point(2, "node", "产品"),
                Point(4, "asst", "开发"), Point(3, "node", "设计"),
                cache ? new XElement(D + "pt", new XAttribute("modelId", 5), new XAttribute("type", "pres"),
                    new XElement(D + "prSet", new XAttribute("presAssocID", 3))) : null),
                new XElement(D + "cxnLst", Edge(11, broken ? 3 : 1, 2, 0), Edge(12, 2, 4, 1), Edge(13, 2, 3, 0),
                    cache ? Edge(14, 3, 5, 0, "presOf") : null));
            if (cache)
            {
                data.Add(new XElement(D + "extLst", new XElement(A + "ext", new XAttribute("uri", Drawing.NamespaceName),
                    new XElement(Drawing + "dataModelExt", new XAttribute("relId", "cache")))));
                Put(zip, "ppt/diagrams/_rels/data1.xml.rels", new XElement(rel + "Relationships", new XElement(rel + "Relationship",
                    new XAttribute("Id", "cache"), new XAttribute("Target", "drawing1.xml"),
                    new XAttribute("Type", "http://schemas.microsoft.com/office/2007/relationships/diagramDrawing"))));
                Put(zip, Cache, new XElement(Drawing + "drawing", new XElement(Drawing + "spTree", new XElement(Drawing + "sp",
                    new XAttribute("modelId", 5), new XElement(Drawing + "txBody", Paragraph("设计"))))));
                AddType(Cache, "application/vnd.ms-office.drawingml.diagramDrawing+xml");
            }
            Put(zip, Data, data);
            Put(zip, "ppt/diagrams/layout1.xml", new XElement(D + "layoutDef",
                new XAttribute("uniqueId", unknown ? "urn:custom:constellation" : "urn:example:orgChart"),
                new XElement(D + "title", new XAttribute("val", "组织结构")), new XElement(D + "desc", new XAttribute("val", "组织结构")), new XElement(D + "layoutNode", new XAttribute("name", "root"),
                    new XElement(D + "alg", new XAttribute("type", unknown ? "composite" : "hierRoot")))));
            foreach (string part in new[] { "style", "colors" })
                Put(zip, $"ppt/diagrams/{part}1.xml", new XElement(D + (part + "Def"), new XAttribute("uniqueId", "urn:example:" + part),
                    new XElement(D + "title", new XAttribute("val", "组织结构")), new XElement(D + "desc", new XAttribute("val", "组织结构")),
                    part == "style" ? new XElement(D + "styleLbl", new XAttribute("name", "node0")) : null));
            Put(zip, "[Content_Types].xml", types);
            void AddType(string key, string type) => types.Add(new XElement(types.Name.Namespace + "Override",
                new XAttribute("PartName", "/" + key), new XAttribute("ContentType", type)));
        }
        output.Position = 0;
        return output;

        static XElement Point(int id, string kind, string? text = null) => new(D + "pt",
            new XAttribute("modelId", id), new XAttribute("type", kind), text is null ? null :
                new XElement(D + "t", new XElement(A + "bodyPr"), new XElement(A + "lstStyle"), Paragraph(text)));
        static XElement Paragraph(string text) => new(A + "p", new XElement(A + "r",
            new XElement(A + "rPr", new XAttribute("b", 1)), new XElement(A + "t", text)));
        static XElement Edge(int id, int source, int dest, int order, string type = "parOf") => new(D + "cxn",
            new XAttribute("modelId", id), new XAttribute("type", type), new XAttribute("srcId", source), new XAttribute("destId", dest),
            new XAttribute("srcOrd", order), new XAttribute("destOrd", 0));
    }

    private static XElement Part(MemoryStream data, string path)
    {
        using var zip = new ZipArchive(new MemoryStream(data.ToArray()));
        return Read(zip, path);
    }

    private static XElement Read(ZipArchive zip, string path)
    {
        using var stream = zip.GetEntry(path)!.Open();
        return XElement.Load(stream);
    }

    private static void Put(ZipArchive zip, string path, XElement element)
    {
        zip.GetEntry(path)?.Delete();
        using var stream = zip.CreateEntry(path).Open();
        element.Save(stream);
    }
}
