using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordTableColumnBookmarkTests
{
    private const string Name = "SelectedCells";
    private static readonly CellRange NativeSelection = new(new(1, 1), new(2, 2));
    private static readonly CellRange Selection = new(new(1, 1), new(2, 1));
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string DocumentPart = "word/document.xml";

    [Fact]
    public async Task ReadsNativeCellAndRowMarkersAndRoundTripsTheSelectedColumns()
    {
        var (document, _) = MakeDocument();
        await using var session = WordSdk.FromDocument(document);
        using var source = new MemoryStream();
        await session.SaveCopyAsync(source, EngineFormat.Docx);
        AddNativeColumnBookmark(source);
        source.Position = 0;

        await using var imported = await WordSdk.OpenAsync(source, new WorksOpenOptions("native.docx"));
        var importedTable = Assert.Single(WordSdk.GetDocument(imported).Tables);
        var bookmark = AssertSelection(imported, importedTable, NativeSelection, "R2C2\nR2C3\nR3C2\nR3C3");
        Assert.Empty(imported.Compatibility);
        Assert.Equal(importedTable.Rows[1].Cells[1].Paragraphs[0].Id, bookmark.Start.ParagraphId);
        Assert.Equal(1, (await WordSdk.UpdateFieldsAsync(imported)).ChangedFields);
        Assert.Equal("R2C2\nR2C3\nR3C2\nR3C3", WordSdk.GetDocument(imported).Paragraphs[^1].Text);
        Assert.True(WordSdk.SetTableCellText(imported, importedTable.Id, new(3, 3), "Edited outside bookmark").Changed);

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var copy = new MemoryStream();
            await imported.SaveCopyAsync(copy, format);
            if (format == EngineFormat.Docx)
            {
                using var word = WordprocessingDocument.Open(new MemoryStream(copy.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(word));
                using var package = new ZipArchive(new MemoryStream(copy.ToArray()));
                using var part = package.GetEntry(DocumentPart)!.Open();
                var xml = XDocument.Load(part);
                var start = Assert.Single(xml.Descendants(W + "bookmarkStart"), element => (string?)element.Attribute(W + "name") == Name);
                Assert.Equal("1", (string?)start.Attribute(W + "colFirst"));
                Assert.Equal("2", (string?)start.Attribute(W + "colLast"));
                var id = (string?)start.Attribute(W + "id");
                Assert.NotNull(id);
                Assert.Single(xml.Descendants(W + "bookmarkEnd"), element => (string?)element.Attribute(W + "id") == id);
            }

            copy.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(copy, new WorksOpenOptions("columns" + DocumentStore.Extension(format)));
            var reopenedTable = Assert.Single(WordSdk.GetDocument(reopened).Tables);
            Assert.Equal(bookmark, AssertSelection(reopened, reopenedTable, NativeSelection, "R2C2\nR2C3\nR3C2\nR3C3"));
            Assert.Empty(reopened.Compatibility);
            Assert.Equal("Edited outside bookmark", reopenedTable.Rows[3].Cells[3].Paragraphs[0].Text);
        }
    }

    [Fact]
    public async Task TableEditsMoveTheSelectionAndKeepMergedContentOnceWithUndo()
    {
        var (document, table) = MakeDocument();
        await using var session = WordSdk.FromDocument(document);
        var bookmarkId = Guid.NewGuid();
        Assert.True(WordSdk.SetTableColumnBookmark(session, bookmarkId, Name, table.Id, Selection, expectedRevision: 0).Changed);
        var original = AssertSelection(session, table, Selection, "R2C2\nR3C2");
        Assert.Equal(bookmarkId, original.Id);

        Assert.True(WordSdk.InsertTableRow(session, table.Id, 0).Changed);
        Assert.True(WordSdk.InsertTableColumn(session, table.Id, 0).Changed);
        var moved = AssertSelection(session, WordSdk.GetTable(session, table.Id), new(new(2, 2), new(3, 2)), "R2C2\nR3C2");
        Assert.Equal(original.Start, moved.Start);
        Assert.Equal(original.End, moved.End);

        Assert.True(session.Undo());
        AssertSelection(session, WordSdk.GetTable(session, table.Id), new(new(2, 1), new(3, 1)), "R2C2\nR3C2");
        Assert.True(session.Undo());
        Assert.Equal(original, AssertSelection(session, table, Selection, "R2C2\nR3C2"));

        Assert.True(WordSdk.MergeTableCells(session, table.Id, Selection).Changed);
        var merged = AssertSelection(session, WordSdk.GetTable(session, table.Id), Selection, "R2C2\nR3C2");
        Assert.Equal(bookmarkId, merged.Id);
        Assert.True(session.Undo());
        Assert.Equal(original, AssertSelection(session, table, Selection, "R2C2\nR3C2"));
        Assert.True(session.Redo());
        Assert.Equal(merged, AssertSelection(session, WordSdk.GetTable(session, table.Id), Selection, "R2C2\nR3C2"));

        using var mergedCopy = new MemoryStream();
        await session.SaveCopyAsync(mergedCopy, EngineFormat.Docx);
        mergedCopy.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(mergedCopy, new WorksOpenOptions("merged.docx"));
        Assert.Equal(merged, AssertSelection(reopened, WordSdk.GetTable(reopened, table.Id), Selection, "R2C2\nR3C2"));

        Assert.True(WordSdk.DeleteTableColumn(session, table.Id, 1).Changed);
        Assert.Empty(WordSdk.GetBookmarks(session));
        Assert.True(session.Undo());
        Assert.Equal(merged, AssertSelection(session, WordSdk.GetTable(session, table.Id), Selection, "R2C2\nR3C2"));
    }

    [Fact]
    public async Task ReplacingTextInTheLastSelectedCellKeepsItsBookmarkEndpoint()
    {
        var (document, table) = MakeDocument();
        await using var session = WordSdk.FromDocument(document);
        WordSdk.SetTableColumnBookmark(session, Guid.NewGuid(), Name, table.Id, Selection);

        const string replacement = "Final selected cell";
        var preview = WordSdk.PreviewReplace(session, new("R3C2"), replacement);
        Assert.True(WordSdk.ApplyReplace(session, preview).Changed);

        var bookmark = AssertSelection(session, WordSdk.GetTable(session, table.Id), Selection, "R2C2\n" + replacement);
        Assert.Equal(replacement.Length, bookmark.End.Offset);
        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, EngineFormat.Docx);
        saved.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(saved, new WorksOpenOptions("replaced.docx"));
        Assert.Equal(bookmark, AssertSelection(reopened, WordSdk.GetTable(reopened, table.Id), Selection, "R2C2\n" + replacement));
    }

    [Fact]
    public async Task PdfDestinationUsesTheFirstSelectedCell()
    {
        var (document, table) = MakeDocument();
        await using var session = WordSdk.FromDocument(document);
        WordSdk.SetTableColumnBookmark(session, Guid.NewGuid(), Name, table.Id, Selection);

        var output = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Table column bookmark");
        Assert.True(NativePdfStructure.TryReadNavigation(output.Bytes, out var navigation, default));
        var target = Assert.Single(navigation.NamedDestinations, mark => mark.Name == Name).Destination;
        using var pdf = PdfFile.Open(output.Bytes);
        var page = pdf.GetPage(target.PageNumber);
        var selected = Assert.Single(page.GetWords(), word => word.Text == "R2C2").BoundingBox;
        Assert.InRange(Math.Abs(page.Width * target.Left!.Value - selected.Left), 0, 1.25);
        Assert.InRange(page.Height * (1 - target.Top!.Value) - selected.Top, -1, 18);
    }

    private static (TextDocument Document, TextTable Table) MakeDocument()
    {
        var intro = TextParagraph.Create("Table bookmarks");
        var reference = TextParagraph.Create("pending") with
        {
            Fields = [new(Guid.NewGuid(), 0, 7, new(" REF " + Name + " ", Dirty: true))]
        };
        var rows = Enumerable.Range(1, 4).Select(row => new TextTableRow(Guid.NewGuid(),
            [.. Enumerable.Range(1, 4).Select(column => new TextTableCell(Guid.NewGuid(), [TextParagraph.Create($"R{row}C{column}")]))]));
        var table = new TextTable(Guid.NewGuid(), intro.Id, [70, 70, 70, 70], [.. rows]);
        return (new TextDocument(Guid.NewGuid(), [intro, reference], new(360, 280, 36, 36, 36, 36)) { Tables = [table] }, table);
    }

    private static TextBookmarkRange AssertSelection(WorksSession session, TextTable table, CellRange expected, string expectedText)
    {
        var document = WordSdk.GetDocument(session);
        var bookmark = Assert.Single(WordSdk.GetBookmarks(session));
        Assert.Equal(Name, bookmark.Name);
        Assert.Equal(new TextBookmarkTableColumns(table.Id, table.Rows[expected.Start.Row].Id, table.Rows[expected.End.Row].Id,
            expected.Start.Column, expected.End.Column), bookmark.TableColumns);
        Assert.True(TextNavigation.TryGetTableBookmarkRange(document, bookmark, out var actual));
        Assert.Equal(expected, actual);
        Assert.Equal(expectedText, TextNavigation.BookmarkText(document, bookmark));
        return bookmark;
    }

    private static void AddNativeColumnBookmark(MemoryStream stream)
    {
        stream.Position = 0;
        using var package = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true);
        var entry = package.GetEntry(DocumentPart)!;
        XDocument xml;
        using (var part = entry.Open())
            xml = XDocument.Load(part);
        var rows = xml.Descendants(W + "tr").ToArray();
        var firstCell = rows[1].Elements(W + "tc").First();
        firstCell.Element(W + "p")!.AddBeforeSelf(new XElement(W + "bookmarkStart",
            new XAttribute(W + "id", 8), new XAttribute(W + "name", Name),
            new XAttribute(W + "colFirst", 1), new XAttribute(W + "colLast", 2)));
        rows[2].Add(new XElement(W + "bookmarkEnd", new XAttribute(W + "id", 8)));
        entry.Delete();
        using var replacement = package.CreateEntry(DocumentPart).Open();
        xml.Save(replacement);
    }
}
