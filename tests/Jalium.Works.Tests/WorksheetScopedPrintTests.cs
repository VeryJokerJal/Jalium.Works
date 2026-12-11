using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class WorksheetScopedPrintTests
{
    private static readonly FixedPageSettings Environment =
        new(new DateTimeOffset(2026, 2, 3, 12, 0, 0, TimeSpan.Zero), "fr-FR", "UTC")
        {
            WorksheetSource = new("Scope.xlsx")
        };

    [Fact]
    public async Task WorkbookAndSheetGroupUseVisibleWorkbookOrderAndRetainHiddenFormulaInputs()
    {
        var workbook = Example();
        var report = workbook.Sheets[0];
        var review = workbook.Sheets[3];
        await using var session = ExcelSdk.FromDocument(workbook);

        var all = await ExcelSdk.PreparePrintAsync(session, environment: Environment);
        Assert.Equal(new[] { "Report", "Archive", "Review" }, all.Pages.Select(page => page.SheetName));

        var active = await ExcelSdk.PreparePrintAsync(session, new()
        {
            Scope = WorksheetPrintScope.Worksheets, SheetIds = [review.Id]
        }, Environment);
        Assert.Equal(review.Id, Assert.Single(active.Pages).SheetId);

        var group = await ExcelSdk.PreparePrintAsync(session, new()
        {
            Scope = WorksheetPrintScope.Worksheets, SheetIds = [review.Id, report.Id]
        }, Environment);
        Assert.Equal(new[] { (1, report.Id, 792d, 612d), (2, review.Id, 612d, 792d) },
            group.Pages.Select(page => (page.Number, page.SheetId, page.Width, page.Height)));

        var pdf = await group.RenderPdfAsync("Selected worksheets");
        Assert.Equal((group.Revision, 2), (pdf.Revision, pdf.PageCount));
        var pages = pdf.Bytes.ToImmutableArray();
        string first = await DocumentOutput.ReadPdfTextAsync(pages, 1);
        string second = await DocumentOutput.ReadPdfTextAsync(pages, 2);
        Assert.Contains("23,75", first);
        Assert.Contains("Scope.xlsx", first);
        Assert.Contains("Start 6 of 2", first);
        Assert.Contains("Repeat", first);
        Assert.Contains("Merge", first);
        Assert.Contains("Floating", first);
        Assert.Contains("ReviewMark", second);
        Assert.DoesNotContain("Confidential", first + second);
        Assert.DoesNotContain("ArchiveMark", first + second);
    }

    [Fact]
    public async Task DisjointSelectionKeepsScopedContentPaperBandsAndFrozenPreviewPixels()
    {
        var workbook = Example();
        var report = workbook.Sheets[0];
        await using var session = ExcelSdk.FromDocument(workbook);
        var options = new WorksheetPrintOptions
        {
            Scope = WorksheetPrintScope.Selection, SheetIds = [report.Id],
            Selection = [Range("B8:D9"), Range("C2:D4"), Range("B2:C4")]
        };
        var job = await ExcelSdk.PreparePrintAsync(session, options, Environment);
        Assert.Equal(new[] { Range("B2:D4"), Range("B8:D9") }, job.Options.Selection.ToArray());
        Assert.Equal(new[] { (1, report.Id, 792d, 612d), (2, report.Id, 792d, 612d) },
            job.Pages.Select(page => (page.Number, page.SheetId, page.Width, page.Height)));

        var request = new PngPageOptions(PageNumber: 1, Dpi: 72);
        var plan = await job.PreflightPagePngAsync(request);
        Assert.Equal((job.Revision, 1, 792, 612), (plan.Image.Revision, plan.Image.PageNumber, plan.Image.PixelWidth, plan.Image.PixelHeight));
        Assert.Equal(Environment.CultureName, plan.Options.CultureName);
        Assert.Equal(Environment.CalculationTime, plan.Options.CalculationTime);
        Assert.Equal(Environment.WorksheetSource, plan.Options.WorksheetSource);

        var pdf = await job.RenderPdfAsync("Selected ranges");
        Assert.Equal((job.Revision, 2), (pdf.Revision, pdf.PageCount));
        var pages = pdf.Bytes.ToImmutableArray();
        string first = await DocumentOutput.ReadPdfTextAsync(pages, 1);
        string second = await DocumentOutput.ReadPdfTextAsync(pages, 2);
        Assert.Contains("North", first);
        Assert.Contains("23,75", first);
        Assert.Contains("Start 6 of 2", first);
        Assert.Contains("South", second);
        Assert.Contains("Page 7 of 2", second);
        Assert.DoesNotContain("South", first);
        Assert.DoesNotContain("North", second);
        foreach (string unselected in new[] { "Repeat", "Merge", "Floating", "Outside", "ReviewMark", "Confidential" })
            Assert.DoesNotContain(unselected, first + second);

        using var original = new MemoryStream();
        Assert.Equal(plan.Image, await job.RenderPagePngAsync(original, request));
        var exported = RasterAssetDecoder.Decode(RasterAsset.Read(original.ToArray()));
        var preview = await job.RenderPrintPageAsync(1, 792, 612, CancellationToken.None);
        Assert.Equal((792, 612), (preview.Width, preview.Height));
        Assert.True(preview.Pixels.AsSpan().SequenceEqual(exported.Pixels));
        var thumbnail = await job.RenderPrintPageAsync(1, 100, 60, CancellationToken.None);
        Assert.InRange(thumbnail.Width, 1, 100);
        Assert.InRange(thumbnail.Height, 1, 60);

        var edit = session.ApplyCommands(new(session.DocumentId, job.Revision, Guid.NewGuid(), "worksheet-print-test",
            [new SetCells(workbook.Sheets[1].Id, ImmutableDictionary<CellAddress, Cell?>.Empty
                .Add(Address("A1"), new("28.75", CellValueKind.Number)))]));
        using var approved = new MemoryStream();
        Assert.Equal(plan.Image, await job.RenderPagePngWithPreflightAsync(approved, plan));
        Assert.Equal(original.ToArray(), approved.ToArray());

        var historical = await ExcelSdk.PreparePrintAsync(session, options, Environment, revision: job.Revision);
        Assert.Equal(job.Revision, historical.Revision);
        var latest = await ExcelSdk.PreparePrintAsync(session, options, Environment with { CultureName = "en-US" });
        Assert.Equal(edit.Revision, latest.Revision);
        var updated = await latest.RenderPdfAsync("Updated values");
        Assert.Contains("39.75", await DocumentOutput.ReadPdfTextAsync(updated.Bytes.ToImmutableArray(), 1));
        using var changed = new MemoryStream();
        await latest.RenderPagePngAsync(changed, request);
        Assert.False(original.ToArray().AsSpan().SequenceEqual(changed.ToArray()));
    }

    [Fact]
    public async Task InvalidScopesAndForeignPrintPlanLeaveCallerOutputIntact()
    {
        var workbook = Example();
        var report = workbook.Sheets[0];
        var review = workbook.Sheets[3];
        await using var session = ExcelSdk.FromDocument(workbook);

        await AssertInvalid(new() { Scope = WorksheetPrintScope.Worksheets, SheetIds = [workbook.Sheets[1].Id] });
        await AssertInvalid(new() { Scope = WorksheetPrintScope.Selection, SheetIds = [report.Id, review.Id], Selection = [Range("B2")] });

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ExcelSdk.PreparePrintAsync(session, cancellationToken: cancellation.Token));

        var options = new WorksheetPrintOptions
        {
            Scope = WorksheetPrintScope.Selection, SheetIds = [report.Id], Selection = [Range("B2:D4")]
        };
        var first = await ExcelSdk.PreparePrintAsync(session, options, Environment);
        var second = await ExcelSdk.PreparePrintAsync(session, options with { Selection = [Range("B8:D9")] }, Environment);
        var plan = await first.PreflightPagePngAsync(new(Dpi: 72, Clip: new(33, 34, 120, 60)));

        byte[] existing = "caller-owned output"u8.ToArray();
        using var output = new MemoryStream();
        output.Write(existing);
        output.Position = 3;
        await Assert.ThrowsAsync<EditConflictException>(() => second.RenderPagePngWithPreflightAsync(output, plan));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            first.RenderPagePngWithPreflightAsync(output, plan, cancellation.Token));
        Assert.Equal(existing, output.ToArray());
        Assert.Equal(3, output.Position);

        var folder = Directory.CreateTempSubdirectory("works-excel-print-");
        string target = Path.Combine(folder.FullName, "existing.png");
        try
        {
            await File.WriteAllBytesAsync(target, existing);
            await Assert.ThrowsAsync<EditConflictException>(() =>
                second.ExportPagePngWithPreflightAsync(target, plan, overwrite: true));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                first.ExportPagePngWithPreflightAsync(target, plan, overwrite: true, cancellation.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                first.ExportPdfAsync("Cancelled workbook", target, overwrite: true, cancellation.Token));
            Assert.Equal(existing, await File.ReadAllBytesAsync(target));
            Assert.Empty(folder.EnumerateFiles(".jalium-*.tmp"));
        }
        finally
        {
            foreach (var file in folder.EnumerateFiles()) file.Delete();
            folder.Delete();
        }

        async Task AssertInvalid(WorksheetPrintOptions invalid)
        {
            var error = await Assert.ThrowsAsync<WorksSdkException>(() => ExcelSdk.PreparePrintAsync(session, invalid));
            Assert.Equal("INVALID_ARGUMENT", error.Diagnostic.Code);
        }
    }

    private static WorkbookDocument Example()
    {
        var drawing = new WorksheetDrawing(Guid.NewGuid(), "Off-selection note", WorksheetDrawingKind.TextBox,
            new(new WorksheetChartMarker(Address("A8")), Width: 2_286_000, Height: 381_000))
        {
            Text = "Floating", Fill = 0xFFFFAADC, FontSize = 10
        };
        var print = new WorksheetPrintSettings
        {
            Paper = WorksheetPaperSize.Letter, Orientation = WorksheetPageOrientation.Landscape,
            Margins = new(.5, .6, .5, .6), PrintArea = Range("A1:G9"), RepeatRows = new(0, 0), FirstPageNumber = 6,
            PageBands = new()
            {
                Header = new(Center: "&F"), DifferentFirst = true, FirstHeader = new(Center: "&F"),
                FirstFooter = new(Center: "Start &P of &N"), Footer = new(Center: "Page &P of &N")
            }
        };
        var report = Worksheet.Create("Report") with
        {
            PrintSettings = print, Merges = [new(Guid.NewGuid(), Range("A4:C4"))], Drawings = [drawing],
            Cells = Cells(("A1", "Repeat"), ("B2", "North"), ("A4", "Merge"), ("E6", "Outside"), ("D8", "South"))
                .Add(Address("C2"), new("=Inputs!A1+11", Style: new() { NumberFormatCode = "0.00" }))
                .Add(Address("B3"), new("=TODAY()", Style: new(NumberFormat: CellNumberFormat.Date)))
        };
        var inputs = Worksheet.Create("Inputs") with
        {
            Visibility = WorksheetVisibility.VeryHidden,
            Cells = Cells(("A2", "Confidential")).Add(Address("A1"), new("12.75", CellValueKind.Number))
        };
        var archive = Worksheet.Create("Archive") with { Cells = Cells(("A1", "ArchiveMark")) };
        var review = Worksheet.Create("Review") with
        {
            Cells = Cells(("A1", "ReviewMark")),
            PrintSettings = new() { Paper = WorksheetPaperSize.Letter, PrintArea = Range("A1") }
        };
        return new(Guid.NewGuid(), [report, inputs, archive, review]);
    }

    private static ImmutableDictionary<CellAddress, Cell> Cells(params (string Address, string Value)[] entries) =>
        entries.ToImmutableDictionary(entry => Address(entry.Address), entry => new Cell(entry.Value));

    private static CellAddress Address(string text) =>
        CellAddress.TryParse(text, out var address) ? address : throw new ArgumentException(text);

    private static CellRange Range(string text) =>
        WorksheetPrintSettings.TryParseArea(text, out var range) ? range : throw new ArgumentException(text);
}
