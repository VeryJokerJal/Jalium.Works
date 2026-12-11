using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using SkiaSharp;
using PresentationDocument = Jalium.Works.Engine.PresentationDocument;
using PresentationDocumentPackage = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using SaveOptions = Jalium.Works.Engine.SaveOptions;

namespace Jalium.Works.Tests;

public sealed class OfficeRoundTripTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("jalium-works-tests-").FullName;

    [Theory]
    [InlineData(".docx")]
    [InlineData(".jwork")]
    public async Task RichTextKeepsItsUnicodeFormattingAndStableObjectIds(string extension)
    {
        var doc = new TextDocument(Guid.NewGuid(),
        [
            new TextParagraph(Guid.NewGuid(), [new TextRun("开场 🔍", new TextFormat("Segoe UI", 22, "#226349", true, true, true))],
                ParagraphRole.Title, ParagraphAlignment.Center),
            TextParagraph.Create("中文\t示例\n第二行")
        ], new PageSetup());
        var path = Path.Combine(_folder, "document" + extension);
        await DocumentStore.SaveAsync(DocumentSession.FromDocument(doc), path);
        var opened = await DocumentStore.OpenAsync(path);
        var actual = Assert.IsType<TextDocument>(opened.Snapshot.Document);
        Assert.Equal(doc.Id, actual.Id);
        Assert.Equal(doc.Paragraphs[0].Id, actual.Paragraphs[0].Id);
        Assert.Equal(doc.Paragraphs[0].Runs[0], actual.Paragraphs[0].Runs[0]);
        Assert.Equal(ParagraphAlignment.Center, actual.Paragraphs[0].Alignment);
        Assert.Equal(doc.Paragraphs[1].Text, actual.Paragraphs[1].Text);
        Assert.False(opened.IsDirty);
        Assert.Empty(opened.Notices);
        if (extension == ".docx")
        {
            using var word = WordprocessingDocument.Open(path, false);
            AssertSchema(word);
        }
    }

    [Fact]
    public async Task DocxRunningTextKeepsVariantsAndPdfFieldsUseActualPagination()
    {
        const string Footer = "Sheet {PAGE} of {NUMPAGES}";
        var doc = new TextDocument(Guid.NewGuid(),
            Enumerable.Range(1, 38).Select(index => TextParagraph.Create($"Body paragraph {index}")).ToImmutableArray(),
            new PageSetup(432, 300, 40, 46, 40, 46));
        var session = DocumentSession.FromDocument(doc);
        var content = new PageHeaderFooter(
            Header: new RunningPageText("Regular {{PAGE}}"),
            Footer: new RunningPageText(Footer, ParagraphAlignment.Right),
            FirstHeader: new RunningPageText("Cover page", ParagraphAlignment.Center),
            FirstFooter: new RunningPageText(Footer),
            EvenHeader: new RunningPageText("Alternate header"),
            EvenFooter: new RunningPageText(Footer),
            DifferentFirstPage: true, DifferentEvenPages: true, HeaderDistance: 14, FooterDistance: 13);
        session.Execute(new SetPageHeaderFooter(content));
        var file = Path.Combine(_folder, "running.docx");
        await DocumentStore.SaveAsync(session, file);

        using (var word = WordprocessingDocument.Open(file, false))
        {
            AssertSchema(word);
            Assert.Equal(3, word.MainDocumentPart!.HeaderParts.Count());
            Assert.Equal(3, word.MainDocumentPart.FooterParts.Count());
        }
        var opened = await DocumentStore.OpenAsync(file);
        var reopened = Assert.IsType<TextDocument>(opened.Snapshot.Document);
        Assert.Equal(content, reopened.HeaderFooter);
        Assert.Empty(opened.Notices);
        var artifact = await DocumentOutput.RenderPdfAsync(opened.Snapshot, "Running text");
        Assert.True(artifact.PageCount >= 3);
        var bytes = ImmutableArray.Create(artifact.Bytes);
        Assert.Contains("Cover page", await DocumentOutput.ReadPdfTextAsync(bytes, 1));
        Assert.Contains("Alternate header", await DocumentOutput.ReadPdfTextAsync(bytes, 2));
        Assert.Contains("Regular {PAGE}", await DocumentOutput.ReadPdfTextAsync(bytes, 3));
        for (int page = 1; page <= artifact.PageCount; page++)
            Assert.Contains($"Sheet {page} of {artifact.PageCount}", await DocumentOutput.ReadPdfTextAsync(bytes, page));
        Assert.True(session.Undo());
        Assert.Null(Assert.IsType<TextDocument>(session.Snapshot.Document).HeaderFooter);
    }

    [Fact]
    public async Task WorkbookUsesSparseStorageAndCrossSheetRecalculation()
    {
        var data = Worksheet.Create("来源 数据");
        data = data with
        {
            Cells = data.Cells.Add(Address("A1"), new Cell("5"))
                .Add(Address("A2"), new Cell("7"))
                .Add(Address("XFD1048576"), new Cell("稀疏单元格", CellValueKind.Text))
        };
        var report = Worksheet.Create("汇总");
        report = report with
        {
            Cells = report.Cells.Add(Address("A1"), new Cell("=SUM('来源 数据'!$A$1:A2)", Style: new CellStyle(Bold: true, Fill: "#E1EFE3")))
                .Add(Address("A2"), new Cell("=IF(A1>0,A1*2,1/0)"))
        };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [data, report]);
        var path = Path.Combine(_folder, "workbook.xlsx");
        await DocumentStore.SaveAsync(DocumentSession.FromDocument(workbook), path);
        using (var excel = SpreadsheetDocument.Open(path, false))
            AssertSchema(excel);
        var reopened = await DocumentStore.OpenAsync(path);
        var first = Assert.IsType<WorkbookDocument>(reopened.Snapshot.Document);
        Assert.Equal(workbook.Id, first.Id);
        Assert.Equal(data.Id, first.Sheets[0].Id);
        Assert.Equal(3, first.Sheets[0].Cells.Count);
        Assert.Equal(24, new WorkbookCalculation(first).Value(report.Id, Address("A2")).Number);
        reopened.Execute(new SetCells(data.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("A1"), new Cell("20"))));
        var second = Assert.IsType<WorkbookDocument>(reopened.Snapshot.Document);
        Assert.Equal(54, new WorkbookCalculation(second).Value(report.Id, Address("A2")).Number);
        Assert.True(reopened.Undo());
        Assert.False(reopened.IsDirty);
    }

    [Theory]
    [InlineData(1, 0, "A2")]
    [InlineData(0, 1, "B1")]
    [InlineData(2, 3, "D3")]
    public async Task WorkbookKeepsFrozenCoordinatesThroughSaveReopenAndUndo(int rows, int columns, string firstScrollingCell)
    {
        var session = DocumentSession.Create(DocumentKind.Workbook);
        var source = (WorkbookDocument)session.Snapshot.Document;
        var sheet = source.Sheets[0];
        var expected = new FrozenWorksheetPane(rows, columns);
        session.Execute(new SetFrozenPane(sheet.Id, expected));
        var file = Path.Combine(_folder, "frozen.xlsx");
        await DocumentStore.SaveAsync(session, file);
        using (var excel = SpreadsheetDocument.Open(file, false))
        {
            AssertSchema(excel);
            var worksheet = excel.WorkbookPart!.WorksheetParts.Single().Worksheet;
            Assert.NotNull(worksheet);
            var pane = Assert.Single(worksheet.Descendants<DocumentFormat.OpenXml.Spreadsheet.Pane>());
            Assert.Equal(firstScrollingCell, pane.TopLeftCell?.Value);
            Assert.Equal(columns, pane.HorizontalSplit?.Value ?? 0);
            Assert.Equal(rows, pane.VerticalSplit?.Value ?? 0);
        }
        var imported = await DocumentStore.OpenAsync(file);
        Assert.Equal(expected, Assert.IsType<WorkbookDocument>(imported.Snapshot.Document).Sheets[0].FrozenPane);
        Assert.Empty(imported.Notices);
        Assert.True(session.Undo());
        Assert.Same(source, session.Snapshot.Document);
        var snapshot = session.Snapshot;
        Assert.Throws<ArgumentOutOfRangeException>(() => session.Execute(new SetFrozenPane(sheet.Id, new FrozenWorksheetPane(-1, 0))));
        Assert.Same(snapshot, session.Snapshot);
    }

    [Fact]
    public async Task UnknownWorkbookFormulaExposesTypedSourceCacheWithoutFeedingCalculationOrRewritingAsValid()
    {
        var seed = DocumentSession.Create(DocumentKind.Workbook);
        var sheet = ((WorkbookDocument)seed.Snapshot.Document).Sheets[0];
        seed.Execute(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(Address("A1"), new Cell("=VENDORFUNCTION(B1)"))
            .Add(Address("A2"), new Cell("=A1+1"))));
        var source = Path.Combine(_folder, "source-cache.xlsx");
        await DocumentStore.SaveAsync(seed, source);
        using (var archive = ZipFile.Open(source, ZipArchiveMode.Update))
        {
            const string Part = "xl/worksheets/sheet1.xml";
            var entry = archive.GetEntry(Part)!;
            XDocument xml;
            using (var stream = entry.Open()) xml = XDocument.Load(stream);
            var cell = xml.Descendants().Single(node => node.Name.LocalName == "c" && (string?)node.Attribute("r") == "A1");
            cell.SetAttributeValue("t", "str");
            cell.Add(new XElement(cell.Name.Namespace + "v", "0021"));
            entry.Delete();
            using var replacement = archive.CreateEntry(Part).Open();
            xml.Save(replacement);
        }

        await using var sdk = await WorksSdk.OpenAsync(source);
        var range = new CellRange(Address("A1"), Address("A2"));
        var result = await sdk.CalculateAsync(sheet.Id, range);
        Assert.Equal("#NAME?", result.Cells[0].Value.Text);
        Assert.Equal(FormulaValue.String("0021"), result.Cells[0].ImportedStaleValue);
        Assert.Equal("#NAME?", result.Cells[1].Value.Text);
        Assert.Null(result.Cells[1].ImportedStaleValue);
        Assert.Contains(result.Diagnostics, value => value.Code == "FORMULA_STALE_CACHE");

        sdk.ApplyCommands(new ApplyRequest(sdk.DocumentId, result.Revision, Guid.NewGuid(), "test",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("B1"), new Cell("12")))]));
        var copy = Path.Combine(_folder, "recalculated.xlsx");
        await sdk.SaveAsync(copy);
        var reopened = await DocumentStore.OpenAsync(copy);
        var book = Assert.IsType<WorkbookDocument>(reopened.Snapshot.Document);
        Assert.Null(book.Sheets[0].Cells[Address("A1")].ImportedCache);
        Assert.Equal("=VENDORFUNCTION(B1)", book.Sheets[0].Cells[Address("A1")].Input);
    }

    [Fact]
    public async Task DeckKeepsNotesGeometryRotationAndIdentity()
    {
        var title = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new LogicalBounds(90, 50, 540, 80), "评审会",
            34, "#FFFFFF", Bold: true, Rotation: -10, Alignment: ParagraphAlignment.Center);
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Ellipse, new LogicalBounds(200, 180, 400, 270), Fill: "#CAFEDD");
        var slide = new Slide(Guid.NewGuid(), "#172922", [shape, title], "审阅报价\n确认范围");
        var deck = new PresentationDocument(Guid.NewGuid(), [slide, DocumentFactory.CreateSlide() with { Hidden = true }]);
        var path = Path.Combine(_folder, "slides.pptx");
        await DocumentStore.SaveAsync(DocumentSession.FromDocument(deck), path);
        using (var powerPoint = PresentationDocumentPackage.Open(path, false))
        {
            AssertSchema(powerPoint);
            var presentation = powerPoint.PresentationPart!;
            Assert.NotEqual(presentation.SlideMasterParts.Single().ThemePart!.Uri, presentation.NotesMasterPart!.ThemePart!.Uri);
        }
        var session = await DocumentStore.OpenAsync(path);
        var actual = Assert.IsType<PresentationDocument>(session.Snapshot.Document);
        Assert.Equal(deck.Id, actual.Id);
        Assert.Equal(slide.Id, actual.Slides[0].Id);
        Assert.Equal(title, actual.Slides[0].Objects[1]);
        Assert.Equal(slide.Notes, actual.Slides[0].Notes);
        Assert.True(actual.Slides[1].Hidden);
        Assert.Empty(session.Notices);
    }

    [Fact]
    public async Task DeckTableKeepsItsDrawingGridMergeAlignmentAndSearchableText()
    {
        var merged = new SlideTableRange(0, 0, 1, 1);
        var table = SlideTable.Create(3, 3, 480, 180).WithColumnWidth(0, 156).WithRowHeight(1, 41);
        var title = table.Rows[0].Cells[0] with
        {
            Text = "Portfolio review", Fill = "#ECF5EE", PointSize = 20, Alignment = ParagraphAlignment.Center,
            Anchor = SlideCellAnchor.Bottom, Borders = new(Top: new("#27553D", 2)), Margins = new(6, 4, 7, 5)
        };
        var rotating = table.Rows[2].Cells[2] with
        {
            Text = "Owner", PointSize = 12, Alignment = ParagraphAlignment.Right, Direction = SlideCellDirection.VerticalReversed, Italic = true
        };
        table = table.WithCell(0, 0, title).WithCell(2, 2, rotating).Merge(merged);
        var slide = DocumentFactory.CreateSlide();
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(80, 115, table.Width, table.Height), AlternateText: "Review table") { Table = table };
        var deck = new PresentationDocument(Guid.NewGuid(), [slide with { Objects = [item] }]);
        foreach (var extension in new[] { ".pptx", ".jwork" })
        {
            var path = Path.Combine(_folder, "review-table" + extension);
            await DocumentStore.SaveAsync(DocumentSession.FromDocument(deck), path);
            if (extension == ".pptx")
            {
                using var powerPoint = PresentationDocumentPackage.Open(path, false);
                AssertSchema(powerPoint);
            }
            var session = await DocumentStore.OpenAsync(path);
            Assert.Empty(session.Notices);
            var saved = Assert.IsType<PresentationDocument>(session.Snapshot.Document).Slides[0].Objects.Single();
            Assert.Equal(item.Id, saved.Id);
            Assert.Equal(item.Bounds, saved.Bounds);
            Assert.Equal(item.AlternateText, saved.AlternateText);
            var restored = Assert.IsType<SlideTable>(saved.Table);
            Assert.Equal(merged, Assert.Single(restored.Merges));
            Assert.Equal(title, restored.Rows[0].Cells[0]);
            Assert.Equal(rotating, restored.Rows[2].Cells[2]);
            Assert.Equal(new LogicalBounds(80, 115, 316, 101), restored.Layout(saved.Bounds).First().Bounds);
            var pdf = await DocumentOutput.RenderPdfAsync(session.Snapshot, "Review");
            Assert.Single(await DocumentOutput.FindPdfAsync(ImmutableArray.Create(pdf.Bytes), "Portfolio review"));
            Assert.Single(await DocumentOutput.FindPdfAsync(ImmutableArray.Create(pdf.Bytes), "Owner"));
            await using var sdk = WorksSdk.FromDocument(Assert.IsType<PresentationDocument>(session.Snapshot.Document));
            var layout = await sdk.LayoutAsync(options: new LayoutOptions(IncludeTextGeometry: false));
            var cells = WorksLayout.GetAccessibilityTree(layout, 1, layout.Pages[0].Bounds).Children.Single().Children;
            Assert.Equal(6, cells.Length);
            Assert.Equal("A1 Portfolio review", cells[0].Name);
            Assert.Equal(cells[0].Id, WorksLayout.HitTest(layout, 1, new LayoutPoint(90, 125))[0].Id);
        }
    }

    [Fact]
    public void SlideTableAxisChangesPreserveCellScaleAndMoveMergedContentAtomically()
    {
        var table = SlideTable.Create(3, 3, 450, 180);
        var title = table.Rows[0].Cells[0] with { Text = "Roadmap", Alignment = ParagraphAlignment.Center };
        var body = table.Rows[2].Cells[2] with { Text = "Unchanged" };
        table = table.WithCell(0, 0, title).WithCell(2, 2, body).Merge(new(0, 0, 1, 1));
        var slide = DocumentFactory.CreateSlide();
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(80, 115, 675, 180)) { Table = table };
        var session = DocumentSession.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide with { Objects = [shape] }]));

        Assert.Throws<InvalidDataException>(() => table.Merge(new(2, 1, 2, 2)));
        Assert.Throws<InvalidDataException>(() => table.Merge(new(0, 1, 1, 2)));
        var updated = table.InsertRow(1, 30).InsertColumn(1, 75).RemoveRow(0).RemoveColumn(0);
        var edit = new SetSlideTable(slide.Id, shape.Id, updated);
        var result = session.Execute(EditCommand.Create(session.Snapshot, edit));

        Assert.Equal(1, result.Revision);
        Assert.Equal([slide.Id, shape.Id], result.Targets.ToArray());
        var item = Assert.IsType<PresentationDocument>(session.Snapshot.Document).Slides[0].Objects[0];
        Assert.Equal(new LogicalBounds(80, 115, 562.5, 150), item.Bounds);
        Assert.Equal(new SlideTableRange(0, 0, 1, 1), Assert.Single(item.Table!.Merges));
        Assert.Equal(title, item.Table.Rows[0].Cells[0]);
        Assert.Equal(body, item.Table.Rows[2].Cells[2]);
        Assert.Empty(item.Table.Split(1, 1).Merges);
        Assert.True(session.Undo());
        Assert.Same(shape, Assert.IsType<PresentationDocument>(session.Snapshot.Document).Slides[0].Objects[0]);
    }

    [Fact]
    public async Task PicturesRemainDeduplicatedAndKeepCropAndAlternateText()
    {
        using var surface = SKSurface.Create(new SKImageInfo(12, 9));
        surface.Canvas.Clear(new SKColor(38, 100, 73));
        using var picture = surface.Snapshot();
        using var png = picture.Encode(SKEncodedImageFormat.Png, 100);
        var asset = RasterAsset.Read(png.ToArray());
        var session = DocumentSession.Create(DocumentKind.Presentation);
        var previous = Assert.IsType<PresentationDocument>(session.Snapshot.Document);
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new LogicalBounds(20, 35, 180, 110),
            Rotation: 3, AssetId: asset.Id, Crop: new ImageCrop(.1, .15, .2, 0), AlternateText: "Ink green sample");
        var items = ImmutableArray.Create(item, item with { Id = Guid.NewGuid(), Bounds = item.Bounds with { X = 230 } });
        session.Execute(new SetSlides([previous.Slides[0] with { Objects = items }], [asset]));
        var path = Path.Combine(_folder, "pictures.pptx");
        await DocumentStore.SaveAsync(session, path);
        using (var file = PresentationDocumentPackage.Open(path, false))
            AssertSchema(file);
        using (var package = ZipFile.OpenRead(path))
            Assert.Single(package.Entries, entry => entry.FullName.StartsWith("ppt/media/", StringComparison.Ordinal));
        var loaded = await DocumentStore.OpenAsync(path);
        var document = Assert.IsType<PresentationDocument>(loaded.Snapshot.Document);
        Assert.Equal(item, document.Slides[0].Objects[0]);
        Assert.Equal(asset.Bytes, document.Assets[asset.Id].Bytes, (IEqualityComparer<byte>)EqualityComparer<byte>.Default);
        var nativeCopy = Path.Combine(_folder, "pictures.jwork");
        await DocumentStore.SaveAsync(loaded, nativeCopy);
        var native = await DocumentStore.OpenAsync(nativeCopy);
        Assert.Equal(item, Assert.IsType<PresentationDocument>(native.Snapshot.Document).Slides[0].Objects[0]);
        Assert.Equal(1, (await DocumentOutput.RenderPdfAsync(loaded.Snapshot, "Pictures")).PageCount);
    }

    [Fact]
    public async Task WordTableKeepsItsAnchorCellsAndSearchablePdfOutput()
    {
        var head = TextParagraph.Create("Agenda", ParagraphRole.Heading);
        var header = new TextTableRow(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [TextParagraph.Create("Action items")], 2, "#E5EDE4")], true);
        var body = new TextTableRow(Guid.NewGuid(),
        [
            new TextTableCell(Guid.NewGuid(), [TextParagraph.Create("Owner")]),
            new TextTableCell(Guid.NewGuid(), [TextParagraph.Create("Kelly")])
        ]);
        var table = new TextTable(Guid.NewGuid(), head.Id, [150, 180], [header, body]);
        var document = new TextDocument(Guid.NewGuid(), [head, TextParagraph.Create("Next review")], new PageSetup()) { Tables = [table] };
        var path = Path.Combine(_folder, "tables.docx");
        await DocumentStore.SaveAsync(DocumentSession.FromDocument(document), path);
        using (var word = WordprocessingDocument.Open(path, false))
            AssertSchema(word);
        var reopened = await DocumentStore.OpenAsync(path);
        Assert.Empty(reopened.Notices);
        var model = Assert.IsType<TextDocument>(reopened.Snapshot.Document);
        Assert.Equal(head.Id, model.Tables[0].AfterParagraphId);
        Assert.Equal(table.Id, model.Tables[0].Id);
        Assert.Equal(header.Cells[0].Id, model.Tables[0].Rows[0].Cells[0].Id);
        Assert.Equal(2, model.Tables[0].Rows[0].Cells[0].ColumnSpan);
        Assert.True(model.Tables[0].Rows[0].Header);
        var pdf = await DocumentOutput.RenderPdfAsync(reopened.Snapshot, "Agenda");
        var text = await DocumentOutput.ReadPdfTextAsync(ImmutableArray.Create(pdf.Bytes), 1);
        Assert.Contains("Action items", text);
        Assert.Contains("Kelly", text);
    }

    [Fact]
    public async Task WordPicturesKeepTheirInlineOrderOriginalBytesCropAndNavigation()
    {
        var asset = ImageAsset();
        var paragraph = TextParagraph.Create("Before after");
        var first = new TextPicture(Guid.NewGuid(), asset.Id, 132, 80, new(.125, .075, .08, .09), 15, "Cover illustration");
        var second = new TextPicture(Guid.NewGuid(), asset.Id, 96, 60, AlternateText: "Same original");
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        var link = new ParagraphLink(Guid.NewGuid(), 0, 12, TextLinkKind.External, "https://example.com/review");
        var bookmark = new ParagraphBookmark(Guid.NewGuid(), "Illustration", 7);
        session.Execute(EditCommand.Create(session.Snapshot, new EditBatch(
        [
            new SetParagraphPicture(paragraph.Id, first, 7, asset),
            new SetParagraphPicture(paragraph.Id, second, 12),
            new SetParagraphNavigation(paragraph.Id, [link], [bookmark])
        ])));

        foreach (var extension in new[] { ".docx", ".jwork" })
        {
            var path = Path.Combine(_folder, "inline-pictures" + extension);
            await DocumentStore.SaveAsync(session, path);
            if (extension == ".docx")
            {
                using var word = WordprocessingDocument.Open(path, false);
                AssertSchema(word);
                Assert.Single(word.MainDocumentPart!.ImageParts);
            }
            var reopened = await DocumentStore.OpenAsync(path);
            Assert.Empty(reopened.Notices);
            var document = Assert.IsType<TextDocument>(reopened.Snapshot.Document);
            Assert.Equal(asset.Bytes.ToArray(), Assert.Single(document.Assets).Value.Bytes.ToArray());
            var actual = Assert.Single(document.Paragraphs);
            Assert.Equal("Before after", actual.Text);
            Assert.Equal(first, actual.Runs[1].Picture);
            Assert.Equal(second, actual.Runs[^1].Picture);
            Assert.Equal(bookmark, Assert.Single(actual.Bookmarks));
            Assert.Equal(link, Assert.Single(actual.Links));
            var pdf = await DocumentOutput.RenderPdfAsync(reopened.Snapshot, "Illustrations");
            using var file = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
            Assert.Equal(2, file.GetPage(1).GetImages().Count());
            Assert.Single(await DocumentOutput.FindPdfAsync(ImmutableArray.Create(pdf.Bytes), "Before"));
            Assert.Single(await DocumentOutput.FindPdfAsync(ImmutableArray.Create(pdf.Bytes), "after"));
        }
        Assert.True(DocumentStore.PreviewSave(session, Jalium.Works.Engine.DocumentFormat.Text).RequiresConfirmation);
    }

    [Fact]
    public void PictureEditsFollowParagraphTextAndPruneAssetsAfterTheLastReference()
    {
        var asset = ImageAsset();
        var paragraph = TextParagraph.Create("Before after");
        var first = new TextPicture(Guid.NewGuid(), asset.Id, 100, 60);
        var second = first with { Id = Guid.NewGuid() };
        var session = DocumentSession.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        session.Execute(EditCommand.Create(session.Snapshot, new EditBatch(
            [new SetParagraphPicture(paragraph.Id, first, 7, asset), new SetParagraphPicture(paragraph.Id, second, 7)])));
        session.Execute(EditCommand.Create(session.Snapshot, new ReplaceParagraphs([paragraph with { Runs = [new TextRun("Start Before after")] }])));
        var updated = Assert.IsType<TextDocument>(session.Snapshot.Document).Paragraphs[0];
        Assert.Equal("Start Before ", updated.Runs[0].Text);
        Assert.Equal(first, updated.Runs[1].Picture);
        Assert.Equal(second, updated.Runs[2].Picture);
        session.Execute(EditCommand.Create(session.Snapshot, new DeleteParagraphPicture(paragraph.Id, first.Id)));
        Assert.Single(Assert.IsType<TextDocument>(session.Snapshot.Document).Assets);
        session.Execute(EditCommand.Create(session.Snapshot, new DeleteParagraphPicture(paragraph.Id, second.Id)));
        Assert.Empty(Assert.IsType<TextDocument>(session.Snapshot.Document).Assets);
        Assert.True(session.Undo());
        Assert.Single(Assert.IsType<TextDocument>(session.Snapshot.Document).Assets);
    }

    private static RasterAsset ImageAsset()
    {
        using var surface = SKSurface.Create(new SKImageInfo(24, 16));
        surface.Canvas.Clear(new SKColor(36, 83, 63));
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return RasterAsset.Read(png.ToArray());
    }

    [Fact]
    public async Task UnchangedExternalPackageCopiesExactlyAndLossCannotOverwriteSource()
    {
        var file = Path.Combine(_folder, "foreign.docx");
        await DocumentStore.SaveAsync(DocumentSession.Create(DocumentKind.Text), file);
        using (var package = ZipFile.Open(file, ZipArchiveMode.Update))
        {
            var entry = package.GetEntry("word/document.xml")!;
            XElement xml;
            using (var body = entry.Open()) xml = XElement.Load(body);
            entry.Delete();
            var ns = xml.Name.Namespace;
            xml.Element(ns + "body")!.AddFirst(new XElement(ns + "sdt",
                new XElement(ns + "sdtContent", new XElement(ns + "p", new XElement(ns + "r", new XElement(ns + "t", "结构化正文"))))));
            using var part = package.CreateEntry("word/document.xml").Open();
            xml.Save(part);
        }
        var original = await File.ReadAllBytesAsync(file);
        var session = await DocumentStore.OpenAsync(file);
        Assert.Contains(session.Notices, notice => notice.Code == "DOC-STRUCTURE");
        var cloned = Path.Combine(_folder, "unchanged.docx");
        await DocumentStore.SaveAsync(session, cloned);
        Assert.Equal(original, await File.ReadAllBytesAsync(cloned));
        session.Execute(new ReplaceParagraphs([TextParagraph.Create("编辑文本")]));
        Assert.True(DocumentStore.PreviewSave(session, cloned).RequiresConfirmation);
        await Assert.ThrowsAsync<CompatibilityException>(() => DocumentStore.SaveAsync(session, cloned));
        var originalPlan = DocumentStore.PreflightSave(session, cloned);
        Assert.Equal(SavePreflightState.RequiresNewDestination, originalPlan.State);
        Assert.True(originalPlan.IsOriginal);
        Assert.Contains(originalPlan.Notices, notice => notice.Impact == CompatibilityImpact.PotentialLoss);
        await Assert.ThrowsAsync<IOException>(() => DocumentStore.SaveAsync(session, cloned, new SaveOptions(true) { Preflight = originalPlan }));
        Assert.Equal(original, await File.ReadAllBytesAsync(cloned));

        var copy = Path.Combine(_folder, "converted.docx");
        var copyPlan = DocumentStore.PreflightSave(session, copy);
        Assert.Equal(SavePreflightState.RequiresConfirmation, copyPlan.State);
        Assert.False(copyPlan.IsOriginal);
        await DocumentStore.SaveAsync(session, copy, new SaveOptions(true) { Preflight = copyPlan });
        var reopened = Assert.IsType<TextDocument>((await DocumentStore.OpenAsync(copy)).Snapshot.Document);
        Assert.Equal("编辑文本", reopened.Paragraphs[0].Text);
    }

    [Fact]
    public async Task ExternalSaveConflictPreservesLatestFileAndInMemoryEdits()
    {
        var path = Path.Combine(_folder, "conflict.docx");
        await DocumentStore.SaveAsync(DocumentSession.Create(DocumentKind.Text), path);
        var left = await DocumentStore.OpenAsync(path);
        var right = await DocumentStore.OpenAsync(path);
        left.Execute(new ReplaceParagraphs([TextParagraph.Create("left")]));
        right.Execute(new ReplaceParagraphs([TextParagraph.Create("right")]));
        await DocumentStore.SaveAsync(left, path);
        await Assert.ThrowsAsync<IOException>(() => DocumentStore.SaveAsync(right, path));
        Assert.True(right.IsDirty);
        Assert.Equal("left", Assert.IsType<TextDocument>((await DocumentStore.OpenAsync(path)).Snapshot.Document).Paragraphs[0].Text);
    }

    [Fact]
    public async Task RecoveryRestoresUnsavedRevisionWithoutOverwritingOriginal()
    {
        var original = Path.Combine(_folder, "working.docx");
        var checkpoint = Path.Combine(_folder, "recovery.json");
        var session = DocumentSession.Create(DocumentKind.Text);
        await DocumentStore.SaveAsync(session, original);
        session.Execute(new ReplaceParagraphs([TextParagraph.Create("尚未保存的修改")]));
        await DocumentStore.WriteRecoveryAsync(checkpoint, session, "working");
        var recovered = await DocumentStore.RecoverAsync(checkpoint);
        Assert.True(recovered.IsRecovered);
        Assert.True(recovered.IsDirty);
        Assert.Null(recovered.Path);
        Assert.Equal(session.Snapshot.Revision, recovered.Snapshot.Revision);
        Assert.Equal("尚未保存的修改", Assert.IsType<TextDocument>(recovered.Snapshot.Document).Paragraphs[0].Text);
        Assert.Equal("", Assert.IsType<TextDocument>((await DocumentStore.OpenAsync(original)).Snapshot.Document).Paragraphs[0].Text);
    }

    [Fact]
    public async Task PdfUsesImmutableRevisionAndSearchableText()
    {
        var session = DocumentSession.Create(DocumentKind.Text);
        session.Execute(new ReplaceParagraphs([TextParagraph.Create("Delivery Brief 测试", ParagraphRole.Title), TextParagraph.Create("Accessible searchable content.")]));
        var capture = session.Snapshot;
        session.Execute(new ReplaceParagraphs([TextParagraph.Create("new revision")]));
        var pdf = await DocumentOutput.RenderPdfAsync(capture, "proof");
        var text = await DocumentOutput.ReadPdfTextAsync(ImmutableArray.Create(pdf.Bytes), 1);
        Assert.Equal(capture.Revision, pdf.Revision);
        Assert.Equal(1, pdf.PageCount);
        Assert.Contains("Delivery Brief", text);
        Assert.Contains("测试", text);
        Assert.DoesNotContain("new revision", text);
    }

    [Fact]
    public async Task CsvKeepsQuotedFieldsAndDoesNotTurnImportedTextIntoAFormula()
    {
        var path = Path.Combine(_folder, "input.csv");
        await File.WriteAllTextAsync(path, "0001,\"new,line\",\"line one\nline two\",=1+2\r\n");
        var session = await DocumentStore.OpenAsync(path);
        var workbook = Assert.IsType<WorkbookDocument>(session.Snapshot.Document);
        var sheet = workbook.Sheets[0];
        Assert.Equal("0001", sheet.Cells[Address("A1")].Input);
        Assert.Equal("new,line", sheet.Cells[Address("B1")].Input);
        Assert.Equal("line one\nline two", sheet.Cells[Address("C1")].Input);
        Assert.Equal(FormulaValue.String("=1+2"), new WorkbookCalculation(workbook).Value(sheet.Id, Address("D1")));
    }

    internal static CellAddress Address(string text) => CellAddress.TryParse(text, out var value)
        ? value : throw new InvalidOperationException(text);

    private static void AssertSchema(OpenXmlPackage package)
    {
        var errors = new OpenXmlValidator().Validate(package)
            .Select(error => $"{error.Part?.Uri}: {error.Description} ({error.Path?.XPath})").ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
