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
    }
}
