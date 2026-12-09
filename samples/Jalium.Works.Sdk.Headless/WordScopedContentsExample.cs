using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordScopedContentsExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var first = TextParagraph.Create("Before range", ParagraphRole.Heading);
        var heading = TextParagraph.Create("Programme", ParagraphRole.Heading);
        var note = TextParagraph.Create("Conference report") with { StyleId = "ConferenceNote" };
        var after = TextParagraph.Create("After range", ParagraphRole.Heading);
        var styles = new TextStyleSheet([
            new("Normal", "Normal"),
            new("Heading1", "Heading 1", "Normal", new(OutlineLevel: 1)),
            new("Title", "Title", "Normal"),
            new("ConferenceNote", "Conference Note", "Normal", new(PointSize: 13))
        ], "Normal");
        var document = new TextDocument(Guid.NewGuid(), [first, heading, note, after], new()) { Styles = styles };
        await using var session = WordSdk.FromDocument(document);
        var range = new TextBookmarkRange(Guid.NewGuid(), "ProgrammeRange", new(heading.Id, 0), new(after.Id, 0));
        WordSdk.SetBookmark(session, range);
        var options = new WordTableOfContentsOptions(Bookmark: range.Name)
            { ParagraphStyles = [new("Conference Note", 2)] };
        await WordSdk.InsertTableOfContentsAsync(session, options, token);
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, DocumentFormat.Docx, cancellationToken: token);
        bytes.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(bytes, new WorksOpenOptions("scoped-contents.docx"), token);
        var result = WordSdk.GetFields(reopened).Single();
        var links = WordSdk.GetDocument(reopened).Paragraphs.TakeWhile(paragraph => paragraph.Id != result.ResultEnd?.ParagraphId)
            .Sum(paragraph => paragraph.Links.Length);
        if (!result.Field.Definition.Code.Contains(@"\b ProgrammeRange", StringComparison.Ordinal) ||
            !result.Field.Definition.Code.Contains(@"\t ", StringComparison.Ordinal) ||
            result.ResultEnd is null || result.CachedResult != "Programme\t1\n\u2002\u2002Conference report\t1\n" ||
            links != 2 || WordSdk.GetDocument(reopened).Paragraphs.SelectMany(paragraph => paragraph.Links).Any(link => link.Target == range.Name) ||
            (await WordSdk.UpdateFieldsAsync(reopened, cancellationToken: token)).ChangedFields != 0)
            throw new InvalidDataException("The configured Word contents changed on DOCX reopening.");
        Console.WriteLine("Reopened a native Word contents field with a bookmark scope and a custom paragraph style.");
    }
}
