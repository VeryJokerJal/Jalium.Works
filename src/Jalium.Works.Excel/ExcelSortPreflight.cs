using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public enum WorksheetSortPreflightStatus { Ready, ReadOnly, Blocked, NoChanges }

/// <summary>A sort request checked against a particular workbook session and revision.</summary>
public sealed class WorksheetSortPreflight
{
    private readonly WeakReference<DocumentSession> _session;

    internal WorksheetSortPreflight(DocumentSession session, DocumentSnapshot snapshot, SortRows sort,
        WorksheetSortPreflightStatus status, CellRange? dataRange, WorksDiagnostic? diagnostic, CellRange? conflictRange = null)
    {
        _session = new(session);
        Sort = sort;
        DocumentId = snapshot.Document.Id;
        Revision = snapshot.Revision;
        Status = status;
        DataRange = dataRange;
        Diagnostic = diagnostic;
        ConflictRange = conflictRange;
    }

    internal SortRows Sort { get; }
    public Guid DocumentId { get; }
    public long Revision { get; }
    public Guid SheetId => Sort.SheetId;
    public CellRange RequestedRange => Sort.Range;
    /// <summary>The records' range after excluding the heading.</summary>
    public CellRange? DataRange { get; }
    /// <summary>A conflicting cell or region, when the validator can locate it.</summary>
    public CellRange? ConflictRange { get; }
    public WorksheetSortPreflightStatus Status { get; }
    public bool IsReady => Status == WorksheetSortPreflightStatus.Ready;
    public WorksDiagnostic? Diagnostic { get; }

    internal void RequireReady(DocumentSession session)
    {
        if (!_session.TryGetTarget(out var owner) || !ReferenceEquals(owner, session))
            throw WorksSdk.Error("REVISION_CONFLICT", "excel-sort", "排序预检属于另一工作簿会话。", "重新检查当前工作簿的排序范围。", true);
        if (!IsReady)
            throw new WorksSdkException(Diagnostic!);
    }
}

public static partial class ExcelSdk
{
    /// <summary>Checks sort settings, range constraints and worksheet permissions without reordering the workbook.</summary>
    public static Task<WorksheetSortPreflight> PreflightSortAsync(WorksSession session, SortRows sort, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sort);
        return session.Start(token => PreflightSortAsync(session.GetEditorSession(), session.GetSnapshot(revision), sort, token),
            cancellationToken, "excel-sort");
    }

    /// <summary>Applies the checked request through the normal revision-checked edit transaction.</summary>
    public static EditResult ApplySortWithPreflight(WorksSession session, WorksheetSortPreflight preflight, Guid? idempotencyKey = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preflight);
        preflight.RequireReady(session.GetEditorSession());
        return session.ApplyCommands(new(preflight.DocumentId, preflight.Revision, idempotencyKey ?? Guid.NewGuid(),
            "excel.sort", [preflight.Sort]));
    }

    internal static Task<WorksheetSortPreflight> PreflightSortAsync(DocumentSession session, DocumentSnapshot snapshot,
        SortRows sort, CancellationToken cancellationToken = default) =>
        Task.Run(() => InspectSort(session, snapshot, sort, cancellationToken), cancellationToken);

    internal static EditResult ApplySortWithPreflight(DocumentSession session, WorksheetSortPreflight preflight)
    {
        preflight.RequireReady(session);
        return session.Execute(new EditCommand(Guid.NewGuid(), preflight.DocumentId, preflight.Revision,
            "local", preflight.Sort, "Desktop"));
    }

    private static WorksheetSortPreflight InspectSort(DocumentSession session, DocumentSnapshot snapshot,
        SortRows sort, CancellationToken token)
    {
        const string location = "excel-sort";
        token.ThrowIfCancellationRequested();
        bool validRange = WorksheetAdvancedFilters.ValidRange(sort.Range);
        CellRange? data = validRange ? sort.DataRange() : null;
        if (session.IsReadOnly)
            return Result(WorksheetSortPreflightStatus.ReadOnly, WorksSdk.Diagnostic("PERMISSION_DENIED", location,
                "工作簿为只读，无法应用排序。", "使用允许编辑的工作簿。"));
        if (snapshot.Document is not WorkbookDocument workbook)
            return Result(WorksheetSortPreflightStatus.Blocked, WorksSdk.Diagnostic("DOCUMENT_KIND_MISMATCH", location,
                "当前文档不是工作簿。", "在网格工作表中选择排序范围。"));
        try
        {
            WorksheetProtectionPolicy.CheckCommand(workbook, sort, token);
            var target = sort.ValidateStructure(workbook, token);
            if (target is not { } resolved ||
                (resolved.Options.Orientation == WorksheetSortOrientation.Columns
                    ? resolved.Data.Left == resolved.Data.Right : resolved.Data.Top == resolved.Data.Bottom))
                return Result(WorksheetSortPreflightStatus.NoChanges, WorksSdk.Diagnostic("SORT_NOTHING_TO_SORT", location,
                    sort.Options.Orientation == WorksheetSortOrientation.Columns ? "请选择至少两列数据。" : "请选择至少两行数据。",
                    "调整排序范围或标题设置。", severity: WorksSeverity.Information));

            _ = WorksheetSorting.Culture(resolved.Options);
            token.ThrowIfCancellationRequested();
            return new(session, snapshot, sort with { Options = resolved.Options }, WorksheetSortPreflightStatus.Ready, resolved.Data, null);
        }
        catch (InvalidDataException) when (!validRange || sort.Range.Count > SortRows.MaximumCells)
        {
            return Result(WorksheetSortPreflightStatus.Blocked, validRange
                ? WorksSdk.Diagnostic("RESOURCE_LIMIT", location, $"一次排序最多支持 {SortRows.MaximumCells:N0} 个单元格。", "缩小排序范围。")
                : WorksSdk.Diagnostic("INVALID_ARGUMENT", location, "排序范围超出工作表或未按左上至右下指定。", "调整排序范围。"));
        }
        catch (ArgumentException error)
        {
            return Result(WorksheetSortPreflightStatus.Blocked, WorksSdk.Diagnostic("INVALID_ARGUMENT", location,
                error.Message, "检查排序范围、排序键和文字顺序。"));
        }
        catch (InvalidOperationException error) when (error is WorksheetSortConstraintException or WorksheetMergeException
            or WorksheetDataTableEditException or SpreadsheetProtectionException or EditConflictException)
        {
            CellRange? conflict = error switch
            {
                WorksheetSortConstraintException constraint => constraint.Range,
                WorksheetMergeException merge => merge.Range,
                WorksheetDataTableEditException table => table.Range,
                SpreadsheetProtectionException { Address: { } address } => new(address, address),
                _ => null
            };
            return Result(WorksheetSortPreflightStatus.Blocked, WorksSdk.Fault(error, location).Diagnostic, conflict);
        }

        WorksheetSortPreflight Result(WorksheetSortPreflightStatus status, WorksDiagnostic diagnostic, CellRange? conflict = null) =>
            new(session, snapshot, sort, status, data, diagnostic, conflict);
    }
}
