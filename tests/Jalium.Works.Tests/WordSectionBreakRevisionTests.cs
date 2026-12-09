using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordSectionBreakRevisionTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly DateTimeOffset Time = new(2026, 12, 9, 8, 10, 0, TimeSpan.Zero);

    [Fact]
    public async Task AdjacentDeletedBreaksRoundTripAndRetainTheTailHeaderAndOriginalInheritance()
    {
        var doc = Sections();
        await using var word = WordSdk.FromDocument(doc);
        WordSdk.SetRevisionTracking(word, true);
        WordSdk.RemoveSectionBreak(word, doc.SectionBreaks[0].AfterParagraphId, "First reviewer", Time);
        WordSdk.RemoveSectionBreak(word, doc.SectionBreaks[1].AfterParagraphId, "Second reviewer", Time.AddMinutes(1));
        var deleted = WordSdk.GetStructureRevisions(word).OfType<TextSectionBreakRevision>().ToArray();
        Assert.Equal(2, deleted.Length);
        Assert.All(deleted, mark => Assert.True(mark.IsDeletion));
        var first = deleted.Single(item => item.Author == "First reviewer");
        var second = deleted.Single(item => item.Author == "Second reviewer");
        Assert.Empty(WordSdk.GetDocument(word).SectionBreaks);
        Assert.Equal(85, WordSdk.GetDocument(word).Page.Top);
        Assert.Equal("Second header", WordSdk.GetDocument(word).HeaderFooter!.Header!.Template);
        Assert.Equal(doc.Paragraphs.Select(item => item.Text), WordSdk.GetDocument(word).Paragraphs.Select(item => item.Text));

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var output = await Save(word, format);
            if (format == EngineFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(output.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(package).Select(error => error.Description));
                var body = ReadBody(output);
                Assert.Equal(2, body.Elements(W + "p").Elements(W + "pPr").Count(item =>
                    item.Element(W + "sectPr") is not null && item.Element(W + "rPr")?.Element(W + "del") is not null));
                output.Position = 0;
            }
            await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions(format == EngineFormat.Docx ? "deleted.docx" : "deleted.jwork"));
            Assert.DoesNotContain(copy.Compatibility, notice => notice.Code == "DOC-REVISION");
            Assert.Equal(deleted.Select(mark => mark.Id).Order(), WordSdk.GetStructureRevisions(copy).Select(mark => mark.Id).Order());
            Assert.NotNull(await WordSdk.LocateStructureRevisionAsync(copy, first.Id));

            WordSdk.ReviewRevisions(copy, [first.Id], accept: false);
            var partly = WordSdk.GetDocument(copy);
            Assert.Equal(doc.Page, partly.Page);
            Assert.Equal(85, Assert.Single(partly.SectionBreaks).Page!.Top);
            Assert.Equal("Second header", partly.SectionBreaks[0].HeaderFooter!.Header!.Template);
            Assert.Single(partly.StructureRevisions);
            Assert.True(copy.Undo());
            WordSdk.ReviewRevisions(copy, [first.Id, second.Id], accept: false);
            var restored = WordSdk.GetDocument(copy);
            Assert.Equal(doc.Page, restored.Page);
            Assert.Equal(doc.HeaderFooter, restored.HeaderFooter);
            Assert.Equal(doc.GetSectionLayouts().Select(item => item.Page), restored.GetSectionLayouts().Select(item => item.Page));
            Assert.Equal(doc.GetSectionLayouts().Select(item => item.HeaderFooter), restored.GetSectionLayouts().Select(item => item.HeaderFooter));
            Assert.Null(restored.SectionBreaks[1].HeaderFooter);
            Assert.True(copy.Undo());
            WordSdk.ReviewRevisions(copy, [second.Id], accept: true);
            WordSdk.ReviewRevisions(copy, [first.Id], accept: false);
            Assert.Equal(85, Assert.Single(WordSdk.GetDocument(copy).SectionBreaks).Page!.Top);
            Assert.Empty(WordSdk.GetStructureRevisions(copy));
        }
    }

    [Fact]
    public async Task ASectionMarkAtTheCaretAccountsForThePhysicalParagraphAndCanBeCancelled()
    {
        var paragraph = TextParagraph.Create("Alpha and omega.");
        var next = TextParagraph.Create("Following paragraph.");
        var document = new TextDocument(Guid.NewGuid(), [paragraph, next], new());
        await using var word = WordSdk.FromDocument(document);
        WordSdk.SetRevisionTracking(word, true);
        WordSdk.InsertSectionBreak(word, paragraph.Id, 6, TextSectionStart.Continuous, "Writer", Time);
        var pending = WordSdk.GetDocument(word);
        var prefix = pending.Paragraphs[0];
        var mark = Assert.IsType<TextSectionBreakRevision>(Assert.Single(pending.StructureRevisions));
        Assert.Equal("Alpha ", prefix.Text);
        Assert.Equal(paragraph.Id, mark.FollowingParagraphId);
        Assert.Equal("and omega.", pending.Paragraphs[1].Text);
        Assert.Equal(TextSectionStart.Continuous, Assert.Single(pending.SectionBreaks).Start);
        using var output = await Save(word, EngineFormat.Docx);
        var body = ReadBody(output);
        var marked = Assert.Single(body.Elements(W + "p"), item => item.Element(W + "pPr")?.Element(W + "sectPr") is not null);
        Assert.Equal("Alpha ", marked.Descendants(W + "t").Single().Value);
        Assert.NotNull(marked.Element(W + "pPr")!.Element(W + "rPr")!.Element(W + "ins"));
        output.Position = 0;
        await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions("inline-break.docx"));
        WordSdk.ReviewRevisions(copy, [mark.Id], accept: false);
        Assert.Equal(new[] { paragraph.Text, next.Text }, WordSdk.GetDocument(copy).Paragraphs.Select(item => item.Text));
        Assert.Empty(WordSdk.GetDocument(copy).SectionBreaks);
        Assert.True(copy.Undo());
        WordSdk.RemoveSectionBreak(copy, prefix.Id, "Writer", Time.AddMinutes(1));
        Assert.Empty(WordSdk.GetStructureRevisions(copy));
        Assert.Empty(WordSdk.GetDocument(copy).SectionBreaks);
        Assert.Equal(paragraph.Id, WordSdk.GetDocument(copy).Paragraphs[0].Id);
        Assert.Equal(paragraph.Text, WordSdk.GetDocument(copy).Paragraphs[0].Text);
    }

    [Fact]
    public async Task LayoutChangesOnAMergedSectionRemainSeparatelyReviewable()
    {
        var original = Sections();
        await using var word = WordSdk.FromDocument(original);
        WordSdk.SetRevisionTracking(word, true);
        Guid at = original.SectionBreaks[0].AfterParagraphId;
        WordSdk.RemoveSectionBreak(word, at, "Structure editor", Time);
        var removal = Assert.IsType<TextSectionBreakRevision>(Assert.Single(WordSdk.GetStructureRevisions(word)));
        WordSdk.SetPageSetup(word, WordSdk.GetDocument(word).Page with { Top = 94 });
        var formatting = Assert.Single(WordSdk.GetStructureRevisions(word).OfType<TextSectionFormatRevision>());
        Assert.Equal(at, formatting.AfterParagraphId);

        using var output = await Save(word, EngineFormat.Docx);
        await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions("independent-layout.docx"));
        WordSdk.ReviewRevisions(copy, [removal.Id], accept: true);
        var moved = Assert.IsType<TextSectionFormatRevision>(Assert.Single(WordSdk.GetStructureRevisions(copy)));
        Assert.Equal(formatting.Id, moved.Id);
        Assert.Null(moved.AfterParagraphId);
        Assert.Equal(94, WordSdk.GetDocument(copy).Page.Top);
        WordSdk.ReviewRevisions(copy, [moved.Id], accept: false);
        Assert.Equal(79, WordSdk.GetDocument(copy).Page.Top);
        Assert.Single(WordSdk.GetDocument(copy).SectionBreaks);

        WordSdk.ReviewRevisions(word, [removal.Id], accept: false);
        Assert.Equal(original.Page, WordSdk.GetDocument(word).Page);
        Assert.Equal(94, WordSdk.GetDocument(word).SectionBreaks[0].Page!.Top);
        WordSdk.ReviewRevisions(word, [formatting.Id], accept: false);
        Assert.Equal(79, WordSdk.GetDocument(word).SectionBreaks[0].Page!.Top);
    }

    [Fact]
    public async Task CompoundDeletionKeepsLaterEditsAndRestoresTheOriginalCutAndPageLayout()
    {
        var original = Sections();
        var left = original.Paragraphs[0];
        var right = original.Paragraphs[1];
        await using var word = WordSdk.FromDocument(original);
        WordSdk.SetRevisionTracking(word, true);
        Guid mark = Guid.NewGuid();
        Apply(word, new DeleteTextParagraphBoundary(left.Id, right.Id, "Layout editor", Time, mark, KeepLeadingFormat: false));
        var pending = WordSdk.GetDocument(word);
        Assert.Equal(left.Text + right.Text, pending.Paragraphs[0].Text);
        Assert.Equal(79, pending.Page.Top);
        WordSdk.ReviseText(word, right.Id, 0, 0, [new TextRun("New ")], "Writer", Time);
        using var output = await Save(word, EngineFormat.Docx);
        await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions("compound-deletion.docx"));
        var boundary = Assert.IsType<TextSectionBreakRevision>(Assert.Single(WordSdk.GetStructureRevisions(copy)));
        Assert.Equal(mark, boundary.Id);
        Assert.Equal(left.Text.Length + 4, boundary.RemovedOffset);
        WordSdk.ReviewRevisions(copy, [mark], accept: false);
        var restored = WordSdk.GetDocument(copy);
        Assert.Equal("New " + left.Text, restored.Paragraphs[0].Text);
        Assert.Equal(right.Text, restored.Paragraphs[1].Text);
        Assert.Equal(original.Page, restored.Page);
        Assert.Equal(2, restored.SectionBreaks.Length);
        Assert.Single(restored.Revisions);
    }

    [Fact]
    public async Task CompareAndMergeRetainReviewableSectionChangesAlongsideOrdinaryText()
    {
        var document = Sections();
        var anchor = document.SectionBreaks[0].AfterParagraphId;
        await using var baseline = WordSdk.FromDocument(document);
        await using var deleted = WordSdk.FromDocument(document);
        WordSdk.RemoveSectionBreak(deleted, anchor);
        var comparison = WordSdk.CompareVersions(baseline, deleted, new(IncomingAuthor: "Comparison", At: Time));
        var change = Assert.Single(comparison.Changes);
        Assert.True(change.HasRevision);
        Assert.Equal(WordReviewPart.SectionStructure, change.Part);
        await using (var review = comparison.Review.Open())
        {
            var mark = Assert.IsType<TextSectionBreakRevision>(Assert.Single(WordSdk.GetStructureRevisions(review)));
            Assert.Equal("Comparison", mark.Author);
            WordSdk.ReviewRevisions(review, [mark.Id], accept: false);
            Assert.Equal<TextSectionBreak>(document.SectionBreaks, WordSdk.GetDocument(review).SectionBreaks);
        }

        await using var current = WordSdk.FromDocument(document);
        await using var incoming = WordSdk.FromDocument(document);
        var last = document.Paragraphs[^1].Id;
        WordSdk.ReviseText(current, last, 0, 0, [new TextRun("Edited ")], "Writer", Time);
        WordSdk.SetRevisionTracking(incoming, true);
        WordSdk.RemoveSectionBreak(incoming, anchor, "Structure editor", Time);
        var originalMark = Assert.Single(WordSdk.GetStructureRevisions(incoming));
        var merged = WordSdk.PrepareVersionMerge(baseline, current, incoming);
        Assert.Empty(merged.Conflicts);
        await using var resolved = merged.Resolve().Merged.Open();
        Assert.Contains(WordSdk.GetStructureRevisions(resolved), item => item.Id == originalMark.Id && item.Author == "Structure editor");
        Assert.Equal("Edited Annex.", WordSdk.GetDocument(resolved).Paragraphs[^1].Text);
        WordSdk.ReviewRevisions(resolved, [originalMark.Id], accept: false);
        Assert.Equal(2, WordSdk.GetDocument(resolved).SectionBreaks.Length);
        Assert.Equal("Edited Annex.", WordSdk.GetDocument(resolved).Paragraphs[^1].Text);
    }

    [Fact]
    public async Task ASeparateSectionMarkKeepsAnAdjacentTableAndItsBodyAnchor()
    {
        var original = Sections();
        Guid anchor = original.SectionBreaks[0].AfterParagraphId;
        var table = new TextTable(Guid.NewGuid(), anchor, [100],
            [new TextTableRow(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [TextParagraph.Create("Following table.")])])]);
        await using var word = WordSdk.FromDocument(original with { Tables = [table] });
        WordSdk.SetRevisionTracking(word, true);
        WordSdk.RemoveSectionBreak(word, anchor, "Layout editor", Time);
        var deletion = Assert.IsType<TextSectionBreakRevision>(Assert.Single(WordSdk.GetStructureRevisions(word)));
        using var output = await Save(word, EngineFormat.Docx);
        var body = ReadBody(output);
        var separator = Assert.Single(body.Elements(W + "p"), item => item.Element(W + "pPr")?.Element(W + "rPr")?.Element(W + "del") is not null);
        Assert.Equal(W + "tbl", separator.ElementsAfterSelf().First().Name);
        output.Position = 0;
        await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions("with-table.docx"));
        Assert.Equal(anchor, Assert.Single(WordSdk.GetDocument(copy).Tables).AfterParagraphId);
        WordSdk.ReviewRevisions(copy, [deletion.Id], accept: false);
        Assert.Equal(anchor, Assert.Single(WordSdk.GetDocument(copy).Tables).AfterParagraphId);
        Assert.Equal(anchor, WordSdk.GetDocument(copy).SectionBreaks[0].AfterParagraphId);
    }

    [Fact]
    public async Task NativeSectionMergesUseTheTailStartAndJaliumCommandsRetainTheCurrentStart()
    {
        var document = Sections();
        Guid anchor = document.SectionBreaks[1].AfterParagraphId;
        var native = TextParagraphBoundaryProjection.Collapse(document,
            [new(Guid.NewGuid(), "Word reviewer", Time, anchor, Removed: true, Kind: TextBoundaryKind.Section, AdoptFollowingStart: true)]);
        Assert.Equal(TextSectionStart.EvenPage, Assert.Single(native.SectionBreaks).Start);
        await using var word = WordSdk.FromDocument(native);
        var id = Assert.Single(WordSdk.GetStructureRevisions(word)).Id;
        WordSdk.ReviewRevisions(word, [id], accept: false);
        Assert.Equal<TextSectionBreak>(document.SectionBreaks, WordSdk.GetDocument(word).SectionBreaks);

        WordSdk.SetRevisionTracking(word, true);
        WordSdk.RemoveSectionBreak(word, anchor, "Jalium reviewer", Time);
        Assert.Equal(TextSectionStart.NextPage, Assert.Single(WordSdk.GetDocument(word).SectionBreaks).Start);
        Assert.Contains(word.PreviewSave(EngineFormat.Docx).Notices, item => item.Code == "EXPORT-DOCX-SECTION-START-REVIEW");
        using var output = await Save(word, EngineFormat.Docx);
        await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions("local-start.docx"));
        var section = Assert.IsType<TextSectionBreakRevision>(Assert.Single(WordSdk.GetStructureRevisions(copy)));
        Assert.False(section.AdoptFollowingStart);
        Assert.Equal(TextSectionStart.NextPage, Assert.Single(WordSdk.GetDocument(copy).SectionBreaks).Start);
    }

    [Fact]
    public void AnUnsupportedNativeCompoundMarkPreservesItsSectionAndTable()
    {
        var document = Sections();
        Guid anchor = document.SectionBreaks[0].AfterParagraphId;
        var table = new TextTable(Guid.NewGuid(), anchor, [100],
            [new TextTableRow(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [TextParagraph.Create("Nested story.")])])]);
        var source = document with { Tables = [table] };
        bool reported = false;
        var result = TextParagraphBoundaryProjection.Collapse(source, [new(Guid.NewGuid(), "Word reviewer", Time, anchor,
            Removed: true, Kind: TextBoundaryKind.SectionAndParagraph, AdoptFollowingStart: true)], () => reported = true);
        Assert.True(reported);
        Assert.Same(source, result);
    }

    private static TextDocument Sections()
    {
        var first = TextParagraph.Create("Opening.");
        var second = TextParagraph.Create("Middle.");
        var last = TextParagraph.Create("Annex.");
        return new TextDocument(Guid.NewGuid(), [first, second, last], new PageSetup(620, 790, 60, 66, 64, 62))
        {
            HeaderFooter = new(Header: new("First header")),
            SectionBreaks =
            [
                new(first.Id, Page: new PageSetup(620, 790, 60, 79, 64, 62), HeaderFooter: new(Header: new("Second header"))),
                new(second.Id, TextSectionStart.EvenPage, Page: new PageSetup(620, 790, 60, 85, 64, 62))
            ]
        };
    }

    private static void Apply(WorksSession word, DocumentEdit edit)
    {
        var snapshot = word.GetSnapshot();
        word.ApplyCommands(new ApplyRequest(word.DocumentId, snapshot.Revision, Guid.NewGuid(), "test", [edit]));
    }

    private static async Task<MemoryStream> Save(WorksSession word, EngineFormat format)
    {
        var stream = new MemoryStream();
        await word.SaveCopyAsync(stream, format);
        stream.Position = 0;
        return stream;
    }

    private static XElement ReadBody(MemoryStream stream)
    {
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        using var xml = zip.GetEntry("word/document.xml")!.Open();
        return XDocument.Load(xml).Root!.Element(W + "body")!;
    }
}
