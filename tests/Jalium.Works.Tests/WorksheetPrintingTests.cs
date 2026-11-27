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
    [Theory]
    [InlineData(72)]
    [InlineData(144)]
    public async Task LinuxControlledFontPrintKeepsFormulaCellAndMergedFormatting(double dpi)
    {
        if (!LinuxFontIdentity.TryCreate(out var fonts) || fonts.UsesSystemDirectories ||
            fonts.Match("DejaVu Sans", false, false) is not { } regular ||
            fonts.Match("DejaVu Sans", true, false) is null) return;
        var model = LinuxPrintFixture();
        await using var session = ExcelSdk.FromDocument(model);
        var snapshot = session.GetSnapshot();
        var options = new PngPageOptions(Dpi: dpi, Background: PngBackground.Transparent);
        var area = new LogicalBounds(31, 31, 217, 73);
        Assert.NotNull(DocumentOutput.PrepareManagedWorksheetPng(snapshot, model, options, null, default));
        Assert.NotNull(DocumentOutput.PrepareManagedWorksheetPng(snapshot, model, options with { Clip = area }, null, default));
        var full = await Render(options);
        var clip = await Render(options with { Clip = area });
        int scale = (int)(dpi / 72);
        for (int row = 0; row < clip.Height; row++)
            Assert.True(full.Pixels.AsSpan(((row + 31 * scale) * full.Width + 31 * scale) * 4, clip.Width * 4)
                .SequenceEqual(clip.Pixels.AsSpan(row * clip.Width * 4, clip.Width * 4)), $"Pixel row {row}");
        Assert.Equal(new byte[] { 230, 241, 237, 255 },
            full.Pixels.AsSpan(((44 * scale) * full.Width + 72 * scale) * 4, 4).ToArray());
        Assert.Equal(new byte[] { 238, 217, 190, 255 },
            full.Pixels.AsSpan(((66 * scale) * full.Width + 155 * scale) * 4, 4).ToArray());

        var settings = FixedPageSettings.Capture();
        var native = await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Release", settings);
        Assert.Equal(DocumentOutput.ManagedWorksheetPdfVersion, native.RendererVersion);
        Assert.Single(await DocumentOutput.FindPdfAsync([.. native.Bytes], "Bold line."));
        Assert.Contains("4", await DocumentOutput.ReadPdfTextAsync([.. native.Bytes], 1));
        Assert.Contains(native.Environment!.Fonts, face => face.RequestedBold && face.ResolvedWeight == 700 &&
            face.Source == FixedPageFontSource.Installed && face.Issues == FixedPageFontIssue.GlyphFallback);
        Assert.Contains(native.Environment.Fonts, face => face.RequestedItalic && face.ResolvedWeight == 400 &&
            face.Issues == (FixedPageFontIssue.GlyphFallback | FixedPageFontIssue.StyleSubstituted));

        var forced = settings with { FontAssets = [new([.. await File.ReadAllBytesAsync(regular.SourcePath)])] };
        var legacy = await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Release", forced);
        Assert.Null(legacy.RendererVersion);
        using var prior = PigDocument.Open(legacy.Bytes);
        using var current = PigDocument.Open(native.Bytes);
        var expected = prior.GetPage(1).Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
        var actual = current.GetPage(1).Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
        Assert.Equal(expected.Select(letter => letter.Value), actual.Select(letter => letter.Value));
        for (int index = 0; index < actual.Length; index++)
        {
            Assert.InRange(actual[index].StartBaseLine.X - expected[index].StartBaseLine.X, -.05, .05);
            Assert.InRange(actual[index].StartBaseLine.Y - expected[index].StartBaseLine.Y, -.05, .05);
        }

        async Task<DecodedRaster> Render(PngPageOptions request)
        {
            using var output = new MemoryStream();
            await session.RenderPagePngAsync(output, request);
            return RasterAssetDecoder.Decode(RasterAsset.Read(output.ToArray()));
        }
    }

    [Fact]
    public async Task LinuxWorksheetAboveHintingSizesUsesManagedOutlinesAndKeepsManagedPdf()
    {
        if (!LinuxFontIdentity.TryCreate(out var fonts) || fonts.Match("DejaVu Sans", false, false) is null ||
            fonts.Match("DejaVu Sans", true, false) is null) return;
        var model = LinuxPrintFixture();
        await using var session = ExcelSdk.FromDocument(model);
        var snapshot = session.GetSnapshot();
        var options = new PngPageOptions(Dpi: 216, Clip: new(31, 31, 217, 73));
        Assert.NotNull(DocumentOutput.PrepareManagedWorksheetPng(snapshot, model, options, null, default));
        using var png = new MemoryStream();
        var image = await session.RenderPagePngAsync(png, options);
        Assert.Equal(651, image.PixelWidth);
        Assert.Equal(219, image.PixelHeight);
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Release");
        Assert.Equal(DocumentOutput.ManagedWorksheetPdfVersion, pdf.RendererVersion);
        Assert.Contains("4", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1));
    }

    [Fact]
    public async Task LinuxWorksheetRasterUsesOutlinesForCompositeGlyphsAtBodySize()
    {
        if (!LinuxFontIdentity.TryCreate(out var fonts) || !fonts.UsesSystemDirectories ||
            fonts.MatchPlatformDefault() is not { FamilyName: "DejaVu Sans" }) return;
        var model = LinuxPrintFixture();
        var sheet = model.Sheets[0];
        sheet = sheet with { Cells = sheet.Cells.SetItem(Address("A1"), new("Café")) };
        model = model with { Sheets = [sheet] };
        await using var session = ExcelSdk.FromDocument(model);
        var options = new PngPageOptions(Dpi: 144, Clip: new(36, 36, 80, 17));
        Assert.NotNull(DocumentOutput.PrepareManagedWorksheetPng(session.GetSnapshot(), model, options, null, default));
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, options);
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.Equal((160, 34), (raster.Width, raster.Height));
        Assert.True(raster.Pixels.Where((value, index) => index % 4 == 0 && value < 100).Count() > 30);
        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Worksheet");
        Assert.Equal(DocumentOutput.ManagedWorksheetPdfVersion, pdf.RendererVersion);
        Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], "Café"));
    }

    [Fact]
    public async Task LinuxWorksheetShapedCellHasSearchablePdfAndManagedPng()
    {
        if (!LinuxFontIdentity.TryCreate(out var fonts) || !fonts.UsesSystemDirectories ||
            fonts.MatchPlatformDefault() is not { FamilyName: "DejaVu Sans" } || fonts.Contains("Segoe UI")) return;
        const string text = "بِسْمِ سلام";
        var sheet = Worksheet.Create("Text") with
        {
            PrintSettings = new()
            {
                Paper = WorksheetPaperSize.Letter, Margins = new(.5, .5, .5, .5), PrintArea = Area("A1")
            },
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(Address("A1"), new(text))
        };
        var model = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        await using var session = ExcelSdk.FromDocument(model);
        using var pdf = new MemoryStream();
        var report = await session.ExportWithEnvironmentAsync(pdf, "Text", FixedPageSettings.Capture());
        Assert.Equal(DocumentOutput.ManagedWorksheetPdfVersion, report.RendererVersion);
        Assert.True(report.Environment!.FontManifestComplete);
        var bytes = pdf.ToArray();
        Assert.True(NativePdfStructure.TryReadFixedPageReplayPages(bytes, 1, out _, default));
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 1, out _, default));
        Assert.Contains(text, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        var search = await DocumentOutput.SearchPdfTextAsync([.. bytes], text);
        Assert.NotEmpty(Assert.Single(Assert.Single(search.Hits).Occurrences).Bounds);

        var options = new PngPageOptions(Dpi: 144, Clip: new(36, 36, 85, 17), Background: PngBackground.Transparent);
        Assert.NotNull(DocumentOutput.PrepareManagedWorksheetPng(session.GetSnapshot(), model, options, null, default));
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, options);
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.True(raster.Pixels.Where((value, index) => index % 4 == 3 && value > 100).Count() > 30);
    }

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
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(DocumentOutput.ManagedWorksheetPdfVersion, artifact.RendererVersion);
            var arial = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf");
            var settingsWithUnrelatedFace = FixedPageSettings.Capture() with
            {
                FontAssets = [new([.. await File.ReadAllBytesAsync(arial)])]
            };
            var legacy = await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Configured worksheet", settingsWithUnrelatedFace);
            Assert.Null(legacy.RendererVersion);
            using var oracle = PigDocument.Open(legacy.Bytes);
            for (int number = 1; number <= artifact.PageCount; number++)
            {
                var expected = oracle.GetPage(number).Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
                var actual = pdf.GetPage(number).Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
                Assert.Equal(expected.Select(letter => letter.Value), actual.Select(letter => letter.Value));
                for (int index = 0; index < expected.Length; index++)
                {
                    Assert.InRange(actual[index].StartBaseLine.X - expected[index].StartBaseLine.X, -.05, .05);
                    Assert.InRange(actual[index].StartBaseLine.Y - expected[index].StartBaseLine.Y, -.05, .05);
                }
            }
        }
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

    private static WorkbookDocument LinuxPrintFixture()
    {
        var print = new WorksheetPrintSettings
        {
            Paper = WorksheetPaperSize.Letter, Margins = new(.5, .5, .5, .5),
            PrintArea = Area("A1:C3"), PrintGridLines = true
        };
        var sheet = Worksheet.Create("Release") with
        {
            PrintSettings = print,
            Merges = [new(Guid.NewGuid(), Area("A2:B2"))],
            Cells = new Dictionary<CellAddress, Cell>
            {
                [Address("A1")] = new("Hello.", Style: new(Fill: "#E6F1ED")),
                [Address("B1")] = new("=2+2"),
                [Address("A2")] = new("Bold line. 4", Style: new(Bold: true, Fill: "#EED9BE")),
                [Address("C3")] = new("hello.", Style: new(Italic: true))
            }.ToImmutableDictionary()
        };
        return new WorkbookDocument(Guid.NewGuid(), [sheet]);
    }

    private static CellAddress Address(string value) => CellAddress.TryParse(value, out var address) ? address : throw new ArgumentException(value);
    private static CellRange Area(string value) => WorksheetPrintSettings.TryParseArea(value, out var area) ? area : throw new ArgumentException(value);
}
