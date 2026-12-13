using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Copies the chart's calculated values and category labels from a single workbook revision.</summary>
    public static WorksChartClipboard CopyChart(WorksSession session, Guid sheetId, Guid chartId, long? revision = null,
        CultureInfo? culture = null) => CopyChart(ReadCalculation(session, revision), sheetId, chartId, culture ?? CultureInfo.CurrentCulture);

    internal static WorksChartClipboard CopyChart(WorkbookCalculation calculation, Guid sheetId, Guid chartId, CultureInfo culture)
    {
        var workbook = calculation.SourceWorkbook;
        var sheet = SheetForOutline(workbook, sheetId);
        var chart = sheet.Charts.FirstOrDefault(item => item.Id == chartId)
            ?? throw new ArgumentException("找不到要复制的工作表图表。", nameof(chartId));
        if (chart.Kind == WorksheetChartKind.Scatter)
            throw new NotSupportedException("演示文稿暂不支持可编辑的散点图粘贴。");
        if (chart.Kind is WorksheetChartKind.Bubble or WorksheetChartKind.Radar or WorksheetChartKind.Combo)
            throw new NotSupportedException("演示文稿暂不支持粘贴可编辑的气泡图、雷达图或组合图。");

        var projection = calculation.CalculateChart(sheetId, chart);
        int count = projection.Series.Max(series => series.Values.Points.Length);
        var labels = ImmutableArray.CreateBuilder<string>();
        var values = projection.Series.Select(_ => ImmutableArray.CreateBuilder<double?>()).ToArray();
        var notices = ImmutableArray.CreateBuilder<WorksPasteNotice>();
        bool differentLabels = false, changedText = false, missingValues = false;
        var categoryStyle = chart.DateAxis ? new CellStyle(NumberFormat: CellNumberFormat.Date) : null;
        var row = new double?[projection.Series.Length];
        for (int index = 0; index < count; index++)
        {
            string? name = null;
            Array.Clear(row);
            for (int seriesIndex = 0; seriesIndex < projection.Series.Length; seriesIndex++)
            {
                var series = projection.Series[seriesIndex];
                if (index >= series.Values.Points.Length) continue;
                var point = series.Values.Points[index];
                var category = series.Categories is { } vector && index < vector.Points.Length ? vector.Points[index] : null;
                if (!chart.IncludeHiddenRows && (point.Hidden || category?.Hidden == true)) continue;

                string categoryName = category?.Value.Display(categoryStyle, culture, projection.DateSystem) ?? "";
                if (categoryName.Length == 0) categoryName = (index + 1).ToString(culture);
                if (name is null) name = categoryName;
                else differentLabels |= name != categoryName;

                var value = point.Value;
                if (value.Kind == FormulaValueKind.Number && double.IsFinite(value.Number))
                    row[seriesIndex] = value.Number;
                else if (value.Kind == FormulaValueKind.Blank && chart.Blanks == WorksheetChartBlankMode.Zero)
                    row[seriesIndex] = 0;
                else
                    missingValues |= value.Kind != FormulaValueKind.Blank;
            }
            if (name is null) continue;
            labels.Add(OneLine(name));
            for (int seriesIndex = 0; seriesIndex < values.Length; seriesIndex++)
                values[seriesIndex].Add(row[seriesIndex]);
        }
        if (labels.Count == 0)
            throw new InvalidOperationException("图表没有可复制的可见数据。");

        bool pie = chart.Kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut;
        var seriesData = projection.Series.Select((series, index) =>
        {
            string name = OneLine(series.Name);
            if (string.IsNullOrWhiteSpace(name)) name = $"系列 {index + 1}";
            return new SlideChartSeries(name, values[index].ToImmutable(), pie ? null : chart.Series[index].Formatting?.Color);
        }).ToImmutableArray();
        var format = chart.Formatting;
        var copied = new SlideChart(chart.Kind, OneLine(chart.Title), labels.ToImmutable(), seriesData, chart.ShowLegend,
            format?.DataLabels?.ShowValue == true, OneLine(format?.CategoryAxis?.Title ?? ""), OneLine(format?.ValueAxis?.Title ?? ""))
        { Grouping = chart.Grouping };

        if (chart.Series.Any(series => series.Values.Formula is not null || series.Categories?.Formula is not null ||
            series.NameSource?.Formula is not null))
            notices.Add(new("CHART-LINKS", "演示文稿内将创建独立的可编辑数据。后续工作簿更新不会同步。"));
        if (chart.DateAxis || differentLabels)
            notices.Add(new("CHART-CATEGORIES", "日期刻度及各系列的不同类别会转换为共用的文本类别轴。"));
        if (projection.HasWarnings || missingValues)
            notices.Add(new("CHART-VALUES", "部分数据源无法重新计算。将使用可读取的数据，保留缺失值的空位。"));
        if (changedText)
            notices.Add(new("CHART-LABELS", "部分标题或标签已转换为最多 255 个字符的单行文本。"));
        if (AxisHasFormatting(format?.CategoryAxis) || AxisHasFormatting(format?.ValueAxis) ||
            chart.ShowLegend && format is { LegendPosition: not WorksheetChartLegendPosition.Bottom } ||
            format?.DataLabels is { } dataLabels && dataLabels != new WorksheetChartDataLabels(ShowValue: dataLabels.ShowValue) ||
            chart.Series.Any(series => series.Formatting is { } style && (style.LinearTrend is not null || style.ErrorBars is not null || pie && style.Color is not null)))
            notices.Add(new("CHART-FORMATTING", "自定义刻度、图例位置、趋势线、误差线和高级数据标签会采用演示文稿支持的样式。"));

        var layout = new WorksheetGridLayout(sheet, calculation.GetRowVisibility(sheetId), calculation.GetColumnVisibility(sheetId));
        var bounds = layout.ChartBounds(chart.Anchor);
        var result = new WorksChartClipboard(copied, ToPoints(bounds.Width), ToPoints(bounds.Height), format?.Description ?? "", notices.ToImmutable());
        WorksClipboard.Validate(result);
        return result;

        string OneLine(string value)
        {
            var clean = new StringBuilder(Math.Min(value.Length, 255));
            foreach (var rune in value.EnumerateRunes())
            {
                if (clean.Length + rune.Utf16SequenceLength > 255) break;
                if (rune.Value <= char.MaxValue && (!XmlConvert.IsXmlChar((char)rune.Value) || rune.Value is '\t' or '\r' or '\n'))
                    clean.Append(' ');
                else
                    clean.Append(rune.ToString());
            }
            var result = clean.ToString();
            changedText |= value != result;
            return result;
        }

        static bool AxisHasFormatting(WorksheetChartAxis? axis) =>
            axis is not null && axis != new WorksheetChartAxis(axis.Title);

        static double ToPoints(double pixels) => Math.Clamp(pixels * WorksheetGridLayout.PointsPerPixel, 1, 14_400);
    }
}
