using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetNoteTests
{
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Props = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace Rels = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Client = "urn:schemas-microsoft-com:office:excel";
    private static readonly XNamespace Threads = "http://schemas.microsoft.com/office/spreadsheetml/2018/threadedcomments";

    [Fact]
    public async Task LegacyXlsxNotesUseCommentAndVmlPartsAndKeepEmptyCellAnchors()
    {
        await using var book = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(book).Sheets[0];
        var a = new CellAddress(2, 1);
        var b = new CellAddress(CellAddress.RowCount - 1, CellAddress.ColumnCount - 1);
        var first = new WorksheetNote(Guid.NewGuid(), "林", "交付前核对  \r\nReference: _x0041_ \U0001F4CC", true);
        var last = new WorksheetNote(Guid.NewGuid(), "林", "Boundary");
        Set(book, new SetWorksheetNote(sheet.Id, b, last), new SetWorksheetNote(sheet.Id, a, first));
        Assert.Empty(ExcelSdk.GetDocument(book).Sheets[0].Cells);

        using var xlsx = new MemoryStream();
        await book.SaveCopyAsync(xlsx, Format.Xlsx);
        using (var data = new MemoryStream(xlsx.ToArray()))
        using (var file = SpreadsheetDocument.Open(data, false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(file));
            var part = file.WorkbookPart!.WorksheetParts.Single();
            using var sheetXml = part.GetStream();
            Assert.Equal(["B3", "XFD1048576"], XElement.Load(sheetXml).Descendants(S + "c").Select(item => (string)item.Attribute("r")!));
            var legacy = Assert.Single(part.VmlDrawingParts);
            using var vml = legacy.GetStream();
            var drawings = XElement.Load(vml).Descendants(Client + "ClientData").ToArray();
            Assert.Equal(["2", (CellAddress.RowCount - 1).ToString()], drawings.Select(item => item.Element(Client + "Row")!.Value));
            Assert.Equal(["1", (CellAddress.ColumnCount - 1).ToString()], drawings.Select(item => item.Element(Client + "Column")!.Value));
            Assert.NotNull(drawings[0].Element(Client + "Visible"));
            Assert.Null(drawings[1].Element(Client + "Visible"));
            using var comments = part.WorksheetCommentsPart!.GetStream();
            var markup = XElement.Load(comments);
            Assert.Single(markup.Element(S + "authors")!.Elements());
            Assert.Equal(["B3", "XFD1048576"], markup.Descendants(S + "comment").Select(item => (string)item.Attribute("ref")!));
        }
        xlsx.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(xlsx, new WorksOpenOptions("notes.xlsx"));
        Assert.Empty(reopened.Compatibility.Where(item => item.Impact == CompatibilityImpact.PotentialLoss));
        var notes = ExcelSdk.GetNotes(reopened, sheet.Id);
        Assert.Empty(ExcelSdk.GetDocument(reopened).Sheets[0].Cells);
        Assert.Equal(first, notes[a]);
        Assert.Equal(last, notes[b]);

        using var jwork = new MemoryStream();
        await reopened.SaveCopyAsync(jwork, Format.Works);
        jwork.Position = 0;
        await using var native = await ExcelSdk.OpenAsync(jwork, new WorksOpenOptions("notes.jwork"));
        Assert.Equal(first, ExcelSdk.GetNotes(native, sheet.Id)[a]);
        Assert.Equal(last, ExcelSdk.GetNotes(native, sheet.Id)[b]);
        Assert.Contains(native.PreviewSave(Format.Csv).Notices, item => item.Code == "EXPORT-XLS-NOTES");
    }

    [Fact]
    public async Task RowAndColumnEditsAndSortMoveTheNoteWithTheRecordAndUndoRestoresIt()
    {
        await using var book = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(book).Sheets[0];
        var rowA = new CellAddress(2, 1);
        var rowB = new CellAddress(3, 1);
        var first = new WorksheetNote(Guid.NewGuid(), "Reviewer", "Move with record");
        var second = new WorksheetNote(Guid.NewGuid(), "Reviewer", "Other record");
        var unused = new WorksheetNote(Guid.NewGuid(), "Reviewer", "Outside sorted selection");
        var outside = new CellAddress(2, 2);
        Set(book, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
                 .Add(new CellAddress(2, 0), new Cell("2", CellValueKind.Number))
                 .Add(new CellAddress(3, 0), new Cell("1", CellValueKind.Number))),
            new SetWorksheetNote(sheet.Id, rowA, first), new SetWorksheetNote(sheet.Id, rowB, second), new SetWorksheetNote(sheet.Id, outside, unused));
        Set(book, new SortRows(sheet.Id, new CellRange(new(2, 0), rowB), [new SheetSortKey(0)]));
        Assert.Equal(first, Notes()[rowB]);
        Assert.Equal(second, Notes()[rowA]);
        Assert.Equal(unused, Notes()[outside]);
        Set(book, new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 1, 2), new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Column, 1, 1));
        Assert.Equal(first, Notes()[new(5, 2)]);
        var changed = first with { Text = "Updated after moving" };
        var request = new ApplyRequest(book.DocumentId, book.GetSnapshot().Revision, Guid.NewGuid(), "notes-test",
            [new SetWorksheetNote(sheet.Id, new(5, 2), changed)]);
        Assert.Equal(book.ApplyCommands(request), book.ApplyCommands(request));
        Assert.Equal(changed, Notes()[new(5, 2)]);
        Set(book, new DeleteWorksheetAxis(sheet.Id, WorksheetAxis.Row, 5, 1));
        Assert.DoesNotContain(Notes().Values, note => note.Id == first.Id);
        Assert.True(book.Undo());
        Assert.Equal(changed, Notes()[new(5, 2)]);
        Assert.True(book.Undo());
        Assert.Equal(first, Notes()[new(5, 2)]);
        Assert.True(book.Undo());
        Assert.Equal(first, Notes()[rowB]);
        Assert.True(book.Undo());
        Assert.Equal(first, Notes()[rowA]);

        ImmutableDictionary<CellAddress, WorksheetNote> Notes() => ExcelSdk.GetNotes(book, sheet.Id);
    }

    [Fact]
    public async Task ThreadPlaceholdersAreExcludedAndLossyRegenerationRequiresConfirmation()
    {
        await using var book = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(book).Sheets[0];
        var legacy = new WorksheetNote(Guid.NewGuid(), "Reviewer", "Legacy note");
        var fallback = new WorksheetNote(Guid.NewGuid(), "Placeholder", "Threads cannot be edited in this Office version");
        Set(book, new SetWorksheetNote(sheet.Id, new(0, 0), legacy), new SetWorksheetNote(sheet.Id, new(0, 1), fallback));
        using var source = new MemoryStream();
        await book.SaveCopyAsync(source, Format.Xlsx);
        using (var zip = new ZipArchive(source, ZipArchiveMode.Update, leaveOpen: true))
        {
            Update(zip, "xl/comments1.xml", markup =>
                markup.Element(S + "authors")!.Elements().Last().Value = "External tc=" + fallback.Id.ToString("B"));
            Update(zip, "xl/worksheets/_rels/sheet1.xml.rels", markup =>
                markup.Add(new XElement(Rels + "Relationship", new XAttribute("Id", "threaded1"),
                    new XAttribute("Type", "http://schemas.microsoft.com/office/2017/10/relationships/threadedComment"),
                    new XAttribute("Target", "../threadedComments/threadedComment1.xml"))));
            Update(zip, "[Content_Types].xml", markup =>
                markup.Add(new XElement(Props + "Override", new XAttribute("PartName", "/xl/threadedComments/threadedComment1.xml"),
                    new XAttribute("ContentType", "application/vnd.ms-excel.threadedcomments+xml"))));
            using var threaded = zip.CreateEntry("xl/threadedComments/threadedComment1.xml").Open();
            new XElement(Threads + "ThreadedComments",
                new XElement(Threads + "threadedComment", new XAttribute("ref", "C1"),
                    new XAttribute("id", fallback.Id.ToString("B")), new XAttribute("personId", Guid.NewGuid().ToString("B")),
                    new XAttribute("dT", "2026-11-27T00:00:00Z"), new XElement(Threads + "text", "Original thread"))).Save(threaded);
        }
        var original = source.ToArray();
        source.Position = 0;
        await using var opened = await ExcelSdk.OpenAsync(source, new WorksOpenOptions("mixed.xlsx"));
        Assert.Equal(legacy, Assert.Single(ExcelSdk.GetNotes(opened, sheet.Id)).Value);
        Assert.Contains(opened.Compatibility, item => item.Code == "XLS-THREADED-COMMENTS" && item.Impact == CompatibilityImpact.PotentialLoss);
        using var copy = new MemoryStream();
        await opened.SaveCopyAsync(copy, Format.Xlsx);
        Assert.Equal(original, copy.ToArray());

        Set(opened, new SetWorksheetNote(sheet.Id, new(0, 0), legacy with { Text = "Edited note" }));
        using var blocked = new MemoryStream();
        var error = await Assert.ThrowsAsync<WorksSdkException>(async () => await opened.SaveCopyAsync(blocked, Format.Xlsx));
        Assert.Equal("EXPORT_LOSS_BLOCKED", error.Diagnostic.Code);
        Assert.Equal(0, blocked.Length);
        using var lossConfirmed = new MemoryStream();
        await opened.SaveCopyAsync(lossConfirmed, Format.Xlsx, allowLoss: true);
        lossConfirmed.Position = 0;
        await using var final = await ExcelSdk.OpenAsync(lossConfirmed, new WorksOpenOptions("traditional-notes.xlsx"));
        Assert.Equal("Edited note", Assert.Single(ExcelSdk.GetNotes(final, sheet.Id)).Value.Text);
    }

    [Fact]
    public void WorksheetProtectionAndInvalidNotesDoNotMutateTheWorkbook()
    {
        var sheet = Worksheet.Create("Protected") with { Protection = new WorksheetProtection() };
        var book = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var address = new CellAddress(0, 0);
        var note = new WorksheetNote(Guid.NewGuid(), "Reviewer", "Legitimate note");
        Assert.Throws<SpreadsheetProtectionException>(() => book.Execute(new SetWorksheetNote(sheet.Id, address, note)));
        Assert.Equal(0, book.Snapshot.Revision);
        book.Execute(new SetWorksheetProtection(sheet.Id, null));
        Assert.Throws<InvalidDataException>(() => book.Execute(new SetWorksheetNote(sheet.Id, address, note with { Text = "Invalid \0 input" })));
        book.Execute(new SetWorksheetNote(sheet.Id, address, note));
        Assert.Throws<InvalidDataException>(() => book.Execute(new SetWorksheetNote(sheet.Id, new(1, 0), note)));
        Assert.Equal(note, Assert.Single(((WorkbookDocument)book.Snapshot.Document).Sheets[0].Notes).Value);
    }

    private static void Set(WorksSession book, params DocumentEdit[] edits)
        => book.ApplyCommands(new ApplyRequest(book.DocumentId, book.GetSnapshot().Revision, Guid.NewGuid(), "notes-test", [.. edits]));

    private static void Update(ZipArchive zip, string name, Action<XElement> edit)
    {
        var prior = zip.GetEntry(name)!;
        XElement markup;
        using (var input = prior.Open()) markup = XElement.Load(input);
        edit(markup);
        prior.Delete();
        using var updated = zip.CreateEntry(name).Open();
        markup.Save(updated);
    }
}
