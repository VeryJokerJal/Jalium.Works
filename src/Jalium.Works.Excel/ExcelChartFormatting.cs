using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Changes chart axes, labels, legend or description in an undoable workbook edit.</summary>
    public static EditResult SetChartFormatting(WorksSession session, Guid sheetId, Guid chartId,
        WorksheetChartFormatting? formatting, long? expectedRevision = null) =>
        ChangeChart(session, sheetId, chartId, chart => chart with { Formatting = formatting }, expectedRevision);

    /// <summary>Changes one series color and analysis settings while retaining its data and cache.</summary>
    public static EditResult SetChartSeriesFormatting(WorksSession session, Guid sheetId, Guid chartId, Guid seriesId,
        WorksheetChartSeriesFormatting? formatting, long? expectedRevision = null) =>
        ChangeChart(session, sheetId, chartId, chart =>
        {
            var series = chart.Series.FirstOrDefault(item => item.Id == seriesId) ??
                throw new ArgumentException("找不到图表数据系列。", nameof(seriesId));
            return chart with { Series = chart.Series.Replace(series, series with { Formatting = formatting }) };
        }, expectedRevision);

    private static EditResult ChangeChart(WorksSession session, Guid sheetId, Guid chartId,
        Func<WorksheetChart, WorksheetChart> edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook)
            throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var chart = SheetForOutline(workbook, sheetId).Charts.FirstOrDefault(item => item.Id == chartId) ??
            throw new ArgumentException("找不到工作表图表。", nameof(chartId));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.charts",
            [new SetWorksheetChart(sheetId, chartId, edit(chart))]));
    }
}
