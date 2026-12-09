using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordSpanningFieldTests
{
    [Fact]
    public async Task WordContentsRecalculatesMultipleRowsAndKeepsTheBodyAtItsEndBoundary()
    {
        string prefix = "Contents prefix: ";
        int start = prefix.Length;
        var first = TextParagraph.Create(prefix + "Overview\t1") with
        {
            Fields = [new TextField(Guid.NewGuid(), start + "Overview\t".Length, 1, new(" PAGEREF OverviewAnchor \\h "))]
        };
        var oldRow = TextParagraph.Create("SECOND OLD ENTRY\t92");
        var heading = TextParagraph.Create("Overview", ParagraphRole.Heading) with
        {
            Bookmarks = [new ParagraphBookmark(Guid.NewGuid(), "OverviewAnchor", 0)]
        };
        var next = TextParagraph.Create("Details", ParagraphRole.Subheading) with { Pagination = new(PageBreakBefore: true) };
        var third = TextParagraph.Create("Appendix", ParagraphRole.Heading);
        var field = new TextFieldSpan(Guid.NewGuid(), new(first.Id, start), new(heading.Id, 0), new(" TOC \\o \"1-3\" \\h ", Dirty: true));
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, oldRow, heading, next, third], new())
        {
            FieldSpans = [field]
        });

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == EngineFormat.Docx)
            {
                using var doc = WordprocessingDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(doc));
            }

            bytes.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(bytes, new WorksOpenOptions("spanning" + DocumentStore.Extension(format)));
            Assert.DoesNotContain(reopened.Compatibility, notice => notice.Code == "DOC-FIELD");
            var restored = Assert.Single(WordSdk.GetFields(reopened), item => item.ResultEnd is not null);
            Assert.Equal(field.Id, restored.Field.Id);
            Assert.Equal(field.End, restored.ResultEnd);
            Assert.StartsWith("Overview\t1\nSECOND OLD ENTRY\t92", restored.CachedResult);

            Assert.Equal(1, (await WordSdk.UpdateFieldsAsync(reopened)).ChangedFields);
            var updated = WordSdk.GetDocument(reopened);
            Assert.Equal("Contents prefix: Overview\t1", updated.Paragraphs[0].Text);
            Assert.Equal("Overview", updated.Paragraphs.Single(paragraph => paragraph.Id == heading.Id).Text);
            Assert.Equal(3, updated.Paragraphs.TakeWhile(paragraph => paragraph.Id != heading.Id).Count());
            var contents = Assert.Single(WordSdk.GetFields(reopened), item => item.ResultEnd is not null);
            Assert.Contains("Details\t2", contents.CachedResult);
            Assert.Contains("Appendix\t2", contents.CachedResult);
            Assert.Equal(field.End, contents.ResultEnd);
            Assert.False(contents.Field.Definition.Dirty);
            Assert.Equal(3, updated.Paragraphs.Take(3).Sum(paragraph => paragraph.Links.Length));
            Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(reopened)).ChangedFields);
            if (format == EngineFormat.Docx)
            {
                using var saved = new MemoryStream();
                await SaveOriginalAsync(reopened, saved);
                await using var roundTrip = await WordSdk.OpenAsync(saved, new WorksOpenOptions("updated.docx"));
                var restoredBody = WordSdk.GetDocument(roundTrip);
                Assert.Equal(updated.FieldSpans.AsEnumerable(), restoredBody.FieldSpans);
                var restoredHeading = restoredBody.Paragraphs.Single(paragraph => paragraph.Id == heading.Id);
                var anchor = Assert.Single(restoredHeading.Bookmarks, mark => mark.Name.StartsWith("_Toc", StringComparison.Ordinal));
                Assert.Equal(0, anchor.Start);
                Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(roundTrip)).ChangedFields);
            }
            Assert.True(reopened.Undo());
            Assert.Contains("SECOND OLD ENTRY\t92", Assert.Single(WordSdk.GetFields(reopened), item => item.ResultEnd is not null).CachedResult);
        }
    }

    [Fact]
    public async Task WordContentsGrowsWithinItsOriginalContentControl()
    {
        var first = TextParagraph.Create("Intro\t99");
        var second = TextParagraph.Create("Details\t99");
        var boundary = TextParagraph.Create();
        var intro = TextParagraph.Create("Intro", ParagraphRole.Heading);
        var details = TextParagraph.Create("Details", ParagraphRole.Subheading) with { Pagination = new(PageBreakBefore: true) };
        var appendix = TextParagraph.Create("Appendix", ParagraphRole.Heading);
        var field = new TextFieldSpan(Guid.NewGuid(), new(first.Id, 0), new(boundary.Id, 0), new(" TOC \\o \"1-3\" \\h "));
        var document = new TextDocument(Guid.NewGuid(), [first, second, boundary, intro, details, appendix], new()) { FieldSpans = [field] };

        using var original = new MemoryStream();
        await using (var seed = WordSdk.FromDocument(document))
            await seed.SaveCopyAsync(original, EngineFormat.Docx);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var properties = new XElement(w + "sdtPr", new XElement(w + "id", new XAttribute(w + "val", 42)),
            new XElement(w + "docPartObj", new XElement(w + "docPartGallery", new XAttribute(w + "val", "Table of Contents")),
                new XElement(w + "docPartUnique")));
        using (var package = new ZipArchive(original, ZipArchiveMode.Update, leaveOpen: true))
        {
            var part = package.GetEntry("word/document.xml")!;
            XDocument xml;
            using (var xmlInput = part.Open()) xml = XDocument.Load(xmlInput);
            var body = xml.Root!.Element(w + "body")!;
            var rows = body.Elements(w + "p").Take(3).ToArray();
            rows[0].AddBeforeSelf(new XElement(w + "sdt", new XElement(properties), new XElement(w + "sdtContent", rows)));
            foreach (var row in rows) row.Remove();
            part.Delete();
            using var xmlOutput = package.CreateEntry("word/document.xml").Open();
            xml.Save(xmlOutput);
        }

        original.Position = 0;
        await using var session = await WordSdk.OpenAsync(original, new WorksOpenOptions("wrapped.docx"));
        Assert.Equal(field.End, Assert.Single(WordSdk.GetFields(session)).ResultEnd);
        Assert.Equal(1, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);
        using var saved = new MemoryStream();
        await SaveOriginalAsync(session, saved);
        using (var package = new ZipArchive(saved, ZipArchiveMode.Read, leaveOpen: true))
        using (var xml = package.GetEntry("word/document.xml")!.Open())
        {
            var wrapper = XDocument.Load(xml).Root!.Element(w + "body")!.Element(w + "sdt")!;
            Assert.True(XNode.DeepEquals(properties, wrapper.Element(w + "sdtPr")));
            Assert.Equal(4, wrapper.Element(w + "sdtContent")!.Elements(w + "p").Count());
        }
        saved.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(saved, new WorksOpenOptions("wrapped-updated.docx"));
        var updated = Assert.Single(WordSdk.GetFields(reopened));
        Assert.Equal(field.Id, updated.Field.Id);
        Assert.Equal("Intro\t1\n\u2002\u2002Details\t2\nAppendix\t2\n", updated.CachedResult);
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(reopened)).ChangedFields);
    }

    [Fact]
    public async Task IndexAndAdjacentAuthorityRangesPreserveSectionsAndBodyWhileRemovingObsoleteResults()
    {
        var marked = TextParagraph.Create("Body citations");
        var indexStart = TextParagraph.Create();
        var stale = TextParagraph.Create("Stale topic\t7");
        var extraStale = TextParagraph.Create("Extra topic\t8");
        var indexSectionEnd = TextParagraph.Create();
        var indexEnd = TextParagraph.Create("Bibliography");
        var caseStart = TextParagraph.Create("\tOld cases");
        var caseEntry = TextParagraph.Create("\tStale case\t5");
        var statuteStart = TextParagraph.Create("\tOld statutes");
        var statuteEntry = TextParagraph.Create("\tStale statute\t6");
        var statuteEnd = TextParagraph.Create("Epilogue");
        var index = new TextFieldSpan(Guid.NewGuid(), new(indexStart.Id, 0), new(indexEnd.Id, 0), new(" INDEX "));
        var cases = new TextFieldSpan(Guid.NewGuid(), new(caseStart.Id, 1), new(statuteStart.Id, 1), new(" TOA \\c 1 \\h "));
        var statutes = new TextFieldSpan(Guid.NewGuid(), new(statuteStart.Id, 1), new(statuteEnd.Id, 0), new(" TOA \\c 2 \\h "));
        var sections = ImmutableArray.Create(new TextSectionBreak(indexStart.Id, Start: TextSectionStart.Continuous),
            new TextSectionBreak(indexSectionEnd.Id, Start: TextSectionStart.Continuous));
        var text = new TextDocument(Guid.NewGuid(), [marked, indexStart, stale, extraStale, indexSectionEnd, indexEnd,
            caseStart, caseEntry, statuteStart, statuteEntry, statuteEnd], new()) { FieldSpans = [index, cases, statutes], SectionBreaks = sections };
        using var original = new MemoryStream();
        await using (var seed = WordSdk.FromDocument(text))
        {
            WordSdk.SetIndexEntry(seed, new(marked.Id, 0), new("New topic"));
            WordSdk.SetAuthorityCitation(seed, new(marked.Id, marked.Text.Length), new("Case", "Case v. History", 1));
            WordSdk.SetAuthorityCitation(seed, new(marked.Id, marked.Text.Length), new("Statute", "Codes § 12", 2));
            await seed.SaveCopyAsync(original, EngineFormat.Docx);
        }
        original.Position = 0;
        await using var session = await WordSdk.OpenAsync(original, new WorksOpenOptions("adjacent.docx"));
        var originalSections = WordSdk.GetDocument(session).SectionBreaks;
        Assert.Equal(2, originalSections.Length);
        Assert.Equal(3, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);
        var updated = WordSdk.GetDocument(session);
        Assert.Equal(originalSections.AsEnumerable(), updated.SectionBreaks);
        Assert.Equal("Bibliography", updated.Paragraphs.Single(paragraph => paragraph.Id == indexEnd.Id).Text);
        Assert.Equal("Epilogue", updated.Paragraphs.Single(paragraph => paragraph.Id == statuteEnd.Id).Text);
        Assert.DoesNotContain(updated.Paragraphs, paragraph => paragraph.Id == extraStale.Id);
        var fields = WordSdk.GetFields(session).Where(item => item.ResultEnd is not null).ToArray();
        Assert.Equal(new[] { index.Id, cases.Id, statutes.Id }, fields.Select(item => item.Field.Id));
        Assert.Contains("New topic, 1", fields[0].CachedResult);
        Assert.Contains("Case v. History\t1", fields[1].CachedResult);
        Assert.DoesNotContain("Codes", fields[1].CachedResult);
        Assert.Contains("Codes § 12\t1", fields[2].CachedResult);
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);

        using var saved = new MemoryStream();
        await SaveOriginalAsync(session, saved);
        await using var roundTrip = await WordSdk.OpenAsync(saved, new WorksOpenOptions("adjacent-updated.docx"));
        var restored = WordSdk.GetDocument(roundTrip);
        Assert.Equal(updated.FieldSpans.AsEnumerable(), restored.FieldSpans);
        Assert.Equal(updated.SectionBreaks.AsEnumerable(), restored.SectionBreaks);
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(roundTrip)).ChangedFields);
    }

    [Fact]
    public async Task AFieldInsideLockedContentsKeepsItsCachedPageNumber()
    {
        var first = TextParagraph.Create("Summary\t99") with
        {
            Fields = [new TextField(Guid.NewGuid(), "Summary\t".Length, 2, new(" PAGEREF SummaryAnchor \\h "))]
        };
        var end = TextParagraph.Create();
        var heading = TextParagraph.Create("Summary", ParagraphRole.Heading) with
        {
            Bookmarks = [new ParagraphBookmark(Guid.NewGuid(), "SummaryAnchor", 0)]
        };
        var locked = new TextFieldSpan(Guid.NewGuid(), new(first.Id, 0), new(end.Id, 0), new(" TOC \\o \"1-3\" ", Locked: true));
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, end, heading], new()) { FieldSpans = [locked] });
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);
        Assert.Equal("Summary\t99\n", Assert.Single(WordSdk.GetFields(session), field => field.ResultEnd is not null).CachedResult);
    }

    private static async Task SaveOriginalAsync(WorksSession session, MemoryStream saved)
    {
        var preview = session.PreviewSave(EngineFormat.Docx);
        Assert.False(preview.RequiresConfirmation, string.Join(Environment.NewLine, preview.Notices));
        Assert.Contains(preview.Notices, notice => notice.Code == "DOC-PACKAGE-PRESERVED");
        await session.SaveCopyAsync(saved, EngineFormat.Docx);
        using var doc = WordprocessingDocument.Open(new MemoryStream(saved.ToArray()), false);
        Assert.Empty(new OpenXmlValidator().Validate(doc));
        saved.Position = 0;
    }
}
