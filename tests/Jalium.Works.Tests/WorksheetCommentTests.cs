using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetCommentTests
{
    private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Threaded = "http://schemas.microsoft.com/office/spreadsheetml/2018/threadedcomments";
    private static readonly XNamespace Revision = "http://schemas.microsoft.com/office/spreadsheetml/2014/revision";
    private static readonly CellAddress Anchor = new(6, 1);

    [Fact]
    public async Task NativeAndXlsxRoundTripsKeepThreadOrderPeopleMentionsAndLegacyNotes()
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        var (thread, people) = Conversation();
        var note = new WorksheetNote(Guid.NewGuid(), "Note owner", "Legacy note");
        var noteAddress = new CellAddress(0, 4);
        Assert.True(ExcelSdk.SetCommentThread(session, sheet.Id, Anchor, thread, people).Changed);
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "comment-test",
            [new SetWorksheetNote(sheet.Id, noteAddress, note)]));
        Assert.Contains(session.PreviewSave(Format.Csv).Notices, item => item.Code == "EXPORT-XLS-THREADS");

        using var xlsx = new MemoryStream();
        await session.SaveCopyAsync(xlsx, Format.Xlsx);
        xlsx.Position = 0;
        using (var spreadsheet = SpreadsheetDocument.Open(xlsx, false))
        {
            var errors = new OpenXmlValidator(FileFormatVersions.Office2019).Validate(spreadsheet)
                .Select(error => $"{error.Part?.Uri} {error.Description}").ToArray();
            Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors));
        }
        xlsx.Position = 0;
        using (var zip = new ZipArchive(xlsx, ZipArchiveMode.Read, leaveOpen: true))
        {
            var comments = ReadPart(zip, "xl/comments1.xml");
            var fallback = comments.Descendants(Spreadsheet + "comment").Single(item => (string?)item.Attribute("ref") == "B7");
            Assert.Equal(thread.Id, Guid.Parse((string)fallback.Attribute(Revision + "uid")!));
            int author = (int)fallback.Attribute("authorId")!;
            Assert.Equal($"tc={thread.Id:B}", comments.Descendants(Spreadsheet + "author").ElementAt(author).Value, ignoreCase: true);
            var payload = ReadPart(zip, "xl/threadedComments/threadedComment1.xml");
            Assert.Equal(4, payload.Elements(Threaded + "threadedComment").Count());
            Assert.Equal("1", (string?)payload.Elements().First().Attribute("done"));
            Assert.All(payload.Elements(), item => Assert.Equal("B7", (string?)item.Attribute("ref")));
        }
        xlsx.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(xlsx, new WorksOpenOptions("threads.xlsx"));
        CheckConversation(reopened);
        Assert.DoesNotContain(reopened.Compatibility, notice => notice.Code.StartsWith("XLS-THREADED-", StringComparison.Ordinal));
        using var jwork = new MemoryStream();
        await reopened.SaveCopyAsync(jwork, Format.Works);
        jwork.Position = 0;
        await using var native = await ExcelSdk.OpenAsync(jwork, new WorksOpenOptions("threads.jwork"));
        CheckConversation(native);

        void CheckConversation(WorksSession book)
        {
            var actual = Assert.Single(ExcelSdk.GetCommentThreads(book, sheet.Id));
            Assert.Equal(Anchor, actual.Key);
            Assert.Equal(thread.Root with { Mentions = [] }, actual.Value.Root with { Mentions = [] });
            Assert.Equal(thread.Root.Mentions.ToArray(), actual.Value.Root.Mentions.ToArray());
            Assert.Equal(thread.Replies.ToArray(), actual.Value.Replies.ToArray());
            Assert.Equal(people.OrderBy(person => person.Id).ToArray(),
                ExcelSdk.GetCommentPeople(book).Values.OrderBy(person => person.Id).ToArray());
            Assert.Equal(note, Assert.Single(ExcelSdk.GetNotes(book, sheet.Id)).Value);
        }
    }

    [Fact]
    public async Task SpreadsheetPlaceholderControlsAnchorAndExtensionContentWarnsBeforeRewrite()
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        var (thread, people) = Conversation();
        ExcelSdk.SetCommentThread(session, sheet.Id, Anchor, thread, people);
        using var xlsx = new MemoryStream();
        await session.SaveCopyAsync(xlsx, Format.Xlsx);
        using (var zip = new ZipArchive(xlsx, ZipArchiveMode.Update, leaveOpen: true))
        {
            const string path = "xl/threadedComments/threadedComment1.xml";
            var markup = ReadPart(zip, path);
            foreach (var message in markup.Elements()) message.SetAttributeValue("ref", "D9");
            markup.Elements().First().Add(new XElement(Threaded + "extLst", new XElement("custom")));
            zip.GetEntry(path)!.Delete();
            using var entry = zip.CreateEntry(path).Open();
            markup.Save(entry);
        }
        xlsx.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(xlsx, new WorksOpenOptions("relocated.xlsx"));
        Assert.Equal(thread.Id, ExcelSdk.GetCommentThreads(reopened, sheet.Id)[Anchor].Id);
        Assert.Empty(ExcelSdk.GetNotes(reopened, sheet.Id));
        Assert.Contains(reopened.Compatibility, notice => notice.Code == "XLS-THREADED-COMMENTS");
        using var copy = new MemoryStream();
        await reopened.SaveCopyAsync(copy, Format.Xlsx);
        Assert.Equal(xlsx.ToArray(), copy.ToArray());
    }

    [Fact]
    public void ThreadsRebaseWithSortAxisEditsAndCrossSheetMoves()
    {
        var first = Worksheet.Create("Records");
        var second = Worksheet.Create("Archive");
        var (thread, people) = Conversation();
        var session = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [first, second]));
        var source = new CellAddress(2, 1);
        var destination = new CellAddress(8, 4);
        var note = new WorksheetNote(Guid.NewGuid(), "Reviewer", "At destination");
        session.Execute(new EditBatch([
            new SetCells(first.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(2, 0), new("2", CellValueKind.Number))
                .Add(new(3, 0), new("1", CellValueKind.Number))),
            new SetWorksheetCommentThread(first.Id, source, thread, people),
            new SetWorksheetNote(second.Id, destination, note)]));
        session.Execute(new SortRows(first.Id, new(new(2, 0), new(3, 1)), [new SheetSortKey(0)]));
        Assert.Equal(thread, Book().Sheets[0].CommentThreads[new(3, 1)]);
        session.Execute(new EditBatch([new InsertWorksheetAxis(first.Id, WorksheetAxis.Row, 1, 2),
            new InsertWorksheetAxis(first.Id, WorksheetAxis.Column, 0, 1)]));
        var shifted = new CellAddress(5, 2);
        Assert.Equal(thread, Book().Sheets[0].CommentThreads[shifted]);

        var move = new MoveWorksheetRange(first.Id, new(shifted, shifted), second.Id, destination, Guid.NewGuid());
        Assert.Equal(1, move.Preview(Book()).OverwrittenObjects);
        Assert.Throws<WorksheetRangeOverwriteException>(() => session.Execute(move));
        session.Execute(move with { AllowOverwrite = true });
        Assert.Empty(Book().Sheets[0].CommentThreads);
        Assert.Empty(Book().Sheets[1].Notes);
        Assert.Equal(thread, Book().Sheets[1].CommentThreads[destination]);
        session.Execute(new DeleteWorksheetAxis(second.Id, WorksheetAxis.Column, destination.Column, 1));
        Assert.Empty(Book().Sheets[1].CommentThreads);
        Assert.True(session.Undo());
        Assert.True(session.Undo());
        Assert.Equal(thread, Book().Sheets[0].CommentThreads[shifted]);
        Assert.Equal(note, Book().Sheets[1].Notes[destination]);

        WorkbookDocument Book() => (WorkbookDocument)session.Snapshot.Document;
    }

    [Fact]
    public async Task ConversionUsesConfirmedCurrentPreviewAndRestoresSourceOnUndo()
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        var (thread, people) = Conversation();
        ExcelSdk.SetCommentThread(session, sheet.Id, Anchor, thread, people);
        var preview = ExcelSdk.PreviewCommentAsNote(session, sheet.Id, Anchor);
        Assert.Equal(3, preview.Losses.Length);
        Assert.Contains(people[1].DisplayName, preview.Note!.Text, StringComparison.Ordinal);
        Assert.Contains(thread.Replies[1].Text, preview.Note.Text, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ConvertCommentToNote(session, preview, acknowledgeLoss: false));
        var reopened = thread with { Root = thread.Root with { Resolved = false } };
        ExcelSdk.SetCommentThread(session, sheet.Id, Anchor, reopened);
        Assert.Throws<WorksSdkException>(() => ExcelSdk.ConvertCommentToNote(session, preview, acknowledgeLoss: true));
        Assert.Equal(reopened, ExcelSdk.GetCommentThreads(session, sheet.Id)[Anchor]);
        preview = ExcelSdk.PreviewCommentAsNote(session, sheet.Id, Anchor);
        var key = Guid.NewGuid();
        var result = ExcelSdk.ConvertCommentToNote(session, preview, acknowledgeLoss: true, idempotencyKey: key);
        Assert.Equal(result, ExcelSdk.ConvertCommentToNote(session, preview, acknowledgeLoss: true, idempotencyKey: key));
        Assert.Empty(ExcelSdk.GetCommentThreads(session, sheet.Id));
        Assert.Equal(preview.Note, ExcelSdk.GetNotes(session, sheet.Id)[Anchor]);
        Assert.True(session.Undo());
        Assert.Equal(reopened, ExcelSdk.GetCommentThreads(session, sheet.Id)[Anchor]);
        Assert.Empty(ExcelSdk.GetNotes(session, sheet.Id));
    }

    [Fact]
    public void InvalidMentionsNotesAndProtectionLeaveWorkbookUntouched()
    {
        var sheet = Worksheet.Create("Protected") with { Protection = new WorksheetProtection() };
        var session = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var (thread, people) = Conversation();
        var valid = new SetWorksheetCommentThread(sheet.Id, Anchor, thread, people);
        Assert.Throws<SpreadsheetProtectionException>(() => session.Execute(valid));
        Assert.Equal(0, session.Snapshot.Revision);
        session.Execute(new SetWorksheetProtection(sheet.Id, null));
        var invalid = thread with { Root = thread.Root with
        {
            Mentions = [thread.Root.Mentions[0] with { StartIndex = 1, Length = 1 }]
        } };
        Assert.Throws<InvalidDataException>(() => session.Execute(valid with { Thread = invalid }));
        Assert.Empty(((WorkbookDocument)session.Snapshot.Document).CommentPeople);
        session.Execute(valid);
        Assert.Throws<InvalidOperationException>(() => session.Execute(new SetWorksheetNote(sheet.Id, Anchor,
            new(Guid.NewGuid(), "Reviewer", "Colliding note"))));
        Assert.Equal(2, session.Snapshot.Revision);
    }

    private static (WorksheetCommentThread Thread, ImmutableArray<WorksheetCommentPerson> People) Conversation()
    {
        var owner = new WorksheetCommentPerson(Guid.NewGuid(), "编辑者", "编辑者", "None");
        var reviewer = new WorksheetCommentPerson(Guid.NewGuid(), "李宁", "reviewer@example.com", "PeoplePicker");
        var time = new DateTimeOffset(2026, 11, 27, 8, 2, 23, TimeSpan.FromHours(8));
        string text = "🗂 @李宁 检查汇总\r\n原文 _x000D_";
        var root = new WorksheetCommentMessage(Guid.NewGuid(), owner.Id, text, time, Resolved: true)
        {
            Mentions = [new(Guid.NewGuid(), reviewer.Id, text.IndexOf('@'), 3)]
        };
        var reply = new WorksheetCommentMessage(Guid.NewGuid(), reviewer.Id, "已复核", time.AddMinutes(1), root.Id);
        var nested = new WorksheetCommentMessage(Guid.NewGuid(), owner.Id, "已更新数字", time.AddMinutes(2), reply.Id);
        var last = new WorksheetCommentMessage(Guid.NewGuid(), owner.Id, "同步清单", time.AddMinutes(3), root.Id);
        return (new(root) { Replies = [reply, nested, last] }, [owner, reviewer]);
    }

    private static XElement ReadPart(ZipArchive zip, string path)
    {
        using var stream = zip.GetEntry(path)!.Open();
        return XElement.Load(stream);
    }
}
