using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using SkiaSharp;
using Format = Jalium.Works.Engine.DocumentFormat;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WorksheetPageBandTests
{
    private static readonly DateTimeOffset Instant = new(2026, 11, 27, 7, 5, 0, TimeSpan.Zero);
    private static readonly FixedPageSettings Environment = new(Instant, "en-US", "UTC")
        { WorksheetSource = new("Bands.xlsx", "/reports/") };
    private static readonly SKColor Logo = new(182, 24, 79);

    [Fact]
    public async Task NativeVariantsAndVmlImageVariantsRoundTripWithByteIdentityAndUndo()
    {
        var art = Image();
        var bands = new WorksheetPageBands
        {
            Header = new("&G", "&BGeneral&B \n_x000A_", "R &N") { LeftImage = art },
            Footer = new("", "&A", "&F"),
            EvenHeader = new("Even"),
            EvenFooter = new("", "&G") { CenterImage = art },
            FirstHeader = new("Front", "", "&G") { RightImage = art },
            FirstFooter = new(),
            DifferentFirst = true, DifferentOddEven = true, ScaleWithDocument = false, AlignWithMargins = false
        };
        var sheet = Worksheet.Create("Annual") with
        {
            Notes = ImmutableDictionary<CellAddress, WorksheetNote>.Empty.Add(new(1, 0), new(Guid.NewGuid(), "Reviewer", "Check source."))
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var command = new SetWorksheetPrintSettings(sheet.Id, new WorksheetPrintSettings { PageBands = bands, FirstPageNumber = 9 });
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "pagebands", [command]));
        Assert.True(session.Undo());
        Assert.Null(ExcelSdk.GetDocument(session).Sheets[0].PrintSettings);
        Assert.True(session.Redo());

        using var xlsx = new MemoryStream();
        await session.SaveCopyAsync(xlsx, Format.Xlsx);
        using (var source = new MemoryStream(xlsx.ToArray()))
        using (var package = SpreadsheetDocument.Open(source, false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(package));
            var native = package.WorkbookPart!.WorksheetParts.Single();
            Assert.NotNull(native.Worksheet!.GetFirstChild<DocumentFormat.OpenXml.Spreadsheet.HeaderFooter>());
            Assert.NotNull(native.Worksheet!.GetFirstChild<DocumentFormat.OpenXml.Spreadsheet.LegacyDrawingHeaderFooter>());
            Assert.Equal(2, native.VmlDrawingParts.Count());
            var vml = native.VmlDrawingParts.Single(part => part.ImageParts.Any());
            using var mark = vml.GetStream();
            XNamespace ns = "urn:schemas-microsoft-com:vml";
            Assert.Equal(["LH", "CFEVEN", "RHFIRST"], XElement.Load(mark).Elements(ns + "shape").Select(shape => (string)shape.Attribute("id")!));
            using var stored = vml.ImageParts.First().GetStream();
            using var bytes = new MemoryStream();
            await stored.CopyToAsync(bytes);
            Assert.Equal(art.Asset.Bytes.ToArray(), bytes.ToArray());
        }
        xlsx.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(xlsx, new WorksOpenOptions("Bands.xlsx"));
        Assert.Empty(reopened.Compatibility.Where(item => item.Impact == CompatibilityImpact.PotentialLoss));
        var settings = ExcelSdk.GetDocument(reopened).Sheets[0].PrintSettings!;
        Assert.Equal(9, settings.FirstPageNumber);
        Assert.False(settings.PageBands!.ScaleWithDocument);
        Assert.False(settings.PageBands.AlignWithMargins);
        Assert.Equal(bands.Header!.Center, settings.PageBands.Header!.Center);
        Assert.Equal(bands.FirstFooter, settings.PageBands.FirstFooter);
        Assert.Equal(art.Crop, settings.PageBands.EvenFooter!.CenterImage!.Crop);
        Assert.Equal(art.Asset.Bytes.ToArray(), settings.PageBands.FirstHeader!.RightImage!.Asset.Bytes.ToArray());

        using var jwork = new MemoryStream();
        await reopened.SaveCopyAsync(jwork, Format.Works);
        jwork.Position = 0;
        await using var packaged = await ExcelSdk.OpenAsync(jwork, new WorksOpenOptions("Bands.jwork"));
        var rebuilt = ExcelSdk.GetDocument(packaged).Sheets[0].PrintSettings!.PageBands!;
        Assert.Equal(art.Asset.Bytes.ToArray(), rebuilt.Header!.LeftImage!.Asset.Bytes.ToArray());
    }

    [Fact]
    public async Task PdfAndPngUseOneTaskTimeAndTheFullWorkbookPageCount()
    {
        var art = Image();
        var sheet = Worksheet.Create("Annual") with
        {
            PrintSettings = new WorksheetPrintSettings
            {
                PrintArea = new CellRange(new(0, 0), new(90, 1)), FirstPageNumber = 9,
                PageBands = new WorksheetPageBands
                {
                    DifferentFirst = true, DifferentOddEven = true,
                    Header = new("ODD &P", "Sheet &A", "Total &N"),
                    EvenHeader = new("EVEN &P", "Sheet &A", "Total &N"),
                    FirstHeader = new("FRONT &F", "&B&12Middle&B &P+5/&N", "&D &T"),
                    FirstFooter = new("&G", "", "&Z") { LeftImage = art }
                }
            }
        };
        var appendix = Worksheet.Create("Appendix") with
        {
            RowHeights = ImmutableDictionary<int, double>.Empty.Add(0, 25),
            PrintSettings = new WorksheetPrintSettings { PageBands = new WorksheetPageBands { Header = new("APPENDIX &P of &N") } }
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet, appendix]));
        using var output = new MemoryStream();
        var pdf = await session.ExportWithEnvironmentAsync(output, "Report", Environment);
        Assert.Equal(4, pdf.PageCount);
        if (OperatingSystem.IsWindows()) Assert.Equal(DocumentOutput.ManagedWorksheetPdfVersion, pdf.RendererVersion);
        var bytes = pdf.Bytes.ToImmutableArray();
        string first = await DocumentOutput.ReadPdfTextAsync(bytes, 1);
        Assert.Contains("FRONT Bands.xlsx", first);
        Assert.Contains("Middle 14/4", first);
        Assert.Contains("11/27/2026", first);
        Assert.Contains("7:05 AM", first);
        Assert.Contains("/reports/", first);
        Assert.Contains("EVEN 10", await DocumentOutput.ReadPdfTextAsync(bytes, 2));
        Assert.Contains("ODD 11", await DocumentOutput.ReadPdfTextAsync(bytes, 3));
        Assert.Contains("APPENDIX 4 of 4", await DocumentOutput.ReadPdfTextAsync(bytes, 4));
        using (var geometry = PdfFile.Open(pdf.Bytes))
        {
            var page = geometry.GetPage(1);
            var positions = page.GetWords().ToArray();
            var front = positions.First(word => word.Text == "FRONT");
            var middle = positions.First(word => word.Text == "Middle");
            var date = positions.First(word => word.Text == "11/27/2026");
            Assert.True(front.BoundingBox.Left < page.Width / 3);
            Assert.InRange(middle.BoundingBox.Left, page.Width / 3, page.Width * 2 / 3);
            Assert.True(date.BoundingBox.Left > page.Width * 2 / 3);
            Assert.Single(page.GetImages());
        }

        using var png = new MemoryStream();
        var receipt = await session.RenderPagePngAsync(png, new PngPageOptions(1, 72, CalculationTime: Instant)
            { WorksheetSource = Environment.WorksheetSource, CultureName = Environment.CultureName });
        using var bitmap = SKBitmap.Decode(png.ToArray());
        Assert.Equal(receipt.PixelHeight, bitmap.Height);
        int logoPixels = 0;
        for (int y = bitmap.Height - 60; y < bitmap.Height - 12; y++)
        for (int x = 40; x < 120; x++)
            if (bitmap.GetPixel(x, y) == Logo) logoPixels++;
        Assert.True(logoPixels > 300);
    }

    [Fact]
    public async Task UnsupportedFormattingStaysNativeAndAnUnresolvedPictureReportsLoss()
    {
        var sheet = Worksheet.Create("Raw") with { PrintSettings = new WorksheetPrintSettings
            { PageBands = new WorksheetPageBands { Header = new("&SStrike&S", "&K02+055Theme", "&G") } } };
        await using var source = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        using var xlsx = new MemoryStream();
        await source.SaveCopyAsync(xlsx, Format.Xlsx);
        var original = xlsx.ToArray();
        xlsx.Position = 0;
        await using var read = await ExcelSdk.OpenAsync(xlsx, new WorksOpenOptions("raw.xlsx"));
        Assert.Contains(read.Compatibility, item => item.Code == "XLS-BAND-FORMAT" && item.Impact == CompatibilityImpact.Limited);
        Assert.Contains(read.Compatibility, item => item.Code == "XLS-BAND-IMAGE" && item.Impact == CompatibilityImpact.PotentialLoss);
        using var untouched = new MemoryStream();
        await read.SaveCopyAsync(untouched, Format.Xlsx);
        Assert.Equal(original, untouched.ToArray());
        read.ApplyCommands(new(read.DocumentId, 0, Guid.NewGuid(), "pagebands", [new RenameWorksheet(sheet.Id, "Renamed")]));
        Assert.False(read.PreviewSave(Format.Xlsx).RequiresConfirmation);
        using var edited = new MemoryStream();
        await read.SaveCopyAsync(edited, Format.Xlsx);
        edited.Position = 0;
        using var sourcePackage = new ZipArchive(new MemoryStream(original), ZipArchiveMode.Read);
        using var renamedPackage = new ZipArchive(edited, ZipArchiveMode.Read);
        using var sourceSheet = sourcePackage.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        using var renamedSheet = renamedPackage.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var sourceHeader = XElement.Load(sourceSheet).Descendants().Single(item => item.Name.LocalName == "oddHeader");
        var renamedHeader = XElement.Load(renamedSheet).Descendants().Single(item => item.Name.LocalName == "oddHeader");
        Assert.True(XNode.DeepEquals(sourceHeader, renamedHeader));
        Assert.Contains("&G", renamedHeader.Value);
    }

    [Fact]
    public void TokensRespectQuotedFontsEscapesOffsetsAndDuplicateSections()
    {
        var band = WorksheetPageBandCodes.Split("implicit&Lone&CTwo&&R&CThree&L&\"Family,&R\"last&R&P-2/&N");
        Assert.Equal("one&\"Family,&R\"last", band.Left);
        Assert.Equal("implicitTwo&&RThree", band.Center);
        var fields = new WorksheetPageFields(5, 12, "Sheet", "File", "/", Instant, CultureInfo.InvariantCulture);
        Assert.Equal("3/12", string.Concat(WorksheetPageBandCodes.Resolve(band.Right, fields).Select(item => item.Text)));
        Assert.Equal("&&Gx", WorksheetPageBandCodes.WithoutPictures("&&G&G&[Picture]x"));
        Assert.Equal("literal &N", string.Concat(WorksheetPageBandCodes.Resolve("literal &&N", fields).Select(item => item.Text)));
        Assert.False(WorksheetPageBandCodes.NeedsTotalPages("literal &&N"));
    }

    private static WorksheetPageBandImage Image()
    {
        using var pixels = new SKBitmap(20, 10);
        pixels.Erase(Logo);
        using var png = pixels.Encode(SKEncodedImageFormat.Png, 100);
        return new(RasterAsset.Read(png.AsSpan()), 33, 14, new ImageCrop(.125, 0, .125, 0));
    }
}
