using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using PdfDocument = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordPaginationTests
{
    [Fact]
    public async Task DirectFalseAndInheritedRulesAndTrackedBreaksRoundTrip()
    {
        var one = TextParagraph.Create("Alpha Next") with { StyleId = "Editorial" };
        var two = TextParagraph.Create("Left Right");
        var document = Document(TextParagraph.Create("Preamble"), one, two) with
        {
            TrackTextRevisions = true,
            Styles = new([
                new("Normal", "Normal", Properties: new() { Pagination = new(KeepTogether: true) }),
                new("Editorial", "Editorial", "Normal", new() { Pagination = new(KeepWithNext: true, PageBreakBefore: true) })
            ], "Normal", new() { Pagination = new(WidowControl: false) })
        };
        await using var session = WordSdk.FromDocument(document);
        var direct = new TextParagraphPagination(KeepWithNext: false, PageBreakBefore: false);
        Assert.True(WordSdk.SetParagraphPagination(session, one.Id, direct).Changed);
        Assert.True(WordSdk.InsertPageBreak(session, one.Id, 6).Changed);
        Assert.True(WordSdk.InsertColumnBreak(session, two.Id, 5).Changed);
        Assert.True(session.Undo());
        Assert.Equal("Left Right", WordSdk.GetDocument(session).Paragraphs[2].Text);
        Assert.True(session.Redo());

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == EngineFormat.Docx)
            {
                using (var package = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false))
                    Assert.Empty(new OpenXmlValidator().Validate(package));
                stream.Position = 0;
                using var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true);
                var part = archive.GetEntry("word/document.xml")!;
                XDocument xml;
                using (var body = part.Open()) xml = XDocument.Load(body);
                var ns = xml.Root!.Name.Namespace;
                Assert.Equal(new[] { "page", "column" }, xml.Descendants(ns + "br").Select(item => (string?)item.Attribute(ns + "type")));
                Assert.Equal("0", (string?)Assert.Single(xml.Descendants(ns + "keepNext")).Attribute(ns + "val"));
                xml.Descendants(ns + "r").First().Add(new XElement(ns + "lastRenderedPageBreak"));
                part.Delete();
                using var editable = archive.CreateEntry("word/document.xml").Open();
                xml.Save(editable);
            }
            stream.Position = 0;
            await using var opened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("pagination" + DocumentStore.Extension(format)));
            Assert.Empty(opened.Compatibility);
            var loaded = WordSdk.GetDocument(opened);
            var first = loaded.Paragraphs[1];
            Assert.Equal("Alpha \vNext", first.Text);
            Assert.Equal("Left \fRight", loaded.Paragraphs[2].Text);
            Assert.Equal(direct, first.Pagination);
            Assert.Equal(2, loaded.Revisions.Length);
            Assert.Equal(new TextParagraphPagination(false, false, true, false), WordSdk.GetEffectiveParagraphPagination(opened, first.Id));
            var anchor = new WordLayoutAnchor(first.Id, 0);
            Assert.Equal(1, (await DocumentOutput.LocateWordAnchorsAsync(opened.GetSnapshot(), [anchor], default)).Locations[anchor].Page);
            Assert.True(WordSdk.SetParagraphPagination(opened, first.Id, null).Changed);
            Assert.Null(WordSdk.GetDocument(opened).Paragraphs[1].Pagination);
            Assert.Equal(new TextParagraphPagination(false, true, true, true), WordSdk.GetEffectiveParagraphPagination(opened, first.Id));
            Assert.Equal(2, (await DocumentOutput.LocateWordAnchorsAsync(opened.GetSnapshot(), [anchor], default)).Locations[anchor].Page);
        }
    }

    [Theory]
    [InlineData(3, null, false, 0)]
    [InlineData(3, false, false, 1)]
    [InlineData(1, true, false, 2)]
    [InlineData(1, false, false, 3)]
    [InlineData(2, false, true, 0)]
    public async Task WidowOrphanAndKeepTogetherUseAvailableLines(int occupied, bool? widowControl, bool keepTogether, int expectedOnFirstPage)
    {
        var filler = TextParagraph.Create(string.Join('\n', Enumerable.Repeat("FILLER", occupied)));
        var body = TextParagraph.Create("ALPHA\nBRAVO\nCHARLIE\nDELTA") with { Pagination = new(widowControl, KeepTogether: keepTogether) };
        await using var session = WordSdk.FromDocument(Document(filler, body));
        var anchors = LineStarts(body);
        var result = await DocumentOutput.LocateWordAnchorsAsync(session.GetSnapshot(), anchors, default);
        Assert.Equal(2, result.PageCount);
        Assert.Equal(Enumerable.Repeat(1, expectedOnFirstPage).Concat(Enumerable.Repeat(2, 4 - expectedOnFirstPage)),
            anchors.Select(anchor => result.Locations[anchor].Page));
    }

    [Fact]
    public async Task KeepChainCarriesACaptionAndTheFirstTableRow()
    {
        var filler = TextParagraph.Create("FIRST\nSECOND\nTHIRD");
        var lead = TextParagraph.Create("LINKED") with { Pagination = new(KeepWithNext: true) };
        var caption = TextParagraph.Create("CAPTION") with { Pagination = new(KeepWithNext: true) };
        var tableText = TextParagraph.Create("TABLELEAD");
        var table = new TextTable(Guid.NewGuid(), caption.Id, [120],
            [new TextTableRow(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [tableText])], Header: true)]);
        await using var session = WordSdk.FromDocument(Document(filler, lead, caption) with { Tables = [table] });
        var rendered = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Paragraph and table pagination");
        using var pdf = PdfDocument.Open(rendered.Bytes);
        Assert.Equal(2, pdf.NumberOfPages);
        Assert.Equal(new[] { "FIRST", "SECOND", "THIRD" }, pdf.GetPage(1).GetWords().Select(word => word.Text));
        Assert.Equal(new[] { "LINKED", "CAPTION", "TABLELEAD" }, pdf.GetPage(2).GetWords().Select(word => word.Text));
    }

    [Fact]
    public async Task ManualPageBreakSkipsRemainingColumnsAndFirstParagraphRuleSkipsTheInitialBlankPage()
    {
        var body = TextParagraph.Create("LEFT\vNEWPAGE\fRIGHT") with { Pagination = new(PageBreakBefore: true, KeepTogether: true) };
        var next = TextParagraph.Create("NEXT") with { Pagination = new(PageBreakBefore: true) };
        var document = Document(body, next) with { Columns = new(2, 24) };
        await using var session = WordSdk.FromDocument(document);
        var rendered = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Manual pagination");
        using var pdf = PdfDocument.Open(rendered.Bytes);
        Assert.Equal(3, pdf.NumberOfPages);
        var firstPage = Assert.Single(pdf.GetPage(1).GetWords());
        Assert.Equal("LEFT", firstPage.Text);
        var second = pdf.GetPage(2).GetWords().ToDictionary(word => word.Text);
        Assert.Equal(2, second.Count);
        Assert.InRange(second["NEWPAGE"].BoundingBox.Left - firstPage.BoundingBox.Left, -1, 1);
        Assert.True(second["RIGHT"].BoundingBox.Left - firstPage.BoundingBox.Left > 100);
        Assert.Equal("NEXT", Assert.Single(pdf.GetPage(3).GetWords()).Text);
    }

    [Fact]
    public async Task OverlongParagraphWithFloatsAndFootnotesReflowsWithoutDroppingText()
    {
        var filler = TextParagraph.Create("FIRST\nSECOND\nTHIRD");
        var words = Enumerable.Range(0, 36).Select(number => $"ITEM{number:D2}").ToArray();
        var body = TextParagraph.Create(string.Join('\n', words)) with { Pagination = new(KeepWithNext: true, KeepTogether: true) };
        var tail = TextParagraph.Create("TAIL");
        var figure = new TextFigure(body.Id, new(HorizontalAlignment: TextPictureAlignment.End, Wrap: TextPictureWrap.Square),
            new TextFigureNode(Guid.NewGuid(), TextFigureKind.Rectangle, new(0, 0, 33, 26), Fill: "#226349"));
        var note = new TextNote(Guid.NewGuid(), TextNoteKind.Footnote, body.Id, body.Text.IndexOf("ITEM09", StringComparison.Ordinal) + 6, "FOOTNOTEENTRY");
        var document = Document(filler, body, tail) with
        {
            Columns = new TextColumnLayout(2) { CustomColumns = [new(164, 16), new(120)] }, Figures = [figure], Notes = [note]
        };
        await using var session = WordSdk.FromDocument(document);
        var first = session.GetSnapshot();
        int firstCount = await Verify(first, words);
        var prefix = new string('\n', 10);
        var edit = new ReviseText(body.Id, 0, 0, [new TextRun(prefix)], "Pagination test", DateTimeOffset.UtcNow, Guid.NewGuid());
        Assert.True(session.ApplyCommands(new(session.DocumentId, first.Revision, Guid.NewGuid(), "pagination test", [edit])).Changed);
        Assert.True(await Verify(session.GetSnapshot(), words) > firstCount);

        async Task<int> Verify(DocumentSnapshot snapshot, string[] expected)
        {
            var layout = await DocumentOutput.LocateWordFiguresAsync(snapshot);
            Assert.Single(layout.Placements, placement => placement.Figure == figure);
            var rendered = await DocumentOutput.RenderPdfAsync(snapshot, "Overlong paragraph pagination");
            Assert.Equal(layout.PageCount, rendered.PageCount);
            using var pdf = PdfDocument.Open(rendered.Bytes);
            var pages = pdf.GetPages().ToArray();
            var text = pages.SelectMany(page => page.GetWords()).Select(word => word.Text).ToArray();
            string sourceOrder = string.Concat(pages.SelectMany(page => page.Letters).Select(letter => letter.Value));
            Assert.Equal(expected, Regex.Matches(sourceOrder, @"ITEM[0-9]{2}").Select(match => match.Value));
            Assert.Single(text, word => word == "FOOTNOTEENTRY");
            Assert.Single(text, word => word == "TAIL");
            return rendered.PageCount;
        }
    }

    private static TextDocument Document(params TextParagraph[] paragraphs) => new(Guid.NewGuid(), [.. paragraphs], new(348, 176, 24, 24, 24, 24))
    {
        Styles = new([new("Normal", "Normal")], "Normal", new(SpaceBefore: 0, SpaceAfter: 0)),
        DocumentGrid = new(LinePitch: 32)
    };

    private static WordLayoutAnchor[] LineStarts(TextParagraph paragraph) => [new(paragraph.Id, 0),
        .. paragraph.Text.Select((character, index) => (character, index)).Where(item => item.character == '\n')
            .Select(item => new WordLayoutAnchor(paragraph.Id, item.index + 1))];
}
