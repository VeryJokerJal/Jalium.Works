using Jalium.Works.Engine;
using Jalium.Works.Pdf;
using SkiaSharp;

internal static class PdfContentEditExample
{
    internal const string Success = "Reopened native PDF text and image replacements at their original positions.";

    internal static async Task<int> RunAsync(string? directory, CancellationToken token)
    {
        if (directory is not null) Directory.CreateDirectory(directory);
        var original = CreatePdf();
        await using var session = PdfSdk.FromDocument(original);
        long revision = session.GetSnapshot().Revision;
        var first = await PdfSdk.ReadPageContentAsync(session, 1, revision, token);
        var text = first.Regions.Single(region => region.Text == "UNIT 2211");
        var changedText = await PdfSdk.ReplacePageContentAsync(session, new(1, text.Number, "UNIT 1122"), revision, token);

        await using var textCopy = PdfSdk.FromDocument(changedText);
        var image = (await PdfSdk.ReadPageContentAsync(textCopy, 1, cancellationToken: token)).Regions
            .First(region => region.Kind == PdfContentKind.Image);
        using var replacement = new SKBitmap(24, 12);
        replacement.Erase(new SKColor(34, 99, 73, 165));
        using var encoded = replacement.Encode(SKEncodedImageFormat.Png, 100);
        var edited = await PdfSdk.ReplacePageContentAsync(textCopy, new(1, image.Number, EncodedImage: [.. encoded.AsSpan()]), cancellationToken: token);

        using var editedStream = new MemoryStream(edited.Bytes.ToArray(), writable: false);
        await using var reopened = await PdfSdk.OpenAsync(editedStream, new("content-edited.pdf"), token);
        var report = await PdfSdk.ReadPageContentAsync(reopened, 1, cancellationToken: token);
        var editedImages = report.Regions.Where(region => region.Kind == PdfContentKind.Image).ToArray();
        if (editedImages.Length != 2 || editedImages[0].Bounds != image.Bounds || editedImages[0].PixelWidth != 24 ||
            editedImages[1].PixelWidth != 18 || (await PdfSdk.SearchTextAsync(reopened, "UNIT 1122", cancellationToken: token)).Hits.Length != 1 ||
            !(await PdfSdk.SearchTextAsync(reopened, "UNIT 2211", cancellationToken: token)).Hits.IsEmpty ||
            (await PdfSdk.SearchTextAsync(session, "UNIT 2211", revision, token)).Hits.Length != 1)
            throw new InvalidDataException("PDF content did not survive the native replacement and reopening.");
        if (directory is not null)
        {
            await SaveAsync(session, Path.Combine(directory, "content-source.pdf"), token);
            await SaveAsync(reopened, Path.Combine(directory, "content-edited.pdf"), token);
            await File.WriteAllBytesAsync(Path.Combine(directory, "content-replacement.png"), encoded.ToArray(), token);
        }
        Console.WriteLine(Success);
        return 0;
    }

    private static async Task SaveAsync(Jalium.Works.Sdk.WorksSession session, string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        await session.SaveCopyAsync(stream, DocumentFormat.Pdf, cancellationToken: token);
    }

    private static PdfDocument CreatePdf()
    {
        using var output = new MemoryStream();
        using var pdf = SKDocument.CreatePdf(output);
        using var face = SKTypeface.FromFamilyName("monospace");
        using var font = new SKFont(face, 24) { Hinting = SKFontHinting.None };
        using var paint = new SKPaint { Color = new SKColor(29, 39, 37), IsAntialias = true };
        using var tile = new SKBitmap(18, 12);
        tile.Erase(new SKColor(218, 151, 82));
        using var image = SKImage.FromBitmap(tile);
        var page = pdf.BeginPage(450, 335);
        page.DrawText("UNIT 2211", 55, 87, SKTextAlign.Left, font, paint);
        page.DrawText("BAY 33", 55, 132, SKTextAlign.Left, font, paint);
        page.DrawImage(image, new SKRect(55, 175, 175, 255));
        page.DrawImage(image, new SKRect(222, 175, 342, 255));
        pdf.EndPage();
        pdf.Close();
        return new(Guid.NewGuid(), [.. output.ToArray()]);
    }
}
