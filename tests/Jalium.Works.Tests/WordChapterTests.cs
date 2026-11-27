using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordChapterTests
{
    [Fact]
    public async Task ChapterMoveKeepsNativeAnchorsAndRetainsShiftedHeadingLevels()
    {
        var preface = TextParagraph.Create("Preface");
        var north = TextParagraph.Create("North", ParagraphRole.Heading);
        var child = TextParagraph.Create("North detail", ParagraphRole.Subheading);
        var bookmark = new ParagraphBookmark(Guid.NewGuid(), "NorthEvidence", 0, 5);
        var body = TextParagraph.Create("Proof north") with { Bookmarks = [bookmark] };
        var south = TextParagraph.Create("South", ParagraphRole.Heading);
        var southBody = TextParagraph.Create("Proof south") with
        {
            Links = [new(Guid.NewGuid(), 0, 5, TextLinkKind.Bookmark, bookmark.Name)]
        };
        var cell = TextParagraph.Create("North table evidence");
        var table = new TextTable(Guid.NewGuid(), body.Id, [105], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [cell])])]);
        var asset = RasterAsset.Read(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/0i8AAAAASUVORK5CYII="));
        var picture = new TextPicture(Guid.NewGuid(), asset.Id, 42, 36, AlternateText: "North evidence image");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(),
            [preface, north, child, body, south, southBody], new PageSetup()) { Tables = [table] });
        session.ApplyCommands(new ApplyRequest(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests",
            [new SetParagraphPicture(body.Id, picture, body.Text.Length, asset)]));
        var bodyNote = WordSdk.AddNote(session, TextNoteKind.Footnote, body.Id, 5, "North body footnote");
        var tableNote = WordSdk.AddNote(session, TextNoteKind.Footnote, cell.Id, 5, "Table footnote");
        var southNote = WordSdk.AddNote(session, TextNoteKind.Footnote, southBody.Id, 5, "South footnote");
        var source = session.GetSnapshot();
        Assert.Equal(new[] { north.Id, child.Id, south.Id }, WordSdk.GetChapters(session).Select(item => item.HeadingId));
        Assert.Equal(new[] { bodyNote, tableNote, southNote }, WordSdk.GetNotes(session).Select(item => item.Note.Id));

        var moved = await WordSdk.MoveChapterAsync(session, north.Id, south.Id, before: false);
        Assert.Equal(source.Revision + 1, moved.Revision);
        var document = WordSdk.GetDocument(session);
        Assert.Equal(new[] { preface.Id, south.Id, southBody.Id, north.Id, child.Id, body.Id },
            document.Paragraphs.Select(paragraph => paragraph.Id));
        Assert.Equal(new[] { southNote, bodyNote, tableNote }, WordSdk.GetNotes(session).Select(item => item.Note.Id));
        Assert.Equal(new[] { north.Id, child.Id, south.Id }, WordSdk.GetChapters(session, source.Revision).Select(item => item.HeadingId));
        Assert.Equal(moved.Revision, (await WordSdk.MoveChapterAsync(session, north.Id, south.Id, before: false)).Revision);

        await WordSdk.SetChapterLevelAsync(session, north.Id, 2);
        var levels = WordSdk.GetChapters(session);
        Assert.Equal(new[] { 1, 2, 3 }, levels.Select(item => item.Level));
        Assert.Equal(new Guid?[] { null, south.Id, north.Id }, levels.Select(item => item.ParentHeadingId));
        Assert.Equal(new[] { 5, 3, 2 }, levels.Select(item => item.ParagraphCount));

        foreach (var format in new[] { Format.Docx, Format.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == Format.Docx) VerifyNativeOutline(stream.ToArray());
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("outline" + DocumentStore.Extension(format)));
            Assert.Equal(levels.AsEnumerable(), WordSdk.GetChapters(reopened).AsEnumerable());
            var restored = WordSdk.GetDocument(reopened);
            var restoredBody = Assert.Single(restored.Paragraphs, paragraph => paragraph.Id == body.Id);
            var restoredTable = Assert.Single(restored.Tables);
            Assert.Equal(body.Id, restoredTable.AfterParagraphId);
            Assert.Equal(table.Id, restoredTable.Id);
            Assert.Equal(cell.Id, restoredTable.Rows[0].Cells[0].Paragraphs[0].Id);
            Assert.Equal(picture, restoredBody.Runs.Last().Picture);
            Assert.Equal(asset.Bytes.AsEnumerable(), restored.Assets[asset.Id].Bytes.AsEnumerable());
            Assert.Equal(bookmark, Assert.Single(restoredBody.Bookmarks));
            Assert.Equal(bookmark.Name, Assert.Single(restored.Paragraphs[2].Links).Target);
            var notes = WordSdk.GetNotes(reopened);
            Assert.Equal(new[] { southNote, bodyNote, tableNote }, notes.Select(item => item.Note.Id));
            Assert.Equal(new[] { southBody.Id, body.Id, cell.Id }, notes.Select(item => item.Note.ParagraphId));
        }
        Assert.True(session.Undo());
        Assert.Equal(new[] { 1, 1, 2 }, WordSdk.GetChapters(session).Select(chapter => chapter.Level));
        Assert.True(session.Undo());
        Assert.Equal(new[] { north.Id, child.Id, south.Id }, WordSdk.GetChapters(session).Select(chapter => chapter.HeadingId));
        Assert.True(session.Redo());
        Assert.Equal(new[] { south.Id, north.Id, child.Id }, WordSdk.GetChapters(session).Select(chapter => chapter.HeadingId));
    }

    [Fact]
    public async Task InvalidTargetsAndDeepLevelsLeaveTheSourceRevisionUnchanged()
    {
        var heading = TextParagraph.Create("Root", ParagraphRole.Heading);
        var deep = TextParagraph.Create("Deep", ParagraphRole.Subheading) with { OutlineLevel = 9 };
        var tail = TextParagraph.Create("Next", ParagraphRole.Heading);
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [heading, deep, tail], new PageSetup()));
        var revision = session.GetSnapshot().Revision;
        await Assert.ThrowsAsync<InvalidOperationException>(() => WordSdk.MoveChapterAsync(session, heading.Id, deep.Id, before: true));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => WordSdk.SetChapterLevelAsync(session, heading.Id, 2));
        await Assert.ThrowsAsync<ArgumentException>(() => WordSdk.SetChapterLevelAsync(session, Guid.NewGuid(), 2));
        var same = await WordSdk.MoveChapterAsync(session, heading.Id, tail.Id, before: true);
        Assert.Equal(revision, same.Revision);
        Assert.Equal(revision, session.GetSnapshot().Revision);
    }

    private static void VerifyNativeOutline(byte[] bytes)
    {
        using var file = WordprocessingDocument.Open(new MemoryStream(bytes), false);
        Assert.Empty(new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Office2013).Validate(file));
        using var archive = new ZipArchive(new MemoryStream(bytes));
        using var entry = archive.GetEntry("word/document.xml")!.Open();
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var xml = XDocument.Load(entry);
        var paragraphs = xml.Descendants(w + "body").Single().Elements(w + "p").ToArray();
        Assert.Equal(2, (int?)paragraphs[4].Element(w + "pPr")?.Element(w + "outlineLvl")?.Attribute(w + "val"));
        Assert.Equal(3, xml.Descendants(w + "footnoteReference").Count());
        Assert.Single(xml.Descendants(w + "bookmarkStart"));
        Assert.Single(xml.Descendants(w + "tbl"));
    }
}
