using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Creates a chart definition linked to a worksheet pivot report.</summary>
    public static WorksheetChart CreatePivotChart(WorksSession session, Guid reportSheetId, Guid pivotId,
        WorksheetChartKind kind = WorksheetChartKind.Column, string? title = null, WorksheetChartAnchor? anchor = null,
        long? revision = null) =>
        WorkbookPivotCharts.FromPivot(GetDocument(session, revision), reportSheetId, pivotId, kind, title, anchor);

    public static EditResult SetPivotChart(WorksSession session, Guid destinationSheetId, WorksheetChart chart,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(chart);
        if (chart.Pivot is not { IsLinked: true }) throw new ArgumentException("图表需要关联透视表。", nameof(chart));
        return ApplyPivotEdit(session, new SetWorksheetChart(destinationSheetId, chart.Id, chart), expectedRevision);
    }

    public static ImmutableArray<WorkbookPivotChartMember> GetPivotChartMembers(WorksSession session, Guid chartSheetId,
        Guid chartId, int sourceField, long? revision = null)
    {
        var workbook = GetDocument(session, revision);
        var chart = FindPivotChart(workbook, chartSheetId, chartId);
        return WorkbookPivotCharts.Members(WorkbookPivotCharts.GetReport(workbook, chart), sourceField);
    }

    /// <summary>Selects members through the chart. An empty selection clears the field's member filter.</summary>
    public static EditResult SelectPivotChartMembers(WorksSession session, Guid chartSheetId, Guid chartId, int sourceField,
        ImmutableArray<FormulaValue> members, long? expectedRevision = null)
    {
        var snapshot = session.GetSnapshot(expectedRevision);
        var workbook = snapshot.Document as WorkbookDocument ?? throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var chart = FindPivotChart(workbook, chartSheetId, chartId);
        var report = WorkbookPivotCharts.GetReport(workbook, chart);
        var updated = WorkbookPivotCharts.SelectMembers(report, sourceField, members);
        return ApplyPivotEdit(session, new SetWorksheetPivot(chart.Pivot!.SheetId, updated), snapshot.Revision);
    }

    /// <summary>Applies a layout change to the report through its linked chart.</summary>
    public static EditResult SetPivotChartLayout(WorksSession session, Guid chartSheetId, Guid chartId, WorkbookPivotDefinition layout,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var snapshot = session.GetSnapshot(expectedRevision);
        var workbook = snapshot.Document as WorkbookDocument ?? throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var chart = FindPivotChart(workbook, chartSheetId, chartId);
        if (chart.Pivot!.PivotId != layout.Id)
            throw new ArgumentException("布局必须属于图表关联的透视表。", nameof(layout));
        return ApplyPivotEdit(session, new SetWorksheetPivot(chart.Pivot.SheetId, layout), snapshot.Revision);
    }

    private static WorksheetChart FindPivotChart(WorkbookDocument workbook, Guid chartSheetId, Guid chartId) =>
        workbook.Sheets.FirstOrDefault(sheet => sheet.Id == chartSheetId)?.Charts.FirstOrDefault(chart =>
            chart.Id == chartId && chart.Pivot is { IsLinked: true }) ??
        throw new WorksheetPivotException("找不到已关联透视表的图表。");
}
