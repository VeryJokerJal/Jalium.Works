using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>The input to place at the same address on each target worksheet. An empty string clears the input.</summary>
public readonly record struct WorksheetCellInput(string Text, CellValueKind Kind = CellValueKind.Auto);

public sealed class ExcelWorksheetGroupEditPreview
{
    internal ExcelWorksheetGroupEditPreview(DocumentSnapshot snapshot, ImmutableArray<Guid> sheets, DocumentEdit edit)
    {
        DocumentId = snapshot.Document.Id;
        Revision = snapshot.Revision;
        SheetIds = sheets;
        Edit = edit;
        ValidationIssues = WorksheetValidationRules.Preview(WorksheetManagement.Workbook(snapshot.Document), edit);
    }

    public Guid DocumentId { get; }
    public long Revision { get; }
    public ImmutableArray<Guid> SheetIds { get; }
    public ImmutableArray<WorksheetValidationIssue> ValidationIssues { get; }
    internal DocumentEdit Edit { get; }
}

public static partial class ExcelSdk
{
    public static WorksheetTabSelection GetWorksheetTabSelection(WorksSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.GetEditorSession().GetWorksheetTabs();
    }

    /// <summary>Changes the saved workbook view without changing the document revision or undo history.</summary>
    public static WorksheetTabSelection SelectWorksheetTabs(WorksSession session, Guid activeSheetId, ImmutableArray<Guid> selectedSheetIds)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.GetEditorSession().SelectWorksheetTabs(activeSheetId, selectedSheetIds);
    }

    public static ExcelWorksheetGroupEditPreview PreviewWorksheetGroupInput(WorksSession session, ImmutableArray<Guid> sheetIds,
        ImmutableDictionary<CellAddress, WorksheetCellInput> values, CultureInfo? culture = null, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        var workbook = WorksheetManagement.Workbook(snapshot.Document);
        var targets = WorksheetTabs.SelectedGrids(workbook, sheetIds);
        return new(snapshot, [.. targets.Select(sheet => sheet.Id)], PlanGroupInput(workbook, targets, values, culture ?? CultureInfo.InvariantCulture));
    }

    public static ExcelWorksheetGroupEditPreview PreviewWorksheetGroupNumberFormat(WorksSession session, ImmutableArray<Guid> sheetIds,
        CellRange range, string? code, long? revision = null) => PreviewGroupCells(session, sheetIds, range.Count, revision,
            (workbook, sheet) => PrepareNumberFormat(sheet, range, code));

    public static ExcelWorksheetGroupEditPreview PreviewWorksheetGroupFill(WorksSession session, ImmutableArray<Guid> sheetIds,
        CellRange range, FillDirection direction, long? revision = null) => PreviewGroupCells(session, sheetIds, range.Count, revision,
            (workbook, sheet) => new FillRange(sheet.Id, range, direction).Prepare(workbook));

    public static ExcelWorksheetGroupEditPreview PreviewWorksheetGroupPaste(WorksSession session, ImmutableArray<Guid> sheetIds,
        CellAddress destination, WorksheetCellClipboard source, WorksheetCellPasteOptions options = default, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        var targets = WorksheetTabs.SelectedGrids(WorksheetManagement.Workbook(snapshot.Document), sheetIds);
        return new(snapshot, [.. targets.Select(sheet => sheet.Id)], PlanGroupPaste(snapshot, targets, destination, source, options).Edit);
    }

    /// <summary>Copies the source rectangle to the same addresses on the other selected worksheets.</summary>
    public static ExcelWorksheetGroupEditPreview PreviewFillAcrossWorksheets(WorksSession session, Guid sourceSheetId,
        ImmutableArray<Guid> sheetIds, CellRange range, WorksheetCellPasteMode mode = WorksheetCellPasteMode.All, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        var group = WorksheetTabs.SelectedGrids(WorksheetManagement.Workbook(snapshot.Document), sheetIds);
        var plan = PlanFillAcross(snapshot, group, sourceSheetId, range, mode);
        return new(snapshot, [.. group.Where(sheet => sheet.Id != sourceSheetId).Select(sheet => sheet.Id)], plan);
    }

    public static EditResult ApplyWorksheetGroupEdit(WorksSession session, ExcelWorksheetGroupEditPreview preview,
        bool acceptWarnings = false, Guid? idempotencyKey = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.ValidationIssues.FirstOrDefault(issue => issue.Alert == WorksheetValidationAlert.Stop) is { } stop)
            throw new WorksheetValidationException(stop.Address, stop.RuleId, stop.Message) { SheetId = stop.SheetId };
        if (!acceptWarnings && !preview.ValidationIssues.IsEmpty)
            throw new InvalidOperationException("请确认组内工作表的数据验证提示后再提交。");
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, idempotencyKey ?? Guid.NewGuid(),
            "excel.worksheetGroup", [preview.Edit]));
    }

    private static ExcelWorksheetGroupEditPreview PreviewGroupCells(WorksSession session, ImmutableArray<Guid> sheetIds,
        long cells, long? revision, Func<WorkbookDocument, Worksheet, SetCells> prepare)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        var workbook = WorksheetManagement.Workbook(snapshot.Document);
        var targets = WorksheetTabs.SelectedGrids(workbook, sheetIds);
        CheckGroupCellBudget(cells, targets.Length);
        return new(snapshot, [.. targets.Select(sheet => sheet.Id)], new SetWorkbookCells([.. targets.Select(sheet => prepare(workbook, sheet))]));
    }

    internal static void CheckGroupCellBudget(long cells, int sheetCount)
    {
        if (cells < 0 || sheetCount < 1 || cells > DocumentValidation.MaximumCells / sheetCount)
            throw new InvalidOperationException("组内编辑总量超过 750,000 个单元格。请缩小选区或工作表组。");
    }

    internal static SetWorkbookCells PlanGroupInput(WorkbookDocument workbook, ImmutableArray<Worksheet> targets,
        ImmutableDictionary<CellAddress, WorksheetCellInput> values, CultureInfo culture, WorkbookCalculation? calculation = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        CheckGroupCellBudget(values.Count, targets.Length);
        if (values.Any(input => !input.Key.IsValid || input.Value.Text is null || !Enum.IsDefined(input.Value.Kind)))
            throw new ArgumentException("组内输入包含无效地址、文本或类型。", nameof(values));
        calculation ??= new WorkbookCalculation(workbook);
        return new([.. targets.Select(sheet =>
        {
            var changes = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
            foreach (var (address, input) in values)
            {
                var previous = sheet.Cells.GetValueOrDefault(address);
                var kind = input.Kind == CellValueKind.Auto && previous?.Style is { } style &&
                    (style.NumberFormatCode == "@" || style.BuiltInNumberFormatId == 49) ? CellValueKind.Text : input.Kind;
                var replacement = ConvertCellText(sheet, address, previous, input.Text, kind, workbook.DateSystem, calculation, culture);
                if (replacement != previous) changes.Add(address, replacement);
            }
            return new SetCells(sheet.Id, changes.ToImmutable());
        })]);
    }

    internal static (EditBatch Edit, CellRange Range, int ConvertedDateCells) PlanGroupPaste(DocumentSnapshot snapshot, ImmutableArray<Worksheet> targets,
        CellAddress destination, WorksheetCellClipboard source, WorksheetCellPasteOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.Validate();
        if (!Enum.IsDefined(options.Mode)) throw new ArgumentOutOfRangeException(nameof(options));
        if (!destination.IsValid) throw new ArgumentOutOfRangeException(nameof(destination));
        CheckGroupCellBudget((long)source.Rows.Length * source.Columns.Length, targets.Length);
        var workbook = WorksheetManagement.Workbook(snapshot.Document);
        WorksheetClipboardMap? destinationMap = null;
        var opening = ImmutableArray.CreateBuilder<DocumentEdit>();
        var cellEdits = ImmutableArray.CreateBuilder<SetCells>();
        var finishing = ImmutableArray.CreateBuilder<DocumentEdit>();
        int convertedDates = 0;
        foreach (var sheet in targets)
        {
            var map = WorksheetClipboardMap.Create(workbook, sheet.Id, destination, source, options);
            if (destinationMap is not null && !destinationMap.SameDestination(map))
                throw new InvalidOperationException("组内工作表的可见目标行列不同。请调整筛选或关闭仅粘贴到可见目标。");
            destinationMap ??= map;
            var paste = PlanWorksheetCellPaste(snapshot, sheet, map, source, options, grouped: true);
            convertedDates += paste.ConvertedDateCells;
            foreach (var edit in paste.Edit.Edits)
            {
                if (edit is SetCells cells) cellEdits.Add(cells);
                else if (edit is DeleteWorksheetMerge or SetWorkbookName) opening.Add(edit);
                else finishing.Add(edit);
            }
        }
        // Validation formulas must see all target values together, after any old merges have been removed.
        if (cellEdits.Count != 0) opening.Add(new SetWorkbookCells(cellEdits.ToImmutable()));
        opening.AddRange(finishing);
        return (new EditBatch(opening.ToImmutable()), destinationMap!.Bounds, convertedDates);
    }

    internal static EditBatch PlanFillAcross(DocumentSnapshot snapshot, ImmutableArray<Worksheet> group, Guid sourceSheetId,
        CellRange range, WorksheetCellPasteMode mode)
    {
        var source = group.FirstOrDefault(sheet => sheet.Id == sourceSheetId);
        if (source is null || group.Length < 2)
            throw new InvalidOperationException("请选择当前工作表和至少一张填充目标工作表。");
        var workbook = WorksheetManagement.Workbook(snapshot.Document);
        var packet = CopyCells(source, range, new WorkbookCalculation(workbook), visibleOnly: false);
        return PlanGroupPaste(snapshot, [.. group.Where(sheet => sheet.Id != sourceSheetId)], new(range.Top, range.Left), packet, new(Mode: mode)).Edit;
    }
}
