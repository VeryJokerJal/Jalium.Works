using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>Review of an editable chart and its source worksheet, bound to a workbook revision.</summary>
public sealed class WorksheetChartPastePreview
{
    private readonly Worksheet _dataSheet;
    private readonly WorksheetChart _draft;

    internal WorksheetChartPastePreview(DocumentSnapshot snapshot, Worksheet sheet, Worksheet dataSheet, WorksheetChart draft,
        SlideChart chart, ImmutableArray<WorksPasteNotice> notices)
    {
        Snapshot = snapshot;
        Sheet = sheet;
        _dataSheet = dataSheet;
        _draft = draft;
        Chart = chart;
        Notices = notices;
    }

    internal DocumentSnapshot Snapshot { get; }
    internal Worksheet Sheet { get; }
    public Guid DocumentId => Snapshot.Document.Id;
    public long Revision => Snapshot.Revision;
    public Guid SheetId => Sheet.Id;
    public Guid ChartId => _draft.Id;
    public CellAddress Destination => _draft.Anchor.From.Cell;
    public Guid DataSheetId => _dataSheet.Id;
    public string DataSheetName => _dataSheet.Name;
    public SlideChart Chart { get; }
    public ImmutableArray<WorksPasteNotice> Notices { get; }
    public bool RequiresConfirmation => !Notices.IsEmpty;

    internal EditBatch ToEdit(WorksPasteFormatting formatting, bool acceptChanges)
    {
        var chart = WorksClipboard.FormatPastedChart(Chart, formatting);
        if (RequiresConfirmation && !acceptChanges)
            throw new InvalidOperationException("请确认粘贴预览中的图表转换。");
        var series = _draft.Series.Select((item, index) => item with
        {
            Formatting = chart.Series[index].Color is { } color ? new WorksheetChartSeriesFormatting(color) : null
        }).ToImmutableArray();
        var insert = new SetWorksheetChart(SheetId, ChartId, _draft with { Series = series });
        return new([new AddWorksheet(_dataSheet), insert]);
    }
}

public static partial class ExcelSdk
{
    /// <summary>Previews a chart at the selected cell and a new worksheet containing its editable data.</summary>
    public static WorksheetChartPastePreview PreviewPasteChart(WorksSession session, Guid sheetId, CellAddress destination,
        WorksChartClipboard source, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PreviewPasteChart(session.GetSnapshot(revision), sheetId, destination, source);
    }

    /// <summary>Adds the reviewed chart and its data worksheet in one undoable revision.</summary>
    public static EditResult PasteChart(WorksSession session, WorksheetChartPastePreview preview,
        WorksPasteFormatting formatting, bool acceptChanges = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, Guid.NewGuid(), "excel.clipboard",
            [preview.ToEdit(formatting, acceptChanges)]));
    }

    internal static WorksheetChartPastePreview PreviewPasteChart(DocumentSnapshot snapshot, Guid sheetId, CellAddress destination,
        WorksChartClipboard source)
    {
        WorksClipboard.Validate(source);
        if (!destination.IsValid) throw new ArgumentOutOfRangeException(nameof(destination));
        var workbook = WorksheetManagement.Workbook(snapshot.Document);
        var sheet = workbook.Sheets[WorksheetManagement.Index(workbook, sheetId)];
        if (sheet.IsChartSheet || !sheet.IsVisible)
            throw new InvalidOperationException("请选择可见的数据工作表粘贴图表。");
        if (workbook.Protection is { LockStructure: true } || sheet.Protection is not null)
            throw new SpreadsheetProtectionException("请先取消工作簿结构和目标工作表保护。", sheet.Id);
        if (workbook.Sheets.Length >= WorksheetManagement.MaximumSheets || sheet.Charts.Length >= WorkbookCharts.MaximumChartsPerSheet ||
            workbook.Sheets.Sum(item => item.Charts.Length) >= WorkbookCharts.MaximumCharts)
            throw new InvalidOperationException("工作簿没有足够空间添加图表和数据工作表。");

        var notices = source.Notices.ToBuilder();
        var chart = source.Chart with { WorkbookLink = null };
        if (source.Chart.WorkbookLink is not null)
            notices.Add(new("CHART-LINKS", "使用原图表的缓存数据，系列改为引用新工作表。"));
        double width = Math.Clamp(source.Width, 180, 720);
        double height = Math.Clamp(source.Height, 120, 480);
        if (width != source.Width || height != source.Height)
            notices.Add(new("CHART-SIZE", "图表尺寸已调整到适合工作表编辑的范围。"));

        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        cells.Add(new(0, 0), new("类别", CellValueKind.Text));
        var data = Worksheet.Create(WorksheetManagement.UnusedSheetName(workbook.Sheets, "图表数据 "));
        var categories = new WorksheetChartSource(WorksheetCharts.SourceFormula(data.Name, 0, 1, chart.Categories.Length),
            WorksheetChartDataKind.Labels);
        for (int row = 0; row < chart.Categories.Length; row++)
            cells.Add(new(row + 1, 0), new(chart.Categories[row], CellValueKind.Text));
        var series = ImmutableArray.CreateBuilder<WorksheetChartSeries>(chart.Series.Length);
        var widths = ImmutableDictionary.CreateBuilder<int, double>();
        widths.Add(0, 20);
        for (int column = 1; column <= chart.Series.Length; column++)
        {
            var sourceSeries = chart.Series[column - 1];
            widths.Add(column, 16);
            cells.Add(new(0, column), new(sourceSeries.Name, CellValueKind.Text));
            for (int row = 0; row < sourceSeries.Values.Length; row++)
                if (sourceSeries.Values[row] is { } value)
                    cells.Add(new(row + 1, column), new(value.ToString("R", CultureInfo.InvariantCulture), CellValueKind.Number));
            var values = new WorksheetChartSource(WorksheetCharts.SourceFormula(data.Name, column, 1, chart.Categories.Length));
            var name = new WorksheetChartSource(WorksheetCharts.SourceFormula(data.Name, column, 0, 0), WorksheetChartDataKind.Labels);
            series.Add(new(Guid.NewGuid(), sourceSeries.Name, values, categories, name));
        }
        data = data with { Cells = cells.ToImmutable(), ColumnWidths = widths.ToImmutable() };
        var anchor = new WorksheetChartAnchor(new(destination), Width: ToEmu(width), Height: ToEmu(height));
        var drawingOrder = sheet.Charts.Select(item => item.DrawingOrder).Concat(sheet.Drawings.Select(item => item.DrawingOrder))
            .Concat(sheet.DrawingPassthrough.Select(item => item.DrawingOrder)).DefaultIfEmpty(-1).Max();
        var draft = new WorksheetChart(Guid.NewGuid(), chart.Title, chart.Kind, anchor, series.MoveToImmutable(), chart.ShowLegend)
        {
            Grouping = chart.Grouping,
            DrawingOrder = drawingOrder == int.MaxValue ? drawingOrder : drawingOrder + 1,
            Formatting = new(
                chart.CategoryAxisTitle.Length == 0 ? null : new WorksheetChartAxis(chart.CategoryAxisTitle),
                chart.ValueAxisTitle.Length == 0 ? null : new WorksheetChartAxis(chart.ValueAxisTitle),
                chart.ShowDataLabels ? new WorksheetChartDataLabels() : null,
                Description: source.AlternateText.Length == 0 ? null : source.AlternateText)
        };
        return new(snapshot, sheet, data, draft, chart, notices.ToImmutable());

        static long ToEmu(double points) => WorksheetGridLayout.Emus(points / WorksheetGridLayout.PointsPerPixel);
    }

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
            throw new NotSupportedException("此散点图无法复制为可编辑的文档图表。");
        if (chart.Kind is WorksheetChartKind.Bubble or WorksheetChartKind.Radar or WorksheetChartKind.Combo)
            throw new NotSupportedException("气泡图、雷达图和组合图无法复制为可编辑的文档图表。");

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
            notices.Add(new("CHART-LINKS", "粘贴为独立的可编辑图表，数据取复制时的工作簿结果。"));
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
            notices.Add(new("CHART-FORMATTING", "自定义刻度、图例位置、趋势线、误差线及高级数据标签将转换为文档图表样式。"));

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
