using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;

internal static class ExcelScopedPrintExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var input = Worksheet.Create("Input") with
        {
            Visibility = WorksheetVisibility.Hidden,
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new("17", CellValueKind.Number)).Add(new(1, 0), new("SourceOnly"))
        };
        var report = Worksheet.Create("Report") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new("Total"))
                .Add(new(0, 1), new("=Input!A1*2"))
                .Add(new(2, 0), new("MiddleOnly"))
                .Add(new(4, 0), new("Approved")),
            PrintSettings = new()
            {
                Paper = WorksheetPaperSize.Letter,
                Margins = new(.5, .5, .5, .5),
                PageBands = new() { Footer = new(Center: "Page &P of &N") }
            }
        };
        var review = Worksheet.Create("Review");
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [report, input, review]));
        var environment = new FixedPageSettings(
            new DateTimeOffset(2026, 2, 3, 12, 0, 0, TimeSpan.Zero), "en-US", "UTC");
        var workbook = await ExcelSdk.PreparePrintAsync(session, environment: environment, cancellationToken: token);
        if (!workbook.Pages.Select(page => page.SheetId).SequenceEqual(new[] { report.Id, review.Id }))
            throw new InvalidDataException("Workbook print should only include visible sheets in workbook order.");

        var print = await ExcelSdk.PreparePrintAsync(session, new()
        {
            Scope = WorksheetPrintScope.Selection, SheetIds = [report.Id],
            Selection = [new(new(4, 0), new(4, 0)), new(new(0, 0), new(0, 1))]
        }, environment, cancellationToken: token);
        var pdf = await print.RenderPdfAsync("Selected ranges", token);
        if (pdf.PageCount != 2 || pdf.Revision != print.Revision)
            throw new InvalidDataException("The scoped workbook PDF has the wrong page count or revision.");
        var bytes = pdf.Bytes.ToImmutableArray();
        string first = await DocumentOutput.ReadPdfTextAsync(bytes, 1, token);
        string second = await DocumentOutput.ReadPdfTextAsync(bytes, 2, token);
        if (!first.Contains("Total", StringComparison.Ordinal) || !first.Contains("34", StringComparison.Ordinal) ||
            !first.Contains("Page 1 of 2", StringComparison.Ordinal) || !second.Contains("Approved", StringComparison.Ordinal) ||
            !second.Contains("Page 2 of 2", StringComparison.Ordinal) ||
            (first + second).Contains("MiddleOnly", StringComparison.Ordinal) ||
            (first + second).Contains("SourceOnly", StringComparison.Ordinal))
            throw new InvalidDataException("Selection print lost selected values, pagination, or scope.");

        var request = new PngPageOptions(PageNumber: 2, Dpi: 144, Clip: new(33, 33, 120, 36));
        var plan = await print.PreflightPagePngAsync(request, token);
        using var approved = new MemoryStream();
        using var direct = new MemoryStream();
        var image = await print.RenderPagePngWithPreflightAsync(approved, plan, token);
        await print.RenderPagePngAsync(direct, request, token);
        if (plan.Image != image || (image.PageNumber, image.PixelWidth, image.PixelHeight) != (2, 240, 72) ||
            !approved.ToArray().AsSpan().SequenceEqual(direct.ToArray()) ||
            RasterAsset.Read(approved.ToArray()).PixelWidth != 240)
            throw new InvalidDataException("The scoped workbook PNG differs from its approved paper region.");

        Console.WriteLine("WORKS_EXCEL_PRINT_SCOPE_OK");
    }
}
