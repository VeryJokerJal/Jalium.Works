using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public sealed class ExcelWorksheetCopyPreview
{
    internal ExcelWorksheetCopyPreview(Guid documentId, long revision, CopyWorksheet command, WorksheetCopyPreview result)
    {
        DocumentId = documentId;
        Revision = revision;
        Command = command;
        Result = result;
    }

    public Guid DocumentId { get; }
    public long Revision { get; }
    public WorksheetCopyPreview Result { get; }
    internal CopyWorksheet Command { get; }
}

public static partial class ExcelSdk
{
    public static EditResult AddWorksheet(WorksSession session, Worksheet sheet, long? expectedRevision = null, Guid? idempotencyKey = null)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        return ApplyWorksheetStructure(session, new AddWorksheet(sheet), expectedRevision, idempotencyKey);
    }

    public static EditResult RenameWorksheet(WorksSession session, Guid sheetId, string name,
        long? expectedRevision = null, Guid? idempotencyKey = null) =>
        ApplyWorksheetStructure(session, new RenameWorksheet(sheetId, name), expectedRevision, idempotencyKey);

    public static EditResult DeleteWorksheet(WorksSession session, Guid sheetId,
        long? expectedRevision = null, Guid? idempotencyKey = null) =>
        ApplyWorksheetStructure(session, new DeleteWorksheet(sheetId), expectedRevision, idempotencyKey);

    public static EditResult MoveWorksheet(WorksSession session, Guid sheetId, Guid? beforeSheetId = null,
        long? expectedRevision = null, Guid? idempotencyKey = null) =>
        ApplyWorksheetStructure(session, new MoveWorksheet(sheetId, beforeSheetId), expectedRevision, idempotencyKey);

    public static EditResult SetWorksheetVisibility(WorksSession session, Guid sheetId, WorksheetVisibility visibility,
        long? expectedRevision = null, Guid? idempotencyKey = null) =>
        ApplyWorksheetStructure(session, new SetWorksheetVisibility(sheetId, visibility), expectedRevision, idempotencyKey);

    public static EditResult SetWorksheetTabColor(WorksSession session, Guid sheetId, string? rgb,
        long? expectedRevision = null, Guid? idempotencyKey = null) =>
        ApplyWorksheetStructure(session, new SetWorksheetTabColor(sheetId, rgb), expectedRevision, idempotencyKey);

    /// <summary>Prepares a copy of a worksheet in its existing workbook, including its names and object identities.</summary>
    public static ExcelWorksheetCopyPreview PreviewCopyWorksheet(WorksSession session, Guid sourceSheetId,
        string? requestedName = null, Guid? beforeSheetId = null, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PrepareWorksheetCopy(session.GetSnapshot(revision), new(sourceSheetId, Guid.NewGuid(), requestedName, beforeSheetId));
    }

    public static EditResult ApplyWorksheetCopy(WorksSession session, ExcelWorksheetCopyPreview preview, Guid? idempotencyKey = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, idempotencyKey ?? Guid.NewGuid(), "excel.worksheets",
            [preview.Command]));
    }

    internal static ExcelWorksheetCopyPreview PrepareWorksheetCopy(DocumentSnapshot snapshot, CopyWorksheet command) =>
        new(snapshot.Document.Id, snapshot.Revision, command, command.Preview(WorksheetManagement.Workbook(snapshot.Document)));

    private static EditResult ApplyWorksheetStructure(WorksSession session, DocumentEdit edit, long? expectedRevision, Guid? idempotencyKey)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.ApplyCommands(new(session.DocumentId, expectedRevision ?? session.GetSnapshot().Revision,
            idempotencyKey ?? Guid.NewGuid(), "excel.worksheets", [edit]));
    }
}
