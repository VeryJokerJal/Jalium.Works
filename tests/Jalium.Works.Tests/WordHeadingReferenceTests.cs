using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;
using Wml = DocumentFormat.OpenXml.Wordprocessing;

namespace Jalium.Works.Tests;

public sealed class WordHeadingReferenceTests
{
    [Fact]
    public async Task HeadingReferencesFollowEditsAndRoundTripAsNativeFields()
    {
        var title = TextParagraph.Create("Title ");
        var number = TextParagraph.Create("Number ");
        var page = TextParagraph.Create("Page ");
        var listStyle = TextListStyle.Create(TextListFormat.Decimal);
        var list = new TextListInstance(Guid.NewGuid(), listStyle.Id, []);
        var first = TextParagraph.Create("Background", ParagraphRole.Heading) with
        {
            Numbering = new(list.Id, 0), Pagination = new(KeepWithNext: false)
        };
        var target = TextParagraph.Create("Protocol", ParagraphRole.Heading) with
        {
            Numbering = new(list.Id, 0), Pagination = new(KeepWithNext: false, PageBreakBefore: true)
        };
        var unnumbered = TextParagraph.Create("Appendix", ParagraphRole.Heading);
        var document = new TextDocument(Guid.NewGuid(), [title, number, page, first, target, unnumbered], new PageSetup())
        {
            ListStyles = [listStyle], Lists = [list]
        };
        await using var session = WordSdk.FromDocument(document);
        var targets = WordSdk.GetHeadingReferenceTargets(session);
        Assert.Equal(new[] { first.Id, target.Id, unnumbered.Id }, targets.Select(item => item.ParagraphId));
        Assert.Equal(new[] { "1", "2", null }, targets.Select(item => item.Number));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WordSdk.InsertHeadingReferenceAsync(session, number.Id, 0, unnumbered.Id, WordHeadingReferenceKind.Number));

        await WordSdk.InsertHeadingReferenceAsync(session, title.Id, title.Text.Length, target.Id, WordHeadingReferenceKind.Text);
        await WordSdk.InsertHeadingReferenceAsync(session, number.Id, number.Text.Length, target.Id, WordHeadingReferenceKind.Number);
        await WordSdk.InsertHeadingReferenceAsync(session, page.Id, page.Text.Length, target.Id, WordHeadingReferenceKind.Page);
        var mark = Assert.Single(WordSdk.GetDocument(session).Paragraphs.Single(item => item.Id == target.Id).Bookmarks);
        AssertReferences(session, "Protocol", "2", "2");

        var current = WordSdk.GetDocument(session).Paragraphs;
        var markedHeading = current.Single(item => item.Id == target.Id);
        var renamed = TextNavigation.ReplaceRuns(markedHeading, [new TextRun("Protocol and checks")]);
        Apply(new ReplaceParagraphs(current.Replace(markedHeading, renamed)));
        var editedMark = Assert.Single(WordSdk.GetDocument(session).Paragraphs.Single(item => item.Id == target.Id).Bookmarks);
        Assert.Equal((mark.Id, 0, renamed.Text.Length), (editedMark.Id, editedMark.Start, editedMark.Length));
        AssertReferences(session, renamed.Text, "2", "2");

        await WordSdk.MoveChapterAsync(session, target.Id, first.Id, before: true);
        AssertReferences(session, renamed.Text, "1", "2");
        Apply(new SetTextList(ImmutableDictionary<Guid, TextListAssignment?>.Empty, Instance: list with { Overrides = [new(0, 9)] }));
        AssertReferences(session, renamed.Text, "9", "2");
        Apply(new SetTextParagraphPagination(target.Id, new(KeepWithNext: false)));
        await WordSdk.UpdateFieldsAsync(session);
        AssertReferences(session, renamed.Text, "9", "1");
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);

        foreach (var format in new[] { Format.Docx, Format.Works })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format);
            if (format == Format.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(copy.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
                var body = package.MainDocumentPart!.Document!.Body!;
                Assert.Equal(new[] { $"REF {mark.Name} \\h", $"REF {mark.Name} \\n \\h", $"PAGEREF {mark.Name} \\h" },
                    body.Descendants<Wml.FieldCode>().Select(code => code.Text.Trim()));
                Assert.Single(body.Descendants<Wml.BookmarkStart>(), bookmark => bookmark.Name?.Value == mark.Name);
                Assert.Empty(body.Descendants<Wml.Hyperlink>());
            }
            copy.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(copy, new WorksOpenOptions("headings" + DocumentStore.Extension(format)));
            AssertReferences(reopened, renamed.Text, "9", "1");
        }

        Apply(new ReplaceParagraphs([.. WordSdk.GetDocument(session).Paragraphs.Where(item => item.Id != target.Id)]));
        var issues = WordSdk.GetReferenceIssues(session);
        Assert.Equal(new[] { title.Id, number.Id, page.Id }, issues.Select(issue => issue.ParagraphId));
        Assert.Equal(WordSdk.GetFields(session).Select(field => field.CachedResult), issues.Select(issue => issue.Message));
        Assert.All(WordSdk.GetDocument(session).Paragraphs, paragraph => Assert.Empty(paragraph.Links));
        session.Undo();
        AssertReferences(session, renamed.Text, "9", "1");

        void Apply(DocumentEdit edit) => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "headings", [edit]));

        void AssertReferences(WorksSession actual, params string[] expected)
        {
            Assert.Equal(expected, WordSdk.GetFields(actual).Select(field => field.CachedResult));
            Assert.Empty(WordSdk.GetReferenceIssues(actual));
            foreach (var paragraph in WordSdk.GetDocument(actual).Paragraphs.Take(3))
            {
                var field = Assert.Single(paragraph.Fields);
                var link = Assert.Single(paragraph.Links);
                Assert.Equal((field.Start, field.Length, mark.Name), (link.Start, link.Length, link.Target));
            }
        }
    }
}
