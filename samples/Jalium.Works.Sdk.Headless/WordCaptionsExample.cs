using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordCaptionsExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var reference = TextParagraph.Create("Measured result: ");
        var firstAnchor = TextParagraph.Create("North collection");
        var secondAnchor = TextParagraph.Create("South collection");
        var section = TextParagraph.Create("End of the first section");
        var appendix = TextParagraph.Create("Appendix");
        var first = Table(firstAnchor, "Measured north");
        var second = Table(secondAnchor, "Measured south");
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [reference, firstAnchor, secondAnchor, section, appendix], new())
        {
            Tables = [first, second], SectionBreaks = [new(section.Id, PageNumberStart: 17)]
        });
        await WordSdk.InsertCaptionAsync(word, first.Id, "North reading", token);
        await WordSdk.InsertCaptionAsync(word, second.Id, "South reading", token);
        var caption = WordSdk.GetCaptions(word).First(item => item.ObjectId == first.Id);
        await WordSdk.InsertCrossReferenceAsync(word, reference.Id, reference.Text.Length, caption.Id, WordCrossReferenceKind.Page, token);
        await WordSdk.InsertCrossReferenceAsync(word, reference.Id, reference.Text.Length, caption.Id, WordCrossReferenceKind.FullCaption, token);
        await WordSdk.MoveCaptionedObjectAsync(word, caption.Id, appendix.Id, token);

        using var output = new MemoryStream();
        await word.SaveCopyAsync(output, DocumentFormat.Docx, cancellationToken: token);
        output.Position = 0;
        await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions("caption-proof.docx"), token);
        var fields = WordSdk.GetFields(copy).Where(field => field.ParagraphId == reference.Id).ToArray();
        var restored = WordSdk.GetDocument(copy);
        if (fields.Length != 2 || !fields[0].Field.Definition.Code.Contains("REF ", StringComparison.Ordinal) ||
            fields[0].CachedResult != "表 2  North reading" || fields[1].CachedResult != "17" ||
            restored.Paragraphs[0].Links.Length != 2 || WordSdk.GetReferenceIssues(copy).Length != 0)
            throw new InvalidDataException("Native caption numbering, linked references, or section page labels changed after reopening.");
        await WordSdk.DeleteCaptionAsync(copy, caption.Id, token);
        if (WordSdk.GetReferenceIssues(copy).Length != 2 || !copy.Undo() || WordSdk.GetReferenceIssues(copy).Length != 0)
            throw new InvalidDataException("Deleting and restoring a caption did not update its references.");
        Console.WriteLine("Reopened DOCX captions and updated linked cross-references after moving a table.");
    }

    private static TextTable Table(TextParagraph anchor, string value) =>
        new(Guid.NewGuid(), anchor.Id, [100], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [TextParagraph.Create(value)])])]);
}
