using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordScopedContentsTests
{
    [Fact]
    public async Task ConfiguredContentsUsesNamedStylesAndMarksWithinTheBookmark()
    {
        var outside = TextParagraph.Create("Outside heading", ParagraphRole.Heading);
        var start = TextParagraph.Create("A heading before the selected characters", ParagraphRole.Heading);
        var inside = TextParagraph.Create("Selected heading", ParagraphRole.Heading) with { Pagination = new(PageBreakBefore: true) };
        var styled = TextParagraph.Create("Reviewed findings") with { StyleId = "ReviewedFindings" };
        var tagged = TextParagraph.Create("Tagged body") with
        {
            Fields = [Mark(1, "Selected entry", "C", 3), Mark(3, "Other entry type", "X", 2)]
        };
        var end = TextParagraph.Create("Heading at selection end", ParagraphRole.Heading) with
        {
            Fields = [Mark(0, "Entry at selection end", "C", 2)]
        };
        var scope = new TextBookmarkRange(Guid.NewGuid(), "ReviewSection", new(start.Id, 2), new(end.Id, 0));
        var styles = TextStyleResolver.BuiltIn with
        {
            ParagraphStyles = TextStyleResolver.BuiltIn.ParagraphStyles.Add(new("ReviewedFindings", "Review Findings", "Normal"))
        };
        var model = new TextDocument(Guid.NewGuid(), [outside, start, inside, styled, tagged, end], new()) { Styles = styles };
        await using var session = WordSdk.FromDocument(model);
        WordSdk.SetBookmark(session, scope);
        var options = new WordTableOfContentsOptions("Review contents", scope.Name, FirstHeadingLevel: 1, LastHeadingLevel: 1, EntryFieldType: "C")
        {
            ParagraphStyles = [new("Review Findings", 2)]
        };
        Assert.Equal(1, (await WordSdk.InsertTableOfContentsAsync(session, options)).ChangedFields);
        var contents = Assert.Single(WordSdk.GetFields(session), item => item.ResultEnd is not null);
        Assert.Equal("Selected heading\t2\n\u2002\u2002Reviewed findings\t2\n\u2002\u2002\u2002\u2002Selected entry\t2\n", contents.CachedResult);
        var links = WordSdk.GetDocument(session).Paragraphs.TakeWhile(paragraph => paragraph.Id != contents.ResultEnd!.ParagraphId)
            .SelectMany(paragraph => paragraph.Links).ToArray();
        Assert.Equal(3, links.Length);
        Assert.DoesNotContain(links, link => link.Target == scope.Name);
        var targetNames = TextNavigation.Bookmarks(WordSdk.GetDocument(session)).ToDictionary(bookmark => bookmark.Name);
        Assert.Equal(new[] { inside.Id, styled.Id, tagged.Id }, links.Select(link => targetNames[link.Target].Start.ParagraphId));
        string code = contents.Field.Definition.Code;
        Assert.Contains(@"\b ReviewSection", code);
        Assert.Contains(@"\f C", code);
        Assert.Contains(@"\t ", code);

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, EngineFormat.Docx);
        using (var file = WordprocessingDocument.Open(new MemoryStream(bytes.ToArray()), false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(file));
            using var main = file.MainDocumentPart!.GetStream();
            XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            var codeNode = XDocument.Load(main).Descendants(w + "instrText").Single(node => node.Value.TrimStart().StartsWith("TOC "));
            Assert.Equal(w + "p", codeNode.Parent!.Parent!.Name);
        }
        bytes.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(bytes, new WorksOpenOptions("scoped.docx"));
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(reopened)).ChangedFields);
        WordSdk.ReplaceText(reopened, new(styled.Id, 0), new(styled.Id, styled.Text.Length), "Revised findings");
        Assert.Equal(1, (await WordSdk.UpdateFieldsAsync(reopened)).ChangedFields);
        Assert.Contains("Revised findings\t2", Assert.Single(WordSdk.GetFields(reopened), item => item.ResultEnd is not null).CachedResult);
        Assert.True(reopened.Undo());
        Assert.Contains("Reviewed findings\t2", Assert.Single(WordSdk.GetFields(reopened), item => item.ResultEnd is not null).CachedResult);
    }

    [Fact]
    public async Task ImportedContentsHonorsRegionalStyleListsAndIndependentEntryLevels()
    {
        var firstCache = TextParagraph.Create("Old result\t99");
        var secondCache = TextParagraph.Create("Old detail\t99");
        var endCache = TextParagraph.Create();
        var styled = TextParagraph.Create("Report detail") with { StyleId = "ReportDetail" };
        var tagged = TextParagraph.Create("Text with entries") with
        {
            Fields = [Mark(0, "Lower level", "C", 1), Mark(3, "Included level", "C", 4), Mark(5, "Higher level", "C", 6)],
            Bookmarks = [new(Guid.NewGuid(), "_Toc42424242", 3)]
        };
        var after = TextParagraph.Create("After scope", ParagraphRole.Heading);
        var field = new TextFieldSpan(Guid.NewGuid(), new(firstCache.Id, 0), new(endCache.Id, 0),
            new(" TOC \\h \\t \"Report detail style;3\" \\f C \\l \"3-5\" \\b Details ", Dirty: true));
        var styles = TextStyleResolver.BuiltIn with
        {
            ParagraphStyles = TextStyleResolver.BuiltIn.ParagraphStyles.Add(new("ReportDetail", "Report detail style", "Normal"))
        };
        var model = new TextDocument(Guid.NewGuid(), [firstCache, secondCache, endCache, styled, tagged, after], new())
            { Styles = styles, FieldSpans = [field] };
        using var source = new MemoryStream();
        await using (var seed = WordSdk.FromDocument(model))
        {
            WordSdk.SetBookmark(seed, new(Guid.NewGuid(), "Details", new(styled.Id, 0), new(after.Id, 0)));
            await seed.SaveCopyAsync(source, EngineFormat.Docx);
        }
        MoveAnchorInsideEntryCode(source);
        source.Position = 0;
        await using var opened = await WordSdk.OpenAsync(source, new WorksOpenOptions("native-scoped.docx"));
        Assert.DoesNotContain(opened.Compatibility, notice => notice.Code == "DOC-FIELD");
        Assert.Equal(1, (await WordSdk.UpdateFieldsAsync(opened)).ChangedFields);
        var links = WordSdk.GetDocument(opened).Paragraphs.SelectMany(paragraph => paragraph.Links).ToArray();
        Assert.Contains(links, link => link.Target == "_Toc42424242");
        Assert.DoesNotContain(links, link => link.Target == "Details");
        var contents = Assert.Single(WordSdk.GetFields(opened), item => item.ResultEnd is not null);
        Assert.Equal(field.Id, contents.Field.Id);
        Assert.Equal("\u2002\u2002\u2002\u2002Report detail\t1\n\u2002\u2002\u2002\u2002\u2002\u2002Included level\t1\n", contents.CachedResult);
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(opened)).ChangedFields);
        Assert.Contains(opened.PreviewSave(EngineFormat.Docx).Notices, notice => notice.Code == "DOC-PACKAGE-PRESERVED");

        using var saved = new MemoryStream();
        await opened.SaveCopyAsync(saved, EngineFormat.Docx);
        saved.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(saved, new WorksOpenOptions("native-scoped-updated.docx"));
        Assert.Equal(contents, Assert.Single(WordSdk.GetFields(reopened), item => item.ResultEnd is not null));
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(reopened)).ChangedFields);
    }

    [Fact]
    public async Task InsertingContentsKeepsALeadingTableAfterTheField()
    {
        var heading = TextParagraph.Create("Document heading", ParagraphRole.Heading);
        var cell = new TextTableCell(Guid.NewGuid(), [TextParagraph.Create("Leading table")]);
        var table = new TextTable(Guid.NewGuid(), null, [110], [new(Guid.NewGuid(), [cell])]);
        var model = new TextDocument(Guid.NewGuid(), [heading], new()) { Tables = [table] };
        await using var session = WordSdk.FromDocument(model);
        Assert.Equal(1, (await WordSdk.InsertTableOfContentsAsync(session)).ChangedFields);
        var generated = Assert.Single(WordSdk.GetFields(session));
        Assert.Contains("Document heading\t1", generated.CachedResult);
        var inserted = Assert.Single(WordSdk.GetDocument(session).Tables);
        Assert.Equal(table.Id, inserted.Id);
        Assert.Equal(generated.ResultEnd!.ParagraphId, inserted.AfterParagraphId);
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);
    }

    private static void MoveAnchorInsideEntryCode(MemoryStream source)
    {
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        using var package = new ZipArchive(source, ZipArchiveMode.Update, leaveOpen: true);
        var entry = package.GetEntry("word/document.xml")!;
        XDocument xml;
        using (var stream = entry.Open()) xml = XDocument.Load(stream);
        var begin = xml.Descendants(w + "bookmarkStart").Single(node => (string?)node.Attribute(w + "name") == "_Toc42424242");
        var end = xml.Descendants(w + "bookmarkEnd").Single(node => (string?)node.Attribute(w + "id") == (string?)begin.Attribute(w + "id"));
        var instruction = xml.Descendants(w + "instrText").Single(node => node.Value.Contains("Included level", StringComparison.Ordinal));
        var run = instruction.Parent!;
        const string title = "Included level";
        int titleStart = instruction.Value.IndexOf(title, StringComparison.Ordinal);
        string remainder = instruction.Value[(titleStart + title.Length)..];
        instruction.Value = instruction.Value[..titleStart];
        begin.Remove();
        end.Remove();
        run.AddAfterSelf(begin, Code(title), end, Code(remainder));
        entry.Delete();
        using var output = package.CreateEntry("word/document.xml").Open();
        xml.Save(output);

        XElement Code(string value) => new(w + "r", new XElement(w + "instrText", new XAttribute(XNamespace.Xml + "space", "preserve"), value));
    }

    private static TextField Mark(int offset, string title, string type, int level) =>
        new(Guid.NewGuid(), offset, 0, new(FormattableString.Invariant($" TC \"{title}\" \\f {type} \\l {level} "), HasResult: false));
}
