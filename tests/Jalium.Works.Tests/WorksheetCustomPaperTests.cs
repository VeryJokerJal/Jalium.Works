using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using PigDocument = UglyToad.PdfPig.PdfDocument;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Tests;

public sealed class WorksheetCustomPaperTests
{
    private static readonly WorksheetPaperDimensions Custom = new(185.5, 266.25);
    private const string WorksheetPart = "xl/worksheets/sheet1.xml";
    private const string PrinterPart = "xl/printerSettings/printerSettings1.bin";

    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Ods)]
    [InlineData(Format.Works)]
    public async Task EditableFormatsReopenNonStandardPaperWithLandscapeOrientation(Format format)
    {
        var print = Settings() with { CustomPaper = Custom, Orientation = WorksheetPageOrientation.Landscape };
        await using var session = ExcelSdk.FromDocument(Workbook(print));
        using var destination = new MemoryStream();
        await session.SaveCopyAsync(destination, format);
        if (format == Format.Xlsx)
        {
            using var validation = SpreadsheetDocument.Open(new MemoryStream(destination.ToArray()), false);
            Assert.Empty(new OpenXmlValidator().Validate(validation));
            Assert.Contains(session.PreviewSave(format).Notices, notice => notice.Code == "XLS-CUSTOM-PAPER-INTEROP");
        }
        destination.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(destination, new("book" + DocumentStore.Extension(format)));
        var actual = ExcelSdk.GetDocument(reopened).Sheets[0].PrintSettings!;
        Assert.Equal(Custom, actual.CustomPaper);
        Assert.Equal(WorksheetPageOrientation.Landscape, actual.Orientation);
        Assert.Equal(print.PaperPoints(), actual.PaperPoints());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PdfAndPngUseTheSameCustomMediaAndPagination(bool anchoredRows)
    {
        var print = Settings() with { CustomPaper = Custom, Orientation = WorksheetPageOrientation.Landscape };
        var book = Workbook(print);
        if (anchoredRows) book = book with { Sheets = [book.Sheets[0] with { DefaultRowHeight = 18 }] };
        var snapshot = new DocumentSnapshot(7, book);
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Custom media");
        Assert.Equal(2, pdf.PageCount);
        var expected = print.PaperPoints();
        using (var reader = PigDocument.Open(pdf.Bytes))
        {
            foreach (var page in reader.GetPages())
            {
                Assert.InRange((double)page.Width, expected.Width - .01, expected.Width + .01);
                Assert.InRange((double)page.Height, expected.Height - .01, expected.Height + .01);
            }
        }
        Assert.Contains("LAST PAGE MARKER", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 2));
        using var png = new MemoryStream();
        var receipt = await DocumentOutput.RenderPagePngAsync(snapshot, png, new(2, 72));
        Assert.Equal(((int)Math.Ceiling(expected.Width), (int)Math.Ceiling(expected.Height)), (receipt.PixelWidth, receipt.PixelHeight));
    }

    [Fact]
    public async Task NativeLengthAttributesAndBadDeviceDimensionsHaveExplicitOutcomes()
    {
        byte[] native = await NativeFixture(setup =>
        {
            setup.SetAttributeValue("paperWidth", "18.55cm");
            setup.SetAttributeValue("paperHeight", "10in");
        });
        await using var imported = await ExcelSdk.OpenAsync(new MemoryStream(native), new("lengths.xlsx"));
        Assert.Equal(new WorksheetPaperDimensions(185.5, 254), ExcelSdk.GetDocument(imported).Sheets[0].PrintSettings!.CustomPaper);

        byte[] invalid = await NativeFixture(setup => setup.SetAttributeValue("paperWidth", "18.55cm"));
        await using var fallback = await ExcelSdk.OpenAsync(new MemoryStream(invalid), new("incomplete.xlsx"));
        Assert.Null(ExcelSdk.GetDocument(fallback).Sheets[0].PrintSettings!.CustomPaper);
        Assert.Contains(fallback.Compatibility, notice => notice.Code == "XLS-PRINT-PAPER-DIMENSIONS");
    }

    [Theory]
    [InlineData(32, 156)]
    [InlineData(64, 220)]
    public async Task SourceDeviceDimensionsCanBeEditedAndClearedWithoutDiscardingDriverData(int nameBytes, int size)
    {
        var devMode = new byte[size + 8];
        WriteUInt16LittleEndian(devMode.AsSpan(nameBytes), 0x0401);
        WriteUInt16LittleEndian(devMode.AsSpan(nameBytes + 4), (ushort)size);
        WriteUInt16LittleEndian(devMode.AsSpan(nameBytes + 6), 8);
        WriteUInt32LittleEndian(devMode.AsSpan(nameBytes + 8), 0x0c);
        WriteInt16LittleEndian(devMode.AsSpan(nameBytes + 16), 2805);
        WriteInt16LittleEndian(devMode.AsSpan(nameBytes + 18), 1715);
        devMode[^1] = 91;
        var relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        byte[] native = await NativeFixture(setup =>
        {
            setup.SetAttributeValue("paperSize", 256);
            setup.SetAttributeValue("horizontalDpi", 600);
            setup.SetAttributeValue(XName.Get("id", relationships), "rIdMedia");
        }, devMode);
        await using var imported = await ExcelSdk.OpenAsync(new MemoryStream(native), new("device.xlsx"));
        var sheet = ExcelSdk.GetDocument(imported).Sheets[0];
        Assert.Equal(new WorksheetPaperDimensions(171.5, 280.5), sheet.PrintSettings!.CustomPaper);
        var print = sheet.PrintSettings with { CustomPaper = Custom, Orientation = WorksheetPageOrientation.Landscape,
            Margins = sheet.PrintSettings.Margins with { Left = .4 } };
        Apply(imported, sheet.Id, print);
        Assert.Contains(imported.PreviewSave(Format.Xlsx).Notices, notice => notice.Code == "XLS-PACKAGE-PRESERVED");
        using var output = new MemoryStream();
        await imported.SaveCopyAsync(output, Format.Xlsx);
        using (var patched = new ZipArchive(new MemoryStream(output.ToArray())))
        {
            using var driver = patched.GetEntry(PrinterPart)!.Open();
            var bytes = new byte[devMode.Length];
            driver.ReadExactly(bytes);
            Assert.Equal(devMode, bytes);
            var xml = Xml(patched, WorksheetPart);
            Assert.Equal("600", (string?)xml.Root!.Element(xml.Root.Name.Namespace + "pageSetup")!.Attribute("horizontalDpi"));
        }
        output.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(output, new("changed.xlsx"));
        var updated = ExcelSdk.GetDocument(reopened).Sheets[0];
        Assert.True(WorksheetPrintSettings.SameValues(print, updated.PrintSettings));
        Apply(reopened, updated.Id, print with { CustomPaper = null });
        using var cleared = new MemoryStream();
        await reopened.SaveCopyAsync(cleared, Format.Xlsx);
        cleared.Position = 0;
        await using var preset = await ExcelSdk.OpenAsync(cleared, new("cleared.xlsx"));
        Assert.Null(ExcelSdk.GetDocument(preset).Sheets[0].PrintSettings!.CustomPaper);
    }

    [Fact]
    public async Task BinaryExportReportsTheStandardPaperFallback()
    {
        await using var session = ExcelSdk.FromDocument(Workbook(Settings() with { CustomPaper = Custom }));
        var notice = Assert.Single(session.PreviewSave(Format.Xls).Notices, item => item.Code == "XLS-BIFF-EXPORT-CUSTOM-PAPER");
        Assert.Equal(CompatibilityImpact.PotentialLoss, notice.Impact);
    }

    private static void Apply(WorksSession session, Guid sheet, WorksheetPrintSettings print)
    {
        var edit = new SetWorksheetPrintSettings(sheet, print);
        Assert.True(session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "paper", [edit])).Changed);
    }

    private static WorksheetPrintSettings Settings() => new()
    {
        PrintArea = new(new(0, 0), new(37, 2)), Margins = new(.5, .5, .5, .5)
    };

    private static WorkbookDocument Workbook(WorksheetPrintSettings settings) => new(Guid.NewGuid(),
        [Worksheet.Create("Media") with { PrintSettings = settings,
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("FIRST PAGE"))
                .Add(new(31, 0), new("LAST PAGE MARKER")) }]);

    private static async Task<byte[]> NativeFixture(Action<XElement> change, byte[]? device = null)
    {
        using var stream = new MemoryStream();
        await using (var session = ExcelSdk.FromDocument(Workbook(Settings())))
            await session.SaveCopyAsync(stream, Format.Xlsx);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var xml = Xml(zip, WorksheetPart);
            change(xml.Root!.Element(xml.Root.Name.Namespace + "pageSetup")!);
            zip.GetEntry(WorksheetPart)!.Delete();
            using (var entry = zip.CreateEntry(WorksheetPart).Open()) xml.Save(entry);
            if (device is not null)
            {
                XNamespace rels = "http://schemas.openxmlformats.org/package/2006/relationships";
                using (var input = zip.CreateEntry("xl/worksheets/_rels/sheet1.xml.rels").Open())
                    new XElement(rels + "Relationships", new XElement(rels + "Relationship", new XAttribute("Id", "rIdMedia"),
                        new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/printerSettings"),
                        new XAttribute("Target", "../printerSettings/printerSettings1.bin"))).Save(input);
                using var printer = zip.CreateEntry(PrinterPart).Open();
                printer.Write(device);
            }
        }
        return stream.ToArray();
    }

    private static XDocument Xml(ZipArchive zip, string part)
    {
        using var input = zip.GetEntry(part)!.Open();
        return XDocument.Load(input);
    }
}
