using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>Shows the exact note and the structured information lost when converting a thread.</summary>
public sealed class ExcelCommentConversionPreview
{
    internal ExcelCommentConversionPreview(Guid documentId, long revision, Guid sheetId, CellAddress address,
        Guid threadId, WorksheetNote? note, ImmutableArray<string> losses)
    {
        DocumentId = documentId;
        Revision = revision;
        SheetId = sheetId;
        Address = address;
        ThreadId = threadId;
        Note = note;
        Losses = losses;
    }

    public Guid DocumentId { get; }
    public long Revision { get; }
    public Guid SheetId { get; }
    public CellAddress Address { get; }
    public Guid ThreadId { get; }
    public WorksheetNote? Note { get; }
    public ImmutableArray<string> Losses { get; }
    public string? BlockedReason => Note is null ? "批注正文、作者和时间超出备注容量，无法完整转换。" : null;

    internal ImmutableArray<DocumentEdit> Confirm(bool acknowledgeLoss)
    {
        if (!acknowledgeLoss) throw new InvalidOperationException("请先确认转为备注时会丢失的线程信息。");
        if (Note is null) throw new InvalidOperationException(BlockedReason);
        return [new SetWorksheetCommentThread(SheetId, Address, null), new SetWorksheetNote(SheetId, Address, Note)];
    }
}

public static partial class ExcelSdk
{
    public static ImmutableDictionary<Guid, WorksheetCommentPerson> GetCommentPeople(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).CommentPeople;

    public static ImmutableDictionary<CellAddress, WorksheetCommentThread> GetCommentThreads(WorksSession session, Guid sheetId,
        long? revision = null) => CommentSheet(GetDocument(session, revision), sheetId).CommentThreads;

    /// <summary>Sets or removes a thread and registers any new participant identities in one edit.</summary>
    public static EditResult SetCommentThread(WorksSession session, Guid sheetId, CellAddress address, WorksheetCommentThread? thread,
        ImmutableArray<WorksheetCommentPerson> newPeople = default, long? expectedRevision = null, Guid? idempotencyKey = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var revision = expectedRevision ?? session.GetSnapshot().Revision;
        return session.ApplyCommands(new(session.DocumentId, revision, idempotencyKey ?? Guid.NewGuid(), "excel.comments",
            [new SetWorksheetCommentThread(sheetId, address, thread, newPeople)]));
    }

    public static ExcelCommentConversionPreview PreviewCommentAsNote(WorksSession session, Guid sheetId, CellAddress address,
        long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PreviewCommentAsNote(session.GetSnapshot(revision), sheetId, address);
    }

    /// <summary>Converts a preview from the current workbook revision as a single undoable edit.</summary>
    public static EditResult ConvertCommentToNote(WorksSession session, ExcelCommentConversionPreview preview, bool acknowledgeLoss,
        Guid? idempotencyKey = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, idempotencyKey ?? Guid.NewGuid(), "excel.comments",
            preview.Confirm(acknowledgeLoss)));
    }

    internal static ExcelCommentConversionPreview PreviewCommentAsNote(DocumentSnapshot snapshot, Guid sheetId, CellAddress address)
    {
        if (snapshot.Document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        var sheet = CommentSheet(workbook, sheetId);
        if (!sheet.CommentThreads.TryGetValue(address, out var thread))
            throw new InvalidOperationException("所选单元格没有线程批注。");

        var losses = ImmutableArray.CreateBuilder<string>();
        losses.Add("备注会保留正文、作者和时间的纯文本，失去线程标识与解决状态。");
        if (!thread.Replies.IsEmpty) losses.Add("回复会合并到备注正文，失去回复之间的层级关系。");
        if (!thread.Root.Mentions.IsEmpty || thread.Replies.Any(reply => !reply.Mentions.IsEmpty))
            losses.Add("@提及会保留显示文字，失去与参与者身份的关联。");

        var text = new StringBuilder();
        foreach (var message in thread.Replies.Prepend(thread.Root))
        {
            if (text.Length > 0) text.Append("\n\n");
            text.Append(workbook.CommentPeople[message.PersonId].DisplayName);
            if (message.CreatedAt is { } date)
                text.Append('\n').Append(date.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF 'UTC'", CultureInfo.InvariantCulture));
            text.Append('\n').Append(message.Text);
            if (text.Length > WorksheetNotes.MaximumTextLength)
                return new(workbook.Id, snapshot.Revision, sheetId, address, thread.Id, null, losses.ToImmutable());
        }

        string author = workbook.CommentPeople[thread.Root.PersonId].DisplayName;
        if (WorksheetNotes.IsThreadPlaceholderAuthor(author)) author = "批注";
        return new(workbook.Id, snapshot.Revision, sheetId, address, thread.Id,
            new WorksheetNote(thread.Id, author, text.ToString()), losses.ToImmutable());
    }

    private static Worksheet CommentSheet(WorkbookDocument workbook, Guid sheetId) =>
        workbook.Sheets.FirstOrDefault(sheet => sheet.Id == sheetId)
            ?? throw new ArgumentException("找不到工作表。", nameof(sheetId));
}
