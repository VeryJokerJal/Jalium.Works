using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordPageBandExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var first = TextParagraph.Create("Forecast");
        var text = new TextDocument(Guid.NewGuid(), [first, TextParagraph.Create("Summary")], new(320, 270, 36, 32, 36, 36))
        {
            SectionBreaks = [new(first.Id, TextSectionStart.NextPage)]
        };
        await using var word = WordSdk.FromDocument(text);
        var header = RunningPageText.FromParagraphs([
            new([new(RunningField.Text, "Planning note") { Format = new(PointSize: 18, Color: "#245A66", Bold: true) }]),
            new([
                new(RunningField.Text, "Budget\tPage "), new(RunningField.PageNumber),
                new(RunningField.Text, " of "), new(RunningField.PageCount) { Format = new(Underline: true) }
            ], Layout: new() { Tabs = [new(220, TextTabAlignment.Right)] })
        ]);
        WordSdk.SetPageBand(word, null, header: true, TextPageVariant.Regular, header);
        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Works })
        {
            using var stream = new MemoryStream();
            await word.SaveCopyAsync(stream, format, cancellationToken: token);
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("page-bands" + DocumentStore.Extension(format)), token);
            var band = WordSdk.GetPageBand(reopened, first.Id, true, TextPageVariant.Regular);
            var paragraphs = band.Content?.FormattedParagraphs ?? [];
            if (!band.IsLinked || paragraphs.Length != 2 || paragraphs[0].Parts[0].Format?.Bold != true ||
                paragraphs[1].Layout?.Tabs.SingleOrDefault() != new TextTabStop(220, TextTabAlignment.Right) ||
                paragraphs[1].Parts.Last().Format?.Underline != true)
                throw new InvalidDataException("The formatted running header did not survive the round-trip.");
            var pdf = await DocumentOutput.RenderPdfAsync(reopened.GetSnapshot(), "Planning note", token);
            if (pdf.PageCount != 2 || !(await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 2, token)).Contains("Page 2 of 2", StringComparison.Ordinal))
                throw new InvalidDataException("The linked running header fields did not match the final page layout.");
        }
        Console.WriteLine("Verified formatted DOCX and JWORK page bands with live PDF fields.");

        var portable = text with
        {
            SectionBreaks = [],
            Paragraphs = [first, text.Paragraphs[1] with { Pagination = new(PageBreakBefore: true) }],
            HeaderFooter = new(Header: header)
        };
        await using var portableWord = WordSdk.FromDocument(portable);
        foreach (var format in new[] { DocumentFormat.Odt, DocumentFormat.Rtf })
        {
            using var stream = new MemoryStream();
            await portableWord.SaveCopyAsync(stream, format, cancellationToken: token);
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("page-bands" + DocumentStore.Extension(format)), token);
            var paragraphs = WordSdk.GetPageBand(reopened, null, true, TextPageVariant.Regular).Content?.FormattedParagraphs ?? [];
            if (paragraphs.Length != 2 || paragraphs[0].Parts[0].Format is not { Bold: true, Color: "#245A66" } ||
                paragraphs[1].Layout?.Tabs.SingleOrDefault() != new TextTabStop(220, TextTabAlignment.Right) ||
                paragraphs[1].Parts.Last() is not { Kind: RunningField.PageCount, Format.Underline: true })
                throw new InvalidDataException($"Native {format} page band formatting did not survive the round-trip.");
            var pdf = await DocumentOutput.RenderPdfAsync(reopened.GetSnapshot(), "Planning note", token);
            if (pdf.PageCount != 2 || !(await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 2, token)).Contains("Page 2 of 2", StringComparison.Ordinal))
                throw new InvalidDataException($"Native {format} page fields did not match the final page layout.");
        }
        Console.WriteLine("Verified native ODT and RTF formatted Word page bands.");

        var chapter = TextParagraph.Create("Chapter");
        var multiSection = portable with
        {
            Paragraphs = [first, chapter, TextParagraph.Create("Appendix")],
            HeaderFooter = new(Header: header, EvenHeader: new("Even {PAGE} of {NUMPAGES}"), DifferentEvenPages: true),
            SectionBreaks =
            [
                new(first.Id, TextSectionStart.NextPage, new(420, 300, 36, 32, 36, 36),
                    new(Header: new("Chapter {PAGE} of {NUMPAGES}")), PageNumberStart: 9),
                new(chapter.Id, TextSectionStart.EvenPage)
            ]
        };
        await using var multiWord = WordSdk.FromDocument(multiSection);
        foreach (var format in new[] { DocumentFormat.Odt, DocumentFormat.Rtf })
        {
            using var stream = new MemoryStream();
            await multiWord.SaveCopyAsync(stream, format, cancellationToken: token);
            stream.Position = 0;
            await using var native = await WordSdk.OpenAsync(stream, new WorksOpenOptions("sections" + DocumentStore.Extension(format)), token);
            var document = WordSdk.GetDocument(native);
            var layout = document.GetSectionLayouts();
            var inherited = WordSdk.GetPageBand(native, chapter.Id, true, TextPageVariant.Regular);
            if (layout.Length != 3 || layout[1].Page.Width != 420 || layout[1].PageNumberStart != 9 ||
                layout[2].Start != TextSectionStart.EvenPage || layout[2].PageNumberStart is not null ||
                inherited is not { IsLinked: true, SourceSectionNumber: 2 } || document.SectionBreaks[1].Page is not null)
                throw new InvalidDataException($"Native {format} did not preserve editable section layout and links.");
            var pages = await DocumentOutput.RenderPdfAsync(native.GetSnapshot(), "Section layouts", token);
            if (pages.PageCount != 4 ||
                !string.IsNullOrWhiteSpace(await DocumentOutput.ReadPdfTextAsync([.. pages.Bytes], 2, token)) ||
                !(await DocumentOutput.ReadPdfTextAsync([.. pages.Bytes], 3, token)).Contains("Chapter 9 of 4", StringComparison.Ordinal) ||
                !(await DocumentOutput.ReadPdfTextAsync([.. pages.Bytes], 4, token)).Contains("Even 10 of 4", StringComparison.Ordinal))
                throw new InvalidDataException($"Native {format} section fields did not match the final page layout.");
            Console.WriteLine($"Verified native {format.ToString().ToUpperInvariant()} section layout, linked bands and live PDF page numbers.");
        }
    }
}
