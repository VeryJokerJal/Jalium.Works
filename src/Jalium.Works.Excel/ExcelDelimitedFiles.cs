using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Previews typed delimited data against a worksheet revision and reports the precise source choices.</summary>
    public static WorksheetDelimitedImportPreview PreviewDelimitedImport(WorksSession session, Guid sheetId, CellAddress destination,
        ReadOnlyMemory<byte> bytes, string sourceName, WorksheetDelimitedImportOptions options, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return WorksheetCleanup.PreviewDelimitedImport(session.GetSnapshot(revision), sheetId, destination, bytes, sourceName, options, cancellationToken);
    }

    /// <summary>Commits the previewed cells and import record as one undoable operation.</summary>
    public static EditResult ApplyDelimitedImport(WorksSession session, WorksheetDelimitedImportPreview preview, Guid idempotencyKey, string actorId)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        var edit = preview.CreateEdit() ?? throw new InvalidOperationException("文本导入预览没有可应用的修改。");
        var plan = preview.Changes;
        if (!ReferenceEquals(session.GetSnapshot(plan.Revision).Document, preview.Basis.Document))
            throw new ArgumentException("预览来自不同的工作簿快照。", nameof(preview));
        return session.ApplyCommands(new ApplyRequest(plan.DocumentId, plan.Revision, idempotencyKey, actorId, [edit]));
    }

    public static ImmutableArray<WorksheetDelimitedImportRecord> GetDelimitedImports(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).DelimitedImports;

    /// <summary>Writes one selected worksheet as delimited text from a fixed revision.</summary>
    public static async Task WriteDelimitedAsync(WorksSession session, Guid sheetId, Stream output,
        WorksheetDelimitedExportOptions options, long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite) throw new ArgumentException("目标流不可写。", nameof(output));
        var workbook = GetDocument(session, revision);
        var bytes = await Task.Run(() => WorksheetCleanup.ExportDelimited(workbook, sheetId, options, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }
}
