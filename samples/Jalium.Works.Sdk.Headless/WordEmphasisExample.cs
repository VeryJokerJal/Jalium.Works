using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class WordEmphasisExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var paragraph = TextParagraph.Create("核对金额后提交");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1, cancellationToken: token);
        var selection = page.SelectText([new(new(paragraph.Id, 2), new(paragraph.Id, 4))]);
        var change = new WordCharacterFormatChange { Emphasis = TextEmphasisMark.UnderDot };
        if (page.GetSelectionText(selection) != "金额" || !WordSdk.ApplyCharacterFormat(word, selection, change).Changed)
            throw new InvalidDataException("The two selected characters did not receive emphasis.");

        using var docx = new MemoryStream();
        await word.SaveCopyAsync(docx, Format.Docx, cancellationToken: token);
        docx.Position = 0;
        await using var copy = await WordSdk.OpenAsync(docx, new WorksOpenOptions("review.docx"), token);
        var body = WordSdk.GetDocument(copy).Paragraphs.Single();
        var layout = await WordSdk.GetPageTextLayoutAsync(copy, 1, cancellationToken: token);
        var range = layout.SelectText([new(new(body.Id, 2), new(body.Id, 4))]);
        if (body.Text != paragraph.Text || layout.GetSelectionText(range) != "金额" ||
            WordSdk.InspectCharacterFormat(range)?.Emphasis != TextEmphasisMark.UnderDot ||
            string.Concat(body.Runs.Where(run => run.Format.Emphasis == TextEmphasisMark.UnderDot).Select(run => run.Text)) != "金额")
            throw new InvalidDataException("Emphasis must survive a DOCX round trip without adding text or extending the selection.");

        using var png = new MemoryStream();
        await copy.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 1, Dpi: 96), cancellationToken: token);
        var pdf = await DocumentOutput.RenderPdfAsync(copy.GetSnapshot(), "Review", token);
        if (png.Length == 0 || pdf.PageCount != 1 || !word.Undo() ||
            !WordSdk.GetDocument(word).Paragraphs[0].Runs.SequenceEqual(paragraph.Runs))
            throw new InvalidDataException("Page output or undo did not preserve the document.");
        Console.WriteLine("WORKS_WORD_EMPHASIS_SDK_OK");
    }
}
