using System.Collections.Immutable;
using System.Security.Cryptography;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;
using PdfSharp.Drawing;
using SkiaSharp;
using DisplayDocument = PdfSharp.Pdf.PdfDocument;
using StoredDocument = Jalium.Works.Engine.PdfDocument;

internal static class PdfOcrLayerExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        using var pixels = new SKBitmap(30, 40);
        pixels.Erase(SKColors.LightSlateGray);
        using var png = pixels.Encode(SKEncodedImageFormat.Png, 100);
        using var encoded = new MemoryStream(png.ToArray());
        using var image = XImage.FromStream(encoded);
        using var source = new DisplayDocument();
        var page = source.AddPage();
        page.Width = XUnit.FromPoint(216);
        page.Height = XUnit.FromPoint(306);
        using (var graphics = XGraphics.FromPdfPage(page))
            graphics.DrawImage(image, 0, 0, 216, 306);
        using var sourceBytes = new MemoryStream();
        source.Save(sourceBytes, closeStream: false);
        var file = new StoredDocument(Guid.NewGuid(), ImmutableArray.Create(sourceBytes.ToArray()));
        await using var original = PdfSdk.FromDocument(file);

        // A headless host can supply reviewed results from its own recognizer.
        var result = new PdfOcrPage(1, "zh-Hans-CN", PdfOcrRotation.None, null,
            [new("Unreviewed note", new(.12, .2, .78, .29), [])])
        {
            SourceSha256 = Convert.ToHexString(SHA256.HashData(file.Bytes.AsSpan()))
        };
        result = result.CorrectLine(0, "Reviewed 交付 2026");
        var searchable = await PdfSdk.CreateOcrSearchableCopyAsync(original, [result], cancellationToken: token);
        await using var authored = PdfSdk.FromDocument(searchable);
        using var output = new MemoryStream();
        await authored.SaveCopyAsync(output, Jalium.Works.Engine.DocumentFormat.Pdf, cancellationToken: token);
        output.Position = 0;
        await using var reopened = await PdfSdk.OpenAsync(output, new WorksOpenOptions("searchable.pdf"), token);
        if (!(await DocumentOutput.FindPdfAsync(file.Bytes, "Reviewed 交付", token)).IsEmpty ||
            (await DocumentOutput.FindPdfAsync(PdfSdk.GetDocument(reopened).Bytes, "Reviewed 交付", token)).Length != 1 ||
            !PdfSdk.GetDocument(original).Bytes.AsSpan().SequenceEqual(file.Bytes.AsSpan()))
            throw new InvalidDataException("The searchable scan copy did not retain its reviewed layer or changed the source.");
        Console.WriteLine("Reopened a PDF with a permanent corrected OCR layer and preserved the original scan.");
    }
}
