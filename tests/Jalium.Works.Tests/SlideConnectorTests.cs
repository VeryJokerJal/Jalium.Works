using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using UglyToad.PdfPig.Core;
using NativePresentation = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using PdfFile = UglyToad.PdfPig.PdfDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SlideConnectorTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Vendor = "urn:example:connector-source";
    private const string SlidePart = "ppt/slides/slide1.xml";
    private const string ConnectorName = "Native elbow";
    private const int EmuPerPoint = 12_700;

    [Fact]
    public async Task ReadsForwardNativeAttachmentsAndWritesAnEditableConnectorInBothFormats()
    {
        using var input = await NativeFixture();
        await using var imported = await PowerPointSdk.OpenAsync(input, new("original.pptx"));
        var document = PowerPointSdk.GetDocument(imported);
        var slide = Assert.Single(document.Slides);
        var connector = slide.Objects[0];
        var first = Named(slide, "Source");
        var last = Named(slide, "Destination");
        Assert.Equal(ConnectorName, connector.Name);
        Assert.Equal(new SlideConnector(SlideConnectorKind.OffsetElbow, new(first.Id, 3), new(last.Id, 1), 60_000),
            connector.Connector);
        AssertEndpoints(connector, new(60, 40), new(170, 130));
        AssertPath(connector, [new(0, 0), new(66, 0), new(66, 90), new(110, 90)]);

        // A new session forces the writer to rebuild the package from the model.
        await using var authored = PowerPointSdk.FromDocument(document);
        foreach (var format in new[] { WorksFormat.Pptx, WorksFormat.Works })
        {
            using var copy = new MemoryStream();
            await authored.SaveCopyAsync(copy, format);
            if (format == WorksFormat.Pptx)
            {
                using var native = NativePresentation.Open(new MemoryStream(copy.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native));
                using var zip = new ZipArchive(new MemoryStream(copy.ToArray()));
                var xml = ReadPart(zip, SlidePart);
                var raw = Assert.Single(xml.Descendants(P + "cxnSp"));
                var names = xml.Descendants(P + "cNvPr").ToDictionary(item => (string)item.Attribute("name")!, item => (uint)item.Attribute("id")!);
                AssertMarker(raw, "stCxn", names["Source"], 3);
                AssertMarker(raw, "endCxn", names["Destination"], 1);
                var geometry = raw.Element(P + "spPr")!.Element(A + "prstGeom")!;
                Assert.Equal("bentConnector3", (string?)geometry.Attribute("prst"));
                Assert.Equal("val 60000", (string?)geometry.Descendants(A + "gd").Single().Attribute("fmla"));
            }

            copy.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(copy, new("connector" + DocumentStore.Extension(format)));
            var restored = PowerPointSdk.GetConnector(reopened, slide.Id, connector.Id);
            Assert.Equal(connector.Connector, restored.Connector);
            AssertEndpoints(restored, new(60, 40), new(170, 130));
            AssertPath(restored, [new(0, 0), new(66, 0), new(66, 90), new(110, 90)]);
        }
    }

    [Fact]
    public async Task UnresolvedNativeAnchorKeepsItsGeometryAndRequiresACopyToReattach()
    {
        using var input = await NativeFixture(sourceMarker: true, missingTarget: true);
        var directory = Directory.CreateTempSubdirectory("works-connector-");
        try
        {
            string path = Path.Combine(directory.FullName, "unresolved.pptx");
            var original = input.ToArray();
            await File.WriteAllBytesAsync(path, original);
            await using var session = await PowerPointSdk.OpenAsync(path);
            var slide = Assert.Single(PowerPointSdk.GetDocument(session).Slides);
            var connector = slide.Objects[0];
            var first = new SlideConnectorAnchor(Named(slide, "Source").Id, 3);
            var attached = Assert.IsType<SlideConnector>(connector.Connector);
            Assert.Equal(first, attached.Start);
            Assert.Null(attached.End);
            AssertEndpoints(connector, new(60, 40), new(170, 130));
            Assert.Contains(session.Compatibility, notice => notice.Code == "PPT-CONNECTOR-ANCHOR" &&
                notice.Location == SlidePart + "#shape-974");

            var last = new SlideConnectorAnchor(Named(slide, "Alternate").Id, 1);
            Assert.True(PowerPointSdk.SetConnectorEndpoints(session, slide.Id, connector.Id, new(1, 2), new(3, 4), first, last).Changed);
            var preview = session.PreviewSave(path);
            Assert.True(preview.RequiresConfirmation);
            Assert.Contains(preview.Notices, notice => notice.Code == "PPT-PACKAGE-DEPENDENCY" &&
                notice.Location == SlidePart + "#shape-974");
            await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveAsync(path, new(AllowLoss: true)));
            Assert.Equal(original, await File.ReadAllBytesAsync(path));

            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, WorksFormat.Pptx, allowLoss: true);
            copy.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(copy, new("repaired.pptx"));
            var repaired = PowerPointSdk.GetConnector(reopened, slide.Id, connector.Id);
            Assert.Equal(last, repaired.Connector!.End);
            AssertEndpoints(repaired, new(60, 40), new(205, 75));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(155, 40)]
    [InlineData(35, 20)]
    public async Task NativeStraightConnectorKeepsZeroExtentAndEndpointDirection(double x, double y)
    {
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", []);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 185, 130));
        var start = new SlideConnectorPoint(35, 40);
        var end = new SlideConnectorPoint(x, y);
        Guid id = PowerPointSdk.CreateConnector(session, slide.Id, start, end, new(SlideConnectorKind.Straight));
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, WorksFormat.Pptx);
        using (var zip = new ZipArchive(new MemoryStream(copy.ToArray())))
        {
            var connector = Assert.Single(ReadPart(zip, SlidePart).Descendants(P + "cxnSp"));
            Assert.Equal("straightConnector1", (string?)connector.Descendants(A + "prstGeom").Single().Attribute("prst"));
            var extent = Assert.Single(connector.Descendants(A + "ext"));
            Assert.Equal(Math.Abs(x - start.X) * EmuPerPoint, (double)extent.Attribute("cx")!);
            Assert.Equal(Math.Abs(y - start.Y) * EmuPerPoint, (double)extent.Attribute("cy")!);
        }
        copy.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(copy, new("straight.pptx"));
        AssertEndpoints(PowerPointSdk.GetConnector(reopened, slide.Id, id), start, end);
    }

    [Fact]
    public async Task PatchesExistingNativeConnectorAndKeepsUnrelatedPackageContent()
    {
        using var input = await NativeFixture(sourceMarker: true);
        var directory = Directory.CreateTempSubdirectory("works-connector-");
        try
        {
            string path = Path.Combine(directory.FullName, "original.pptx");
            await File.WriteAllBytesAsync(path, input.ToArray());
            var original = Parts(path);
            await using var session = await PowerPointSdk.OpenAsync(path);
            var slide = Assert.Single(PowerPointSdk.GetDocument(session).Slides);
            var connector = slide.Objects[0];
            var source = Named(slide, "Source");
            var alternate = Named(slide, "Alternate");

            Assert.True(PowerPointSdk.MoveObjects(session, slide.Id, [source.Id], 13, 7, bypassSnapping: true).Changed);
            var moved = PowerPointSdk.GetConnector(session, slide.Id, connector.Id);
            AssertEndpoints(moved, new(73, 47), new(170, 130));
            Assert.True(PowerPointSdk.SetConnectorEndpoints(session, slide.Id, connector.Id, new(1, 2), new(3, 4),
                new(source.Id, 3), new(alternate.Id, 1)).Changed);

            var preview = session.PreviewSave(path);
            Assert.False(preview.RequiresConfirmation);
            Assert.Contains(preview.Notices, item => item.Code == "PPT-PACKAGE-PRESERVED");
            Assert.True((await session.SaveAsync(path)).SourceCommitted);

            var patched = Parts(path);
            foreach (var (name, bytes) in original)
                if (name is not ("[Content_Types].xml" or "_rels/.rels" or SlidePart))
                    Assert.Equal(bytes, patched[name]);

            using var saved = ZipFile.OpenRead(path);
            var xml = ReadPart(saved, SlidePart);
            var raw = Assert.Single(xml.Descendants(P + "cxnSp"));
            Assert.Equal(974u, (uint)raw.Descendants(P + "cNvPr").Single().Attribute("id")!);
            AssertMarker(raw, "stCxn", 71, 3);
            AssertMarker(raw, "endCxn", 990, 1);
            Assert.Equal("keep connector metadata", (string?)raw.Attribute(Vendor + "tag"));
            Assert.Equal("keep slide extension", Assert.Single(xml.Descendants(Vendor + "record")).Value);

            await using var reopened = await PowerPointSdk.OpenAsync(path);
            var restored = PowerPointSdk.GetConnector(reopened, slide.Id, connector.Id);
            Assert.Equal(new SlideConnectorAnchor(alternate.Id, 1), restored.Connector!.End);
            AssertEndpoints(restored, new(73, 47), new(205, 75));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ConnectorsFollowGroupedShapesAndUndoDeletionAndRemapCopies()
    {
        var source = Rectangle("Source", 20, 30, 40, 20);
        var destination = Rectangle("Destination", 150, 100, 50, 40);
        var alternate = Rectangle("Alternate", 112, 70, 35, 24);
        var group = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, new(90, 80, 280, 194), Rotation: 30)
        {
            Group = new("Flow", new(0, 0, 240, 160), [source, destination, alternate]),
            FlipHorizontal = true
        };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [group]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 430, 330));
        Guid connectorId = PowerPointSdk.CreateConnector(session, slide.Id, new(1, 2), new(3, 4),
            new(SlideConnectorKind.OffsetElbow, new(source.Id, 3), new(destination.Id, 1), 60_000), group.Id, expectedRevision: 0);

        var original = PowerPointSdk.GetConnector(session, slide.Id, connectorId);
        AssertEndpoints(original, new(60, 40), new(150, 120));

        var prior = PowerPointSdk.GetObjectGeometry(session, slide.Id, source.Id);
        Assert.True(PowerPointSdk.SetObjectGeometry(session, slide.Id, source.Id, prior with
        {
            Bounds = prior.Bounds with { X = prior.Bounds.X + 24, Y = prior.Bounds.Y + 15 },
            Rotation = prior.Rotation + 25,
            FlipVertical = !prior.FlipVertical
        }).Changed);
        var changed = PowerPointSdk.GetConnector(session, slide.Id, connectorId);
        var localSource = SlideObjectTree.Find(CurrentSlide().Objects, source.Id)!.Value.Source;
        Assert.True(SlideConnectorGeometry.TryConnectionSite(localSource, 3, out var movedSite));
        Assert.NotEqual(SlideConnectorGeometry.GetEndpoints(original).Start, movedSite);
        AssertEndpoints(changed, movedSite, new(150, 120));
        AssertPaintedAttachment(CurrentSlide(), connectorId, source.Id, 3, destination.Id, 1);
        Assert.True(session.Undo());
        AssertEndpoints(PowerPointSdk.GetConnector(session, slide.Id, connectorId), new(60, 40), new(150, 120));
        Assert.True(session.Redo());
        AssertEndpoints(PowerPointSdk.GetConnector(session, slide.Id, connectorId), movedSite, new(150, 120));

        Assert.True(PowerPointSdk.SetConnectorEndpoints(session, slide.Id, connectorId, new(1, 2), new(3, 4),
            new(source.Id, 3), new(alternate.Id, 0)).Changed);
        var reattached = PowerPointSdk.GetConnector(session, slide.Id, connectorId);
        AssertEndpoints(reattached, movedSite, new(129.5, 70));

        var removal = SlideObjectTree.Remove(CurrentSlide().Objects, new HashSet<Guid> { alternate.Id });
        var deck = PowerPointSdk.GetDocument(session);
        session.ApplyCommands(new(deck.Id, session.GetSnapshot().Revision, Guid.NewGuid(), "connector-test",
            [new SetSlides(deck.Slides.SetItem(0, CurrentSlide() with { Objects = removal }))]));
        var detached = PowerPointSdk.GetConnector(session, slide.Id, connectorId);
        Assert.Null(detached.Connector!.End);
        Assert.Equal(new SlideConnectorAnchor(source.Id, 3), detached.Connector.Start);
        AssertEndpoints(detached, movedSite, new(129.5, 70));
        Assert.True(session.Undo());
        Assert.Equal(reattached.Connector, PowerPointSdk.GetConnector(session, slide.Id, connectorId).Connector);

        Guid copyId = Guid.NewGuid();
        Assert.True(PowerPointSdk.DuplicateSlide(session, slide.Id, copyId).Changed);
        var copied = PowerPointSdk.GetDocument(session).Slides[1];
        var copiedSource = Named(copied, "Source");
        var copiedAlternate = Named(copied, "Alternate");
        var copiedConnector = Assert.Single(SlideObjectTree.All(copied.Objects), item => item.Connector is not null);
        Assert.NotEqual(source.Id, copiedSource.Id);
        Assert.NotEqual(alternate.Id, copiedAlternate.Id);
        Assert.NotEqual(connectorId, copiedConnector.Id);
        Assert.Equal(new SlideConnectorAnchor(copiedSource.Id, 3), copiedConnector.Connector!.Start);
        Assert.Equal(new SlideConnectorAnchor(copiedAlternate.Id, 0), copiedConnector.Connector.End);
        AssertEndpoints(copiedConnector, movedSite, new(129.5, 70));

        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, WorksFormat.Pptx);
        copy.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(copy, new("grouped-connectors.pptx"));
        var restored = PowerPointSdk.GetDocument(reopened).Slides;
        AssertPaintedAttachment(restored[0], connectorId, source.Id, 3, alternate.Id, 0);
        AssertPaintedAttachment(restored[1], copiedConnector.Id, copiedSource.Id, 3, copiedAlternate.Id, 0);

        Slide CurrentSlide() => PowerPointSdk.GetDocument(session).Slides[0];
    }

    [Fact]
    public async Task FixedOutputStrokesTheThreeElbowSegments()
    {
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", []);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 180, 120));
        Guid connector = PowerPointSdk.CreateConnector(session, slide.Id, new(25, 35), new(145, 95), new(SlideConnectorKind.OffsetElbow));
        Assert.Equal(connector, PowerPointSdk.HitTestObject(session, slide.Id, 85, 65)?.ObjectId);
        Assert.Null(PowerPointSdk.HitTestObject(session, slide.Id, 55, 50));

        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Elbow route");
        using var opened = PdfFile.Open(pdf.Bytes);
        var page = opened.GetPage(1);
        var stroke = Assert.Single(page.Paths, path => path.IsStroked);
        var lines = Assert.Single(stroke).Commands.OfType<PdfSubpath.Line>().ToArray();
        Assert.Equal(3, lines.Length);
        var route = new[] { new SlideConnectorPoint(25, 35), new(85, 35), new(85, 95), new(145, 95) };
        for (int index = 0; index < lines.Length; index++)
        {
            AssertPoint(route[index], new(lines[index].From.X, page.Height - lines[index].From.Y), tolerance: .01);
            AssertPoint(route[index + 1], new(lines[index].To.X, page.Height - lines[index].To.Y), tolerance: .01);
        }

        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new(Dpi: 144, Background: PngBackground.Transparent));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.True(InkNear(55, 35));
        Assert.True(InkNear(85, 65));
        Assert.True(InkNear(112, 95));
        Assert.False(InkNear(55, 50));

        bool InkNear(int x, int y)
        {
            for (int row = y * 2 - 2; row <= y * 2 + 2; row++)
                for (int column = x * 2 - 2; column <= x * 2 + 2; column++)
                    if (raster.Pixels[(row * raster.Width + column) * 4 + 3] >= 100) return true;
            return false;
        }
    }

    private static async Task<MemoryStream> NativeFixture(bool sourceMarker = false, bool missingTarget = false)
    {
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF",
            [Rectangle("Source", 20, 30, 40, 20), Rectangle("Destination", 170, 110, 50, 40), Rectangle("Alternate", 205, 65, 40, 20)]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 330, 225));
        using var seed = new MemoryStream();
        await session.SaveCopyAsync(seed, WorksFormat.Pptx);
        using (var zip = new ZipArchive(seed, ZipArchiveMode.Update, leaveOpen: true))
        {
            var relationships = ReadPart(zip, "_rels/.rels");
            var identity = Assert.Single(relationships.Elements(),
                element => ((string?)element.Attribute("Type"))?.EndsWith("/identity", StringComparison.Ordinal) == true);
            string identityPath = ((string)identity.Attribute("Target")!).TrimStart('/');
            identity.Remove();
            zip.GetEntry(identityPath)!.Delete();
            WritePart(zip, "_rels/.rels", relationships);
            var types = ReadPart(zip, "[Content_Types].xml");
            types.Elements().Where(element => (string?)element.Attribute("PartName") == "/" + identityPath).Remove();
            WritePart(zip, "[Content_Types].xml", types);

            var xml = ReadPart(zip, SlidePart);
            var shapes = xml.Descendants(P + "sp").ToArray();
            uint[] ids = [71, 153, 990];
            for (int index = 0; index < ids.Length; index++)
                shapes[index].Descendants(P + "cNvPr").Single().SetAttributeValue("id", ids[index]);

            var connector = new XElement(P + "cxnSp",
                new XElement(P + "nvCxnSpPr",
                    new XElement(P + "cNvPr", new XAttribute("id", 974), new XAttribute("name", ConnectorName)),
                    new XElement(P + "cNvCxnSpPr",
                        new XElement(A + "stCxn", new XAttribute("id", 71), new XAttribute("idx", 3)),
                        new XElement(A + "endCxn", new XAttribute("id", missingTarget ? 404 : 153), new XAttribute("idx", 1))),
                    new XElement(P + "nvPr")),
                new XElement(P + "spPr",
                    new XElement(A + "xfrm",
                        new XElement(A + "off", new XAttribute("x", 60 * EmuPerPoint), new XAttribute("y", 40 * EmuPerPoint)),
                        new XElement(A + "ext", new XAttribute("cx", 110 * EmuPerPoint), new XAttribute("cy", 90 * EmuPerPoint))),
                    new XElement(A + "prstGeom", new XAttribute("prst", "bentConnector3"),
                        new XElement(A + "avLst", new XElement(A + "gd", new XAttribute("name", "adj1"), new XAttribute("fmla", "val 60000")))),
                    new XElement(A + "ln", new XElement(A + "solidFill", new XElement(A + "srgbClr", new XAttribute("val", "17627D"))))));
            shapes[0].AddBeforeSelf(connector);

            if (sourceMarker)
            {
                XNamespace markup = "http://schemas.openxmlformats.org/markup-compatibility/2006";
                xml.SetAttributeValue(XNamespace.Xmlns + "vendor", Vendor);
                xml.SetAttributeValue(markup + "Ignorable", "vendor");
                connector.SetAttributeValue(Vendor + "tag", "keep connector metadata");
                xml.Add(new XElement(P + "extLst", new XElement(P + "ext",
                    new XAttribute("uri", "{9EA257B9-38BC-49ED-9C08-AD615AF192C6}"), new XElement(Vendor + "record", "keep slide extension"))));
            }
            WritePart(zip, SlidePart, xml);
        }
        return new MemoryStream(seed.ToArray());
    }

    private static SlideObject Rectangle(string name, double x, double y, double width, double height)
        => new(Guid.NewGuid(), SlideObjectKind.Rectangle, new LogicalBounds(x, y, width, height), Fill: "#D9E9EA") { Name = name };

    private static SlideObject Named(Slide slide, string name)
        => Assert.Single(SlideObjectTree.All(slide.Objects), item => item.Name == name);

    private static void AssertMarker(XElement connector, string endpoint, uint shapeId, int site)
    {
        var nonVisual = connector.Element(P + "nvCxnSpPr")!.Element(P + "cNvCxnSpPr")!;
        var marker = Assert.Single(nonVisual.Elements(A + endpoint));
        Assert.Equal(shapeId, (uint)marker.Attribute("id")!);
        Assert.Equal(site, (int)marker.Attribute("idx")!);
    }

    private static void AssertPaintedAttachment(Slide slide, Guid connector, Guid source, int sourceSite, Guid target, int targetSite)
    {
        var display = SlideObjectTree.Project(slide.Objects).ToDictionary(item => item.Id);
        Assert.True(SlideConnectorGeometry.TryConnectionSite(display[source], sourceSite, out var start));
        Assert.True(SlideConnectorGeometry.TryConnectionSite(display[target], targetSite, out var end));
        AssertEndpoints(display[connector], start, end);
    }

    private static void AssertEndpoints(SlideObject connector, SlideConnectorPoint start, SlideConnectorPoint end)
    {
        var points = SlideConnectorGeometry.GetEndpoints(connector);
        AssertPoint(start, points.Start);
        AssertPoint(end, points.End);
    }

    private static void AssertPath(SlideObject connector, SlideConnectorPoint[] expected)
    {
        var path = SlideConnectorGeometry.GetPath(connector);
        Assert.Equal(expected.Length, path.Length);
        for (int index = 0; index < path.Length; index++) AssertPoint(expected[index], path[index]);
    }

    private static void AssertPoint(SlideConnectorPoint expected, SlideConnectorPoint actual, double tolerance = .001)
    {
        Assert.InRange(Math.Abs(actual.X - expected.X), 0, tolerance);
        Assert.InRange(Math.Abs(actual.Y - expected.Y), 0, tolerance);
    }

    private static XElement ReadPart(ZipArchive zip, string part)
    {
        using var stream = zip.GetEntry(part)!.Open();
        return XElement.Load(stream);
    }

    private static void WritePart(ZipArchive zip, string part, XElement content)
    {
        zip.GetEntry(part)!.Delete();
        using var stream = zip.CreateEntry(part).Open();
        content.Save(stream);
    }

    private static Dictionary<string, byte[]> Parts(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return zip.Entries.ToDictionary(entry => entry.FullName, entry =>
        {
            using var input = entry.Open();
            using var copy = new MemoryStream();
            input.CopyTo(copy);
            return copy.ToArray();
        });
    }
}
