using System.Collections.Immutable;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using Wml = DocumentFormat.OpenXml.Wordprocessing;

namespace Jalium.Works.Tests;

public sealed class TextNumberingTests
{
    [Fact]
    public async Task ImportsStyleBindingAndOverridesAndWritesEditableWordNumbering()
    {
        using var source = NativeListDocument();
        await using var imported = await WordSdk.OpenAsync(source, new WorksOpenOptions("lists.docx"));
        var document = WordSdk.GetDocument(imported);
        string[] expected = ["III)", "III.a)", "III.a.05", "III.a.06", "IV)", "IV.a)", "IV.a.07", "VI)", "V)"];
        Assert.Equal(expected, OrderedMarkers(document));
        Assert.Equal(1, document.Paragraphs[1].Numbering?.Level);
        Assert.Equal("Heading2", document.Paragraphs[1].Numbering?.ParagraphStyleId);
        Assert.Equal(54, document.Paragraphs[1].Numbering?.TextIndent);
        Assert.Equal(TextListAlignment.Right, TextNumbering.Resolve(document)[document.Paragraphs[0].Id].Alignment);
        Assert.DoesNotContain(imported.Compatibility, notice => notice.Code == "DOC-NUMBERING");
        imported.ApplyCommands(new(imported.DocumentId, imported.GetSnapshot().Revision, Guid.NewGuid(), "lists",
            [new SetPageSetup(document.Page with { Left = document.Page.Left + 10 })]));

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var copy = new MemoryStream();
            await imported.SaveCopyAsync(copy, format, allowLoss: true);
            if (format == EngineFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(copy.ToArray()), false);
                var part = Assert.IsType<NumberingDefinitionsPart>(package.MainDocumentPart?.NumberingDefinitionsPart);
                Assert.Empty(new OpenXmlValidator().Validate(part));
                Assert.Equal(2, part.Numbering!.Elements<DocumentFormat.OpenXml.Wordprocessing.NumberingInstance>().Count());
            }
            copy.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(copy, new WorksOpenOptions("copy" + DocumentStore.Extension(format)));
            var actual = WordSdk.GetDocument(reopened);
            Assert.Empty(reopened.Compatibility);
            Assert.Equal(expected, OrderedMarkers(actual));
            Assert.Equal(document.Lists.Select(list => list.Id), actual.Lists.Select(list => list.Id));
            Assert.Equal<TextListLevel>(document.ListStyles[0].Levels, actual.ListStyles[0].Levels);
            Assert.Equal(document.Paragraphs[1].Numbering, actual.Paragraphs[1].Numbering);
            Assert.Equal("Child", actual.Paragraphs[1].Text);
        }
    }

    [Fact]
    public async Task RecalculatesNumberingAfterInsertionDeletionUndoAndRestart()
    {
        var title = TextParagraph.Create("Plan");
        var style = TextListStyle.Create(TextListFormat.Decimal);
        var sequence = new TextListInstance(Guid.NewGuid(), style.Id, []);
        var first = TextParagraph.Create("Alpha") with { Numbering = new(sequence.Id, 0) };
        var child = TextParagraph.Create("Beta") with { Numbering = new(sequence.Id, 1) };
        var next = TextParagraph.Create("Gamma") with { Numbering = new(sequence.Id, 0) };
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [title, first, child, next], new PageSetup())
            { ListStyles = [style], Lists = [sequence] });
        Assert.Equal(new[] { "1.", "1.1.", "2." }, OrderedMarkers(WordSdk.GetDocument(session)));
        var inserted = TextParagraph.Create("New item") with { Numbering = new(sequence.Id, 0) };

        Commit(new ReplaceParagraphs([title, inserted, first, child, next]));
        Assert.Equal(new[] { "1.", "2.", "2.1.", "3." }, OrderedMarkers(WordSdk.GetDocument(session)));
        Commit(new ReplaceParagraphs([title, inserted, child, next]));
        Assert.Equal(new[] { "1.", "1.1.", "2." }, OrderedMarkers(WordSdk.GetDocument(session)));
        session.Undo();
        Assert.Equal(new[] { "1.", "2.", "2.1.", "3." }, OrderedMarkers(WordSdk.GetDocument(session)));

        var restart = new TextListInstance(Guid.NewGuid(), style.Id, [new(0, 5)]);
        Commit(new SetTextList(ImmutableDictionary<Guid, TextListAssignment?>.Empty.Add(next.Id, new(restart.Id, 0)), Instance: restart));
        Assert.Equal(new[] { "1.", "2.", "2.1.", "5." }, OrderedMarkers(WordSdk.GetDocument(session)));
        Commit(new SetTextList(ImmutableDictionary<Guid, TextListAssignment?>.Empty.Add(next.Id, new(sequence.Id, 0))));
        Assert.Equal(new[] { "1.", "2.", "2.1.", "3." }, OrderedMarkers(WordSdk.GetDocument(session)));
        var revision = session.GetSnapshot().Revision;
        Assert.Throws<WorksSdkException>(() => Commit(new SetTextList(ImmutableDictionary<Guid, TextListAssignment?>.Empty.Add(next.Id, new(sequence.Id, 9)))));
        Assert.Equal(revision, session.GetSnapshot().Revision);
        Assert.Equal("Gamma", WordSdk.GetDocument(session).Paragraphs[^1].Text);

        void Commit(DocumentEdit edit) => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "lists", [edit]));
    }

    [Fact]
    public async Task FixedPageAndPlainTextOutputUseResolvedNumbering()
    {
        var level = new TextListLevel(0, TextListFormat.Decimal, "Step-%1", Start: 8);
        var style = new TextListStyle(Guid.NewGuid(), [level]);
        var sequence = new TextListInstance(Guid.NewGuid(), style.Id, []);
        var first = TextParagraph.Create("Morning inspection") with { Numbering = new(sequence.Id, 0) };
        var second = TextParagraph.Create("Handover inspection") with { Numbering = new(sequence.Id, 0) };
        var document = new TextDocument(Guid.NewGuid(), [first, second], new PageSetup()) { ListStyles = [style], Lists = [sequence] };
        await using var model = WordSdk.FromDocument(document);
        var pdf = await DocumentOutput.RenderPdfAsync(model.GetSnapshot(), "Checklist");
        using var pages = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes);
        var words = pages.GetPage(1).GetWords().Select(word => word.Text).ToArray();
        Assert.Contains("Step-8", words);
        Assert.Contains("Step-9", words);
        using var png = new MemoryStream();
        var color = await model.RenderPagePngAsync(png, new PngPageOptions(Dpi: 96));
        Assert.Equal(1, color.PageNumber);
        Assert.True(png.Length > 800);
        using var text = new MemoryStream();
        Assert.Contains((await model.SaveCopyAsync(text, EngineFormat.Text, allowLoss: true)).Preview.Notices, notice => notice.Code == "EXPORT-TEXT");
        Assert.Contains("Step-8 Morning inspection", Encoding.UTF8.GetString(text.ToArray()));
    }

    [Theory]
    [InlineData(false, 94)]
    [InlineData(true, 116)]
    public async Task EditsOneListLevelAndPreservesNativeSpacingAndTabGeometry(bool ignoreHangingIndent, double firstLineX)
    {
        var levelLayout = new TextParagraphLayout(LeftIndent: 52, RightIndent: 8, FirstLineIndent: -40, SpaceBefore: 5, SpaceAfter: 8,
            LineSpacing: new(TextLineSpacingRule.Exact, 19))
        {
            Tabs = [new(72, TextTabAlignment.Clear), new(80, TextTabAlignment.Number), new(164, TextTabAlignment.Decimal, TextTabLeader.Dot)]
        };
        var root = new TextListLevel(0, TextListFormat.Decimal, "%1)");
        var detail = new TextListLevel(1, TextListFormat.Decimal, "%1-%2)") { Layout = levelLayout, ParagraphAlignment = ParagraphAlignment.Left };
        var style = new TextListStyle(Guid.NewGuid(), [root, detail]);
        var list = new TextListInstance(Guid.NewGuid(), style.Id, [new(1, Start: 4)]);
        var otherList = new TextListInstance(Guid.NewGuid(), style.Id, []);
        var title = TextParagraph.Create("Phase") with { Numbering = new(list.Id, 0) };
        var values = TextParagraph.Create("Tally\t2.70\nTally\t120.11") with { Numbering = new(list.Id, 1) };
        var peer = TextParagraph.Create("Balance") with { Numbering = new(list.Id, 1), Layout = new(RightIndent: 23) };
        var unrelated = TextParagraph.Create("Reference") with { Numbering = new(otherList.Id, 1) };
        var inCell = TextParagraph.Create("Cell") with { Numbering = new(list.Id, 1) };
        var table = new TextTable(Guid.NewGuid(), unrelated.Id, [240],
            [new TextTableRow(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [inCell])])]);
        var document = new TextDocument(Guid.NewGuid(), [title, values, peer, unrelated], new(380, 360, 36, 36, 36, 36))
        {
            ListStyles = [style], Lists = [list, otherList], Tables = [table],
            Styles = new([new("Normal", "Normal", Properties: new(Alignment: ParagraphAlignment.Center, SpaceBefore: 2)
                { ParagraphLayout = new(LeftIndent: 10) { Tabs = [new(72)] } })], "Normal")
        };
        await using var session = WordSdk.FromDocument(document);
        if (ignoreHangingIndent)
        {
            var snapshot = session.GetSnapshot();
            session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "numbering-tabs",
                [new SetTextDefaultTabWidth(null) { IgnoreHangingIndentForNumberingTab = true }]));
        }
        Assert.True(WordSdk.SetListLevelLayout(session, list.Id, 1, levelLayout with { LeftIndent = 58 }, ParagraphAlignment.Left).Changed);
        Assert.Equal(58, WordSdk.GetEffectiveParagraphLayout(session, inCell.Id).LeftIndent);
        Assert.Equal(23, WordSdk.GetEffectiveParagraphLayout(session, peer.Id).RightIndent);
        Assert.Equal(52, WordSdk.GetEffectiveParagraphLayout(session, unrelated.Id).LeftIndent);
        Assert.Equal(ParagraphAlignment.Left, WordSdk.InspectParagraphStyle(session, values.Id).EffectiveAlignment);
        Assert.Equal("1-4)", TextNumbering.Resolve(WordSdk.GetDocument(session))[values.Id].Text);
        Assert.True(WordSdk.SetListLevelLayout(session, list.Id, 1, null, restoreStyle: true).Changed);
        Assert.Equal(52, WordSdk.GetEffectiveParagraphLayout(session, values.Id).LeftIndent);
        Assert.Null(Assert.Single(WordSdk.GetDocument(session).Lists[0].Overrides).Definition);
        Assert.True(session.Undo());

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == EngineFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
                var nativeLists = package.MainDocumentPart!.NumberingDefinitionsPart!.Numbering!.Elements<Wml.NumberingInstance>().ToArray();
                var restart = Assert.Single(nativeLists[0].Elements<Wml.LevelOverride>(), item => item.LevelIndex?.Value == 1);
                Assert.Equal(4, restart.Level!.StartNumberingValue!.Val!.Value);
                Assert.Equal(4, restart.StartOverrideNumberingValue!.Val!.Value);
                Assert.NotEqual(nativeLists[0].AbstractNumId!.Val!.Value, nativeLists[1].AbstractNumId!.Val!.Value);
                Assert.Empty(nativeLists[1].Elements<Wml.LevelOverride>());
            }
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("level" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var model = WordSdk.GetDocument(reopened);
            Assert.Equal(ignoreHangingIndent, model.IgnoreHangingIndentForNumberingTab);
            Assert.All(model.Lists, item => Assert.Equal(Assert.Single(model.ListStyles).Id, item.StyleId));
            Assert.Equal(4, Assert.Single(model.Lists[0].Overrides, item => item.Level == 1).Start);
            Assert.Equal(values.Text, model.Paragraphs[1].Text);
            var effective = WordSdk.GetEffectiveParagraphLayout(reopened, values.Id);
            Assert.Equal(58, effective.LeftIndent);
            Assert.Equal(-40, effective.FirstLineIndent);
            Assert.Equal(5, effective.SpaceBefore);
            Assert.Equal(8, effective.SpaceAfter);
            Assert.Equal(levelLayout.LineSpacing, effective.LineSpacing);
            Assert.Equal(levelLayout.Tabs.AsEnumerable(), effective.Tabs.AsEnumerable());
            var markers = TextNumbering.Resolve(model);
            Assert.Equal("1-1)", markers[unrelated.Id].Text);
            Assert.Equal("1-6)", markers[inCell.Id].Text);

            var output = await DocumentOutput.RenderPdfAsync(reopened.GetSnapshot(), "Nested list");
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(output.Bytes);
            var page = pdf.GetPage(1);
            var tally = page.Letters.Where(letter => letter.Value == "T").ToArray();
            Assert.Equal(2, tally.Length);
            Assert.InRange(tally[0].StartBaseLine.X, firstLineX - .5, firstLineX + .5);
            Assert.InRange(tally[1].StartBaseLine.X, 93.5, 94.5);
            Assert.InRange(tally[0].StartBaseLine.Y - tally[1].StartBaseLine.Y, 18.7, 19.3);
            Assert.Equal(2, page.Letters.Count(letter => letter.Value == "." && letter.StartBaseLine.X is >= 199.5 and <= 200.5));
        }
    }

    private static string[] OrderedMarkers(TextDocument document)
    {
        var markers = TextNumbering.Resolve(document);
        return document.Paragraphs.SelectMany(paragraph => new[] { paragraph }.Concat(document.Tables.Where(table => table.AfterParagraphId == paragraph.Id)
                .SelectMany(table => table.Rows).SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs)))
            .Where(paragraph => markers.ContainsKey(paragraph.Id)).Select(paragraph => markers[paragraph.Id].Text).ToArray();
    }

    private static MemoryStream NativeListDocument()
    {
        var data = new MemoryStream();
        using (var package = WordprocessingDocument.Create(data, WordprocessingDocumentType.Document))
        {
            var main = package.AddMainDocumentPart();
            Feed(main, """
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
                  <w:p><w:pPr><w:numPr><w:ilvl w:val="0"/><w:numId w:val="7"/></w:numPr></w:pPr><w:r><w:t>First chapter</w:t></w:r></w:p>
                  <w:p><w:pPr><w:pStyle w:val="Heading2"/><w:ind w:left="1080" w:hanging="480"/></w:pPr><w:r><w:t>Child</w:t></w:r></w:p>
                  <w:tbl><w:tblPr/><w:tblGrid><w:gridCol w:w="3200"/></w:tblGrid>
                    <w:tr><w:tc><w:p><w:pPr><w:numPr><w:ilvl w:val="2"/><w:numId w:val="7"/></w:numPr></w:pPr><w:r><w:t>Cell</w:t></w:r></w:p></w:tc></w:tr>
                  </w:tbl>
                  <w:p><w:pPr><w:numPr><w:ilvl w:val="2"/><w:numId w:val="7"/></w:numPr></w:pPr><w:r><w:t>Another detail</w:t></w:r></w:p>
                  <w:p><w:pPr><w:numPr><w:ilvl w:val="0"/><w:numId w:val="7"/></w:numPr></w:pPr><w:r><w:t>Second chapter</w:t></w:r></w:p>
                  <w:p><w:pPr><w:pStyle w:val="Heading2"/></w:pPr><w:r><w:t>Child restarted</w:t></w:r></w:p>
                  <w:p><w:pPr><w:numPr><w:ilvl w:val="2"/><w:numId w:val="7"/></w:numPr></w:pPr><w:r><w:t>Detail continues</w:t></w:r></w:p>
                  <w:p><w:pPr><w:numPr><w:ilvl w:val="0"/><w:numId w:val="9"/></w:numPr></w:pPr><w:r><w:t>Independent sequence</w:t></w:r></w:p>
                  <w:p><w:pPr><w:numPr><w:ilvl w:val="0"/><w:numId w:val="7"/></w:numPr></w:pPr><w:r><w:t>Continued chapter</w:t></w:r></w:p>
                </w:body></w:document>
                """);
            Feed(main.AddNewPart<StyleDefinitionsPart>(), """
                <w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:style w:type="paragraph" w:styleId="Heading2"><w:name w:val="Heading 2"/><w:pPr>
                    <w:numPr><w:ilvl w:val="0"/><w:numId w:val="7"/></w:numPr>
                  </w:pPr></w:style>
                </w:styles>
                """);
            Feed(main.AddNewPart<NumberingDefinitionsPart>(), """
                <w:numbering xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:abstractNum w:abstractNumId="4">
                    <w:multiLevelType w:val="multilevel"/><w:name w:val="Chapter numbers"/>
                    <w:lvl w:ilvl="0"><w:start w:val="3"/><w:numFmt w:val="upperRoman"/><w:lvlText w:val="%1)"/><w:lvlJc w:val="right"/></w:lvl>
                    <w:lvl w:ilvl="1"><w:start w:val="1"/><w:numFmt w:val="lowerLetter"/><w:pStyle w:val="Heading2"/><w:lvlText w:val="%1.%2)"/></w:lvl>
                    <w:lvl w:ilvl="2"><w:start w:val="5"/><w:numFmt w:val="decimalZero"/><w:lvlRestart w:val="0"/><w:lvlText w:val="%1.%2.%3"/></w:lvl>
                  </w:abstractNum>
                  <w:num w:numId="7"><w:abstractNumId w:val="4"/></w:num>
                  <w:num w:numId="9"><w:abstractNumId w:val="4"/><w:lvlOverride w:ilvl="0"><w:startOverride w:val="6"/></w:lvlOverride></w:num>
                </w:numbering>
                """);
        }
        data.Position = 0;
        return data;

        static void Feed(OpenXmlPart part, string markup)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(markup));
            part.FeedData(stream);
        }
    }
}
