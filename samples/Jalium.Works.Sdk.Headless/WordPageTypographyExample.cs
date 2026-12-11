using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordPageTypographyExample
{
    internal static async Task VerifyEastAsianTypographyAsync(CancellationToken token)
    {
        var paragraph = new TextParagraph(Guid.NewGuid(), [new TextRun("甲A1乙", new TextFormat(PointSize: 20))])
        {
            Typography = new() { SnapToGrid = false }
        };
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup(260, 180, 24, 24, 24, 24));
        await using var session = WordSdk.FromDocument(document);
        double defaultPosition = await LatinPositionAsync(session, paragraph.Id);
        var edit = WordSdk.SetEastAsianTypography(session, [paragraph.Id],
            spaceLatin: TextTypographyChange.Disabled, spaceDigits: TextTypographyChange.Enabled,
            punctuationCompression: TextPunctuationCompressionChange.None);
        if (!edit.Changed || !session.Undo() || WordSdk.GetDocument(session).PunctuationCompression is not null || !session.Redo())
            throw new InvalidDataException("The CJK typography edit did not undo and redo as one operation.");

        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format, cancellationToken: token);
            stream.Position = 0;
            await using var loaded = await WordSdk.OpenAsync(stream, new WorksOpenOptions("typography" + DocumentStore.Extension(format)), token);
            var actual = WordSdk.GetDocument(loaded);
            var restored = actual.Paragraphs.Single();
            if (actual.PunctuationCompression != TextPunctuationCompression.None ||
                restored.Typography is not { UseKinsoku: null, SpaceLatin: false, SpaceDigits: true, SnapToGrid: false } ||
                await LatinPositionAsync(loaded, restored.Id) >= defaultPosition - 1)
                throw new InvalidDataException($"The {format} document lost the selected CJK typography or its page layout effect.");
        }
        Console.WriteLine("WORKS_WORD_EAST_ASIAN_TYPOGRAPHY_OK");

        async Task<double> LatinPositionAsync(WorksSession word, Guid paragraphId)
        {
            var layout = await WordSdk.GetPageTextLayoutAsync(word, 1, cancellationToken: token);
            return layout.GetSelectionBounds(new(paragraphId, 1), new(paragraphId, 2)).Single().X;
        }
    }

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
