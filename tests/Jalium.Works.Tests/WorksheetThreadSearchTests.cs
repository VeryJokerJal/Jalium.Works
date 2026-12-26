using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetThreadSearchTests
{
    private static readonly WorksheetCommentPerson Owner = new(Guid.NewGuid(), "Nora");
    private static readonly WorksheetCommentPerson Reviewer = new(Guid.NewGuid(), "Tao");
    private static readonly DateTimeOffset Time = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
    private static readonly CellAddress First = new(0, 1);
    private static readonly CellAddress Second = new(5, 2);

    [Fact]
    public async Task FindsRootAndRepliesInThreadOrderWithWorkbookScopeVisibilityAndFormat()
    {
        var format = new CellStyle(Bold: true, Fill: "#E7DBFA");
        var root = Message("Review 🗂?");
        var reply = Message("REVIEW a?", root.Id);
        var nested = Message("Review z?", reply.Id);
        var hidden = new WorksheetCommentThread(Message("Review q?"));
        var unstyled = new WorksheetCommentThread(Message("Review f?"));
        var last = new WorksheetCommentThread(Message("Review b?"));
        var plan = Worksheet.Create("Plan") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(First, new("", Style: format)).Add(Second, new("", Style: format)),
            ManuallyHiddenRows = [Second.Row],
            CommentThreads = ImmutableDictionary<CellAddress, WorksheetCommentThread>.Empty
                .Add(Second, hidden).Add(First, new(root) { Replies = [reply, nested] })
        };
        var archive = Worksheet.Create("Archive") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(Second, new("", Style: format)),
            CommentThreads = ImmutableDictionary<CellAddress, WorksheetCommentThread>.Empty.Add(First, unstyled).Add(Second, last)
        };
        await using var session = ExcelSdk.FromDocument(Book(plan, archive));
        var options = new ExcelSearchOptions("Review ?~?", ExcelSearchTarget.ThreadedComments, MatchWholeCell: true, Wildcards: true, Format: format);
        var matches = (await ExcelSdk.FindMatchesAsync(session, options)).Matches;
        Assert.Equal(new[] { root.Id, reply.Id, nested.Id, last.Id }, matches.Select(hit => hit.Comment!.MessageId));
        Assert.Equal(new[] { plan.Id, plan.Id, plan.Id, archive.Id }, matches.Select(hit => hit.SheetId));
        Assert.False(matches[0].Comment!.IsReply);
        Assert.True(matches[1].Comment!.IsReply);
        Assert.Equal(Reviewer.DisplayName, matches[1].Comment!.Author);
        Assert.Equal(new[] { root.Id, nested.Id, last.Id }, (await ExcelSdk.FindMatchesAsync(session, options with { MatchCase = true }))
            .Matches.Select(hit => hit.Comment!.MessageId));
        var hiddenHit = Assert.Single((await ExcelSdk.FindMatchesAsync(session, options with
        {
            SheetId = plan.Id, Selection = new(Second, Second), VisibleOnly = false
        })).Matches);
        Assert.False(hiddenHit.IsVisible);
        Assert.Equal(hidden.Id, hiddenHit.Comment!.ThreadId);
    }

    [Fact]
    public async Task WholeWordRegexUpdatesOneReplyAndKeepsMentionPositionsAfterVariableLengthMatches()
    {
        var root = Message("FY2");
        const string text = "FY2 / FY2026 @Nora FY2A";
        var mention = new WorksheetCommentMention(Guid.NewGuid(), Owner.Id, text.IndexOf("@Nora", StringComparison.Ordinal), 5);
        var reply = Message(text, root.Id) with { Mentions = [mention] };
        var plan = Sheet("Plan", First, new(root) { Replies = [reply] });
        await using var session = ExcelSdk.FromDocument(Book(plan));
        var options = new ExcelSearchOptions(@"FY\d+", ExcelSearchTarget.ThreadedComments)
        {
            UseRegularExpression = true, MatchWholeWord = true, CommentMessageId = reply.Id
        };
        var preview = await ExcelSdk.PreviewReplaceAsync(session, options, "年度");
        Assert.Equal(2, preview.OccurrenceCount);
        Assert.Equal(0, preview.RemovedMentionCount);
        Assert.Equal(reply.Id, Assert.Single(preview.Replacements).Match.Comment!.MessageId);
        Assert.True(ExcelSdk.ApplyReplace(session, preview).Changed);
        var changed = ExcelSdk.GetCommentThreads(session, plan.Id)[First];
        Assert.Equal(root.Text, changed.Root.Text);
        var updated = Assert.Single(changed.Replies);
        Assert.Equal("年度 / 年度 @Nora FY2A", updated.Text);
        Assert.Equal(mention with { StartIndex = updated.Text.IndexOf("@Nora", StringComparison.Ordinal) }, Assert.Single(updated.Mentions));
        Assert.True(session.Undo());
        Assert.Equal(text, ExcelSdk.GetCommentThreads(session, plan.Id)[First].Replies[0].Text);
    }

    [Fact]
    public async Task CrossSheetReplacementKeepsThreadIdentityAndMovesMentionRangesWithUndoAndNativeFiles()
    {
        const string text = "🗂 Q1 @Nora / Q1 @Tao";
        var firstMention = new WorksheetCommentMention(Guid.NewGuid(), Owner.Id, text.IndexOf("@Nora", StringComparison.Ordinal), 5);
        var lastMention = new WorksheetCommentMention(Guid.NewGuid(), Reviewer.Id, text.IndexOf("@Tao", StringComparison.Ordinal), 4);
        var root = Message(text) with { Resolved = true, Mentions = [firstMention, lastMention] };
        var reply = Message("q1 needs review", root.Id);
        var nested = Message("Q1 cleared", reply.Id);
        var other = Message("Q1 confirmed");
        var plan = Sheet("Plan", First, new(root) { Replies = [reply, nested] });
        var archive = Sheet("Archive", Second, new(other));
        var book = Book(plan, archive);
        await using var session = ExcelSdk.FromDocument(book);
        var options = new ExcelSearchOptions("Q1", ExcelSearchTarget.ThreadedComments);
        var preview = await ExcelSdk.PreviewReplaceAsync(session, options, "FY 2026");
        Assert.Null(preview.BatchError);
        Assert.Equal(4, preview.MatchCount);
        Assert.Equal(5, preview.OccurrenceCount);
        Assert.Equal(4, preview.ChangeCount);
        Assert.Equal(0, preview.RemovedMentionCount);
        Assert.Same(book, ExcelSdk.GetDocument(session));

        var key = Guid.NewGuid();
        var edit = ExcelSdk.ApplyReplace(session, preview, key);
        Assert.True(edit.Changed);
        Assert.Equal(edit, ExcelSdk.ApplyReplace(session, preview, key));
        Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyReplace(session, preview));
        Check(session);
        Assert.True(session.Undo());
        Assert.Same(book, ExcelSdk.GetDocument(session));
        Assert.True(session.Redo());

        foreach (var (format, name) in new[] { (Format.Xlsx, "threads.xlsx"), (Format.Works, "threads.jwork") })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format);
            data.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(data, new WorksOpenOptions(name));
            Check(reopened);
        }

        void Check(WorksSession current)
        {
            var thread = ExcelSdk.GetCommentThreads(current, plan.Id)[First];
            Assert.True(thread.IsResolved);
            Assert.Equal(root with { Text = "🗂 FY 2026 @Nora / FY 2026 @Tao", Mentions = [] }, thread.Root with { Mentions = [] });
            Assert.Equal(new[] { firstMention with { StartIndex = firstMention.StartIndex + 5 },
                lastMention with { StartIndex = lastMention.StartIndex + 10 } }, thread.Root.Mentions.ToArray());
            Assert.Equal(new[] { reply with { Text = "FY 2026 needs review" }, nested with { Text = "FY 2026 cleared" } },
                thread.Replies.ToArray());
            Assert.Equal(other with { Text = "FY 2026 confirmed" }, ExcelSdk.GetCommentThreads(current, archive.Id)[Second].Root);
        }
    }

    [Fact]
    public async Task ReplacesOneIdentifiedReplyAndReportsOnlyTheMentionLinksActuallyRemoved()
    {
        var root = Message("@Tao");
        var keep = new WorksheetCommentMention(Guid.NewGuid(), Reviewer.Id, 0, 4);
        var removed = new WorksheetCommentMention(Guid.NewGuid(), Reviewer.Id, 7, 4);
        var reply = Message("@Tao / @tao", root.Id) with { Mentions = [keep, removed] };
        var sibling = Message("@tao", root.Id);
        var sheet = Sheet("Plan", First, new(root) { Replies = [reply, sibling] });
        await using var session = ExcelSdk.FromDocument(Book(sheet));
        var options = new ExcelSearchOptions("tao", ExcelSearchTarget.ThreadedComments) { CommentMessageId = reply.Id };
        var preview = await ExcelSdk.PreviewReplaceAsync(session, options, "Tao");
        var row = Assert.Single(preview.Replacements);
        Assert.Equal(2, row.Match.Occurrences);
        Assert.Equal(reply.Id, row.Match.Comment!.MessageId);
        Assert.Equal("@Tao / @Tao", row.After);
        Assert.Equal(1, row.RemovedMentionCount);
        Assert.Equal(1, preview.RemovedMentionCount);
        ExcelSdk.ApplyReplace(session, preview);

        var updated = ExcelSdk.GetCommentThreads(session, sheet.Id)[First];
        Assert.Equal(root, updated.Root);
        Assert.Equal(sibling, updated.Replies[1]);
        Assert.Equal(keep, Assert.Single(updated.Replies[0].Mentions));
        var clear = await ExcelSdk.PreviewReplaceAsync(session, options with { Query = "*", Wildcards = true, MatchWholeCell = true }, "");
        Assert.Equal(1, clear.RemovedMentionCount);
        ExcelSdk.ApplyReplace(session, clear);
        var cleared = ExcelSdk.GetCommentThreads(session, sheet.Id)[First].Replies[0];
        Assert.Equal(reply.Id, cleared.Id);
        Assert.Equal(root.Id, cleared.ParentId);
        Assert.Empty(cleared.Text);
        Assert.Empty(cleared.Mentions);
    }

    [Fact]
    public async Task ProtectedAndOversizedMessagesRemainInPreviewWithNoChange()
    {
        var locked = Sheet("Locked", First, new(Message("x"))) with { Protection = new WorksheetProtection() };
        var big = Sheet("Long text", First, new(Message("x x x")));
        var allowed = Sheet("Editable", First, new(Message("x")));
        await using var session = ExcelSdk.FromDocument(Book(locked, big, allowed));
        var preview = await ExcelSdk.PreviewReplaceAsync(session, new("x", ExcelSearchTarget.ThreadedComments), new string('z', 16000));
        Assert.Equal(3, preview.MatchCount);
        Assert.Equal(5, preview.OccurrenceCount);
        Assert.Equal(1, preview.ChangeCount);
        Assert.Contains("保护", preview.Replacements[0].BlockedReason);
        Assert.Contains("批注容量", preview.Replacements[1].BlockedReason);
        Assert.True(ExcelSdk.ApplyReplace(session, preview).Changed);
        Assert.Same(locked, ExcelSdk.GetDocument(session).Sheets[0]);
        Assert.Same(big, ExcelSdk.GetDocument(session).Sheets[1]);
        Assert.Equal(16000, ExcelSdk.GetCommentThreads(session, allowed.Id)[First].Root.Text.Length);
    }

    [Fact]
    public void BulkCommandRejectsMissingProtectedAndDuplicateMessagesAtomically()
    {
        var root = Message("Initial");
        var lockedRoot = Message("Protected");
        var plan = Sheet("Plan", First, new(root));
        var archive = Sheet("Locked", Second, new(lockedRoot)) with { Protection = new WorksheetProtection() };
        var book = Book(plan, archive);
        var session = DocumentSession.FromDocument(book);
        var change = new WorksheetCommentTextChange(plan.Id, First, root.Id, root.Id, "Changed", []);
        Assert.Throws<EditConflictException>(() => session.Execute(new SetWorkbookCommentTexts(
            [change, change with { MessageId = Guid.NewGuid() }])));
        Assert.Throws<InvalidDataException>(() => session.Execute(new SetWorkbookCommentTexts([change, change])));
        Assert.Throws<SpreadsheetProtectionException>(() => session.Execute(new SetWorkbookCommentTexts(
            [change, new(archive.Id, Second, lockedRoot.Id, lockedRoot.Id, "Denied", [])])));
        Assert.Same(book, session.Snapshot.Document);
        Assert.Equal(0, session.Snapshot.Revision);
    }

    private static WorksheetCommentMessage Message(string text, Guid? parent = null) =>
        new(Guid.NewGuid(), parent is null ? Owner.Id : Reviewer.Id, text, Time, parent);

    private static Worksheet Sheet(string name, CellAddress address, WorksheetCommentThread thread) =>
        Worksheet.Create(name) with { CommentThreads = ImmutableDictionary<CellAddress, WorksheetCommentThread>.Empty.Add(address, thread) };

    private static WorkbookDocument Book(params Worksheet[] sheets) => new(Guid.NewGuid(), [.. sheets])
    {
        CommentPeople = ImmutableDictionary<Guid, WorksheetCommentPerson>.Empty.Add(Owner.Id, Owner).Add(Reviewer.Id, Reviewer)
    };
}
