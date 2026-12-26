using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class WordPhoneticGuideExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var paragraph = TextParagraph.Create("到重庆看长江");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var guide = new TextPhoneticGuide(1, 2, "chóng qìng", "zh-CN", 7.5, TextPhoneticAlignment.DistributeSpace);
        var revision = word.GetSnapshot().Revision;
        WordSdk.SetPhoneticGuide(word, paragraph.Id, guide, revision);
        WordSdk.ReplaceText(word, new(paragraph.Id, 0), new(paragraph.Id, 0), "一起");

        foreach (var format in new[] { Format.Docx, Format.Works, Format.Odt, Format.Html })
        {
            using var data = new MemoryStream();
            await word.SaveCopyAsync(data, format, cancellationToken: token);
            data.Position = 0;
            var options = new WorksOpenOptions("reading" + DocumentStore.Extension(format));
            await using var copy = await WordSdk.OpenAsync(data, options, token);
            var row = WordSdk.GetDocument(copy).Paragraphs.Single();
            var reading = WordSdk.GetPhoneticGuides(copy, row.Id).Single();
            var layout = await WordSdk.GetPageTextLayoutAsync(copy, 1, cancellationToken: token);
            if (row.Text != "一起到重庆看长江" || reading.Start != 3 || reading.Length != 2 ||
                reading.Reading != guide.Reading || reading.Language != guide.Language ||
                reading.PointSize != guide.PointSize || reading.Alignment != guide.Alignment ||
                layout.GetSelectionText(new(row.Id, 3), new(row.Id, 5)) != "重庆")
                throw new InvalidDataException($"A reading or its source range changed in {format}.");
        }

        using var png = new MemoryStream();
        await word.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 1, Dpi: 96), cancellationToken: token);
        var pdf = await DocumentOutput.RenderPdfAsync(word.GetSnapshot(), "City", token);
        if (png.Length == 0 || pdf.PageCount != 1 ||
            !WordSdk.ClearPhoneticGuide(word, paragraph.Id, 3, 2).Changed || !word.Undo() ||
            WordSdk.GetPhoneticGuides(word, paragraph.Id).Single() != (guide with { Start = 3 }))
            throw new InvalidDataException("The fixed page or the undo history lost the reading.");
        Console.WriteLine("WORKS_WORD_PHONETIC_GUIDE_SDK_OK");
    }
}
