using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordCaptionTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    [Fact]
    public async Task NativeFieldsFollowMovedTableAndKeepPreciseBrokenLinkLocations()
    {
        var references = TextParagraph.Create("Label: | Details: | Page: ");
        var firstAnchor = TextParagraph.Create("First anchor");
        var secondAnchor = TextParagraph.Create("Second anchor");
        var pageStart = TextParagraph.Create("New page");
        var finalAnchor = TextParagraph.Create("Final anchor");
        var firstTable = Table(firstAnchor, "ALPHA source");
        var secondTable = Table(secondAnchor, "BETA source");
        var document = new TextDocument(Guid.NewGuid(), [references, firstAnchor, secondAnchor, pageStart, finalAnchor], new PageSetup())
        {
            Tables = [firstTable, secondTable], SectionBreaks = [new(pageStart.Id, PageNumberStart: 17)]
        };
        await using var session = WordSdk.FromDocument(document);
        await WordSdk.InsertCaptionAsync(session, firstTable.Id, "ALPHA caption");
        await WordSdk.InsertCaptionAsync(session, secondTable.Id, "BETA caption");
        var initial = WordSdk.GetCaptions(session);
        Assert.Equal(new[] { "表 1", "表 2" }, initial.Select(item => item.LabelAndNumber));
        var first = initial[0];

        await WordSdk.InsertCrossReferenceAsync(session, references.Id, references.Text.Length, first.Id, WordCrossReferenceKind.Page);
        await WordSdk.InsertCrossReferenceAsync(session, references.Id, references.Text.IndexOf(" | Page:", StringComparison.Ordinal), first.Id,
            WordCrossReferenceKind.FullCaption);
        await WordSdk.InsertCrossReferenceAsync(session, references.Id, "Label: ".Length, first.Id, WordCrossReferenceKind.LabelAndNumber);
        var before = WordSdk.GetFields(session).Where(item => item.ParagraphId == references.Id).ToArray();
        Assert.Equal(new[] { "表 1", "表 1  ALPHA caption", "1" }, before.Select(item => item.CachedResult));
        long priorRevision = session.GetSnapshot().Revision;
        await WordSdk.MoveCaptionedObjectAsync(session, first.Id, finalAnchor.Id);
        Assert.Equal(priorRevision + 1, session.GetSnapshot().Revision);
        var persisted = WordSdk.GetDocument(session);
        Assert.Equal(new[] { secondTable.Id, firstTable.Id }, WordSdk.GetCaptions(session).Select(item => item.ObjectId!.Value));
        Assert.Equal(first.ParagraphId, persisted.Tables.Single(table => table.Id == firstTable.Id).AfterParagraphId);
        var after = WordSdk.GetFields(session).Where(item => item.ParagraphId == references.Id).ToArray();
        Assert.Equal(before.Select(item => item.Field.Id), after.Select(item => item.Field.Id));
        Assert.Equal(new[] { "表 2", "表 2  ALPHA caption", "17" }, after.Select(item => item.CachedResult));
        Assert.Empty(WordSdk.GetReferenceIssues(session));
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);

        foreach (var format in new[] { Format.Docx, Format.Works })
        {
            using var saved = new MemoryStream();
            await session.SaveCopyAsync(saved, format);
            if (format == Format.Docx)
                ValidateDocx(saved.ToArray());
            saved.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(saved, new WorksOpenOptions("reopened" + DocumentStore.Extension(format)));
            Assert.Equal(WordSdk.GetCaptions(session).AsEnumerable(), WordSdk.GetCaptions(reopened).AsEnumerable());
            Assert.Empty(WordSdk.GetReferenceIssues(reopened));
            var restored = WordSdk.GetDocument(reopened).Paragraphs.Single(paragraph => paragraph.Id == references.Id);
            Assert.Equal(persisted.Paragraphs[0].Links.AsEnumerable(), restored.Links.AsEnumerable());
            Assert.Equal(after.Select(item => item.CachedResult), WordSdk.GetFields(reopened)
                .Where(item => item.ParagraphId == references.Id).Select(item => item.CachedResult));

            using var pdf = new MemoryStream();
            var artifact = await reopened.ExportAsync(pdf, "Cross-references");
            Assert.NotEmpty(await DocumentOutput.FindPdfAsync([.. artifact.Bytes], "ALPHA caption"));
            await WordSdk.DeleteCaptionAsync(reopened, first.Id);
            Assert.Contains(WordSdk.GetDocument(reopened).Tables, table => table.Id == firstTable.Id);
            var issues = WordSdk.GetReferenceIssues(reopened);
            Assert.Equal(after.Select(item => item.Field.Id), issues.Select(issue => issue.FieldId));
            Assert.All(issues, issue =>
            {
                Assert.Equal(references.Id, issue.ParagraphId);
                Assert.Equal(issue.Message, WordSdk.GetDocument(reopened).Paragraphs[0].Text.Substring(issue.Start, issue.Length));
            });
            Assert.Empty(WordSdk.GetDocument(reopened).Paragraphs[0].Links);
        }
    }

    [Fact]
    public async Task ExistingLabelBookmarksGrowWithCaptionRenumberAndTextEdits()
    {
        var target = TextParagraph.Create("Anchor");
        var reference = TextParagraph.Create("See ");
        var tables = Enumerable.Range(0, 10).Select(index => Table(target, $"table-{index}")).ToImmutableArray();
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [reference, target], new PageSetup()) { Tables = tables });
        await WordSdk.InsertCaptionAsync(session, tables[9].Id, "End");
        var last = Assert.Single(WordSdk.GetCaptions(session));
        await WordSdk.InsertCrossReferenceAsync(session, reference.Id, reference.Text.Length, last.Id, WordCrossReferenceKind.FullCaption);
        foreach (var table in tables.Take(9).Reverse()) await WordSdk.InsertCaptionAsync(session, table.Id, "");
        Assert.Equal("表 10  End", WordSdk.GetFields(session).Single(item => item.ParagraphId == reference.Id).CachedResult);
        var document = WordSdk.GetDocument(session);
        var paragraphs = document.Paragraphs.Select(paragraph => paragraph.Id == last.ParagraphId
            ? TextNavigation.ReplaceRuns(paragraph, [new TextRun(paragraph.Text + " revised")]) : paragraph).ToImmutableArray();
        session.ApplyCommands(new ApplyRequest(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test", [new ReplaceParagraphs(paragraphs)]));
        await WordSdk.UpdateFieldsAsync(session);
        Assert.Equal("表 10  End revised", WordSdk.GetFields(session).Single(item => item.ParagraphId == reference.Id).CachedResult);
    }

    [Fact]
    public async Task CaptionedFigureKeepsNativeObjectAndImageAcrossMoveAndReopen()
    {
        var asset = RasterAsset.Read(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/0i8AAAAASUVORK5CYII="));
        var image = new TextPicture(Guid.NewGuid(), asset.Id, 48, 36, AlternateText: "Beach monitor");
        var first = TextParagraph.Create("Original location");
        var second = TextParagraph.Create("New location");
        var date = TextParagraph.Create("Old date") with { Fields = [new(Guid.NewGuid(), 0, 8, new(" DATE ", Dirty: true))] };
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, date, second], new PageSetup()));
        session.ApplyCommands(new ApplyRequest(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test",
            [new SetParagraphPicture(first.Id, image, first.Text.Length, asset)]));
        await WordSdk.InsertCaptionAsync(session, image.Id, "Beach monitor");
        var caption = Assert.Single(WordSdk.GetCaptions(session));
        Assert.Equal("图 1", caption.LabelAndNumber);
        Assert.Equal(caption.ParagraphId, WordSdk.GetDocument(session).Paragraphs[1].Id);
        await WordSdk.MoveCaptionedObjectAsync(session, caption.Id, second.Id);
        Assert.Equal("Old date", WordSdk.GetFields(session).Single(field => field.ParagraphId == date.Id).CachedResult);
        Assert.DoesNotContain(WordSdk.GetDocument(session).Paragraphs[0].Runs, run => run.Picture is not null);
        Assert.Equal(second.Id, Assert.Single(WordSdk.GetCaptionObjects(session)).ParagraphId);

        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, Format.Docx);
        using (var word = WordprocessingDocument.Open(new MemoryStream(saved.ToArray()), false))
            Assert.Empty(new OpenXmlValidator().Validate(word));
        saved.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(saved, new WorksOpenOptions("figure.docx"));
        var restored = WordSdk.GetDocument(reopened);
        Assert.Equal(image.Id, Assert.Single(WordSdk.GetCaptions(reopened)).ObjectId);
        Assert.Equal(asset.Bytes.AsEnumerable(), restored.Assets[asset.Id].Bytes.AsEnumerable());
        Assert.Equal(caption.ParagraphId, restored.Paragraphs[^1].Id);
        Assert.Equal(image, restored.Paragraphs[^2].Runs.Last().Picture);
    }

    [Fact]
    public async Task NativeWordCaptionAndHyperlinkedReferenceAreCalculatedWithoutPrivateMetadata()
    {
        using var file = new MemoryStream();
        await using (var seed = WordSdk.Create()) await seed.SaveCopyAsync(file, Format.Docx);
        using (var zip = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true))
        {
            zip.GetEntry("jalium/identities.xml")!.Delete();
            using (var relationships = zip.GetEntry("_rels/.rels")!.Open())
            {
                var packageRelationships = XDocument.Load(relationships);
                packageRelationships.Root!.Elements().Single(node => (string?)node.Attribute("Id") == "rId2").Remove();
                relationships.Position = 0;
                relationships.SetLength(0);
                packageRelationships.Save(relationships);
            }
            using var input = zip.GetEntry("word/document.xml")!.Open();
            var xml = XDocument.Load(input);
            var original = xml.Descendants(W + "p").First();
            original.ReplaceWith(
                new XElement(W + "p",
                    new XElement(W + "pPr", new XElement(W + "pStyle", new XAttribute(W + "val", "Caption"))),
                    new XElement(W + "bookmarkStart", new XAttribute(W + "id", "15"), new XAttribute(W + "name", "_Ref1234")),
                    Run("Figure "), Simple(" SEQ Figure \\r 9 \\* ARABIC ", "1"),
                    new XElement(W + "bookmarkEnd", new XAttribute(W + "id", "15")), Run("  North")),
                new XElement(W + "p", Run("See "), Simple(@" REF _Ref1234 \h \* MERGEFORMAT ", "stale")));
            input.Position = 0;
            input.SetLength(0);
            xml.Save(input);
        }
        file.Position = 0;
        await using var opened = await WordSdk.OpenAsync(file, new WorksOpenOptions("Word-reference.docx"));
        Assert.Equal("Figure 1", Assert.Single(WordSdk.GetCaptions(opened)).LabelAndNumber);
        Assert.Equal("_Ref1234", Assert.Single(WordSdk.GetDocument(opened).Paragraphs[1].Links).Target);
        await WordSdk.UpdateFieldsAsync(opened);
        Assert.Equal("Figure 9", Assert.Single(WordSdk.GetCaptions(opened)).LabelAndNumber);
        Assert.Equal("See Figure 9", WordSdk.GetDocument(opened).Paragraphs[1].Text);
    }

    private static TextTable Table(TextParagraph anchor, string text)
        => new(Guid.NewGuid(), anchor.Id, [90], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [TextParagraph.Create(text)])])]);

    private static XElement Run(string value) => new(W + "r", new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), value));
    private static XElement Simple(string code, string cached) => new(W + "fldSimple", new XAttribute(W + "instr", code), Run(cached));

    private static void ValidateDocx(byte[] bytes)
    {
        using var file = WordprocessingDocument.Open(new MemoryStream(bytes), false);
        Assert.Empty(new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Office2013).Validate(file));
        using var zip = new ZipArchive(new MemoryStream(bytes));
        using var stream = zip.GetEntry("word/document.xml")!.Open();
        var markup = XDocument.Load(stream);
        var instructions = markup.Descendants(W + "instrText").Select(item => item.Value.Trim()).ToArray();
        Assert.Equal(2, instructions.Count(text => text.StartsWith(@"SEQ Table \* ARABIC", StringComparison.Ordinal)));
        Assert.Equal(2, instructions.Count(text => text.StartsWith("REF ", StringComparison.Ordinal) && text.EndsWith(@"\h", StringComparison.Ordinal)));
        Assert.Single(instructions, text => text.StartsWith("PAGEREF ", StringComparison.Ordinal) && text.EndsWith(@"\h", StringComparison.Ordinal));
        Assert.Equal(4, markup.Descendants(W + "bookmarkStart").Count());
        Assert.Equal(4, markup.Descendants(W + "bookmarkEnd").Count());
        Assert.Equal(2, markup.Descendants(W + "pStyle").Count(item => (string?)item.Attribute(W + "val") == "Caption"));
        Assert.Empty(markup.Descendants(W + "hyperlink"));
    }
}
