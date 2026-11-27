using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Pdf;
using SkiaSharp;

internal static class PdfSearchExample
{
    internal static async Task<int> VerifyAsync(string? destination, CancellationToken token)
    {
        using var bytes = new MemoryStream();
        using (var file = SKDocument.CreatePdf(bytes))
        {
            using var face = SKTypeface.FromFamilyName("sans-serif");
            using var font = new SKFont(face, 16);
            using var ink = new SKPaint { Color = SKColors.DarkSlateGray };
            var page = file.BeginPage(420, 282);
            page.DrawText("Quarterly audit", 62, 72, SKTextAlign.Left, font, ink);
            page.DrawText("trail and follow-up records", 62, 94, SKTextAlign.Left, font, ink);
            page.DrawText("Next audit begins in June.", 62, 157, SKTextAlign.Left, font, ink);
            file.EndPage();
            file.BeginPage(420, 282).DrawRect(SKRect.Create(64, 72, 244, 142), ink);
            file.EndPage();
            file.Close();
        }
        var document = new PdfDocument(Guid.NewGuid(), ImmutableArray.Create(bytes.ToArray()));
        await using var session = PdfSdk.FromDocument(document);
        var single = await PdfSdk.SearchTextAsync(session, "audit", cancellationToken: token);
        var group = single.Hits.Single();
        var phrase = await PdfSdk.SearchTextAsync(session, "AUDIT trail", cancellationToken: token);
        if (single.PagesWithText != 1 || single.PageCount != 2 || group.Count != 2 ||
            group.Occurrences.Length != 2 || group.Occurrences[0].Bounds[0].Y >= group.Occurrences[1].Bounds[0].Y ||
            phrase.Hits.Single().Occurrences.Single().Bounds.Length != 2)
            throw new InvalidDataException("PDF search did not preserve match geometry or text-layer presence.");
        if (destination is not null)
            await AtomicFile.WriteAsync(Path.GetFullPath(destination), document.Bytes.AsMemory(), overwrite: false, token);
        Console.WriteLine("Located individual PDF text matches and separate boxes for a phrase crossing lines.");
        return 0;
    }
}
