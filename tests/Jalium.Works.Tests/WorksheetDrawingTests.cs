using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using SkiaSharp;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetDrawingTests
{
    private static readonly XNamespace Drawing = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private static readonly XNamespace Art = "http://schemas.openxmlformats.org/drawingml/2006/main";

    [Fact]
    public async Task JworkV2FromBeforeWorksheetDrawingsSupportsUntouchedSaveAndFirstObject()
    {
        // Direct envelope from the 0.35 Native CLI reading a small CSV workbook.
        const string legacy = """
            JALIUM-WORKS
            {"schemaVersion":2,"modelSchemaVersion":1,"model":{"$document":"workbook","sheets":[{"id":"1cc09cf7-b1a9-b966-c4de-94bb362f6201","name":"Sheet1","cells":{"A2":{"input":"14","valueKind":2,"style":null,"importedCache":null},"B2":{"input":"18","valueKind":2,"style":null,"importedCache":null},"A1":{"input":"7","valueKind":2,"style":null,"importedCache":null},"B1":{"input":"9","valueKind":2,"style":null,"importedCache":null}},"notes":{},"validations":[],"merges":[],"tables":[],"arrayFormulas":[],"pivotTables":[],"charts":[],"sparklineGroups":[],"defaultRowHeight":null,"rowHeights":{},"conditionalFormats":[],"editableRanges":[],"manuallyHiddenRows":[],"manuallyHiddenColumns":[]}],"definedNames":[],"id":"1b2a7cfc-42d1-ee4a-0e1a-b2fc6e9f7de3"}}
            """;
        byte[] input = Encoding.UTF8.GetBytes(legacy.Replace("\r\n", "\n", StringComparison.Ordinal));
        using var data = new MemoryStream(input);
        await using var session = await ExcelSdk.OpenAsync(data, new WorksOpenOptions("Budget.jwork"));
        var sheet = Assert.Single(ExcelSdk.GetDocument(session).Sheets);
        Assert.Empty(sheet.Drawings);
        Assert.Empty(sheet.DrawingPassthrough);
        Assert.Equal("7", sheet.Cells[Address("A1")].Input);
        using var untouched = new MemoryStream();
        await session.SaveCopyAsync(untouched, Format.Works);
        Assert.Equal(input, untouched.ToArray());
        var label = Graphic(WorksheetDrawingKind.TextBox, "First drawing", Anchor("D1")) with { Text = "Visible label" };
        ExcelSdk.SetDrawing(session, sheet.Id, label.Id, label);
        using var updated = new MemoryStream();
        await session.SaveCopyAsync(updated, Format.Works);
        updated.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(updated, new WorksOpenOptions("Updated budget.jwork"));
        var result = Assert.Single(ExcelSdk.GetDocument(reopened).Sheets);
        Assert.Equal("7", result.Cells[Address("A1")].Input);
        Assert.Equal(label, Assert.Single(result.Drawings));
    }

    [Fact]
    public async Task NativeDrawingCoexistsWithChartAndPreservesPassivePictureAfterAnEdit()
    {
        var report = Worksheet.Create("Drawing samples") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(Address("A1"), new("7"))
        };
        var chart = WorksheetCharts.FromSelection(new(Guid.NewGuid(), [report]), report.Id, new(Address("A1"), Address("A1")),
            WorksheetChartKind.Column, "Volume", firstRowIsHeader: false, firstColumnIsCategories: false) with { DrawingOrder = 2 };
        var image = Graphic(WorksheetDrawingKind.Picture, "Preview", Anchor("C3"), 1) with
        {
            Picture = Bitmap(SKColors.DarkBlue), Crop = new(.10, .20, .05, .10), Hyperlink = "https://example.com/worksheet",
            Rotation = 32.5, AlternateText = "Preview of the plan"
        };
        var title = Graphic(WorksheetDrawingKind.TextBox, "Caption", Anchor("B2"), 3) with
        {
            Text = "Inputs\nFollow-up", Fill = 0xFFE0EADF, Rotation = -9.25
        };
        await using var original = ExcelSdk.FromDocument(new(Guid.NewGuid(), [report with { Charts = [chart] }]));
        ExcelSdk.SetDrawing(original, report.Id, image.Id, image);
        ExcelSdk.SetDrawing(original, report.Id, title.Id, title);
        using var saved = new MemoryStream();
        await original.SaveCopyAsync(saved, Format.Xlsx);
        ValidatePackage(saved.ToArray());
        using var foreign = new MemoryStream();
        saved.Position = 0;
        await saved.CopyToAsync(foreign);
        using (var package = new ZipArchive(foreign, ZipArchiveMode.Update, leaveOpen: true))
        {
            var part = package.GetEntry("xl/drawings/drawing1.xml")!;
            XElement root;
            using (var input = part.Open()) root = XElement.Load(input);
            var picture = Assert.Single(root.Descendants(Drawing + "pic"));
            picture.Descendants(Art + "prstGeom").Single().SetAttributeValue("prst", "ellipse");
            part.Delete();
            using var output = package.CreateEntry("xl/drawings/drawing1.xml").Open();
            root.Save(output);
        }
        ValidatePackage(foreign.ToArray());
        foreign.Position = 0;
        await using var editable = await ExcelSdk.OpenAsync(foreign, new WorksOpenOptions("Mixed visual.xlsx"));
        var imported = Assert.Single(ExcelSdk.GetDocument(editable).Sheets);
        var importedTitle = Assert.Single(imported.Drawings);
        Assert.Equal(title.Id, importedTitle.Id);
        Assert.Equal(title.Text, importedTitle.Text);
        Assert.Equal(title.Rotation, importedTitle.Rotation);
        Assert.Equal(chart.Id, Assert.Single(imported.Charts).Id);
        var raw = Assert.Single(imported.DrawingPassthrough);
        var notice = Assert.Single(editable.GetCompatibilityReport().Items, item => item.Notice.Code == "XLS-DRAWING-PRESERVED");
        var location = Assert.Single(notice.Locations);
        Assert.True(location.CanLocate);
        Assert.Equal(new(imported.Id, raw.Id), location.Target);
        Assert.Equal("Drawing samples · C3", location.Label);
        var originalPixels = Assert.Single(raw.Parts).Bytes;
        Assert.Equal(image.Picture!.Bytes.ToArray(), originalPixels.ToArray());
        Assert.Equal("ellipse", (string?)XElement.Parse(raw.Xml).Descendants(Art + "prstGeom").Single().Attribute("prst"));
        Assert.Contains(raw.Relationships, edge => edge.External && edge.Target == image.Hyperlink);
        ExcelSdk.SetDrawing(editable, imported.Id, importedTitle.Id, importedTitle with { Text = "Updated caption" });

        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var next = new MemoryStream();
            await editable.SaveCopyAsync(next, format);
            if (format == Format.Xlsx) ValidatePackage(next.ToArray());
            next.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(next, new WorksOpenOptions("Reopened" + DocumentStore.Extension(format)));
            var sheet = Assert.Single(ExcelSdk.GetDocument(reopened).Sheets);
            Assert.Equal("Updated caption", Assert.Single(sheet.Drawings).Text);
            Assert.Equal(chart.Id, Assert.Single(sheet.Charts).Id);
            var rawPicture = Assert.Single(sheet.DrawingPassthrough);
            Assert.Equal(originalPixels.ToArray(), Assert.Single(rawPicture.Parts).Bytes.ToArray());
            Assert.Contains(rawPicture.Relationships, edge => edge.External && edge.Target == image.Hyperlink);
            if (format == Format.Xlsx)
            {
                ExcelSdk.SetDrawing(reopened, sheet.Id, importedTitle.Id, Assert.Single(sheet.Drawings) with { Text = "Updated again" });
                using var resaved = new MemoryStream();
                await reopened.SaveCopyAsync(resaved, Format.Xlsx);
                ValidatePackage(resaved.ToArray());
                using var zip = new ZipArchive(resaved, ZipArchiveMode.Read, leaveOpen: true);
                Assert.Single(zip.Entries.Where(entry => entry.FullName.StartsWith("xl/drawings/native/", StringComparison.Ordinal) &&
                    entry.FullName.EndsWith(".png", StringComparison.Ordinal)));
            }
        }
    }

    [Fact]
    public async Task AnchorBehaviorsRebaseAcrossRowsAndColumnsAndUndo()
    {
        var editable = Worksheet.Create("Anchors");
        var start = new WorksheetChartMarker(Address("B2"));
        var end = new WorksheetChartMarker(Address("D5"));
        var twoCell = new WorksheetChartAnchor(start, end);
        var resize = Graphic(WorksheetDrawingKind.Rectangle, "Resize", twoCell);
        var move = Graphic(WorksheetDrawingKind.Ellipse, "Move", twoCell with { Behavior = WorksheetChartAnchorBehavior.MoveOnly });
        var fixedPosition = Graphic(WorksheetDrawingKind.TextBox, "Fixed", twoCell with { Behavior = WorksheetChartAnchorBehavior.Fixed });
        var absolute = Graphic(WorksheetDrawingKind.Line, "Absolute", new(default, Absolute: new(500_000, 700_000)));
        editable = editable with { Drawings = [resize, move, fixedPosition, absolute] };
        var original = new WorksheetGridLayout(editable);
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [editable]));
        Edit(session, new InsertWorksheetAxis(editable.Id, WorksheetAxis.Row, 2, 2));
        Edit(session, new InsertWorksheetAxis(editable.Id, WorksheetAxis.Column, 1, 1));
        var shifted = Assert.Single(ExcelSdk.GetDocument(session).Sheets);
        var layout = new WorksheetGridLayout(shifted);
        Assert.Equal(Address("C2"), shifted.Drawings[0].Anchor.From.Cell);
        Assert.Equal(Address("E7"), shifted.Drawings[0].Anchor.To?.Cell);
        Assert.Equal(original.ChartBounds(resize.Anchor).Height + 56, layout.ChartBounds(shifted.Drawings[0].Anchor).Height);
        var moved = layout.ChartBounds(shifted.Drawings[1].Anchor);
        var beforeMove = original.ChartBounds(move.Anchor);
        Assert.Equal(beforeMove with { X = beforeMove.X + WorksheetGridLayout.ColumnWidth }, moved);
        Assert.Equal(original.ChartBounds(fixedPosition.Anchor), layout.ChartBounds(shifted.Drawings[2].Anchor));
        Assert.Equal(absolute.Anchor, shifted.Drawings[3].Anchor);
        Edit(session, new DeleteWorksheetAxis(editable.Id, WorksheetAxis.Row, 1, 9));
        var collapsed = ExcelSdk.GetDrawings(session, editable.Id)[0];
        Assert.Equal(WorksheetChartAnchorKind.OneCell, collapsed.Anchor.Kind);
        Assert.True(session.Undo());
        Assert.Equal(shifted.Drawings[0], ExcelSdk.GetDrawings(session, editable.Id)[0]);
    }

    [Fact]
    public async Task PictureCropRotationLayerAndPrintFlagWorkInModelAndFixedPage()
    {
        var sheet = Worksheet.Create("Rendering");
        var anchor = new WorksheetChartAnchor(new(Address("B3")), Width: Emu(150), Height: Emu(35));
        var clip = Graphic(WorksheetDrawingKind.Picture, "Dot image", Anchor("E3"), 1) with
        {
            Picture = Bitmap(SKColors.Blue), Crop = new(.20, .10, .30, .05)
        };
        var caption = Graphic(WorksheetDrawingKind.TextBox, "Rotated label", anchor, 4) with
        {
            Text = "Vertical\nNotes", Rotation = 90, Fill = 0xFFCE4680
        };
        var reverse = caption with { Id = Guid.NewGuid(), Name = "Beneath", Rotation = 0, DrawingOrder = 0, PrintWithSheet = false, Fill = 0xFF124D29 };
        sheet = sheet with { Drawings = [reverse, caption, clip] };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var bounds = new WorksheetGridLayout(sheet).ChartBounds(anchor);
        double x = bounds.X + bounds.Width / 2, y = bounds.Y + bounds.Height / 2;
        Assert.Equal(caption.Id, ExcelSdk.HitTestDrawing(session, sheet.Id, x, y - 65)?.Id);
        Assert.Equal(reverse.Id, ExcelSdk.HitTestDrawing(session, sheet.Id, x + 65, y)?.Id);
        Assert.Equal(caption.Id, ExcelSdk.HitTestDrawing(session, sheet.Id, x, y)?.Id);
        using var image = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(session.GetSnapshot(), image, new(1, 72));
        using var pixels = SKBitmap.Decode(image.ToArray());
        var colors = pixels.Pixels;
        Assert.Contains(colors, value => value == new SKColor(0xCE, 0x46, 0x80));
        Assert.Contains(colors, value => value == SKColors.Blue);
        Assert.DoesNotContain(colors, value => value == new SKColor(0x12, 0x4D, 0x29));

        if (OperatingSystem.IsWindows())
        {
            var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Drawings");
            Assert.Equal(DocumentOutput.ManagedWorksheetPdfVersion, pdf.RendererVersion);
            using var reopened = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
            var page = reopened.GetPage(1);
            Assert.Single(page.GetImages());
            Assert.Contains(page.Letters, letter => letter.Value == "V" &&
                Math.Abs(letter.StartBaseLine.X - letter.EndBaseLine.X) < .01 &&
                Math.Abs(letter.StartBaseLine.Y - letter.EndBaseLine.Y) > 1);

            var options = new PngPageOptions(Dpi: 288, Background: PngBackground.Transparent);
            using var fullOutput = new MemoryStream();
            using var croppedOutput = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(session.GetSnapshot(), fullOutput, options);
            var region = new LogicalBounds(27, 32, 373, 128);
            var receipt = await DocumentOutput.RenderPagePngAsync(session.GetSnapshot(), croppedOutput, options with { Clip = region });
            Assert.Equal((1492, 512), (receipt.PixelWidth, receipt.PixelHeight));
            var full = RasterAssetDecoder.Decode(RasterAsset.Read(fullOutput.ToArray()));
            var crop = RasterAssetDecoder.Decode(RasterAsset.Read(croppedOutput.ToArray()));
            Assert.Equal(0, full.Pixels[3]);
            Assert.Contains(Enumerable.Range(0, crop.Width * crop.Height), index =>
                crop.Pixels[index * 4 + 2] == 255 && crop.Pixels[index * 4] == 0 && crop.Pixels[index * 4 + 3] == 255);
            for (int row = 0; row < crop.Height; row++)
                Assert.True(crop.Pixels.AsSpan(row * crop.Width * 4, crop.Width * 4).SequenceEqual(
                    full.Pixels.AsSpan(((row + 128) * full.Width + 108) * 4, crop.Width * 4)));
        }
    }

    [Fact]
    public async Task DrawingHitTestUsesTheAutomaticHeightOfRowsAboveItsAnchor()
    {
        const double drawingSize = 24;
        var caption = new Cell(string.Join('\n', Enumerable.Repeat("Wrapped note", 8)), Style: new CellStyle { WrapText = true });
        var anchor = Anchor("B3") with { Width = Emu(drawingSize), Height = Emu(drawingSize) };
        var drawing = Graphic(WorksheetDrawingKind.Rectangle, "Below merged text", anchor);
        var sheet = Worksheet.Create("Drawings and merged rows") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(Address("A1"), caption),
            Merges = [new(Guid.NewGuid(), new(Address("A1"), Address("A2")))],
            Drawings = [drawing]
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));

        var original = new WorksheetGridLayout(sheet).ChartBounds(anchor);
        double x = original.X + drawingSize / 2;
        double measuredTop = (ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 0) +
            ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 1)) / WorksheetGridLayout.PointsPerPixel;

        Assert.True(measuredTop > original.Y + drawingSize);
        Assert.Equal(drawing.Id, ExcelSdk.HitTestDrawing(session, sheet.Id, x, measuredTop + drawingSize / 2)?.Id);
        Assert.Null(ExcelSdk.HitTestDrawing(session, sheet.Id, x, original.Y + drawingSize / 2));
    }

    private static RasterAsset Bitmap(SKColor color)
    {
        using var pixels = new SKBitmap(16, 16);
        pixels.Erase(color);
        using var png = pixels.Encode(SKEncodedImageFormat.Png, 100);
        return RasterAsset.Read(png.AsSpan());
    }

    private static void ValidatePackage(byte[] payload)
    {
        using var file = SpreadsheetDocument.Open(new MemoryStream(payload), false);
        Assert.Empty(new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Office2019).Validate(file)
            .Select(issue => issue.Description));
    }

    private static WorksheetDrawing Graphic(WorksheetDrawingKind kind, string name, WorksheetChartAnchor anchor, int order = 0) =>
        new(Guid.NewGuid(), name, kind, anchor) { DrawingOrder = order, Stroke = 0xFF215841 };

    private static WorksheetChartAnchor Anchor(string address) => new(new WorksheetChartMarker(Address(address)));
    private static CellAddress Address(string value) => CellAddress.TryParse(value, out var cell) ? cell : throw new ArgumentException(value);
    private static long Emu(double pixels) => (long)(pixels * WorksheetGridLayout.EmusPerPixel);

    private static void Edit(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test.drawings", [edit]));
}
