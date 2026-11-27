using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordColumnsExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        const string first = "The waterfront route opens after the morning ferry.";
        const string second = "Download the return timetable at the visitor centre.";
        var title = TextParagraph.Create("Harbour field notes", ParagraphRole.Heading);
        var body = TextParagraph.Create(first + second);
        var appendix = TextParagraph.Create("Field notes end at the lighthouse.");
        var document = new TextDocument(Guid.NewGuid(), [title, body, appendix], new PageSetup(420, 320, 36, 42, 36, 38))
        {
            HeaderFooter = new(Header: new("Harbour guide"), Footer: new("Page {PAGE} of {NUMPAGES}", ParagraphAlignment.Right)),
            SectionBreaks = [new(title.Id, TextSectionStart.Continuous), new(body.Id, TextSectionStart.Continuous)]
        };
        await using var session = WordSdk.FromDocument(document);
        WordSdk.SetSectionColumns(session, new(2, Separator: true) { CustomColumns = [new(180, 24), new(144)] }, title.Id);
        WordSdk.SetSectionColumns(session, new(), body.Id);
        WordSdk.InsertColumnBreak(session, body.Id, first.Length);
        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Works })
        {
            string path = Path.Combine(directory, "harbour-columns" + DocumentStore.Extension(format));
            await using (var stream = File.Create(path)) await session.SaveCopyAsync(stream, format, cancellationToken: token);
            await using var reopened = await WordSdk.OpenAsync(path, token);
            var actual = WordSdk.GetDocument(reopened);
            if (actual.Paragraphs[1].Text != first + TextColumnLayout.Break + second ||
                !actual.GetSectionLayouts()[1].Columns.CustomColumns.SequenceEqual(new[] { new TextColumn(180, 24), new TextColumn(144) }) ||
                reopened.Compatibility.Length != 0)
                throw new InvalidDataException($"The {format} column layout did not survive reopening.");
        }

        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Harbour field notes", token);
        var text = await DocumentOutput.ReadPdfTextAsync(ImmutableArray.Create(pdf.Bytes), 1, token);
        if (pdf.PageCount != 1 || new[] { "Harbour field notes", "waterfront", "timetable", "lighthouse" }
            .Any(fragment => !text.Contains(fragment, StringComparison.Ordinal)))
            throw new InvalidDataException($"The fixed page lost content or changed page count ({pdf.PageCount}). Extracted content: {text}");
        await File.WriteAllBytesAsync(Path.Combine(directory, "harbour-columns.pdf"), pdf.Bytes, token);
        await using (var png = File.Create(Path.Combine(directory, "harbour-columns.png")))
            await session.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 1, Dpi: 96), cancellationToken: token);
        Console.WriteLine("WORD_COLUMNS_OK");
        return 0;
    }
}
