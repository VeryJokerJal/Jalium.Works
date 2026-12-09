using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

internal static class WordSpanningFieldsExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var first = TextParagraph.Create("Summary\t99");
        var oldEntry = TextParagraph.Create("Missing title\t99");
        var boundary = TextParagraph.Create();
        var summary = TextParagraph.Create("Summary", ParagraphRole.Heading);
        var evidence = TextParagraph.Create("Evidence", ParagraphRole.Subheading) with { Pagination = new(PageBreakBefore: true) };
        var appendix = TextParagraph.Create("Appendix", ParagraphRole.Heading);
        var field = new TextFieldSpan(Guid.NewGuid(), new(first.Id, 0), new(boundary.Id, 0), new(" TOC \\o \"1-3\" \\h ", Dirty: true));
        var model = new TextDocument(Guid.NewGuid(), [first, oldEntry, boundary, summary, evidence, appendix], new()) { FieldSpans = [field] };

        using var original = new MemoryStream();
        await using (var seed = WordSdk.FromDocument(model))
            await seed.SaveCopyAsync(original, WorksFormat.Docx, cancellationToken: token);
        original.Position = 0;
        await using var session = await WordSdk.OpenAsync(original, new WorksOpenOptions("original-toc.docx"), token);
        if ((await WordSdk.UpdateFieldsAsync(session, cancellationToken: token)).ChangedFields != 1)
            throw new InvalidDataException("The imported Word contents did not refresh.");
        var preview = session.PreviewSave(WorksFormat.Docx);
        if (preview.RequiresConfirmation || !preview.Notices.Any(notice => notice.Code == "DOC-PACKAGE-PRESERVED"))
            throw new InvalidDataException("Updating Word contents did not keep the original DOCX package.");

        foreach (var format in new[] { WorksFormat.Docx, WorksFormat.Works })
        {
            using var saved = new MemoryStream();
            await session.SaveCopyAsync(saved, format, cancellationToken: token);
            saved.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(saved, new WorksOpenOptions("updated-toc" + DocumentStore.Extension(format)), token);
            var contents = WordSdk.GetFields(reopened).Single();
            var updated = WordSdk.GetDocument(reopened);
            if (contents.Field.Id != field.Id || contents.ResultEnd != field.End ||
                !contents.CachedResult.Contains("Evidence\t2", StringComparison.Ordinal) ||
                !contents.CachedResult.Contains("Appendix\t2", StringComparison.Ordinal) ||
                updated.Paragraphs.TakeWhile(paragraph => paragraph.Id != boundary.Id).Sum(paragraph => paragraph.Links.Length) != 3 ||
                (await WordSdk.UpdateFieldsAsync(reopened, cancellationToken: token)).ChangedFields != 0)
                throw new InvalidDataException("The updated multi-paragraph Word contents did not survive reopening.");
        }
        Console.WriteLine("Updated an imported multi-paragraph Word field in its original DOCX package and reopened DOCX and JWORK.");
    }
}
