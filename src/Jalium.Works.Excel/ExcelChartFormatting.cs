using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Changes chart axes, labels, legend or description in an undoable workbook edit.</summary>
    public static EditResult SetChartFormatting(WorksSession session, Guid sheetId, Guid chartId,
        WorksheetChartFormatting? formatting, long? expectedRevision = null) =>
        ChangeChart(session, sheetId, chartId, chart => chart with { Formatting = formatting }, expectedRevision);

    /// <summary>Sets grouping on an ordinary or pivot category chart. Use SetChartCombination for per-group assignments.</summary>
    public static EditResult SetChartGrouping(WorksSession session, Guid sheetId, Guid chartId,
        WorksheetChartGrouping grouping, long? expectedRevision = null) =>
        ChangeChart(session, sheetId, chartId, chart =>
        {
            if (!chart.Kind.SupportsStacking()) throw new ArgumentException("请在柱形、条形、面积或折线图上设置堆积方式。", nameof(chartId));
            if (!Enum.IsDefined(grouping)) throw new ArgumentOutOfRangeException(nameof(grouping));
            return chart with { Grouping = grouping };
        }, expectedRevision);

    public static EditResult SetChartDataTable(WorksSession session, Guid sheetId, Guid chartId,
        WorksheetChartDataTable? table, long? expectedRevision = null) =>
        ChangeChart(session, sheetId, chartId, chart =>
        {
            if (table is not null && !chart.Kind.SupportsDataTable())
                throw new ArgumentException("此图表类型不支持数据表。", nameof(chartId));
            var format = (chart.Formatting ?? new()) with { DataTable = table };
            return chart with { Formatting = format == new WorksheetChartFormatting() ? null : format };
        }, expectedRevision);

    public static EditResult SetChartPalette(WorksSession session, Guid sheetId, Guid chartId,
        WorksheetChartPalette palette, long? expectedRevision = null) =>
        ChangeChart(session, sheetId, chartId, chart => WorksheetChartPalettes.Apply(chart, palette), expectedRevision);

    public static WorksheetChartTemplate CaptureChartTemplate(WorksSession session, Guid sheetId, Guid chartId,
        long? revision = null)
    {
        var chart = SheetForOutline(GetDocument(session, revision), sheetId).Charts.FirstOrDefault(c => c.Id == chartId)
            ?? throw new ArgumentException("找不到工作表图表。", nameof(chartId));
        return WorksheetChartTemplate.Capture(chart);
    }

    public static EditResult ApplyChartTemplate(WorksSession session, Guid sheetId, Guid chartId,
        WorksheetChartTemplate template, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        return ChangeChart(session, sheetId, chartId, template.ApplyTo, expectedRevision);
    }

    /// <summary>Changes one series color and analysis settings while retaining its data and cache.</summary>
    public static EditResult SetChartSeriesFormatting(WorksSession session, Guid sheetId, Guid chartId, Guid seriesId,
        WorksheetChartSeriesFormatting? formatting, long? expectedRevision = null) =>
        ChangeChart(session, sheetId, chartId, chart =>
        {
            var series = chart.Series.FirstOrDefault(item => item.Id == seriesId) ??
                throw new ArgumentException("找不到图表数据系列。", nameof(seriesId));
            return chart with { Series = chart.Series.Replace(series, series with { Formatting = formatting }) };
        }, expectedRevision);

    /// <summary>Assigns every category series by ID in one undoable edit. An omitted right scale retains its current settings.</summary>
    public static EditResult SetChartCombination(WorksSession session, Guid sheetId, Guid chartId,
        IReadOnlyDictionary<Guid, WorksheetComboSeries> series, WorksheetChartAxis? secondaryValueAxis = null,
        long? expectedRevision = null) =>
        ChangeChart(session, sheetId, chartId, chart =>
        {
            ArgumentNullException.ThrowIfNull(series);
            if (chart.Pivot is not null || chart.Kind is not (WorksheetChartKind.Column or WorksheetChartKind.Area or
                WorksheetChartKind.Line or WorksheetChartKind.Combo))
                throw new ArgumentException("仅可将普通柱形图、面积图或折线图组合。", nameof(chartId));
            if (series.Count != chart.Series.Length || chart.Series.Any(s => !series.TryGetValue(s.Id, out var value) || value is null))
                throw new ArgumentException("请按系列标识指定所有系列的图形与坐标轴。", nameof(series));
            var result = chart with
            {
                Kind = WorksheetChartKind.Combo, Grouping = WorksheetChartGrouping.Standard,
                Series = [.. chart.Series.Select(s => s with { Combo = series[s.Id] })]
            };
            var axis = secondaryValueAxis ?? (result.HasSecondaryAxis ? chart.Formatting?.SecondaryValueAxis : null);
            return result with { Formatting = axis == chart.Formatting?.SecondaryValueAxis ? chart.Formatting :
                (chart.Formatting ?? new()) with { SecondaryValueAxis = axis } };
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
