using System.Collections.Immutable;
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

public sealed class WordStructureRevisionTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly DateTimeOffset Time = new(2026, 9, 15, 10, 7, 0, TimeSpan.Zero);

    [Fact]
    public async Task NativeAndWorksCopiesRetainIndependentRowsAndParagraphFormatting()
    {
        var (document, paragraph, table) = Model("Header", "Remove first", "Remove second", "Last");
        await using var word = WordSdk.FromDocument(document);
        WordSdk.SetRevisionTracking(word, true);
        Format(word, paragraph.Id, 42, "Layout editor");
        WordSdk.ReviseText(word, paragraph.Id, 0, 0, [new("New ")], "Writer", Time);
        WordSdk.DeleteTableRow(word, table.Id, 1);
        WordSdk.DeleteTableRow(word, table.Id, 1);
        WordSdk.InsertTableRow(word, table.Id, 1);
        WordSdk.SetTableCellText(word, table.Id, new(1, 0), "Inserted");
        Assert.Equal(new[] { "Header", "Inserted", "Last" }, Labels(WordSdk.GetDocument(word)));

        using var docx = await Save(word, EngineFormat.Docx);
        using (var package = WordprocessingDocument.Open(new MemoryStream(docx.ToArray()), false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(package).Select(error => error.Description));
        using (var archive = new ZipArchive(docx, ZipArchiveMode.Read, leaveOpen: true))
        {
            using var main = archive.GetEntry("word/document.xml")!.Open();
            var xml = XDocument.Load(main);
            var old = Assert.Single(xml.Descendants(W + "pPrChange")).Element(W + "pPr")!;
            Assert.Equal("240", (string?)old.Element(W + "ind")?.Attribute(W + "left"));
            Assert.Equal(new[] { "Header", "Remove first", "Remove second", "Inserted", "Last" },
                xml.Descendants(W + "tr").Select(row => row.Element(W + "tc")!.Value));
            Assert.Equal(2, xml.Descendants(W + "trPr").Elements(W + "del").Count());
            Assert.Single(xml.Descendants(W + "trPr").Elements(W + "ins"));
        }

        docx.Position = 0;
        await using var native = await WordSdk.OpenAsync(docx, new WorksOpenOptions("structure.docx"));
        var marked = WordSdk.GetStructureRevisions(native);
        Assert.Equal(WordSdk.GetStructureRevisions(word).Select(item => item.Id).Order(), marked.Select(item => item.Id).Order());
        var inserted = Assert.Single(marked.OfType<TextTableRowRevision>(), item => item.Removed is null);
        var restored = marked.OfType<TextTableRowRevision>().Where(item => item.Removed is not null).OrderBy(item => item.RemovedIndex).ToArray();
        Assert.Equal(new int?[] { 1, 2 }, restored.Select(item => item.RemovedIndex));
        Assert.Equal("Layout editor", Assert.Single(marked.OfType<TextParagraphFormatRevision>()).Author);
        Assert.Equal(1, (await WordSdk.LocateStructureRevisionAsync(native, restored[0].Id))!.PageNumber);

        var snapshot = native.GetSnapshot();
        Assert.IsType<EditConflictException>(Assert.Throws<WorksSdkException>(() =>
            WordSdk.ReviewRevisions(native, [inserted.Id, Guid.NewGuid()], accept: false)).InnerException);
        Assert.Same(snapshot.Document, native.GetSnapshot().Document);
        WordSdk.ReviewRevisions(native, [restored[1].Id], accept: false);
        Assert.Equal(new[] { "Header", "Remove second", "Inserted", "Last" }, Labels(WordSdk.GetDocument(native)));
        WordSdk.ReviewRevisions(native, [inserted.Id, restored[0].Id], accept: false);
        Assert.Equal(Labels(document), Labels(WordSdk.GetDocument(native)));
        Assert.DoesNotContain(WordSdk.GetRevisions(native), item => item.ParagraphId != paragraph.Id);
        Assert.True(native.Undo());
        Assert.True(native.Undo());
        Assert.Equal(new[] { "Header", "Inserted", "Last" }, Labels(WordSdk.GetDocument(native)));

        using var jwork = await Save(native, EngineFormat.Works);
        await using var internalCopy = await WordSdk.OpenAsync(jwork, new WorksOpenOptions("structure.jwork"));
        var ids = AllIds(internalCopy);
        WordSdk.ReviewRevisions(internalCopy, ids, accept: false);
        var rejected = WordSdk.GetDocument(internalCopy);
        Assert.Equal(Labels(document), Labels(rejected));
        var sentence = Assert.Single(rejected.Paragraphs);
        Assert.Equal(paragraph.Text, sentence.Text);
        Assert.Equal(12, sentence.Layout!.LeftIndent);
        Assert.Equal(ParagraphAlignment.Left, sentence.Alignment);
        Assert.Empty(rejected.StructureRevisions);
        Assert.True(internalCopy.Undo());
        WordSdk.ReviewRevisions(internalCopy, ids, accept: true);
        Assert.Equal(new[] { "Header", "Inserted", "Last" }, Labels(WordSdk.GetDocument(internalCopy)));
        Assert.Equal(42, WordSdk.GetDocument(internalCopy).Paragraphs[0].Layout!.LeftIndent);
        Assert.Empty(WordSdk.GetRevisions(internalCopy));
    }

    [Fact]
    public async Task ComparingTwoVersionsProducesReviewableLayoutAndRowDifferences()
    {
        var (original, paragraph, table) = Model("Before", "Removed", "Retained");
        var added = Row("Added");
        var revised = original with
        {
            Paragraphs = [paragraph with { Alignment = ParagraphAlignment.Center, Layout = new(30, SpaceAfter: 16) }],
            Tables = [table with { Rows = [table.Rows[0], table.Rows[2], added] }]
        };
        await using var oldVersion = WordSdk.FromDocument(original);
        await using var newVersion = WordSdk.FromDocument(revised);
        var result = WordSdk.CompareVersions(oldVersion, newVersion, new(IncomingAuthor: "Version reviewer", At: Time));
        var tracked = result.Changes.Where(item => item.HasRevision).ToArray();
        Assert.Equal(3, tracked.Length);
        Assert.Contains(tracked, item => item.Part == WordReviewPart.ParagraphFormat);
        Assert.Contains(tracked, item => item is { Part: WordReviewPart.TableStructure, Kind: DocumentChangeKind.Removed });
        Assert.Contains(tracked, item => item is { Part: WordReviewPart.TableStructure, Kind: DocumentChangeKind.Added });
        await using var review = result.Review.Open();
        Assert.All(WordSdk.GetStructureRevisions(review), item => Assert.Equal("Version reviewer", item.Author));
        WordSdk.ReviewRevisions(review, AllIds(review), accept: false);
        Assert.Equal(Labels(original), Labels(WordSdk.GetDocument(review)));
        Assert.Equal(paragraph.Layout, WordSdk.GetDocument(review).Paragraphs[0].Layout);
        Assert.Equal(Labels(revised), Labels(WordSdk.GetDocument(newVersion)));
    }

    [Fact]
    public async Task WordRowDeletionRestoresTextWrappedInCompanionDeletionMarks()
    {
        var (document, _, table) = Model("Header", "Remove", "Keep");
        await using var original = WordSdk.FromDocument(document);
        WordSdk.SetRevisionTracking(original, true);
        WordSdk.DeleteTableRow(original, table.Id, 1);
        using var file = await Save(original, EngineFormat.Docx);
        using (var zip = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = zip.GetEntry("word/document.xml")!;
            XDocument xml;
            using (var stream = entry.Open()) xml = XDocument.Load(stream);
            var deletion = Assert.Single(xml.Descendants(W + "trPr").Elements(W + "del"));
            int next = 100;
            foreach (var paragraph in deletion.Parent!.Parent!.Descendants(W + "p"))
            {
                var properties = new XElement(W + "pPr", new XElement(W + "rPr", Companion()));
                var runs = paragraph.Elements(W + "r").ToArray();
                var text = new XElement(W + "del", Companion().Attributes(), runs);
                foreach (var value in text.Descendants(W + "t")) value.Name = W + "delText";
                paragraph.ReplaceNodes(properties, text.HasElements ? text : null);
            }
            entry.Delete();
            using var updated = zip.CreateEntry("word/document.xml").Open();
            xml.Save(updated);

            XElement Companion()
            {
                var copy = new XElement(deletion);
                copy.SetAttributeValue(W + "id", next++);
                return copy;
            }
        }
        file.Position = 0;
        await using var word = await WordSdk.OpenAsync(file, new WorksOpenOptions("word-deletion.docx"));
        Assert.DoesNotContain(word.Compatibility, item => item.Code == "DOC-REVISION");
        Assert.Empty(WordSdk.GetRevisions(word));
        var mark = Assert.IsType<TextTableRowRevision>(Assert.Single(WordSdk.GetStructureRevisions(word)));
        Assert.Equal("Remove", mark.Removed!.Cells[0].Paragraphs[0].Text);
        Assert.Equal(new[] { "Header", "Keep" }, Labels(WordSdk.GetDocument(word)));
        WordSdk.ReviewRevisions(word, [mark.Id], accept: false);
        Assert.Equal(Labels(document), Labels(WordSdk.GetDocument(word)));
    }

    [Fact]
    public async Task MergingReviewedVersionsRetainsTheAuthorsOfParagraphAndTableChanges()
    {
        var (document, paragraph, table) = Model("First", "Remove", "Last");
        await using var baseline = WordSdk.FromDocument(document);
        await using var current = WordSdk.FromDocument(document);
        await using var incoming = WordSdk.FromDocument(document);
        WordSdk.SetRevisionTracking(current, true);
        Format(current, paragraph.Id, 32, "One reviewer");
        WordSdk.SetRevisionTracking(incoming, true);
        WordSdk.DeleteTableRow(incoming, table.Id, 1);
        var row = Assert.Single(WordSdk.GetStructureRevisions(incoming));
        var plan = WordSdk.PrepareVersionMerge(baseline, current, incoming);
        Assert.Empty(plan.Conflicts);
        await using var reviewed = plan.Resolve().Merged.Open();
        var revisions = WordSdk.GetStructureRevisions(reviewed);
        Assert.Equal(row.Id, Assert.Single(revisions.OfType<TextTableRowRevision>()).Id);
        Assert.Equal("One reviewer", Assert.Single(revisions.OfType<TextParagraphFormatRevision>()).Author);
        WordSdk.ReviewRevisions(reviewed, AllIds(reviewed), accept: false);
        Assert.Equal(Labels(document), Labels(WordSdk.GetDocument(reviewed)));
        Assert.Equal(12, WordSdk.GetDocument(reviewed).Paragraphs[0].Layout!.LeftIndent);
    }

    private static void Format(WorksSession session, Guid paragraph, double indent, string author)
    {
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), author,
            [new SetTextParagraphLayout(paragraph, new(indent, SpaceAfter: 9), ParagraphAlignment.Center)
                { RevisionAuthor = author, RevisionTime = Time }]));
    }

    private static (TextDocument Document, TextParagraph Paragraph, TextTable Table) Model(params string[] labels)
    {
        var paragraph = TextParagraph.Create("Layout example") with { Layout = new(12, SpaceAfter: 9) };
        var table = new TextTable(Guid.NewGuid(), paragraph.Id, [110, 110], [.. labels.Select(Row)]);
        return (new TextDocument(Guid.NewGuid(), [paragraph], new()) { Tables = [table] }, paragraph, table);
    }

    private static TextTableRow Row(string label) => new(Guid.NewGuid(),
        [new(Guid.NewGuid(), [TextParagraph.Create(label)]), TextTableCell.Create()]);

    private static string[] Labels(TextDocument document) => [.. document.Tables[0].Rows.Select(row => row.Cells[0].Paragraphs[0].Text)];
    private static ImmutableArray<Guid> AllIds(WorksSession session) =>
        [.. WordSdk.GetRevisions(session).Select(item => item.Id), .. WordSdk.GetStructureRevisions(session).Select(item => item.Id)];

    private static async Task<MemoryStream> Save(WorksSession session, EngineFormat format)
    {
        var output = new MemoryStream();
        await session.SaveCopyAsync(output, format);
        output.Position = 0;
        return output;
    }
}
