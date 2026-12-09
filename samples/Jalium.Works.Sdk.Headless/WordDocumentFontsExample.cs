using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Word;

internal static class WordDocumentFontsExample
{
    internal static async Task<int> RunAsync(string? directory, CancellationToken token)
    {
        const string missingFamily = "Works Font Sample Alternate";
        const string directText = "Embedded type";
        string[] paths = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts", "cour.ttf")]
            : ["/usr/share/fonts/truetype/liberation/LiberationMono-Regular.ttf",
               "/usr/share/fonts/truetype/liberation2/LiberationMono-Regular.ttf",
               "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf",
               "/System/Library/Fonts/Supplemental/Courier New.ttf"];
        string fontPath = paths.FirstOrDefault(File.Exists) ??
            throw new FileNotFoundException("This sample needs an editable TrueType font such as Courier New or Liberation Mono.");
        byte[] bytes = await File.ReadAllBytesAsync(fontPath, token);
        var title = TextParagraph.Create("");
        var body = TextParagraph.Create("") with
        {
            Runs = [new("Fallback & missing glyph " + char.ConvertFromUtf32(0x10FFFF), new(missingFamily, 14))]
        };
        await using var document = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [title, body], new()));
        WordSdk.EmbedFont(document, bytes);
        string family = WordSdk.GetDocumentFonts(document).Single().Family;
        WordSdk.SetFontSubstitution(document, missingFamily, family);
        var withFont = WordSdk.GetDocument(document) with
        {
            Paragraphs = [title with { Runs = [new(directText, new(family, 22))] }, body]
        };
        await using var formatted = WordSdk.FromDocument(withFont);

        if (directory is not null) Directory.CreateDirectory(directory);
        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Works })
        {
            string file = "document-fonts" + DocumentStore.Extension(format);
            using var stream = new MemoryStream();
            await formatted.SaveCopyAsync(stream, format, cancellationToken: token);
            if (directory is not null) await File.WriteAllBytesAsync(Path.Combine(directory, file), stream.ToArray(), token);
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new(file), token);
            var fonts = WordSdk.GetDocumentFonts(reopened);
            if (!bytes.AsSpan().SequenceEqual(fonts.Single(font => font.Family == family).Faces.Single().Bytes.AsSpan()) ||
                fonts.Single(font => font.Family == missingFamily).AlternateName != family)
                throw new InvalidDataException($"Document fonts did not survive reopening {format}.");

            var comparison = await WordSdk.CompareFontLayoutsAsync(reopened, cancellationToken: token);
            var current = comparison.DocumentFonts.Fonts;
            if (!current.Any(font => font.Source == FixedPageFontSource.EmbeddedDocument && font.RequestedFamily == family) ||
                !current.Any(font => font.RequestedFamily == missingFamily && font.Issues.HasFlag(FixedPageFontIssue.ConfiguredSubstitution)) ||
                !current.Any(font => font.MissingCodePoints.Contains(0x10FFFF)) ||
                comparison.SystemFonts.Fonts.Any(font => font.Source == FixedPageFontSource.EmbeddedDocument))
                throw new InvalidDataException("Document fonts or missing glyphs were absent from the pagination report.");

            if (format != DocumentFormat.Docx) continue;
            var preview = await WordSdk.OpenPagePreviewAsync(reopened, cancellationToken: token);
            var pdf = await DocumentOutput.RenderPdfAsync(reopened.GetSnapshot(), directText, token);
            if (pdf.PageCount != preview.PageCount || pdf.PageCount != comparison.DocumentFonts.PageCount ||
                !Encoding.ASCII.GetString(pdf.Bytes).Contains("/FontFile2", StringComparison.Ordinal))
                throw new InvalidDataException("Preview and PDF disagree on the embedded face or page count.");
            if (directory is not null)
                await File.WriteAllBytesAsync(Path.Combine(directory, "document-fonts.pdf"), pdf.Bytes, token);
        }
        Console.WriteLine("WORD_DOCUMENT_FONTS_OK");
        return 0;
    }
}
