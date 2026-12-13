using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>Creates and opens workbook sessions for Excel files and templates, delimited text and JWORK.</summary>
public static partial class ExcelSdk
{
    public const string ThemeUri = "/Jalium.Works.Excel;component/Themes/Excel.jalxaml";

#if WORKS_JALIUM_UI
    /// <summary>Creates the default Excel control theme for an initialized Jalium application.</summary>
    public static Jalium.UI.ResourceDictionary CreateTheme() => WorksTheme.Load(typeof(ExcelEditor), ThemeUri);
#endif

    public static WorksSession Create() => WorksSdk.Create(DocumentKind.Workbook);
    public static WorksSession FromDocument(WorkbookDocument document) => WorksSdk.FromDocument(document);

    /// <summary>Creates an independent workbook from the current revision of an XLTX, XLTM or XLT template.</summary>
    public static WorksSession CreateFromTemplate(WorksSession template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return new WorksSession(DocumentStore.CreateWorkbookFromTemplate(template.GetEditorSession()));
    }

    /// <summary>Opens an XLTX, XLTM or XLT template to create an independent editable workbook.</summary>
    public static Task<WorksSession> CreateFromTemplateAsync(string path, CancellationToken cancellationToken = default) =>
        WorksSdk.Guard(async () => new WorksSession(DocumentStore.CreateWorkbookFromTemplate(
            await DocumentStore.OpenAsync(path, cancellationToken).ConfigureAwait(false))), "open");

    public static WorkbookDocument GetDocument(WorksSession session, long? revision = null) => ProductSession.Read<WorkbookDocument>(session, revision);

    // Read the revision exactly once. Only a completed generation for this very snapshot
    // can participate in a projection. No registration is consulted during a read.
    private static WorkbookCalculation ReadCalculation(WorksSession session, long? revision)
    {
        var workbook = ProductSession.Read<WorkbookDocument>(session, revision, out var snapshot);
        return session.FunctionResults(snapshot) ?? new WorkbookCalculation(workbook);
    }

    /// <summary>Reads the calculation precision mode stored at the requested workbook revision.</summary>
    public static bool GetPrecisionAsDisplayed(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).PrecisionAsDisplayed;

    /// <summary>Changes the precision mode in one undoable edit. Enabling rounds existing editable numeric constants.</summary>
    public static EditResult SetPrecisionAsDisplayed(WorksSession session, bool enabled, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.precision",
            [new SetWorkbookDisplayPrecision(enabled)]));
    }

    /// <summary>Sets a workbook's calculation policy, capturing results when entering manual mode.</summary>
    public static Task<EditResult> SetCalculationModeAsync(WorksSession session, WorkbookCalculationMode mode,
        CancellationToken cancellationToken = default, IProgress<WorkbookRecalculationProgress>? progress = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.RunEditorOperationAsync((engine, token) => engine.SetWorkbookCalculationModeAsync(mode, token, progress, timeProvider),
            cancellationToken);
    }

    /// <summary>Recalculates a workbook or the specified worksheet and commits the resulting revision.</summary>
    public static Task<EditResult> RecalculateAsync(WorksSession session, Guid? worksheetId = null,
        CancellationToken cancellationToken = default, IProgress<WorkbookRecalculationProgress>? progress = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.RunEditorOperationAsync((engine, token) => engine.RecalculateWorkbookAsync(worksheetId, token, progress, timeProvider),
            cancellationToken);
    }

    /// <summary>Reads the page boundaries of a worksheet revision in the same order used for print output.</summary>
    public static ImmutableArray<WorksheetPrintRegion> GetPagination(WorksSession session, Guid sheetId,
        long? revision = null, DateTimeOffset? calculationTime = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return DocumentOutput.GetWorksheetPagination(session.GetSnapshot(revision), sheetId, calculationTime, cancellationToken);
    }

    /// <summary>Gets the active or blocked spill anchored at or projected onto the address in a workbook revision.</summary>
    public static WorksheetSpill? GetSpill(WorksSession session, Guid sheetId, CellAddress address, long? revision = null)
    {
        var calculation = ReadCalculation(session, revision);
        _ = SheetForOutline(calculation.SourceWorkbook, sheetId);
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        return calculation.SpillAt(sheetId, address);
    }

    /// <summary>Reads worksheet outline groups and summary positions at the requested revision.</summary>
    public static WorksheetOutline GetOutline(WorksSession session, Guid sheetId, long? revision = null) =>
        SheetForOutline(GetDocument(session, revision), sheetId).Outline ?? WorksheetOutline.Empty;

    public static EditResult SetOutline(WorksSession session, Guid sheetId, WorksheetOutline? outline, long? expectedRevision = null)
        => ApplyOutlineEdit(session, new SetWorksheetOutline(sheetId, outline), expectedRevision);

    public static EditResult InsertSubtotals(WorksSession session, InsertWorksheetSubtotals command, long? expectedRevision = null)
        => ApplyOutlineEdit(session, command, expectedRevision);

    /// <summary>Projects a rectangular selection by original visible row and column indices.</summary>
    public static WorksheetVisibleSelection GetVisibleSelection(WorksSession session, Guid sheetId, CellRange selection,
        long? revision = null)
    {
        var calculation = ReadCalculation(session, revision);
        _ = SheetForOutline(calculation.SourceWorkbook, sheetId);
        return ProjectVisibleSelection(calculation, sheetId, selection);
    }

    internal static WorksheetVisibleSelection ProjectVisibleSelection(WorkbookCalculation calculation, Guid sheetId, CellRange selection)
    {
        if (!selection.Start.IsValid || !selection.End.IsValid)
            throw new ArgumentOutOfRangeException(nameof(selection));
        var rows = calculation.GetRowVisibility(sheetId);
        var columns = calculation.GetColumnVisibility(sheetId);
        if (!rows.IsComplete) throw new InvalidOperationException("无法完成筛选后的可见选区。");
        int row = rows.CountBefore(selection.Top), column = columns.CountBefore(selection.Left);
        return new([.. Enumerable.Range(row, rows.CountBefore(selection.Bottom + 1) - row).Select(rows.RowAt)],
            [.. Enumerable.Range(column, columns.CountBefore(selection.Right + 1) - column).Select(columns.ColumnAt)]);
    }

    private static Worksheet SheetForOutline(WorkbookDocument workbook, Guid sheetId) =>
        workbook.Sheets.FirstOrDefault(sheet => sheet.Id == sheetId) ?? throw new ArgumentException("找不到工作表。", nameof(sheetId));

    private static EditResult ApplyOutlineEdit(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.outline", [edit]));
    }

    /// <summary>Audits declared and resolved references and evaluation steps at a specific workbook revision.</summary>
    public static Task<WorksheetFormulaAudit> AuditFormulaAsync(WorksSession session, Guid sheetId, CellAddress address,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var calculation = ReadCalculation(session, revision);
        return Task.Run(() => calculation.Audit(new(sheetId, address), cancellationToken), cancellationToken);
    }

    /// <summary>Reads the legacy notes and their cell addresses in a worksheet revision.</summary>
    public static ImmutableDictionary<CellAddress, WorksheetNote> GetNotes(WorksSession session, Guid sheetId, long? revision = null)
        => (GetDocument(session, revision).Sheets.FirstOrDefault(sheet => sheet.Id == sheetId)
            ?? throw new ArgumentException("找不到工作表。", nameof(sheetId))).Notes;

    /// <summary>Creates an editable worksheet chart definition from a rectangle of column data.</summary>
    public static WorksheetChart CreateChart(WorksSession session, Guid sheetId, CellRange range, WorksheetChartKind kind, string title,
        bool firstRowIsHeader = true, bool firstColumnIsCategories = true, long? revision = null)
        => WorksheetCharts.FromSelection(GetDocument(session, revision), sheetId, range, kind, title, firstRowIsHeader, firstColumnIsCategories);

    /// <summary>Resolves sources of a chart in a workbook revision and reports any cache fallback.</summary>
    public static WorksheetChartProjection CalculateChart(WorksSession session, Guid sheetId, Guid chartId, long? revision = null)
    {
        var calculation = ReadCalculation(session, revision);
        var chart = calculation.SourceWorkbook.Sheets.FirstOrDefault(sheet => sheet.Id == sheetId)?.Charts.FirstOrDefault(item => item.Id == chartId) ??
            throw new ArgumentException("找不到工作表图表。", nameof(chartId));
        return calculation.CalculateChart(sheetId, chart);
    }

    /// <summary>Previews splitting one worksheet column at the selected delimiter.</summary>
    public static WorksheetCleanupPreview PreviewTextToColumns(WorksSession session, Guid sheetId, CellRange source,
        CellAddress destination, WorksheetSplitOptions options, long? revision = null)
        => WorksheetCleanup.PreviewTextToColumns(session.GetSnapshot(revision), sheetId, source, destination, options);

    /// <summary>Previews decoding and splitting delimited bytes into the worksheet.</summary>
    public static WorksheetCleanupPreview PreviewDelimitedBytes(WorksSession session, Guid sheetId, CellAddress destination,
        ReadOnlyMemory<byte> bytes, WorksheetTextEncoding encoding, WorksheetSplitOptions options, long? revision = null)
        => WorksheetCleanup.PreviewDelimitedBytes(session.GetSnapshot(revision), sheetId, destination, bytes, encoding, options);

    /// <summary>Previews first-occurrence deduplication and reports original duplicate row indexes.</summary>
    public static WorksheetCleanupPreview PreviewRemoveDuplicates(WorksSession session, Guid sheetId, CellRange range,
        WorksheetDuplicateOptions options, long? revision = null)
        => WorksheetCleanup.PreviewRemoveDuplicates(session.GetSnapshot(revision), sheetId, range, options);

    /// <summary>Infers text fill rules from a single target column and explicit source columns at the given revision.</summary>
    public static WorksheetQuickFillPreview PreviewQuickFill(WorksSession session, Guid sheetId, CellRange target,
        ImmutableArray<int> sourceColumns, ImmutableArray<int> exampleRows = default, bool allowOverwrite = false,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return WorksheetCleanup.PreviewQuickFill(session.GetSnapshot(revision), sheetId, target, sourceColumns,
            exampleRows, allowOverwrite, cancellationToken);
    }

    /// <summary>Applies one explicitly chosen rule as a single, revision-checked undoable change.</summary>
    public static EditResult ApplyQuickFill(WorksSession session, WorksheetQuickFillPreview preview, int candidateIndex)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return ApplyCleanup(session, preview.CreatePlan(candidateIndex), Guid.NewGuid(), "excel.quick-fill");
    }

    /// <summary>Commits the exact cleanup preview as a single undoable command against its original revision.</summary>
    public static EditResult ApplyCleanup(WorksSession session, WorksheetCleanupPreview preview, Guid idempotencyKey, string actorId)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        var command = preview.Command ?? throw new InvalidOperationException("预览没有可应用的编辑。");
        return session.ApplyCommands(new ApplyRequest(preview.DocumentId, preview.Revision, idempotencyKey, actorId, [command]));
    }

    /// <summary>Verifies a workbook structure password locally and removes the edit guard.</summary>
    public static Task<EditResult> RemoveWorkbookProtectionAsync(WorksSession session, string password, CancellationToken cancellationToken = default)
        => RemoveProtectionAsync(session, null, password, cancellationToken);

    /// <summary>Verifies a worksheet password locally and removes the edit guard.</summary>
    public static Task<EditResult> RemoveWorksheetProtectionAsync(WorksSession session, Guid worksheetId, string password,
        CancellationToken cancellationToken = default) => RemoveProtectionAsync(session, worksheetId, password, cancellationToken);

    private static Task<EditResult> RemoveProtectionAsync(WorksSession session, Guid? id, string password, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(password);
        _ = GetDocument(session);
        return session.RemoveSpreadsheetProtectionAsync(id, password, token);
    }

    /// <summary>Finds a match in the specified revision, reporting progress over populated cells.</summary>
    public static Task<WorksheetSearchResult> FindNextAsync(WorksSession session, Guid sheetId, string query, CellAddress after,
        long? revision = null, IProgress<WorksheetSearchProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.FindWorksheetCellsAsync(sheetId, query, after, revision, progress, cancellationToken);
    }

    public static Task<WorksSession> OpenAsync(string path, CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenAsync(path, cancellationToken), DocumentKind.Workbook);

    public static Task<WorksSession> OpenAsync(Stream input, WorksOpenOptions options, CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenAsync(input, options, cancellationToken), DocumentKind.Workbook);

    public static Task<WorksSession> OpenProtectedAsync(string path, string password, CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenProtectedAsync(path, password, cancellationToken), DocumentKind.Workbook);

    public static Task<WorksSession> OpenProtectedAsync(Stream input, WorksOpenOptions options, string password,
        CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenProtectedAsync(input, options, password, cancellationToken), DocumentKind.Workbook);
}
