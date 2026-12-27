using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    public static ImmutableArray<WorksheetAdvancedChart> GetAdvancedCharts(WorksSession session, Guid sheetId, long? revision = null) =>
        WorksheetAdvancedCharts.Get(GetDocument(session, revision).Sheets.FirstOrDefault(sheet => sheet.Id == sheetId)
            ?? throw new ArgumentException("找不到工作表。", nameof(sheetId)));

    public static WorksheetAdvancedChart PreviewAdvancedChart(WorksSession session, Guid sheetId, CellRange range,
        WorksheetAdvancedChartKind kind, string title, WorksheetAdvancedChartOptions? options = null, long? revision = null) =>
        WorksheetAdvancedCharts.FromSelection(GetDocument(session, revision), sheetId, range, kind, title, options);

    public static EditResult InsertAdvancedChart(WorksSession session, Guid sheetId, Guid chartId, CellRange range,
        WorksheetAdvancedChartKind kind, string title, WorksheetAdvancedChartOptions? options = null, long? expectedRevision = null) =>
        AdvancedChartCommand(session, new InsertWorksheetAdvancedChart(sheetId, chartId, range, kind, title, options), expectedRevision);

    public static EditResult MoveAdvancedChart(WorksSession session, Guid sheetId, Guid chartId, WorksheetChartAnchor anchor,
        long? expectedRevision = null) =>
        AdvancedChartCommand(session, new PlaceWorksheetAdvancedChart(sheetId, chartId,
            anchor ?? throw new ArgumentNullException(nameof(anchor))), expectedRevision);

    public static EditResult RemoveAdvancedChart(WorksSession session, Guid sheetId, Guid chartId, long? expectedRevision = null) =>
        AdvancedChartCommand(session, new PlaceWorksheetAdvancedChart(sheetId, chartId, null), expectedRevision);

    private static EditResult AdvancedChartCommand(WorksSession session, DocumentEdit command, long? revision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not WorkbookDocument) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.advancedCharts", [command]));
    }
}
