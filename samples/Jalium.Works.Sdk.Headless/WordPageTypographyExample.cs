using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordPageTypographyExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var instructions = TextParagraph.Create("Inspect the sample.\nRecord the readings.\nRepeat after calibration.");
        var citation = TextParagraph.Create("Retain the instrument serial number with the log.");
        var source = new TextDocument(Guid.NewGuid(), [instructions, citation], new PageSetup(360, 245, 52, 40, 32, 30))
        {
            HeaderFooter = new(Header: new("Calibration log"))
        };
        var numbers = new TextLineNumbering(30, 2, 14, TextLineNumberRestart.Continuous);
        var grid = new TextDocumentGrid(LinePitch: 26);
        await using var session = WordSdk.FromDocument(source);
        WordSdk.SetSectionTypography(session, numbers, grid);
        WordSdk.SetParagraphGrid(session, citation.Id, true, false);
        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Works })
        {
            string path = Path.Combine(directory, "calibration-log" + DocumentStore.Extension(format));
            await using (var stream = File.Create(path)) await session.SaveCopyAsync(stream, format, cancellationToken: token);
            await using var loaded = await WordSdk.OpenAsync(path, token);
            var actual = WordSdk.GetDocument(loaded);
            if (actual.LineNumbering != numbers || actual.DocumentGrid != grid || loaded.Compatibility.Length != 0 ||
                !actual.Paragraphs[1].SuppressLineNumbering || actual.Paragraphs[1].Typography?.SnapToGrid != false)
                throw new InvalidDataException($"The {format} section or paragraph layout did not survive reopening.");
        }

        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Calibration log", token);
        var text = await DocumentOutput.ReadPdfTextAsync(ImmutableArray.Create(pdf.Bytes), 1, token);
        if (pdf.PageCount != 1 || new[] { "30", "32", "Repeat after calibration.", "instrument serial number" }
            .Any(fragment => !text.Contains(fragment, StringComparison.Ordinal)))
            throw new InvalidDataException($"The page lost line numbers or body content ({pdf.PageCount}). Extracted content: {text}");
        await File.WriteAllBytesAsync(Path.Combine(directory, "calibration-log.pdf"), pdf.Bytes, token);
        await using (var png = File.Create(Path.Combine(directory, "calibration-log.png")))
            await session.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 1, Dpi: 96), cancellationToken: token);
        Console.WriteLine("WORD_PAGE_TYPOGRAPHY_OK");
        return 0;
    }
}
