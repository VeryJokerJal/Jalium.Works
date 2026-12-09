using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordSectionFormatRevisionTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly DateTimeOffset Time = new(2026, 12, 8, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task ExistingSectionCommandsRoundTripAndReviewIndependentlyOfText()
    {
        var original = Model();
        var section = original.SectionBreaks[0];
        await using var word = WordSdk.FromDocument(original);
        WordSdk.SetRevisionTracking(word, true);
        WordSdk.SetPageSetup(word, original.Page with { Top = 54, Left = 60 });
        Apply(word, new SetTextSectionBreak(section with
        {
            Start = TextSectionStart.OddPage,
            Page = original.Page with { Width = 760, Height = 640 },
            HeaderFooter = section.HeaderFooter! with { DifferentFirstPage = true, HeaderDistance = 32 },
            PageNumberStart = 17
        }));
        Apply(word, new SetTextSectionColumns(new(2, 26, true), section.AfterParagraphId));
        Apply(word, new SetTextSectionTypography(new(5, 2, 14), new(LinePitch: 19), section.AfterParagraphId));
        WordSdk.ReviseText(word, original.Paragraphs[1].Id, 0, 0, [new("New ")], "Writer", Time);

        var pending = WordSdk.GetStructureRevisions(word).OfType<TextSectionFormatRevision>().ToArray();
        Assert.Equal(2, pending.Length);
        var later = Assert.Single(pending, item => item.AfterParagraphId == section.AfterParagraphId);
        Assert.Equal("Layout reviewer", later.Author);
        Assert.Equal(Time, later.At);
        Assert.Null(later.Previous.Page);
        Assert.Null(later.Previous.Columns);

        Assert.Contains(word.PreviewSave(EngineFormat.Docx).Notices, item => item.Code == "EXPORT-DOCX-REVISION-PAGE-NUMBER");
        Assert.DoesNotContain(word.PreviewSave(EngineFormat.Works).Notices, item => item.Code == "EXPORT-DOCX-REVISION-PAGE-NUMBER");
        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var output = await Save(word, format);
            if (format == EngineFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(output.ToArray()), false);
                // Microsoft Word uses a zero count in the previous section to restore disabled line numbering.
                var validation = new OpenXmlValidator(FileFormatVersions.Office2013).Validate(package)
                    .Where(item => item.Node is not LineNumberType { CountBy.Value: 0, Parent: PreviousSectionProperties } ||
                        !item.Description.Contains("MinInclusive", StringComparison.Ordinal)).ToArray();
                Assert.True(validation.Length == 0, string.Join(Environment.NewLine,
                    validation.Select(item => $"{item.Path?.XPath} {item.Description}")));
                var text = ReadMain(output);
                Assert.Single(text.Descendants(W + "pPr").Elements(W + "sectPr").Elements(W + "sectPrChange"));
                var previous = Assert.Single(text.Descendants(W + "body").Elements(W + "sectPr").Elements(W + "sectPrChange")).Element(W + "sectPr")!;
                Assert.Equal("0", (string?)previous.Element(W + "lnNumType")?.Attribute(W + "countBy"));
                output.Position = 0;
            }
            await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions(format == EngineFormat.Docx ? "sections.docx" : "sections.jwork"));
            Assert.Equal(pending.Select(item => item.Id).Order(), WordSdk.GetStructureRevisions(copy).Select(item => item.Id).Order());
            Assert.DoesNotContain(copy.Compatibility, item => item.Code == "DOC-REVISION");
            Assert.NotNull(await WordSdk.LocateStructureRevisionAsync(copy, later.Id));

            WordSdk.ReviewRevisions(copy, [later.Id], accept: false);
            var partlyRejected = WordSdk.GetDocument(copy);
            Assert.Equal(section, partlyRejected.SectionBreaks[0]);
            Assert.Equal(54, partlyRejected.Page.Top);
            Assert.Contains("New ", partlyRejected.Paragraphs[1].Text);
            Assert.Single(partlyRejected.Revisions);
            Assert.True(copy.Undo());
            Assert.Equal(17, WordSdk.GetDocument(copy).SectionBreaks[0].PageNumberStart);
            WordSdk.ReviewRevisions(copy, [.. pending.Select(item => item.Id)], accept: false);
            Assert.Equal(original.Page, WordSdk.GetDocument(copy).Page);
            Assert.Equal(section, WordSdk.GetDocument(copy).SectionBreaks[0]);
            Assert.Empty(WordSdk.GetStructureRevisions(copy));
            Assert.True(copy.Undo());
            WordSdk.ReviewRevisions(copy, [.. pending.Select(item => item.Id)], accept: true);
            Assert.Equal(17, WordSdk.GetDocument(copy).SectionBreaks[0].PageNumberStart);
            Assert.Empty(WordSdk.GetStructureRevisions(copy));
        }
    }

    [Fact]
    public async Task ImportsSparseWordSectionPropertiesAndKeepsUnmentionedDimensionsAndBands()
    {
        var original = Model();
        var after = original with
        {
            SectionBreaks = [original.SectionBreaks[0] with
            {
                Start = TextSectionStart.OddPage, Page = original.Page with { Width = 760, Height = 640 },
                Columns = new(2, 26), HeaderFooter = original.SectionBreaks[0].HeaderFooter! with
                {
                    DifferentFirstPage = true, HeaderDistance = 32
                },
                LineNumbering = new(3, 2)
            }]
        };
        await using var word = WordSdk.FromDocument(after);
        using var docx = await Save(word, EngineFormat.Docx);
        using (var archive = new ZipArchive(docx, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = archive.GetEntry("word/document.xml")!;
            XDocument xml;
            using (var reader = entry.Open()) xml = XDocument.Load(reader);
            var section = xml.Root!.Element(W + "body")!.Element(W + "sectPr")!;
            section.Add(new XElement(W + "sectPrChange", new XAttribute(W + "id", "88"), new XAttribute(W + "author", "Word reviewer"),
                new XElement(W + "sectPr",
                    new XElement(W + "type", new XAttribute(W + "val", "nextPage")),
                    new XElement(W + "pgMar", new XAttribute(W + "top", "980"), new XAttribute(W + "header", "480")),
                    new XElement(W + "lnNumType", new XAttribute(W + "countBy", "0")),
                    new XElement(W + "cols", new XAttribute(W + "num", "1")),
                    new XElement(W + "titlePg", new XAttribute(W + "val", "0")))));
            entry.Delete();
            using var writer = archive.CreateEntry("word/document.xml").Open();
            xml.Save(writer);
        }
        docx.Position = 0;
        await using var imported = await WordSdk.OpenAsync(docx, new WorksOpenOptions("native-section-format.docx"));
        Assert.DoesNotContain(imported.Compatibility, item => item.Code is "DOC-REVISION" or "DOC-SECTION");
        var mark = Assert.IsType<TextSectionFormatRevision>(Assert.Single(WordSdk.GetStructureRevisions(imported)));
        Assert.Equal("Word reviewer", mark.Author);
        WordSdk.ReviewRevisions(imported, [mark.Id], accept: false);
        var restored = WordSdk.GetDocument(imported).SectionBreaks[0];
        Assert.Equal(TextSectionStart.NextPage, restored.Start);
        Assert.Equal(after.SectionBreaks[0].Page! with { Top = 49 }, restored.Page);
        Assert.Equal(1, restored.Columns!.Count);
        Assert.Null(restored.LineNumbering);
        Assert.False(restored.HeaderFooter!.DifferentFirstPage);
        Assert.Equal(24, restored.HeaderFooter.HeaderDistance);
        Assert.Equal(original.SectionBreaks[0].HeaderFooter!.Header, restored.HeaderFooter.Header);
    }

    [Fact]
    public async Task SameAuthorCanReturnToOriginalValuesAndPlainHeaderContentStaysOutsideLayoutReview()
    {
        var original = Model();
        await using var word = WordSdk.FromDocument(original);
        WordSdk.SetRevisionTracking(word, true);
        Apply(word, new SetPageHeaderFooter(new(Header: new("New header"))));
        Assert.Empty(WordSdk.GetStructureRevisions(word));
        Apply(word, new SetTextPageSetup(original.Page with { Left = 66 }));
        var mark = Assert.Single(WordSdk.GetStructureRevisions(word));
        Assert.IsType<WorksSdkException>(Record.Exception(() => Apply(word, new SetFirstPageNumber(8), "Other reviewer")));
        Assert.Equal(mark, Assert.Single(WordSdk.GetStructureRevisions(word)));
        Apply(word, new SetTextPageSetup(original.Page));
        Assert.Empty(WordSdk.GetStructureRevisions(word));
        Assert.Equal("New header", WordSdk.GetDocument(word).HeaderFooter!.Header!.Template);
    }

    [Fact]
    public async Task ComparisonAndMergeReviewChangedSectionsAndRetainContributorMetadata()
    {
        var document = Model();
        Guid anchor = document.SectionBreaks[0].AfterParagraphId;
        await using var baseline = WordSdk.FromDocument(document);
        await using var current = WordSdk.FromDocument(document);
        await using var incoming = WordSdk.FromDocument(document);
        WordSdk.SetRevisionTracking(current, true);
        Apply(current, new SetTextPageSetup(document.Page with { Top = 60 }), "Paper editor");
        var ownMark = Assert.Single(WordSdk.GetStructureRevisions(current));
        WordSdk.SetSectionColumns(incoming, new(3, 16), anchor);

        var compared = WordSdk.CompareVersions(baseline, incoming, new(IncomingAuthor: "Layout comparison", At: Time));
        var change = Assert.Single(compared.Changes);
        Assert.Equal(WordReviewPart.SectionFormat, change.Part);
        Assert.True(change.HasRevision);
        Assert.Equal(document.Paragraphs[1].Id, change.Revised!.Position!.ParagraphId);
        await using (var review = compared.Review.Open())
        {
            var mark = Assert.Single(WordSdk.GetStructureRevisions(review));
            Assert.Equal("Layout comparison", mark.Author);
            WordSdk.ReviewRevisions(review, [mark.Id], accept: false);
            Assert.Null(WordSdk.GetDocument(review).SectionBreaks[0].Columns);
        }

        var options = new WordReviewOptions(IncomingAuthor: "Column editor", At: Time);
        var merge = WordSdk.PrepareVersionMerge(baseline, current, incoming, options);
        Assert.Empty(merge.Conflicts);
        await using (var merged = merge.Resolve().Merged.Open())
        {
            var marks = WordSdk.GetStructureRevisions(merged);
            Assert.Equal(2, marks.Length);
            Assert.Contains(ownMark, marks);
            Assert.Contains(marks, item => item.Author == "Column editor" && item.At == Time);
            Assert.Equal(60, WordSdk.GetDocument(merged).Page.Top);
            Assert.Equal(3, WordSdk.GetDocument(merged).SectionBreaks[0].Columns!.Count);
            WordSdk.ReviewRevisions(merged, [.. marks.Select(item => item.Id)], accept: false);
            Assert.Equal(document.Page, WordSdk.GetDocument(merged).Page);
            Assert.Equal(document.SectionBreaks[0], WordSdk.GetDocument(merged).SectionBreaks[0]);
        }

        Apply(current, new SetTextSectionColumns(new(2, 33), anchor), "Paper editor");
        var conflictPlan = WordSdk.PrepareVersionMerge(baseline, current, incoming, options);
        var conflict = Assert.Single(conflictPlan.Conflicts);
        Assert.Equal(WordReviewPart.SectionFormat, conflict.Part);
        Assert.Equal("第 2 节", conflict.Location);
        var keepBoth = conflictPlan.Resolve(new Dictionary<Guid, WordReviewDecision> { [conflict.Id] = WordReviewDecision.KeepBoth });
        Assert.Equal(2, keepBoth.RetainedVersions.Length);
        var useIncoming = conflictPlan.Resolve(new Dictionary<Guid, WordReviewDecision> { [conflict.Id] = WordReviewDecision.UseIncoming });
        Assert.Equal(3, useIncoming.Merged.Document.SectionBreaks[0].Columns!.Count);
        Assert.Equal(60, useIncoming.Merged.Document.Page.Top);
    }

    private static TextDocument Model()
    {
        var first = TextParagraph.Create("Chapter one.");
        var second = TextParagraph.Create("Chapter two.");
        return new TextDocument(Guid.NewGuid(), [first, second, TextParagraph.Create("Last paragraph.")], new PageSetup(610, 780, 54, 48, 54, 48))
        {
            Columns = new(2, 21),
            SectionBreaks = [new(first.Id, HeaderFooter: new(Header: new("Original header")))]
        };
    }

    private static void Apply(WorksSession word, TextSectionFormatEdit edit, string author = "Layout reviewer")
    {
        var snapshot = word.GetSnapshot();
        word.ApplyCommands(new ApplyRequest(word.DocumentId, snapshot.Revision, Guid.NewGuid(), "test",
            [edit with { RevisionAuthor = author, RevisionTime = Time }]));
    }

    private static async Task<MemoryStream> Save(WorksSession word, EngineFormat format)
    {
        var stream = new MemoryStream();
        await word.SaveCopyAsync(stream, format);
        stream.Position = 0;
        return stream;
    }

    private static XDocument ReadMain(MemoryStream stream)
    {
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        using var main = archive.GetEntry("word/document.xml")!.Open();
        return XDocument.Load(main);
    }
}
