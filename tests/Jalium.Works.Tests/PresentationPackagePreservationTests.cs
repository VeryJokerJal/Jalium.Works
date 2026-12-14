using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PresentationPackagePreservationTests : IDisposable
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace P14 = "http://schemas.microsoft.com/office/powerpoint/2010/main";
    private static readonly XNamespace Vendor = "urn:example:original-presentation-content";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("works-pptx-preservation-");

    [Fact]
    public async Task NativePasteAddsGroupTableAndEmbeddedChartAndAllowsAnotherOriginalSave()
    {
        string path = await Fixture();
        const string slidePart = "ppt/slides/slide1.xml";
        const string relationships = "ppt/slides/_rels/slide1.xml.rels";
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var root = ReadPart(zip, slidePart);
            root.Descendants(P + "spTree").Single().Add(new XElement(P + "extLst",
                new XElement(P + "ext", new XAttribute("uri", "urn:example:drawing-provenance"),
                    new XElement(Vendor + "treeRecord", "Retain the drawing extension"))));
            WritePart(zip, slidePart, root);
            var rels = ReadPart(zip, relationships);
            rels.Elements().Single(node => (string?)node.Attribute("Id") == "rIdOpaque").SetAttributeValue("Id", "rIdWorksChart");
            WritePart(zip, relationships, rels);
        }
        var original = Parts(path);
        var oldTree = Parse(original[slidePart]).Descendants(P + "spTree").Single();
        await using var session = await PowerPointSdk.OpenAsync(path);
        var slide = PowerPointSdk.GetDocument(session).Slides[0];
        var label = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Rectangle, new(0, 0, 130, 55), "Release", Text: "Ready",
            Fill: "#BCE3DD", Stroke: "#31746A") { AlternateText = "Release status" };
        var line = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Connector, new(140, 24, 52, 0), "Next",
            Stroke: "#31746A");
        var group = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Group, new(0, 0, 192, 55), "Delivery")
            { ChildSpace = new(0, 0, 192, 55), Children = [label, line] };
        var shape = PowerPointSdk.PreviewPasteShape(session, slide.Id, new(group, []));
        Assert.True(PowerPointSdk.PasteShape(session, shape, WorksPasteFormatting.KeepSource).Changed);
        var table = new WorksTableClipboard([120, 80], [new([new("Delivery", 2, null, [])], true),
            new([new("Pilot", 1, null, []), new("18", 1, null, [])], false)], ImmutableDictionary<Guid, RasterAsset>.Empty, []);
        var pastedTable = PowerPointSdk.PreviewPasteTable(session, slide.Id, table);
        Assert.True(PowerPointSdk.PasteTable(session, pastedTable, WorksPasteFormatting.KeepSource, acceptChanges: true).Changed);
        var chart = new SlideChart(WorksheetChartKind.Line, "Growth", ["Pilot", "Launch"], [new("Units", [18, 31], "#7657C6")]);
        var pastedChart = PowerPointSdk.PreviewPasteChart(session, slide.Id, new(chart, 320, 170, "Growth by phase", []));
        Assert.True(PowerPointSdk.PasteChart(session, pastedChart, WorksPasteFormatting.KeepSource).Changed);
        var preview = session.PreviewSave(path);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "PPT-PACKAGE-PRESERVED");
        Assert.True((await session.SaveAsync(path)).SourceCommitted);

        var first = Parts(path);
        AssertUnchanged(original, first, "[Content_Types].xml", "_rels/.rels", slidePart, relationships);
        var afterRelationships = Parse(first[relationships]).Elements().ToArray();
        foreach (var prior in Parse(original[relationships]).Elements())
            Assert.Contains(afterRelationships, candidate => XNode.DeepEquals(candidate, prior));
        Assert.Contains(afterRelationships, node => (string?)node.Attribute("Id") == "rIdWorksChart1" &&
            ((string?)node.Attribute("Type"))?.EndsWith("/chart", StringComparison.Ordinal) == true);
        var tree = Parse(first[slidePart]).Descendants(P + "spTree").Single();
        foreach (var (before, after) in oldTree.Elements().Where(element => element.Name != P + "extLst").Zip(tree.Elements()))
            Assert.True(XNode.DeepEquals(before, after));
        Assert.True(XNode.DeepEquals(oldTree.Element(P + "extLst"), tree.Elements().Last()));
        var ids = tree.Descendants(P + "cNvPr").Select(node => (uint)node.Attribute("id")!).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        string embedded = Assert.Single(first.Keys, key => key == $"ppt/embeddings/works-chart-{pastedChart.ObjectId:N}.xlsx");
        await using (var workbook = await ExcelSdk.OpenAsync(new MemoryStream(first[embedded]), new("data.xlsx")))
            Assert.Equal("31", ExcelSdk.GetDocument(workbook).Sheets[0].Cells[new(2, 1)].Input);
        using (var package = DocumentFormat.OpenXml.Packaging.PresentationDocument.Open(path, false))
            Assert.Single(package.PresentationPart!.SlideParts.SelectMany(part => part.ChartParts));

        var edited = PowerPointSdk.GetDocument(session);
        var current = edited.Slides[0];
        var inserted = current.Objects.Single(item => item.Id == shape.Shape.Id);
        var originalLabel = inserted.Group!.Children[0];
        var renamed = inserted with { Group = inserted.Group with { Children = inserted.Group.Children.SetItem(0,
            originalLabel with { Text = "Ready to ship" }) } };
        var moved = renamed with { Bounds = renamed.Bounds with { X = renamed.Bounds.X + 28 } };
        Apply(session, edited.Slides.SetItem(0, current with { Objects = current.Objects.Replace(inserted, moved) }));
        Assert.Contains(session.PreviewSave(path).Notices, notice => notice.Code == "PPT-PACKAGE-PRESERVED");
        Assert.True((await session.SaveAsync(path)).SourceCommitted);
        AssertUnchanged(first, Parts(path), slidePart);

        await using var reopened = await PowerPointSdk.OpenAsync(path);
        var saved = PowerPointSdk.GetDocument(reopened).Slides[0];
        Assert.Equal(slide.Objects.Select(item => item.Id), saved.Objects.Take(slide.Objects.Length).Select(item => item.Id));
        var savedGroup = saved.Objects.Single(item => item.Id == shape.Shape.Id);
        Assert.Equal(moved.Bounds.X, savedGroup.Bounds.X, 3);
        Assert.Equal(originalLabel.Id, savedGroup.Group!.Children[0].Id);
        Assert.Equal("Ready to ship", savedGroup.Group.Children[0].Text);
        Assert.Equal("Release status", savedGroup.Group.Children[0].AlternateText);
        Assert.Equal("18", saved.Objects.Single(item => item.Id == pastedTable.ObjectId).Table!.Rows[1].Cells[1].Text);
        Assert.True(chart.HasSameData(saved.Objects.Single(item => item.Id == pastedChart.ObjectId).Chart));
    }

    [Fact]
    public async Task SourceEditsKeepUnrelatedPackagePartsNativeFormattingAndIdentities()
    {
        string path = await Fixture();
        var original = Parts(path);
        await using var session = await PowerPointSdk.OpenAsync(path);
        var model = PowerPointSdk.GetDocument(session);
        var slide = model.Slides[0];
        var title = slide.Objects[0];
        var table = slide.Objects[1];
        var rich = title.RichText!;
        var changedTitle = title.WithRichText(new(rich.Paragraphs.SetItem(0, rich.Paragraphs[0].EditText("FY27 results"))))
            with { Bounds = title.Bounds with { X = title.Bounds.X + 19 } };
        var cell = table.Table!.Rows[0].Cells[0] with { Text = "West region" };
        var changedTable = table with { Table = table.Table.WithCell(0, 0, cell) };
        Apply(session, model.Slides.SetItem(0, slide with
        {
            Hidden = true,
            Notes = "Read the west region summary.\nVerify revised figures.",
            Objects = slide.Objects.SetItem(0, changedTitle).SetItem(1, changedTable)
        }));

        var preview = session.PreviewSave(path);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, item => item.Code == "PPT-PACKAGE-PRESERVED");

        var first = await session.SaveAsync(path);
        Assert.True(first.SourceCommitted);
        var firstParts = Parts(path);
        AssertUnchanged(original, firstParts, "[Content_Types].xml", "_rels/.rels", "ppt/slides/slide1.xml", "ppt/notesSlides/notesSlide1.xml");
        Assert.Equal(original.Count + 1, firstParts.Count);
        Assert.Equal("preserve shape metadata", (string?)Parse(firstParts["ppt/slides/slide1.xml"]).Descendants(P + "sp").First()
            .Attribute(Vendor + "marker"));
        Assert.Equal("preserve slide extension", Parse(firstParts["ppt/slides/slide1.xml"]).Descendants(Vendor + "record").Single().Value);
        var firstProperties = Parse(original["ppt/slides/slide1.xml"]).Descendants(A + "rPr").First();
        Assert.True(XNode.DeepEquals(firstProperties, Parse(firstParts["ppt/slides/slide1.xml"]).Descendants(A + "rPr").First()));

        // The same session can save again. A new session keeps the original object identities too.
        var updated = PowerPointSdk.GetDocument(session);
        Apply(session, updated.Slides.SetItem(0, updated.Slides[0] with { Notes = "Final notes." }));
        await session.SaveAsync(path);
        AssertUnchanged(firstParts, Parts(path), "ppt/notesSlides/notesSlide1.xml");

        await using var reopened = await PowerPointSdk.OpenAsync(path);
        var result = PowerPointSdk.GetDocument(reopened);
        Assert.Equal(model.Id, result.Id);
        Assert.Equal(slide.Id, result.Slides[0].Id);
        Assert.Equal(title.Id, result.Slides[0].Objects[0].Id);
        Assert.Equal("FY27 results", result.Slides[0].Objects[0].Text);
        Assert.Equal(changedTitle.Bounds.X, result.Slides[0].Objects[0].Bounds.X, 3);
        Assert.Equal("West region", result.Slides[0].Objects[1].Table!.Rows[0].Cells[0].Text);
        Assert.Equal(table.Table.Merges.ToArray(), result.Slides[0].Objects[1].Table!.Merges.ToArray());
        Assert.Equal("Final notes.", result.Slides[0].Notes);
        Assert.True(result.Slides[0].Hidden);
    }

    [Fact]
    public async Task RenamingAndHidingObjectsPatchesNativePropertiesAndKeepsForeignParts()
    {
        string path = await Fixture();
        var original = Parts(path);
        await using var session = await PowerPointSdk.OpenAsync(path);
        var slide = PowerPointSdk.GetDocument(session).Slides[0];
        var shape = slide.Objects[0];
        PowerPointSdk.SetObjectProperties(session, slide.Id, shape.Id, name: "Regional revenue", hidden: true);
        var preview = session.PreviewSave(path);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "PPT-PACKAGE-PRESERVED");
        Assert.True((await session.SaveAsync(path)).SourceCommitted);
        var actual = Parts(path);
        AssertUnchanged(original, actual, "[Content_Types].xml", "_rels/.rels", "ppt/slides/slide1.xml");
        var xml = Parse(actual["ppt/slides/slide1.xml"]);
        var properties = xml.Descendants(P + "sp").First().Descendants(P + "cNvPr").Single();
        Assert.Equal("Regional revenue", (string?)properties.Attribute("name"));
        Assert.Equal("1", (string?)properties.Attribute("hidden"));
        Assert.Equal("preserve slide extension", xml.Descendants(Vendor + "record").Single().Value);
        await using var reopened = await PowerPointSdk.OpenAsync(path);
        var changed = PowerPointSdk.GetDocument(reopened).Slides[0].Objects[0];
        Assert.Equal(shape.Id, changed.Id);
        Assert.True(changed.Hidden);
        Assert.Equal("Regional revenue", changed.Name);
        Assert.Equal(shape.Text, changed.Text);
    }

    [Fact]
    public async Task MovingATableWithinATransformedGroupKeepsTheNativeTableAndPackage()
    {
        string path = await Fixture(grouped: true);
        var original = Parts(path);
        await using var session = await PowerPointSdk.OpenAsync(path);
        var slide = PowerPointSdk.GetDocument(session).Slides[0];
        var group = Assert.Single(slide.Objects);
        var table = group.Group!.Children[1];
        var frame = PowerPointSdk.GetObjectGeometry(session, slide.Id, table.Id);
        PowerPointSdk.MoveObjects(session, slide.Id, [table.Id], 21, -8, bypassSnapping: true);
        var next = PowerPointSdk.GetDocument(session).Slides[0].Objects[0].Group!.Children[1];
        Assert.Equal(table.Bounds.Width, next.Bounds.Width);
        Assert.Equal(table.Bounds.Height, next.Bounds.Height);
        Assert.Contains(session.PreviewSave(path).Notices, item => item.Code == "PPT-PACKAGE-PRESERVED");
        Assert.True((await session.SaveAsync(path)).SourceCommitted);
        var actual = Parts(path);
        const string slidePart = "ppt/slides/slide1.xml";
        AssertUnchanged(original, actual, "[Content_Types].xml", "_rels/.rels", slidePart);
        var before = Parse(original[slidePart]);
        var after = Parse(actual[slidePart]);
        Assert.True(XNode.DeepEquals(before.Descendants(A + "tbl").Single(), after.Descendants(A + "tbl").Single()));
        Assert.True(XNode.DeepEquals(before.Descendants(P + "grpSp").Single().Element(P + "grpSpPr"),
            after.Descendants(P + "grpSp").Single().Element(P + "grpSpPr")));
        await using var reopened = await PowerPointSdk.OpenAsync(path);
        var position = PowerPointSdk.GetObjectGeometry(reopened, slide.Id, table.Id);
        Assert.InRange(Math.Abs(position.Bounds.X - (frame.Bounds.X + 21)), 0, .001);
        Assert.InRange(Math.Abs(position.Bounds.Y - (frame.Bounds.Y - 8)), 0, .001);
    }

    [Fact]
    public async Task AddingAndEditingNativeHandoutFieldsKeepsTheSourceSlidesAndNotes()
    {
        string path = await Fixture();
        var original = Parts(path);
        await using var session = await PowerPointSdk.OpenAsync(path);
        var master = new PresentationPrintMaster
        {
            Header = new("Planning packet"),
            Footer = new("Internal distribution"),
            PageNumber = new(Visible: false),
            Background = "#E5F6F2"
        };
        PowerPointSdk.SetHandoutMaster(session, master);
        Assert.False(session.PreviewSave(path).RequiresConfirmation);
        Assert.True((await session.SaveAsync(path)).SourceCommitted);
        var created = Parts(path);
        AssertUnchanged(original, created, "[Content_Types].xml", "_rels/.rels", "ppt/presentation.xml", "ppt/_rels/presentation.xml.rels");
        const string masterPath = "ppt/handoutMasters/worksHandoutMaster.xml";
        var root = Parse(created[masterPath]);
        Assert.Equal("0", (string?)root.Element(P + "hf")?.Attribute("sldNum"));
        Assert.Contains(root.Descendants(A + "t"), value => value.Value == "Planning packet");

        await using var reopened = await PowerPointSdk.OpenAsync(path);
        var loaded = Assert.IsType<PresentationPrintMaster>(PowerPointSdk.GetHandoutMaster(reopened));
        Assert.Equal(master.Background, loaded.Background);
        Assert.False(loaded.PageNumber!.Visible);
        Assert.Equal(master.Footer.Text, loaded.Footer!.Text);
        PowerPointSdk.SetHandoutMaster(reopened, loaded with { Header = loaded.Header! with { Text = "Revised packet" } });
        Assert.True((await reopened.SaveAsync(path)).SourceCommitted);
        var patched = Parts(path);
        AssertUnchanged(created, patched, masterPath);
        Assert.Contains(Parse(patched[masterPath]).Descendants(A + "t"), value => value.Value == "Revised packet");
    }

    [Fact]
    public async Task SourceCopyRetainsEmbeddedContentWhenOpenedFromAStream()
    {
        string path = await Fixture();
        var original = Parts(path);
        await using var input = File.OpenRead(path);
        await using var session = await PowerPointSdk.OpenAsync(input, new("source.pptx"));
        var model = PowerPointSdk.GetDocument(session);
        Apply(session, model.Slides.SetItem(0, model.Slides[0] with { Notes = "Updated speaker notes" }));

        using var output = new MemoryStream();
        var receipt = await session.SaveCopyAsync(output, WorksFormat.Pptx);
        Assert.False(receipt.SourceCommitted);
        using var copy = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true);
        AssertUnchanged(original, ReadParts(copy), "[Content_Types].xml", "_rels/.rels", "ppt/notesSlides/notesSlide1.xml");
        Assert.Equal(original["ppt/notesSlides/notesSlide1.xml"], Parts(path)["ppt/notesSlides/notesSlide1.xml"]);
    }

    [Fact]
    public async Task RemovingAnObjectWithOpaquePackageContentRequiresAnExplicitCopy()
    {
        string path = await Fixture();
        byte[] bytes = await File.ReadAllBytesAsync(path);
        await using var session = await PowerPointSdk.OpenAsync(path);
        var model = PowerPointSdk.GetDocument(session);
        var slide = model.Slides[0];
        Apply(session, model.Slides.SetItem(0, slide with { Objects = slide.Objects.RemoveAt(0) }));

        var preview = session.PreviewSave(path);
        Assert.Contains(preview.Notices, item => item.Code == "PPT-PACKAGE-DEPENDENCY" && item.Location == "ppt/slides/slide1.xml");
        Assert.True(preview.RequiresConfirmation);
        await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveAsync(path, new(AllowLoss: true)));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));

        string copy = Path.Combine(_folder.FullName, "revised.pptx");
        await session.SaveAsync(copy, new(AllowLoss: true));
        await using var result = await PowerPointSdk.OpenAsync(copy);
        Assert.Single(PowerPointSdk.GetDocument(result).Slides[0].Objects);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task UpdatingASeparateParagraphPreservesANativeFieldAndItsRelationships()
    {
        string path = await Fixture(withField: true);
        var baseline = Parts(path);
        await using var session = await PowerPointSdk.OpenAsync(path);
        var deck = PowerPointSdk.GetDocument(session);
        var slide = deck.Slides[0];
        var title = slide.Objects[0];
        var rich = title.RichText!;
        var revised = rich.Paragraphs[0].EditText("FY27 results");
        PowerPointSdk.SetRichText(session, slide.Id, title.Id, new(rich.Paragraphs.SetItem(0, revised)));
        await session.SaveAsync(path);
        var saved = Parts(path);
        AssertUnchanged(baseline, saved, "[Content_Types].xml", "_rels/.rels", "ppt/slides/slide1.xml");
        Assert.True(XNode.DeepEquals(Parse(baseline["ppt/slides/slide1.xml"]).Descendants(A + "fld").Single(),
            Parse(saved["ppt/slides/slide1.xml"]).Descendants(A + "fld").Single()));

        var reopened = PowerPointSdk.GetDocument(session);
        rich = reopened.Slides[0].Objects[0].RichText!;
        PowerPointSdk.SetRichText(session, slide.Id, title.Id,
            new(rich.Paragraphs.SetItem(1, rich.Paragraphs[1].EditText("Try to overwrite field"))));
        Assert.Contains(session.PreviewSave(path).Notices, item => item.Code == "PPT-PACKAGE-DEPENDENCY" &&
            item.Location.StartsWith("ppt/slides/slide1.xml#shape-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InsertingAnAuthoredPagePreservesExistingSlidesAndUsesTheirLayoutAndShows()
    {
        string path = await Fixture(withStructure: true);
        const string main = "ppt/presentation.xml";
        var original = Parts(path);
        await using var session = await PowerPointSdk.OpenAsync(path);
        var baseline = PowerPointSdk.GetDocument(session);
        var layout = baseline.Design!.Layouts.Single(item => item.Id == baseline.Slides[0].Design!.LayoutId);
        var text = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(60, 75, 360, 48), "综合评审")
            { ClickAction = new(SlideActionKind.Slide, baseline.Slides[2].Id) };
        var inserted = PowerPointSdk.CreateFromLayout(layout) with { Objects = [text], Notes = "浏览关键指标。" };
        PowerPointSdk.InsertSlide(session, 1, inserted);
        var show = Assert.Single(baseline.CustomShows) with { SlideIds = [inserted.Id, baseline.Slides[2].Id] };
        PowerPointSdk.SetCustomShows(session, [show], show.Id);
        Assert.Equal(SavePreflightState.PreservesSource, session.PreflightSave(path).State);
        Assert.True((await session.SaveAsync(path)).SourceCommitted);

        var saved = Parts(path);
        AssertUnchanged(original, saved, "[Content_Types].xml", "_rels/.rels", main, "ppt/_rels/presentation.xml.rels", "ppt/presProps.xml");
        var native = Parse(saved[main]).Element(P + "sldIdLst")!.Elements().Select(node => (uint)node.Attribute("id")!).ToArray();
        Assert.Equal(new uint[] { 256, 259, 257, 258 }, native);
        Assert.Equal(4, saved.Keys.Count(part => part.StartsWith("ppt/slides/slide", StringComparison.Ordinal)));
        await using var reopened = await PowerPointSdk.OpenAsync(path);
        var deck = PowerPointSdk.GetDocument(reopened);
        Assert.Equal(baseline.Slides.Select(slide => slide.Id).Take(1).Concat([inserted.Id]).Concat(baseline.Slides.Skip(1).Select(slide => slide.Id)),
            deck.Slides.Select(slide => slide.Id));
        var current = deck.Slides[1];
        Assert.Equal(layout.Id, current.Design?.LayoutId);
        Assert.Equal(inserted.Notes, current.Notes);
        Assert.Equal(text.Id, Assert.Single(current.Objects).Id);
        Assert.Equal(baseline.Slides[2].Id, current.Objects[0].ClickAction?.TargetSlideId);
        Assert.Equal(show.SlideIds.AsEnumerable(), PowerPointSdk.GetSlideShowOrder(reopened));
        Assert.Equal(new[] { baseline.Slides[0].Id, inserted.Id, baseline.Slides[1].Id }, deck.Sections[0].SlideIds);
    }

    [Fact]
    public async Task SuccessiveInsertAndCopyKeepNativeNotesChartsAndIndependentEditIdentities()
    {
        string path = Path.Combine(_folder.FullName, "native-copy.pptx");
        var cover = new Slide(Guid.NewGuid(), "#FFFFFF", []);
        await using (var source = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [cover])))
            await source.SaveAsync(path);
        var original = Parts(path);

        await using var session = await PowerPointSdk.OpenAsync(path);
        var chart = new SlideChart(WorksheetChartKind.Line, "Growth", ["Pilot", "Launch"], [new("Units", [18, 31], "#7657C6")]);
        var title = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(50, 30, 240, 44), "Release");
        var column = new SlideObject(Guid.NewGuid(), SlideObjectKind.Chart, new(50, 96, 380, 210)) { Chart = chart };
        var page = new Slide(Guid.NewGuid(), "#FFFFFF", [title, column], "Briefing notes.")
        {
            Animations = [new(Guid.NewGuid(), title.Id, SlideAnimationKind.Appear, SlideAnimationTrigger.OnClick, DurationMilliseconds: 1)]
        };
        PowerPointSdk.InsertSlide(session, 1, page);
        var comment = new AddSlideComment(Guid.NewGuid(), page.Id, title.Id, new(Guid.NewGuid(), "Lou", "Check the chart.", Initials: "L"));
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "review", [comment]));
        Assert.Equal(SavePreflightState.PreservesSource, session.PreflightSave(path).State);
        Assert.True((await session.SaveAsync(path)).SourceCommitted);
        var first = Parts(path);
        AssertUnchanged(original, first, "[Content_Types].xml", "ppt/presentation.xml", "ppt/_rels/presentation.xml.rels", "jalium/identities.xml");
        Assert.Contains(first.Keys, key => key.StartsWith("ppt/notesMasters/", StringComparison.Ordinal) && key.EndsWith(".xml", StringComparison.Ordinal));
        Assert.Contains("ppt/commentAuthors.xml", first.Keys);

        Guid duplicate = Guid.NewGuid();
        PowerPointSdk.DuplicateSlide(session, page.Id, duplicate);
        var draft = PowerPointSdk.GetDocument(session).Slides;
        var copiedChart = chart with { Series = [new("Units", [18, 42], "#7657C6")] };
        Apply(session, draft.SetItem(2, draft[2] with { Objects = draft[2].Objects.SetItem(1, draft[2].Objects[1] with { Chart = copiedChart }) }));
        var copyPreview = session.PreflightSave(path);
        Assert.Equal(SavePreflightState.PreservesSource, copyPreview.State);
        Assert.Contains(copyPreview.Notices, item => item.Code == "PPT-PACKAGE-NATIVE-SLIDE-COPY");
        Assert.True((await session.SaveAsync(path)).SourceCommitted);
        var second = Parts(path);
        AssertUnchanged(first, second, "[Content_Types].xml", "ppt/presentation.xml", "ppt/_rels/presentation.xml.rels",
            "jalium/identities.xml", "ppt/commentAuthors.xml");
        Assert.Equal(2, second.Keys.Count(key => key.StartsWith("ppt/embeddings/", StringComparison.Ordinal) && key.EndsWith(".xlsx", StringComparison.Ordinal)));
        await using (var reopened = await PowerPointSdk.OpenAsync(path))
        {
            var deck = PowerPointSdk.GetDocument(reopened);
            var copy = deck.Slides[2];
            Assert.Equal(duplicate, copy.Id);
            Assert.Equal(page.Notes, copy.Notes);
            Assert.NotEqual(title.Id, copy.Objects[0].Id);
            Assert.NotEqual(column.Id, copy.Objects[1].Id);
            Assert.True(chart.HasSameData(deck.Slides[1].Objects[1].Chart));
            Assert.True(copiedChart.HasSameData(copy.Objects[1].Chart));
            Assert.NotEqual(page.Animations[0].Id, Assert.Single(copy.Animations).Id);
            Assert.Equal(copy.Objects[0].Id, copy.Animations[0].ObjectId);
            var annotation = Assert.Single(deck.CommentThreads, item => item.Anchor.SlideId == duplicate);
            Assert.NotEqual(comment.ThreadId, annotation.Id);
            Assert.NotEqual(comment.Message.Id, annotation.Messages[0].Id);
            Assert.Equal(copy.Objects[0].Id, annotation.Anchor.ObjectId);
        }

        var edited = PowerPointSdk.GetDocument(session);
        var current = edited.Slides[2];
        Apply(session, edited.Slides.SetItem(2, current with { Objects = current.Objects.SetItem(0, current.Objects[0] with { Text = "Release notes" }) }));
        Assert.Equal(SavePreflightState.PreservesSource, session.PreflightSave(path).State);
        Assert.True((await session.SaveAsync(path)).SourceCommitted);
        await using var final = await PowerPointSdk.OpenAsync(path);
        Assert.Equal("Release", PowerPointSdk.GetDocument(final).Slides[1].Objects[0].Text);
        Assert.Equal("Release notes", PowerPointSdk.GetDocument(final).Slides[2].Objects[0].Text);
    }

    [Fact]
    public async Task CopiesOpaqueSlideMarkupAndNestedPartsAndRebasesItsNativeIdentities()
    {
        const string main = "ppt/presentation.xml";
        const string sourcePart = "ppt/slides/slide1.xml";
        const string originalNotes = "ppt/notesSlides/notesSlide1.xml";
        const string binary = "ppt/embeddings/opaque.bin";
        const string childFile = "评审记录.bin";
        const string child = "ppt/embeddings/" + childFile;
        const string binaryRelationships = "ppt/embeddings/_rels/opaque.bin.rels";
        XNamespace creationNamespace = "http://schemas.microsoft.com/office/drawing/2014/main";
        Guid drawingId = Guid.NewGuid();
        string path = await Fixture(withStructure: true);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var source = ReadPart(zip, sourcePart);
            var extension = source.Descendants(Vendor + "record").Single();
            extension.SetAttributeValue(R + "id", "rIdOpaque");
            extension.SetAttributeValue("drawing", drawingId.ToString("B"));
            extension.Parent!.Parent!.Add(new XElement(P + "ext", new XAttribute("uri", "{BB962C8B-B14F-4D97-AF65-F5344CB8AC3E}"),
                new XElement(P14 + "creationId", new XAttribute("val", 417))));
            var properties = source.Descendants(P + "cNvPr").Skip(1).First();
            properties.Add(new XElement(A + "extLst", new XElement(A + "ext", new XAttribute("uri", "{FF2B5EF4-FFF2-40B4-BE49-F238E27FC236}"),
                new XElement(creationNamespace + "creationId", new XAttribute("id", drawingId.ToString("B"))))));
            WritePart(zip, sourcePart, source);
            var notes = ReadPart(zip, originalNotes);
            notes.Add(new XElement(P + "extLst", new XElement(P + "ext", new XAttribute("uri", Vendor.NamespaceName),
                new XElement(Vendor + "notesData", "keep alongside editable speaker notes"))));
            WritePart(zip, originalNotes, notes);

            var types = ReadPart(zip, "[Content_Types].xml");
            types.Add(new XElement(types.Name.Namespace + "Override", new XAttribute("PartName", "/ppt/embeddings/" + Uri.EscapeDataString(childFile)),
                new XAttribute("ContentType", "application/octet-stream")));
            WritePart(zip, "[Content_Types].xml", types);
            using (var payload = zip.CreateEntry(child).Open()) payload.Write([95, 62, 11]);
            var rel = ReadPart(zip, "ppt/slides/_rels/slide1.xml.rels").Name.Namespace;
            WritePart(zip, binaryRelationships, new XElement(rel + "Relationships",
                new XElement(rel + "Relationship", new XAttribute("Id", "rIdChild"),
                    new XAttribute("Type", "urn:example:opaque-child"), new XAttribute("Target", Uri.EscapeDataString(childFile)))));
        }

        var original = Parts(path);
        await using var session = await PowerPointSdk.OpenAsync(path);
        var baseline = PowerPointSdk.GetDocument(session).Slides[0];
        Guid duplicate = Guid.NewGuid();
        PowerPointSdk.DuplicateSlide(session, baseline.Id, duplicate);
        var draft = PowerPointSdk.GetDocument(session).Slides;
        Apply(session, draft.SetItem(1, draft[1] with
        {
            Notes = "Review the revised summary.",
            Objects = draft[1].Objects.SetItem(0, draft[1].Objects[0] with { AlternateText = "Independent cover" })
        }));
        var decision = session.PreflightSave(path);
        Assert.Equal(SavePreflightState.PreservesSource, decision.State);
        Assert.Contains(decision.Notices, item => item.Code == "PPT-PACKAGE-NATIVE-SLIDE-COPY" && item.Location == sourcePart &&
            item.Targets.Any(target => target.ContainerId == duplicate));
        Assert.True((await session.SaveAsync(path)).SourceCommitted);

        var saved = Parts(path);
        AssertUnchanged(original, saved, "[Content_Types].xml", "_rels/.rels", main, "ppt/_rels/presentation.xml.rels");
        string copiedSlide = Assert.Single(saved.Keys.Except(original.Keys), name =>
            name.StartsWith("ppt/slides/slide", StringComparison.Ordinal));
        var root = Parse(saved[copiedSlide]);
        var duplicateRecord = Assert.Single(root.Descendants(Vendor + "record"));
        Assert.Equal("preserve slide extension", duplicateRecord.Value);
        Assert.Equal("rIdOpaque", (string?)duplicateRecord.Attribute(R + "id"));
        Guid copiedDrawing = Guid.Parse((string)root.Descendants(creationNamespace + "creationId").Single().Attribute("id")!);
        Assert.NotEqual(drawingId, copiedDrawing);
        Assert.Equal(copiedDrawing, Guid.Parse((string)duplicateRecord.Attribute("drawing")!));
        Assert.NotEqual(417u, (uint)root.Descendants(P14 + "creationId").Single().Attribute("val")!);

        string copiedRel = "ppt/slides/_rels/" + Path.GetFileName(copiedSlide) + ".rels";
        var relationships = Parse(saved[copiedRel]).Elements().ToArray();
        string copiedBinary = ((string)relationships.Single(link => (string?)link.Attribute("Id") == "rIdOpaque").Attribute("Target")!).TrimStart('/');
        Assert.NotEqual(binary, copiedBinary);
        Assert.Equal(original[binary], saved[copiedBinary]);
        var children = Parse(saved["ppt/embeddings/_rels/" + Path.GetFileName(copiedBinary) + ".rels"]).Elements().Single();
        string copiedChild = Uri.UnescapeDataString(((string)children.Attribute("Target")!).TrimStart('/'));
        Assert.NotEqual(child, copiedChild);
        Assert.Equal(original[child], saved[copiedChild]);
        string copiedNotes = ((string)relationships.Single(link => (string?)link.Attribute("Type") == R.NamespaceName + "/notesSlide")
            .Attribute("Target")!).TrimStart('/');
        Assert.Equal("keep alongside editable speaker notes", Parse(saved[copiedNotes]).Descendants(Vendor + "notesData").Single().Value);
        var notesBack = Parse(saved["ppt/notesSlides/_rels/" + Path.GetFileName(copiedNotes) + ".rels"]).Elements()
            .Single(link => (string?)link.Attribute("Type") == R.NamespaceName + "/slide");
        Assert.Equal("/" + copiedSlide, (string?)notesBack.Attribute("Target"));

        await using var reopened = await PowerPointSdk.OpenAsync(path);
        var output = PowerPointSdk.GetDocument(reopened).Slides[1];
        Assert.Equal(duplicate, output.Id);
        Assert.Equal("Review the revised summary.", output.Notes);
        Assert.Equal("Independent cover", output.Objects[0].AlternateText);
        Assert.NotEqual(baseline.Objects[0].Id, output.Objects[0].Id);
        Assert.NotEqual(baseline.Animations[0].Id, Assert.Single(output.Animations).Id);
        PowerPointSdk.DuplicateSlide(reopened, output.Id, Guid.NewGuid());
        Assert.Equal(SavePreflightState.PreservesSource, reopened.PreflightSave(path).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyingOpaquePageLocatesTheDependencyBeforeAnOriginalSave(bool removeIntermediateCopy)
    {
        string path = await Fixture(withStructure: true);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            const string relationships = "ppt/slides/_rels/slide1.xml.rels";
            var rel = ReadPart(zip, relationships);
            rel.Add(new XElement(rel.Name.Namespace + "Relationship", new XAttribute("Id", "rIdOtherPage"),
                new XAttribute("Type", "urn:example:opaque-page-reference"), new XAttribute("Target", "slide2.xml")));
            WritePart(zip, relationships, rel);
        }
        var original = Parts(path);
        await using var session = await PowerPointSdk.OpenAsync(path);
        Guid source = PowerPointSdk.GetDocument(session).Slides[0].Id;
        Guid copy = Guid.NewGuid();
        PowerPointSdk.DuplicateSlide(session, source, copy);
        if (removeIntermediateCopy)
        {
            PowerPointSdk.DuplicateSlide(session, copy, Guid.NewGuid());
            Apply(session, PowerPointSdk.GetDocument(session).Slides.RemoveAt(1));
        }

        var decision = session.PreflightSave(path);
        Assert.Equal(SavePreflightState.RequiresNewDestination, decision.State);
        Assert.Contains(decision.Notices, item => item.Code == "PPT-PACKAGE-SLIDE-ORDER" && item.Location == "ppt/slides/slide1.xml" &&
            item.Targets.Any(target => target.ContainerId == source));
        AssertUnchanged(original, Parts(path));
    }

    [Fact]
    public async Task ReorderingSectionsAndSlidesKeepsTheOriginalPartsAndStableIdsOnRepeatedSaves()
    {
        string path = await Fixture(withStructure: true);
        const string mainPart = "ppt/presentation.xml";
        const string linkedPart = "ppt/slides/slide1.xml";
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var slide = ReadPart(zip, linkedPart);
            slide.Descendants(P + "cNvPr").Skip(1).First().AddFirst(new XElement(A + "hlinkClick",
                new XAttribute(R + "id", ""), new XAttribute("action", "ppaction://hlinkshowjump?jump=2"),
                new XAttribute("tooltip", "Appendix link")));
            WritePart(zip, linkedPart, slide);
            var main = ReadPart(zip, mainPart);
            main.Element(P + "extLst")!.Add(new XElement(P + "ext", new XAttribute("uri", Vendor.NamespaceName),
                new XElement(Vendor + "deckRecord", "Retain presentation metadata")));
            WritePart(zip, mainPart, main);
        }

        var original = Parts(path);
        await using var opened = await PowerPointSdk.OpenAsync(path);
        var baseline = PowerPointSdk.GetDocument(opened);
        var (primary, secondary, third) = (baseline.Slides[0], baseline.Slides[1], baseline.Slides[2]);
        Guid opening = baseline.Sections[0].Id, closing = baseline.Sections[1].Id;
        Guid animation = Assert.Single(primary.Animations).Id;
        Assert.Equal(secondary.Id, primary.Objects[0].ClickAction?.TargetSlideId);

        PowerPointSdk.MoveSection(opened, closing, 0);
        PowerPointSdk.RenameSection(opened, opening, "详细结果");
        var moved = PowerPointSdk.GetDocument(opened);
        var revised = moved.Slides.Single(slide => slide.Id == primary.Id);
        var addition = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(45, 230, 150, 40), "摘要");
        Apply(opened, moved.Slides.Replace(revised, revised with { Objects = revised.Objects.Add(addition) }));
        Assert.Equal(SavePreflightState.PreservesSource, opened.PreflightSave(path).State);
        Assert.True((await opened.SaveAsync(path)).SourceCommitted);

        var first = Parts(path);
        AssertUnchanged(original, first, "[Content_Types].xml", "_rels/.rels", mainPart, linkedPart);
        Assert.Equal(new uint[] { 258, 256, 257 }, Parse(first[mainPart]).Element(P + "sldIdLst")!.Elements()
            .Select(node => (uint)node.Attribute("id")!));
        Assert.Equal("Retain presentation metadata", Parse(first[mainPart]).Descendants(Vendor + "deckRecord").Single().Value);
        Assert.Equal("ppaction://hlinkshowjump?jump=3", (string?)Parse(first[linkedPart]).Descendants(A + "hlinkClick").Single().Attribute("action"));

        PowerPointSdk.MoveSlideToSection(opened, secondary.Id, closing);
        Guid empty = Guid.NewGuid();
        PowerPointSdk.AddSection(opened, empty, "备用");
        Assert.True(opened.Undo());
        Assert.True(opened.Redo());
        Assert.True((await opened.SaveAsync(path)).SourceCommitted);
        var second = Parts(path);
        AssertUnchanged(first, second, mainPart, linkedPart, "ppt/works-source-identities.xml");
        Assert.Equal("ppaction://hlinkshowjump?jump=2", (string?)Parse(second[linkedPart]).Descendants(A + "hlinkClick").Single().Attribute("action"));

        await using var readback = await PowerPointSdk.OpenAsync(path);
        var result = PowerPointSdk.GetDocument(readback);
        Assert.Equal(baseline.Id, result.Id);
        Assert.Equal(new[] { third.Id, secondary.Id, primary.Id }, result.Slides.Select(slide => slide.Id));
        Assert.Equal(new[] { "Closing", "详细结果", "备用" }, result.Sections.Select(section => section.Name));
        Assert.Equal(new[] { third.Id, secondary.Id }, result.Sections[0].SlideIds);
        Assert.Equal(new[] { secondary.Id, third.Id }, Assert.Single(result.CustomShows).SlideIds);
        Assert.Equal(primary.Objects.Select(item => item.Id).Append(addition.Id), result.Slides[2].Objects.Select(item => item.Id));
        Assert.Equal(animation, Assert.Single(result.Slides[2].Animations).Id);
        Assert.Equal(secondary.Id, result.Slides[2].Objects[0].ClickAction?.TargetSlideId);
        Assert.Equal("Appendix link", result.Slides[2].Objects[0].ClickAction?.ScreenTip);
    }

    [Fact]
    public async Task RemovingSlidesUpdatesLinksAndShowsAndRetainsUnrelatedNativeParts()
    {
        string path = await Fixture(withStructure: true);
        const string main = "ppt/presentation.xml";
        const string mainRelations = "ppt/_rels/presentation.xml.rels";
        const string first = "ppt/slides/slide1.xml";
        const string firstRelations = "ppt/slides/_rels/slide1.xml.rels";
        const string second = "ppt/slides/slide2.xml";
        const string secondRelations = "ppt/slides/_rels/slide2.xml.rels";
        const string secondNotes = "ppt/notesSlides/notesSlide2.xml";
        const string secondNotesRelations = "ppt/notesSlides/_rels/notesSlide2.xml.rels";
        const string third = "ppt/slides/slide3.xml";
        const string detached = "ppt/embeddings/detached.bin";
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var slide = ReadPart(zip, first);
            var shapes = slide.Descendants(P + "cNvPr").Skip(1).ToArray();
            shapes[0].AddFirst(new XElement(A + "hlinkClick", new XAttribute(R + "id", "rIdRemoved"),
                new XAttribute("action", "ppaction://hlinksldjump")));
            shapes[1].AddFirst(new XElement(A + "hlinkClick", new XAttribute(R + "id", ""),
                new XAttribute("action", "ppaction://hlinkshowjump?jump=3")));
            WritePart(zip, first, slide);
            var relationships = ReadPart(zip, firstRelations);
            relationships.Add(new XElement(relationships.Name.Namespace + "Relationship",
                new XAttribute("Id", "rIdRemoved"), new XAttribute("Type", R.NamespaceName + "/slide"), new XAttribute("Target", "slide2.xml")));
            WritePart(zip, firstRelations, relationships);

            var owned = ReadPart(zip, secondRelations);
            owned.Add(new XElement(owned.Name.Namespace + "Relationship", new XAttribute("Id", "rIdDetached"),
                new XAttribute("Type", "urn:example:extension-payload"), new XAttribute("Target", "../embeddings/detached.bin")));
            WritePart(zip, secondRelations, owned);
            var types = ReadPart(zip, "[Content_Types].xml");
            types.Add(new XElement(types.Name.Namespace + "Override", new XAttribute("PartName", "/" + detached),
                new XAttribute("ContentType", "application/octet-stream")));
            WritePart(zip, "[Content_Types].xml", types);
            using var bytes = zip.CreateEntry(detached).Open();
            bytes.Write([41, 91, 13]);
        }

        var original = Parts(path);
        await using var session = await PowerPointSdk.OpenAsync(path);
        var baseline = PowerPointSdk.GetDocument(session);
        var (cover, removed, appendix) = (baseline.Slides[0], baseline.Slides[1], baseline.Slides[2]);
        Assert.Equal(removed.Id, cover.Objects[0].ClickAction?.TargetSlideId);
        Apply(session, baseline.Slides.RemoveAt(1));
        var preflight = session.PreflightSave(path);
        Assert.Equal(SavePreflightState.PreservesSource, preflight.State);
        Assert.Contains(preflight.Notices, item => item.Code == "PPT-PACKAGE-RETAINED-PART" && item.Location == detached);
        Assert.True((await session.SaveAsync(path)).SourceCommitted);

        var written = Parts(path);
        AssertUnchanged(original, written, "[Content_Types].xml", "_rels/.rels", main, mainRelations, first, firstRelations,
            second, secondRelations, secondNotes, secondNotesRelations);
        Assert.DoesNotContain(second, written.Keys);
        Assert.DoesNotContain(secondRelations, written.Keys);
        Assert.DoesNotContain(secondNotes, written.Keys);
        Assert.DoesNotContain(secondNotesRelations, written.Keys);
        Assert.DoesNotContain(Parse(written["[Content_Types].xml"]).Elements(), node =>
            (string?)node.Attribute("PartName") == "/" + second || (string?)node.Attribute("PartName") == "/" + secondNotes);
        Assert.DoesNotContain(Parse(written[firstRelations]).Elements(), item => (string?)item.Attribute("Id") == "rIdRemoved");
        Assert.Equal("ppaction://hlinkshowjump?jump=2",
            (string?)Parse(written[first]).Descendants(A + "hlinkClick").Single().Attribute("action"));
        await using (var reopened = await PowerPointSdk.OpenAsync(path))
        {
            var result = PowerPointSdk.GetDocument(reopened);
            Assert.Equal(new[] { cover.Id, appendix.Id }, result.Slides.Select(slide => slide.Id));
            Assert.Equal(cover.Animations[0].Id, result.Slides[0].Animations[0].Id);
            Assert.Equal(appendix.Objects[0].Id, result.Slides[1].Objects[0].Id);
            Assert.Equal(new[] { cover.Id }, result.Sections[0].SlideIds);
            Assert.Equal(new[] { appendix.Id }, Assert.Single(result.CustomShows).SlideIds);
            Assert.Null(result.Slides[0].Objects[0].ClickAction);
            Assert.Equal(appendix.Id, result.Slides[0].Objects[1].ClickAction?.TargetSlideId);
        }

        Apply(session, PowerPointSdk.GetDocument(session).Slides.RemoveAt(1));
        Assert.Equal(SavePreflightState.PreservesSource, session.PreflightSave(path).State);
        Assert.True((await session.SaveAsync(path)).SourceCommitted);
        var repeated = Parts(path);
        Assert.DoesNotContain(third, repeated.Keys);
        Assert.Empty(Parse(repeated[first]).Descendants(A + "hlinkClick"));
        await using var final = await PowerPointSdk.OpenAsync(path);
        Assert.Equal(cover.Id, Assert.Single(PowerPointSdk.GetDocument(final).Slides).Id);
        Assert.Empty(PowerPointSdk.GetDocument(final).CustomShows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpaqueReferencesInSurvivingSlideBlockOriginalDeletionBeforeWriting(bool numberedLink)
    {
        string path = await Fixture(withStructure: true);
        const string owner = "ppt/slides/slide3.xml";
        const string relations = "ppt/slides/_rels/slide3.xml.rels";
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var slide = ReadPart(zip, owner);
            var record = new XElement(Vendor + "record");
            if (numberedLink)
                record.Add(new XElement(A + "hlinkClick", new XAttribute(R + "id", ""),
                    new XAttribute("action", "ppaction://hlinkshowjump?jump=2")));
            else
                record.SetAttributeValue(R + "id", "rIdVendorTarget");
            slide.Add(new XElement(P + "extLst", new XElement(P + "ext", new XAttribute("uri", Vendor.NamespaceName),
                record)));
            WritePart(zip, owner, slide);
            if (!numberedLink)
            {
                var relationships = ReadPart(zip, relations);
                relationships.Add(new XElement(relationships.Name.Namespace + "Relationship", new XAttribute("Id", "rIdVendorTarget"),
                    new XAttribute("Type", "urn:example:protected-slide-link"), new XAttribute("Target", "slide2.xml")));
                WritePart(zip, relations, relationships);
            }
        }

        var original = Parts(path);
        await using var session = await PowerPointSdk.OpenAsync(path);
        var deck = PowerPointSdk.GetDocument(session);
        Apply(session, deck.Slides.RemoveAt(1));
        var preview = session.PreflightSave(path);
        Assert.Equal(SavePreflightState.RequiresNewDestination, preview.State);
        Assert.Contains(preview.Notices, item => item.Code == "PPT-PACKAGE-SLIDE-ORDER" && item.Location == owner &&
            item.Targets.Any(target => target.ContainerId == deck.Slides[1].Id));
        await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveAsync(path, new(AllowLoss: true)));
        AssertUnchanged(original, Parts(path));
    }

    [Fact]
    public async Task RemapsAContiguousShowRangeAndProtectsTheSourceWhenItWouldSplit()
    {
        string path = await Fixture(withStructure: true);
        const string propertiesPart = "ppt/presProps.xml";
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var rels = ReadPart(zip, "ppt/_rels/presentation.xml.rels");
            if (zip.GetEntry(propertiesPart) is null)
            {
                rels.Add(new XElement(rels.Name.Namespace + "Relationship", new XAttribute("Id", "rIdRangeProperties"),
                    new XAttribute("Type", R.NamespaceName + "/presProps"), new XAttribute("Target", "presProps.xml")));
                WritePart(zip, "ppt/_rels/presentation.xml.rels", rels);
                var types = ReadPart(zip, "[Content_Types].xml");
                types.Add(new XElement(types.Name.Namespace + "Override", new XAttribute("PartName", "/" + propertiesPart),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.presentationml.presProps+xml")));
                WritePart(zip, "[Content_Types].xml", types);
            }
            WritePart(zip, propertiesPart, new XElement(P + "presentationPr", new XElement(P + "showPr",
                new XElement(P + "sldRg", new XAttribute("st", 1), new XAttribute("end", 2)))));
        }
        await using var opened = await PowerPointSdk.OpenAsync(path);
        var deck = PowerPointSdk.GetDocument(opened);
        PowerPointSdk.MoveSection(opened, deck.Sections[1].Id, 0);
        Assert.Equal(SavePreflightState.PreservesSource, opened.PreflightSave(path).State);
        await opened.SaveAsync(path);
        var saved = Parts(path);
        var range = Parse(saved[propertiesPart]).Descendants(P + "sldRg").Single();
        Assert.Equal(2, (int)range.Attribute("st")!);
        Assert.Equal(3, (int)range.Attribute("end")!);

        PowerPointSdk.MoveSlide(opened, deck.Slides[1].Id, 0);
        var decision = opened.PreflightSave(path);
        Assert.Equal(SavePreflightState.RequiresNewDestination, decision.State);
        Assert.Contains(decision.Notices, notice => notice.Code == "PPT-PACKAGE-SLIDE-ORDER" && notice.Location == propertiesPart);
        await Assert.ThrowsAsync<WorksSdkException>(() => opened.SaveAsync(path, new(AllowLoss: true)));
        AssertUnchanged(saved, Parts(path));
    }

    [Fact]
    public async Task RenamingASectionKeepsItsOpaqueMetadataAndRejectsRemoval()
    {
        string path = await Fixture(withStructure: true);
        const string mainPart = "ppt/presentation.xml";
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var root = ReadPart(zip, mainPart);
            root.Descendants(P14 + "section").First().Add(new XElement(Vendor + "sectionRecord", "Keep section details"));
            WritePart(zip, mainPart, root);
        }
        await using var opened = await PowerPointSdk.OpenAsync(path);
        Guid section = PowerPointSdk.GetDocument(opened).Sections[0].Id;
        PowerPointSdk.RenameSection(opened, section, "原始节");
        Assert.Equal(SavePreflightState.PreservesSource, opened.PreflightSave(path).State);
        await opened.SaveAsync(path);
        var saved = Parts(path);
        var node = Parse(saved[mainPart]).Descendants(P14 + "section").First();
        Assert.Equal("原始节", (string?)node.Attribute("name"));
        Assert.Equal("Keep section details", node.Element(Vendor + "sectionRecord")?.Value);
        PowerPointSdk.RemoveSection(opened, section);
        Assert.Contains(opened.PreflightSave(path).Notices, notice => notice.Code == "PPT-PACKAGE-SLIDE-ORDER" && notice.Location == mainPart);
        await Assert.ThrowsAsync<WorksSdkException>(() => opened.SaveAsync(path, new(AllowLoss: true)));
        AssertUnchanged(saved, Parts(path));
    }

    private async Task<string> Fixture(bool withField = false, bool grouped = false, bool withStructure = false)
    {
        var table = new SlideTable([115, 115], [new(30, [new("East region"), new()]), new(30, [new("Actual"), new("Plan")])])
            { Merges = [new(0, 0, 0, 1)] };
        var title = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(36, 32, 480, 40)).WithRichText(new(
            [new([new("FY26 ", new(Bold: true)), new("results", new(Italic: true))])]));
        var grid = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(45, 105, table.Width, table.Height))
            { Table = table };
        var group = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, new(110, 100, 530, 171), Rotation: 38)
        {
            Group = new("Regional results", new(36, 32, 480, 133), [title, grid]), FlipHorizontal = true
        };
        var primary = new Slide(Guid.NewGuid(), "#FFFFFF", grouped ? [group] : [title, grid], "Read the east region summary.");
        var secondary = new Slide(Guid.NewGuid(), "#F7F7F7",
            [new(Guid.NewGuid(), SlideObjectKind.Text, new(40, 50, 410, 40), "Appendix")], "Appendix notes.");
        var deck = new PresentationDocument(Guid.NewGuid(), [primary, secondary]);
        if (withStructure)
        {
            var third = new Slide(Guid.NewGuid(), "#FAFAF4", [new(Guid.NewGuid(), SlideObjectKind.Text, new(40, 52, 410, 40), "Review")]);
            primary = primary with
            {
                Animations = [new(Guid.NewGuid(), title.Id, SlideAnimationKind.Appear, SlideAnimationTrigger.OnClick, DurationMilliseconds: 1)]
            };
            deck = deck with
            {
                Slides = [primary, secondary, third],
                Sections = [new(Guid.NewGuid(), "Opening", [primary.Id, secondary.Id]), new(Guid.NewGuid(), "Closing", [third.Id])],
                CustomShows = [new(Guid.NewGuid(), "Review", [secondary.Id, third.Id])]
            };
        }
        string path = Path.Combine(_folder.FullName, "source.pptx");
        await using (var source = PowerPointSdk.FromDocument(deck))
            await source.SaveAsync(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        var relationships = ReadPart(zip, "_rels/.rels");
        var identity = relationships.Elements().Single(element => ((string?)element.Attribute("Type"))?.EndsWith("/identity", StringComparison.Ordinal) == true);
        string identityPath = ((string)identity.Attribute("Target")!).TrimStart('/');
        identity.Remove();
        zip.GetEntry(identityPath)!.Delete();
        WritePart(zip, "_rels/.rels", relationships);
        var types = ReadPart(zip, "[Content_Types].xml");
        types.Elements().Where(element => (string?)element.Attribute("PartName") == "/" + identityPath).Remove();
        types.Add(new XElement(types.Name.Namespace + "Override",
            new XAttribute("PartName", "/ppt/embeddings/opaque.bin"), new XAttribute("ContentType", "application/octet-stream")));
        WritePart(zip, "[Content_Types].xml", types);
        using (var embedded = zip.CreateEntry("ppt/embeddings/opaque.bin").Open()) embedded.Write([16, 34, 155, 0]);
        const string slidePart = "ppt/slides/slide1.xml";
        var slide = ReadPart(zip, slidePart);
        slide.SetAttributeValue(XNamespace.Xmlns + "vendor", Vendor);
        slide.SetAttributeValue(XNamespace.Get("http://schemas.openxmlformats.org/markup-compatibility/2006") + "Ignorable", "vendor");
        slide.Descendants(P + "sp").First().SetAttributeValue(Vendor + "marker", "preserve shape metadata");
        slide.Add(new XElement(P + "extLst", new XElement(P + "ext", new XAttribute("uri", "{4B7D4758-A672-4DFB-BF41-975F31F20EA9}"),
            new XElement(Vendor + "record", "preserve slide extension"))));
        if (withField)
            slide.Descendants(P + "txBody").First().Add(new XElement(A + "p", new XElement(A + "fld",
                new XAttribute("id", "{76F29482-EC77-4BC0-94D1-C2E425A64962}"),
                new XAttribute("type", "slidenum"), new XElement(A + "t", "1"))));
        WritePart(zip, slidePart, slide);
        const string rels = "ppt/slides/_rels/slide1.xml.rels";
        var slideRelationships = ReadPart(zip, rels);
        slideRelationships.Add(new XElement(slideRelationships.Name.Namespace + "Relationship",
            new XAttribute("Id", "rIdOpaque"), new XAttribute("Type", "urn:example:extension-payload"),
            new XAttribute("Target", "../embeddings/opaque.bin")));
        WritePart(zip, rels, slideRelationships);
        return path;
    }

    private static void Apply(WorksSession session, System.Collections.Immutable.ImmutableArray<Slide> slides) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests", [new SetSlides(slides)]));

    private static Dictionary<string, byte[]> Parts(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return ReadParts(zip);
    }

    private static Dictionary<string, byte[]> ReadParts(ZipArchive zip) => zip.Entries.ToDictionary(entry => entry.FullName, entry =>
    {
        using var input = entry.Open();
        using var result = new MemoryStream();
        input.CopyTo(result);
        return result.ToArray();
    });

    private static void AssertUnchanged(Dictionary<string, byte[]> before, Dictionary<string, byte[]> after, params string[] changed)
    {
        foreach (var (name, bytes) in before)
            if (!changed.Contains(name)) Assert.Equal(bytes, after[name]);
    }

    private static XElement ReadPart(ZipArchive zip, string part)
    {
        using var stream = zip.GetEntry(part)!.Open();
        return XElement.Load(stream, LoadOptions.PreserveWhitespace);
    }

    private static void WritePart(ZipArchive zip, string name, XElement content)
    {
        zip.GetEntry(name)?.Delete();
        using var output = zip.CreateEntry(name).Open();
        content.Save(output, System.Xml.Linq.SaveOptions.DisableFormatting);
    }

    private static XElement Parse(byte[] bytes) => XElement.Load(new MemoryStream(bytes), LoadOptions.PreserveWhitespace);

    public void Dispose() => _folder.Delete(recursive: true);
}
