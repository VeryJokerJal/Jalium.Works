using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using SkiaSharp;

internal static class ExcelHeaderFooterExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        using var pixels = new SKBitmap(8, 4);
        pixels.Erase(new SKColor(34, 99, 73));
        using var png = pixels.Encode(SKEncodedImageFormat.Png, 100);
        var picture = new WorksheetPageBandImage(RasterAsset.Read(png.AsSpan()), 28, 14);
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        var settings = new WorksheetPrintSettings
        {
            PrintArea = new CellRange(new(0, 0), new(54, 1)),
            PageBands = new WorksheetPageBands
            {
                DifferentFirst = true, DifferentOddEven = true,
                Header = new("Standard &P/&N", "&A", "&D"),
                FirstHeader = new("Cover &P/&N", "", "&F"),
                FirstFooter = new("&G") { LeftImage = picture },
                EvenHeader = new("Even &P/&N", "", "&T")
            }
        };
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "sdk-pagebands", [new SetWorksheetPrintSettings(sheet.Id, settings)]));
        using var xlsx = new MemoryStream();
        await session.SaveCopyAsync(xlsx, DocumentFormat.Xlsx, cancellationToken: token);
        xlsx.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(xlsx, new WorksOpenOptions("Field proof.xlsx"), token);
        var reopenedBands = ExcelSdk.GetDocument(reopened).Sheets[0].PrintSettings!.PageBands!;
        if (reopenedBands.FirstFooter?.LeftImage is not { } artwork || !artwork.Asset.Bytes.AsSpan().SequenceEqual(picture.Asset.Bytes.AsSpan()))
            throw new InvalidDataException("The XLSX page footer changed its original image.");

        var environment = new FixedPageSettings(new DateTimeOffset(2026, 11, 27, 7, 5, 0, TimeSpan.Zero), "en-US", "UTC");
        using var output = new MemoryStream();
        var pdf = await reopened.ExportWithEnvironmentAsync(output, "Field proof", environment, cancellationToken: token);
        var bytes = pdf.Bytes.ToImmutableArray();
        using var parsed = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
        if (pdf.PageCount != 2 || parsed.GetPage(1).GetImages().Count() != 1 ||
            !(await DocumentOutput.ReadPdfTextAsync(bytes, 1, token)).Contains("Cover 1/2", StringComparison.Ordinal) ||
            !(await DocumentOutput.ReadPdfTextAsync(bytes, 2, token)).Contains("Even 2/2", StringComparison.Ordinal))
            throw new InvalidDataException("The page variants, total count, or artwork changed in fixed-page rendering.");
        Console.WriteLine("Reopened XLSX headers and footers and rendered fixed page fields and original artwork.");
    }
}
