using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;

internal static class PdfTextRecoveryExample
{
    internal static async Task<int> VerifyAsync(string? destination, CancellationToken token)
    {
        var source = CreateSource();
        await using var pdfSession = PdfSdk.FromDocument(source);
        var recovered = await PdfSdk.RecoverTextAsync(pdfSession, cancellationToken: token);
        if (recovered.Document is not { } document || document.Paragraphs[0].Text != "Project handover" ||
            recovered.Pages is not [_, { ParagraphCount: 0, OmittedImages: 1 }] ||
            !recovered.Notices.Any(notice => notice.Code == "PDF_RECOVERY_NO_TEXT"))
            throw new InvalidDataException("PDF recovery did not preserve reading order and fidelity evidence.");

        await using var word = WordSdk.FromDocument(document);
        using var copy = new MemoryStream();
        await word.SaveCopyAsync(copy, DocumentFormat.Docx, cancellationToken: token);
        copy.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(copy, new WorksOpenOptions("Recovered.docx"), token);
        var result = WordSdk.GetDocument(reopened);
        if (result.Paragraphs[0].Text != "Project handover" || result.SectionBreaks.Length != 1)
            throw new InvalidDataException("Recovered paragraphs or the second source page were missing from the DOCX.");

        if (destination is not null)
        {
            string folder = Path.GetFullPath(destination);
            Directory.CreateDirectory(folder);
            await AtomicFile.WriteAsync(Path.Combine(folder, "Source.pdf"), source.Bytes.AsMemory(), overwrite: false, token);
            await AtomicFile.WriteAsync(Path.Combine(folder, "Recovered.docx"), copy.ToArray(), overwrite: false, token);
        }
        Console.WriteLine("Recovered PDF text as editable DOCX with geometric reading order and skipped-page diagnostics.");
        return 0;
    }

    internal static PdfDocument CreateSource()
    {
        using var input = new MemoryStream();
        using var blue = new SKPaint { Color = SKColors.DarkSlateBlue };
        using var face = SKTypeface.FromFamilyName("sans-serif");
        using var title = new SKFont(face, 24);
        using var body = new SKFont(face, 12);
        using (var pdf = SKDocument.CreatePdf(input))
        {
            var page = pdf.BeginPage(420, 345);
            page.DrawText("The approval note was drawn first.", 42, 107, SKTextAlign.Left, body, blue);
            page.DrawText("The editable copy preserves this paragraph.", 42, 123, SKTextAlign.Left, body, blue);
            page.DrawText("Project handover", 42, 61, SKTextAlign.Left, title, blue);
            pdf.EndPage();
            using var bitmap = new SKBitmap(4, 4);
            bitmap.Erase(SKColors.CornflowerBlue);
            pdf.BeginPage(420, 345).DrawBitmap(bitmap, SKRect.Create(40, 40, 340, 240));
            pdf.EndPage();
            pdf.Close();
        }
        return new PdfDocument(Guid.NewGuid(), ImmutableArray.Create(input.ToArray()));
    }
}
