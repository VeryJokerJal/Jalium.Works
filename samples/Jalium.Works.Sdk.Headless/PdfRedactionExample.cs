using System.Collections.Immutable;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;
using SkiaSharp;
using StoredDocument = Jalium.Works.Engine.PdfDocument;
using PigDocument = UglyToad.PdfPig.PdfDocument;

internal static class PdfRedactionExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        using var raw = PageImage(432, 576);
        using var image = SKImage.FromBitmap(raw);
        using var input = new MemoryStream();
        using (var pdf = SKDocument.CreatePdf(input, new SKDocumentPdfMetadata { Author = "PRIVATE-AUTHOR-321" }))
        {
            pdf.BeginPage(216, 288).DrawImage(image, SKRect.Create(216, 288));
            pdf.EndPage();
            pdf.Close();
        }
        var document = new StoredDocument(Guid.NewGuid(), ImmutableArray.Create(input.ToArray()));
        await using var session = PdfSdk.FromDocument(document);

        // A portable host supplies a renderer bound to the immutable document given to it.
        var copy = await PdfSdk.CreateRedactedCopyAsync(session, [new(1, new(.25, .25, .75, .75))], RenderPage,
            dpi: 144, cancellationToken: token);
        using var stream = new MemoryStream(copy.Bytes.ToArray());
        await using var reopened = await PdfSdk.OpenAsync(stream, new WorksOpenOptions("redacted.pdf"), token);
        using var parsed = PigDocument.Open(PdfSdk.GetDocument(reopened).Bytes.ToArray());
        var page = parsed.GetPage(1);
        if (parsed.Information.Author is "PRIVATE-AUTHOR-321" || page.Letters.Count != 0 ||
            !page.GetImages().Single().TryGetPng(out var encoded))
            throw new InvalidDataException("The redacted copy retained private document structures.");
        using var sanitized = SKBitmap.Decode(encoded);
        if (sanitized.GetPixel(216, 288) != SKColors.Black || sanitized.GetPixel(10, 10) != SKColors.CornflowerBlue)
            throw new InvalidDataException("The redacted copy did not replace the selected pixels.");
        Console.WriteLine("Reopened a redacted PDF with new pixels and without original metadata.");

        static ValueTask<ReadOnlyMemory<byte>> RenderPage(StoredDocument _, PdfRedactionRenderRequest page, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            using var bitmap = PageImage(page.PixelWidth, page.PixelHeight);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(png.ToArray());
        }
    }

    private static SKBitmap PageImage(int width, int height)
    {
        var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.CornflowerBlue);
        using var ink = new SKPaint { Color = SKColors.OrangeRed };
        canvas.DrawRect(SKRect.Create(width / 3f, height / 3f, width / 3f, height / 3f), ink);
        return bitmap;
    }
}
