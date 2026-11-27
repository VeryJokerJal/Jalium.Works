using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordNoteTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    [Fact]
    public async Task NativeNotesKeepIdentityNumberingFieldsCommentsAndTableAnchors()
    {
        var first = TextParagraph.Create("Prefix 1 linked phrase.") with
        {
            Fields = [new TextField(Guid.NewGuid(), 7, 1, new TextFieldDefinition(" PAGE ", Locked: true))],
            Links = [new ParagraphLink(Guid.NewGuid(), 9, 6, TextLinkKind.External, "https://example.test")]
        };
        var next = TextParagraph.Create("Second section");
        var cell = TextParagraph.Create("Table reference");
        var table = new TextTable(Guid.NewGuid(), first.Id, [160], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [cell])])]);
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, next], new PageSetup())
        {
            SectionBreaks = [new(first.Id)], Tables = [table]
        });
        WordSdk.SetNoteSettings(session, new(new(TextNoteRestart.EachSection, Start: 3), new(Format: TextListFormat.LowerRoman)));
        Guid comment = WordSdk.AddComment(session, first.Id, 9, 6, "Reviewer", "A comment near the notes.");
        Guid foot = WordSdk.AddNote(session, TextNoteKind.Footnote, first.Id, 7, "First line\nSecond\tline");
        Guid end = WordSdk.AddNote(session, TextNoteKind.Endnote, first.Id, 14, "End of the document");
        Guid secondFoot = WordSdk.AddNote(session, TextNoteKind.Footnote, cell.Id, 5, "Table footnote text");
        Guid thirdFoot = WordSdk.AddNote(session, TextNoteKind.Footnote, next.Id, next.Text.Length, "Next footnote text");
        Assert.Equal(new[] { "3", "i", "3", "4" }, WordSdk.GetNotes(session).Select(entry => entry.Label));
        using var docx = new MemoryStream();
        await session.SaveCopyAsync(docx, EngineFormat.Docx);
        using (var native = WordprocessingDocument.Open(new MemoryStream(docx.ToArray()), false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(native).Select(error => error.Description));
        using (var zip = new ZipArchive(docx, ZipArchiveMode.Read, leaveOpen: true))
        {
            Assert.Equal(3, Open(zip, "word/document.xml").Descendants(W + "footnoteReference").Count());
            Assert.Single(Open(zip, "word/document.xml").Descendants(W + "endnoteReference"));
            Assert.Single(Open(zip, "word/footnotes.xml").Descendants(W + "continuationSeparator"));
            Assert.Equal("eachSect", Open(zip, "word/settings.xml").Element(W + "footnotePr")?.Element(W + "numRestart")?.Attribute(W + "val")?.Value);
        }
        docx.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(docx, new WorksOpenOptions("notes.docx"));
        Assert.Empty(reopened.Compatibility);
        Assert.Equal(WordSdk.GetNotes(session).ToArray(), WordSdk.GetNotes(reopened).ToArray());
        Assert.Equal(" PAGE ", Assert.Single(WordSdk.GetDocument(reopened).Paragraphs[0].Fields).Definition.Code);
        Assert.Equal(comment, Assert.Single(WordSdk.GetDocument(reopened).CommentThreads).Id);
        Assert.Equal(9, Assert.Single(WordSdk.GetDocument(reopened).Paragraphs[0].Links).Start);
        Assert.Equal(1, (await WordSdk.LocateNoteAsync(reopened, foot))?.NotePage);
        var locatedTable = Assert.IsType<WordNoteLocation>(await WordSdk.LocateNoteAsync(reopened, secondFoot));
        Assert.Equal(2, locatedTable.ReferencePage);
        Assert.Equal(2, locatedTable.NotePage);
        Assert.Equal(2, (await WordSdk.LocateNoteAsync(reopened, thirdFoot))?.NotePage);
        Assert.Equal(3, (await WordSdk.LocateNoteAsync(reopened, end))?.NotePage);

        WordSdk.UpdateNote(reopened, secondFoot, "Edited after opening a native file");
        WordSdk.DeleteNote(reopened, thirdFoot);
        using var saved = new MemoryStream();
        await reopened.SaveCopyAsync(saved, EngineFormat.Docx);
        saved.Position = 0;
        await using var rewritten = await WordSdk.OpenAsync(saved, new WorksOpenOptions("edited.docx"));
        Assert.Equal("Edited after opening a native file", WordSdk.GetNotes(rewritten).Single(item => item.Note.Id == secondFoot).Note.Body);
        Assert.DoesNotContain(WordSdk.GetNotes(rewritten), entry => entry.Note.Id == thirdFoot);
    }

    [Fact]
    public async Task LongNotesContinueAfterTheirReferencePageAndKeepBidirectionalPdfLinks()
    {
        string text = string.Join('\n', Enumerable.Repeat("body line", 12));
        var paragraph = TextParagraph.Create(text);
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new(230, 240, 30, 25, 30, 25)));
        Guid foot = WordSdk.AddNote(session, TextNoteKind.Footnote, paragraph.Id, text.Length, string.Join('\n', Enumerable.Repeat("footnote explanation", 42)));
        Guid end = WordSdk.AddNote(session, TextNoteKind.Endnote, paragraph.Id, 1, "endnote content");
        var footLocation = Assert.IsType<WordNoteLocation>(await WordSdk.LocateNoteAsync(session, foot));
        var endLocation = Assert.IsType<WordNoteLocation>(await WordSdk.LocateNoteAsync(session, end));
        Assert.True(footLocation.ReferencePage > 1);
        Assert.Equal(footLocation.ReferencePage, footLocation.NotePage);
        Assert.True(footLocation.NoteTop > footLocation.ReferenceTop);
        Assert.True(endLocation.NotePage >= footLocation.ReferencePage + 2);

        var artifact = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Footnote links");
        Assert.Equal(endLocation.NotePage, artifact.PageCount);
        string pdf = Encoding.Latin1.GetString(artifact.Bytes);
        Assert.Contains($"note-source-{foot:N}", pdf);
        Assert.Contains($"note-body-{foot:N}", pdf);
        Assert.Contains("/Subtype /Link", pdf);

        using var png = new MemoryStream();
        var receipt = await session.RenderPagePngAsync(png, new PngPageOptions(PageNumber: footLocation.NotePage + 1, Dpi: 72));
        Assert.Equal(footLocation.NotePage + 1, receipt.PageNumber);
    }

    [Fact]
    public async Task TextEditsPreserveOrRemoveAnchorsAndRenumberWithUndo()
    {
        var paragraph = TextParagraph.Create("Original body text");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        Guid first = WordSdk.AddNote(session, TextNoteKind.Footnote, paragraph.Id, 2, "first");
        Guid other = WordSdk.AddNote(session, TextNoteKind.Footnote, paragraph.Id, 14, "second");
        Change("New Original body text");
        Assert.Equal(6, WordSdk.GetNotes(session)[0].Note.Offset);
        Change("New body text");
        var kept = Assert.Single(WordSdk.GetNotes(session));
        Assert.Equal(other, kept.Note.Id);
        Assert.Equal("1", kept.Label);
        Assert.True(session.Undo());
        Assert.Equal(new[] { first, other }, WordSdk.GetNotes(session).Select(entry => entry.Note.Id));
        Assert.Equal(new[] { "1", "2" }, WordSdk.GetNotes(session).Select(entry => entry.Label));

        void Change(string text) => session.ApplyCommands(new ApplyRequest(session.DocumentId, session.GetSnapshot().Revision,
            Guid.NewGuid(), "test", [new ReplaceParagraphs([paragraph with { Runs = [new TextRun(text)] }])]));
    }

    private static XElement Open(ZipArchive archive, string path)
    {
        using var part = archive.GetEntry(path)!.Open();
        return XElement.Load(part);
    }
}
