using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;

internal static class WordWatermarkExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var paragraph = TextParagraph.Create("Proof copy");
        using var image = new SKBitmap(4, 4);
        image.Erase(SKColors.Blue);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        var asset = RasterAsset.Read(encoded.AsSpan());
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new(240, 240, 32, 32, 32, 32)));
        var border = new TextPageBorder("#18705A", 2, 13, Pages: TextPageBorderPages.First);
        var decorations = new TextPageDecorations(border, Regular: new("DRAFT", Width: 140, Height: 40),
            First: new(AssetId: asset.Id, Width: 42, Height: 28, Opacity: .8, Rotation: 0));
        WordSdk.SetPageDecorations(word, decorations, image: asset, differentFirstPage: true);
        WordSdk.SetPageBackgroundColor(word, "#F5EBDB");

        using var docx = new MemoryStream();
        await word.SaveCopyAsync(docx, DocumentFormat.Docx, cancellationToken: token);
        docx.Position = 0;
        await using var copy = await WordSdk.OpenAsync(docx, new WorksOpenOptions("watermark.docx"), token);
        var document = WordSdk.GetDocument(copy);
        if (document.PageDecorations != decorations || document.HeaderFooter?.DifferentFirstPage != true ||
            document.PageBackgroundColor != "#F5EBDB" || !document.Assets.ContainsKey(asset.Id))
            throw new InvalidDataException("The native DOCX did not retain the expected page decorations.");

        using var png = new MemoryStream();
        await copy.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 1, Dpi: 72), cancellationToken: token);
        png.Position = 0;
        using var page = SKBitmap.Decode(png) ?? throw new InvalidDataException("The rendered PNG could not be decoded.");
        var center = page.GetPixel(120, 120);
        var pdf = await DocumentOutput.RenderPdfAsync(copy.GetSnapshot(), "Watermark proof", token);
        if (page.GetPixel(3, 3) != new SKColor(245, 235, 219) || page.GetPixel(120, 13) != new SKColor(24, 112, 90) ||
            center.Blue - center.Red < 140 || pdf.PageCount != 1)
            throw new InvalidDataException("The fixed page did not render the first-page watermark, border, and background.");
        Console.WriteLine("Verified DOCX watermarks, page borders, and fixed-page decorations.");
    }
}
