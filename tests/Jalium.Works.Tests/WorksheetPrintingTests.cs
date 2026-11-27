using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using SkiaSharp;
using Format = Jalium.Works.Engine.DocumentFormat;
using PigDocument = UglyToad.PdfPig.PdfDocument;
using Spreadsheet = DocumentFormat.OpenXml.Spreadsheet;

namespace Jalium.Works.Tests;

public sealed class WorksheetPrintingTests
{
    [Fact]
    public async Task PageSetupRoundTripsThroughNativeXlsxAndWorks()
    {
        var print = Settings() with
        {
            Orientation = WorksheetPageOrientation.Landscape, Paper = WorksheetPaperSize.A3,
            FitToPages = true, FitWidth = 1, FitHeight = 0, ScalePercent = 135,
            PageOrder = WorksheetPageOrder.OverThenDown, Monochrome = true, Draft = true,
            CenterHorizontally = true, CenterVertically = true
        };
        var original = Example(print);
        await using var session = ExcelSdk.FromDocument(original);
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format);
            output.Position = 0;
            if (format == Format.Xlsx)
            {
                using var inspection = new MemoryStream(output.ToArray());
                using var file = SpreadsheetDocument.Open(inspection, false);
                Assert.Empty(new OpenXmlValidator().Validate(file));
                var workbook = Assert.IsType<WorkbookPart>(file.WorkbookPart);
                var worksheet = workbook!.WorksheetParts.Single().Worksheet;
                Assert.True(worksheet.SheetProperties!.PageSetupProperties!.FitToPage!.Value);
                var setup = worksheet.GetFirstChild<Spreadsheet.PageSetup>();
                Assert.Equal(8u, setup!.PaperSize!.Value);
                Assert.Equal(0u, setup.FitToHeight!.Value);
                Assert.True(setup.BlackAndWhite!.Value);
                Assert.True(worksheet.GetFirstChild<Spreadsheet.PrintOptions>()!.Headings!.Value);
                var names = workbook.Workbook!.DefinedNames!.Elements<Spreadsheet.DefinedName>()
                    .ToDictionary(name => name.Name!.Value!, name => name.Text);
                Assert.Equal("'Review, ''Q4'!$B$2:$I$71", names["_xlnm.Print_Area"]);
                Assert.Equal("'Review, ''Q4'!$1:$1,'Review, ''Q4'!$A:$A", names["_xlnm.Print_Titles"]);
            }
            await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("print" + DocumentStore.Extension(format)));
            var document = ExcelSdk.GetDocument(reopened);
            Assert.Equal(print, document.Sheets[0].PrintSettings);
            Assert.Empty(document.DefinedNames);
        }
        Assert.Contains(session.PreviewSave(Format.Csv).Notices, notice => notice.Code == "EXPORT-PRINT-SETUP");
    }

    [Fact]
    public async Task ConfiguredPaginationRepeatsTitlesAndHonorsRangeOrderAndOutputGeometry()
    {
        var settings = Settings();
        var snapshot = new DocumentSnapshot(12, Example(settings));
        var artifact = await DocumentOutput.RenderPdfAsync(snapshot, "Configured worksheet");
        Assert.Equal(4, artifact.PageCount);
        using var pdf = PigDocument.Open(artifact.Bytes);
        Assert.Equal(612, pdf.GetPage(1).Width);
        Assert.Equal(792, pdf.GetPage(1).Height);
        var bytes = artifact.Bytes.ToImmutableArray();
        for (int page = 1; page <= 4; page++)
        {
            string text = await DocumentOutput.ReadPdfTextAsync(bytes, page);
            Assert.Contains("Repeat", text);
            Assert.DoesNotContain("Outside", text);
            Assert.DoesNotContain("Hidden", text);
        }
        Assert.Contains("Down", await DocumentOutput.ReadPdfTextAsync(bytes, 2));
        Assert.Contains("Across", await DocumentOutput.ReadPdfTextAsync(bytes, 3));
        var reordered = await DocumentOutput.RenderPdfAsync(new(13, Example(settings with { PageOrder = WorksheetPageOrder.OverThenDown })), "Across first");
        Assert.Contains("Across", await DocumentOutput.ReadPdfTextAsync(reordered.Bytes.ToImmutableArray(), 2));

        using var png = new MemoryStream();
        var receipt = await DocumentOutput.RenderPagePngAsync(snapshot, png, new(4, 72));
        Assert.Equal((4, 612, 792), (receipt.PageNumber, receipt.PixelWidth, receipt.PixelHeight));
        using var bitmap = SKBitmap.Decode(png.ToArray());
        Assert.Equal(new SKColor(0xD4, 0x73, 0x66), bitmap.GetPixel(142, 65));
        using var gray = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(new(13, Example(settings with { Monochrome = true })), gray, new(4, 72));
        using var grayBitmap = SKBitmap.Decode(gray.ToArray());
        var grayFill = grayBitmap.GetPixel(142, 65);
        Assert.Equal(grayFill.Red, grayFill.Green);
        Assert.Equal(grayFill.Red, grayFill.Blue);
        Assert.NotEqual(SKColors.White, grayFill);
        using var draft = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(new(14, Example(settings with { Draft = true })), draft, new(4, 72));
        using var draftBitmap = SKBitmap.Decode(draft.ToArray());
        Assert.Equal(SKColors.White, draftBitmap.GetPixel(142, 65));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => DocumentOutput.RenderPagePngAsync(snapshot, new MemoryStream(), new(5, 72)));

        var fitted = await DocumentOutput.RenderPdfAsync(new(15, Example(settings with { FitToPages = true })), "Fit one page");
        Assert.Equal(1, fitted.PageCount);
        var fitText = await DocumentOutput.ReadPdfTextAsync(fitted.Bytes.ToImmutableArray(), 1);
        Assert.Contains("Across", fitText);
        Assert.Contains("Down", fitText);
    }

    [Fact]
    public void AxisChangesRebasePrintAreaAndTitlesAndCanBeUndone()
    {
        var workbook = Example(Settings());
        var id = workbook.Sheets[0].Id;
        var session = DocumentSession.FromDocument(workbook);
        session.Execute(new InsertWorksheetAxis(id, WorksheetAxis.Row, 0, 1));
        session.Execute(new InsertWorksheetAxis(id, WorksheetAxis.Column, 0, 1));
        Assert.Equal("C3:J72", Current().PrintArea.ToString());
        Assert.Equal(new WorksheetPrintSpan(1, 1), Current().RepeatRows);
        Assert.Equal(new WorksheetPrintSpan(1, 1), Current().RepeatColumns);
        Assert.True(session.Undo());
        Assert.Equal("B3:I72", Current().PrintArea.ToString());
        session.Execute(new SetWorksheetPrintSettings(id, null));
        Assert.Null(((WorkbookDocument)session.Snapshot.Document).Sheets[0].PrintSettings);
        Assert.True(session.Undo());
        Assert.Equal("B3:I72", Current().PrintArea.ToString());

        WorksheetPrintSettings Current() => ((WorkbookDocument)session.Snapshot.Document).Sheets[0].PrintSettings!;
    }

    private static WorksheetPrintSettings Settings() => new()
    {
        Paper = WorksheetPaperSize.Letter, Margins = new(.5, .5, .5, .5), PrintArea = Area("B2:I71"),
        RepeatRows = new(0, 0), RepeatColumns = new(0, 0), PrintGridLines = true, PrintHeadings = true
    };

    private static WorkbookDocument Example(WorksheetPrintSettings settings)
    {
        var sheet = Worksheet.Create("Review, 'Q4") with
        {
            PrintSettings = settings, ManuallyHiddenRows = [7],
            Cells = new Dictionary<CellAddress, Cell>
            {
                [Address("A1")] = new("Repeat", Style: new(Fill: "#D47366")), [Address("B4")] = new("First"),
                [Address("B55")] = new("Down"), [Address("H3")] = new("Across"), [Address("I65")] = new("Last"),
                [Address("J4")] = new("Outside"), [Address("C8")] = new("Hidden")
            }.ToImmutableDictionary()
        };
        return new WorkbookDocument(Guid.NewGuid(), [sheet]);
    }

    private static CellAddress Address(string value) => CellAddress.TryParse(value, out var address) ? address : throw new ArgumentException(value);
    private static CellRange Area(string value) => WorksheetPrintSettings.TryParseArea(value, out var area) ? area : throw new ArgumentException(value);
}
