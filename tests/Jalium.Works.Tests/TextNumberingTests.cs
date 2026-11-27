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
