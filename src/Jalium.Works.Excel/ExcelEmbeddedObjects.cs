using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>A single, reviewable cell update. It holds no executable content or network target.</summary>
public sealed class ExcelControlChange
{
    internal ExcelControlChange(WorksSession session, long revision, Guid sheet, WorksheetEmbeddedView view, int value, SetCells edit)
    {
        Session = session;
        Edit = edit;
        Revision = revision;
        SheetId = sheet;
        Target = view.Object.LinkedCell!.Value;
        ObjectId = view.Object.Id;
        Before = view.Value;
        After = value;
        IsCheckBox = view.Object.Control == WorksheetFormKind.CheckBox;
    }

    internal WorksSession Session { get; }
    internal SetCells Edit { get; }
    public long Revision { get; }
    public Guid SheetId { get; }
    public Guid ObjectId { get; }
    public CellAddress Target { get; }
    public int? Before { get; }
    public int After { get; }
    public bool IsCheckBox { get; }
    public string CellText => Edit.Values[Target]!.Input;
}

public static partial class ExcelSdk
{
    public static ImmutableArray<WorksheetEmbeddedView> GetEmbeddedObjects(WorksSession session, Guid sheetId, long? revision = null)
    {
        var book = GetDocument(session, revision);
        var sheet = SheetForOutline(book, sheetId);
        var views = WorksheetEmbeddedObjects.Describe(sheet);
        if (session.State != WorksSessionState.Ready)
            return [.. views.Select(item => item with { CanUpdateCell = false, Status = "当前会话只读。" })];
        WorkbookCalculation? calculation = null;
        return [.. views.Select(view => view.CanUpdateCell && view.Object.LinkedCell is { } target &&
            (calculation ??= new(book)).IsCalculatedDestination(sheetId, target)
                ? view with { CanUpdateCell = false, Status = "关联单元格属于计算区域。" } : view)];
    }

    public static ExcelControlChange PrepareControlChange(WorksSession session, Guid sheetId, Guid objectId,
        int value, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not WorkbookDocument workbook)
            throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        if (session.State != WorksSessionState.Ready)
            throw new InvalidOperationException("当前会话只读。");
        var sheet = SheetForOutline(workbook, sheetId);
        var edit = ControlEdit(sheet, objectId, value, new WorkbookCalculation(workbook), out var view);
        return new(session, snapshot.Revision, sheetId, view, value, edit);
    }

    internal static SetCells ControlEdit(Worksheet sheet, Guid objectId, int value, WorkbookCalculation calculation,
        out WorksheetEmbeddedView view)
    {
        var item = sheet.EmbeddedObjects.FirstOrDefault(item => item.Id == objectId) ??
            throw new ArgumentException("找不到工作表控件。", nameof(objectId));
        view = WorksheetEmbeddedObjects.Describe(sheet, item);
        if (!view.CanUpdateCell || item.LinkedCell is not { } target)
            throw new InvalidOperationException(view.Status);
        if (!WorksheetEmbeddedObjects.TryValue(item, value.ToString(CultureInfo.InvariantCulture), out _))
            throw new ArgumentOutOfRangeException(nameof(value), "控件值超出允许的范围。");
        if (calculation.IsCalculatedDestination(sheet.Id, target))
            throw new InvalidOperationException("不能通过表单控件更改计算区域。");
        bool check = item.Control == WorksheetFormKind.CheckBox;
        string text = check ? (value == 1 ? "TRUE" : "FALSE") : value.ToString(CultureInfo.InvariantCulture);
        var cell = new Cell(text, check ? CellValueKind.Boolean : CellValueKind.Number, sheet.Cells.GetValueOrDefault(target)?.Style);
        return new(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(target, cell));
    }

    /// <summary>Call after explicit approval. Applies through the normal worksheet edit, validation and history path.</summary>
    public static EditResult ApplyControlChange(WorksSession session, ExcelControlChange change)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(change);
        if (change.Session != session) throw new ArgumentException("控件预览来自其他工作簿会话。", nameof(change));
        var snapshot = session.GetSnapshot();
        if (snapshot.Revision != change.Revision) throw new InvalidOperationException("工作簿已变化，请重新预览控件值。");
        return session.ApplyCommands(new(session.DocumentId, change.Revision, Guid.NewGuid(), "excel.formControl", [change.Edit]));
    }
}
