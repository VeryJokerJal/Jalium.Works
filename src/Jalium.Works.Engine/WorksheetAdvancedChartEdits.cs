using System.Collections.Immutable;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

/// <summary>Subtotal indices are zero-based data row indices, excluding the optional header.</summary>
public sealed record WorksheetAdvancedChartOptions
{
    public bool FirstRowIsHeader { get; init; } = true;
    public bool PrintWithSheet { get; init; } = true;
    public bool InclusiveMedian { get; init; }
    public int? BinCount { get; init; }
    public ImmutableArray<int> Subtotals { get; init; } = [];
    public string Description { get; init; } = "";
    public WorksheetChartAnchor? Anchor { get; init; }
}

public sealed record InsertWorksheetAdvancedChart(Guid SheetId, Guid ChartId, CellRange Range,
    WorksheetAdvancedChartKind Kind, string Title, WorksheetAdvancedChartOptions? Options = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, ChartId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        var native = WorksheetAdvancedCharts.Capture(workbook, this);
        var sheets = workbook.Sheets.SetItem(index, sheet with { DrawingPassthrough = sheet.DrawingPassthrough.Add(native) });
        WorksheetDrawings.Validate(sheets);
        return workbook with { Sheets = sheets };
    }
}

/// <summary>Repositions a retained chart, or explicitly removes it when Anchor is null.</summary>
public sealed record PlaceWorksheetAdvancedChart(Guid SheetId, Guid ChartId, WorksheetChartAnchor? Anchor) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, ChartId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        if (sheet.IsChartSheet || sheet.DrawingPassthrough.FirstOrDefault(item => item.Id == ChartId) is not { } item ||
            WorksheetAdvancedCharts.Read(item) is null) throw new ArgumentException("找不到嵌入的高级图表。");
        if (Anchor == item.Anchor) return workbook;
        if (Anchor is not null && !WorkbookCharts.ValidAnchor(Anchor)) throw new ArgumentException("图表位置无效。");
        var retained = Anchor is null ? sheet.DrawingPassthrough.Remove(item) :
            sheet.DrawingPassthrough.Replace(item, item with { Anchor = Anchor });
        return workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { DrawingPassthrough = retained }) };
    }
}

public static partial class WorksheetAdvancedCharts
{
    /// <summary>Validates and previews a selection without modifying the workbook or retaining a link to it.</summary>
    public static WorksheetAdvancedChart FromSelection(WorkbookDocument workbook, Guid sheetId, CellRange range,
        WorksheetAdvancedChartKind kind, string title, WorksheetAdvancedChartOptions? options = null,
        WorkbookCalculation? calculation = null) =>
        Read(Capture(workbook, new(sheetId, Guid.NewGuid(), range, kind, title, options), calculation))!;

    internal static WorksheetDrawingPassthrough Capture(WorkbookDocument workbook, InsertWorksheetAdvancedChart request,
        WorkbookCalculation? calculation = null)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        var kind = request.Kind;
        var profile = Profile(kind);
        if (!profile.CanCreateSnapshot) throw new ArgumentException(profile.DataHint);
        var sheet = workbook.Sheets.FirstOrDefault(item => item.Id == request.SheetId && !item.IsChartSheet) ??
            throw new ArgumentException("找不到可用的工作表。");
        var range = request.Range;
        var options = request.Options ?? new();
        if (request.ChartId == Guid.Empty || workbook.Sheets.Any(tab => tab.Charts.Any(chart => chart.Id == request.ChartId) ||
                tab.Drawings.Any(drawing => drawing.Id == request.ChartId) || tab.DrawingPassthrough.Any(item => item.Id == request.ChartId)))
            throw new ArgumentException("图表标识无效或重复。");
        if (request.Title is null || request.Title.Length > 512 || options.Description is null || options.Description.Length > 2048)
            throw new ArgumentException("标题限 512 字，替代说明限 2,048 字。");
        string title = string.IsNullOrWhiteSpace(request.Title) ? profile.Name : request.Title.Trim();
        CheckText(title);
        CheckText(options.Description);
        if (!range.Start.IsValid || !range.End.IsValid) throw new ArgumentException("选区超出工作表范围。");
        int first = range.Top + (options.FirstRowIsHeader ? 1 : 0);
        int length = range.Bottom - first + 1;
        int width = range.Right - range.Left + 1;
        int categories = kind switch
        {
            WorksheetAdvancedChartKind.Histogram or WorksheetAdvancedChartKind.BoxAndWhisker => 0,
            WorksheetAdvancedChartKind.Treemap or WorksheetAdvancedChartKind.Sunburst => width - 1,
            _ => 1
        };
        int count = width - categories;
        bool shape = kind switch
        {
            WorksheetAdvancedChartKind.BoxAndWhisker => length >= 2 && width <= MaxSeries,
            WorksheetAdvancedChartKind.Stock => width is 4 or 5,
            WorksheetAdvancedChartKind.Treemap or WorksheetAdvancedChartKind.Sunburst => width is >= 2 and <= 5,
            _ => count == 1
        };
        if (length < 1 || !shape) throw new ArgumentException(profile.DataHint);
        if (length > MaxPoints / count ||
            kind is not (WorksheetAdvancedChartKind.Histogram or WorksheetAdvancedChartKind.BoxAndWhisker) && length > MaxCategories)
            throw new ArgumentException("分类图表最多 128 行，直方图和箱线图合计最多 4,096 个数值。");
        if (options.BinCount is not null && (kind != WorksheetAdvancedChartKind.Histogram || options.BinCount is < 1 or > MaxCategories))
            throw new ArgumentException("只有直方图支持设置组数，范围为 1–128。");
        if (options.Subtotals.IsDefault || !options.Subtotals.IsEmpty && (kind != WorksheetAdvancedChartKind.Waterfall ||
            options.Subtotals.Length > length || options.Subtotals.Any(i => i < 0 || i >= length) ||
            options.Subtotals.Distinct().Count() != options.Subtotals.Length))
            throw new ArgumentException("瀑布图的合计行必须位于数据区内且不能重复。");
        if (options.InclusiveMedian && kind != WorksheetAdvancedChartKind.BoxAndWhisker)
            throw new ArgumentException("只有箱线图支持设置中位数算法。");
        var anchor = options.Anchor ?? new WorksheetChartAnchor(new(new(range.Top, Math.Min(range.Right + 2, CellAddress.ColumnCount - 1))));
        if (!WorkbookCharts.ValidAnchor(anchor)) throw new ArgumentException("请检查图表位置和大小。");
        if (!ReferenceEquals(calculation?.SourceWorkbook, workbook)) calculation = new WorkbookCalculation(workbook);
        var labels = new string[categories][];
        for (int i = 0; i < categories; i++)
        {
            labels[i] = new string[length];
            for (int j = 0; j < length; j++) labels[i][j] = Label(new(first + j, range.Left + i));
        }
        var names = new string[count];
        var values = new double[count][];
        for (int i = 0; i < count; i++)
        {
            int column = range.Left + categories + i;
            names[i] = options.FirstRowIsHeader ? Label(new(range.Top, column)) : $"系列 {i + 1}";
            values[i] = new double[length];
            for (int j = 0; j < length; j++)
            {
                var address = new CellAddress(first + j, column);
                var value = calculation.Value(sheet.Id, address);
                if (value.Kind != FormulaValueKind.Number || !Finite(value.Number))
                    throw new ArgumentException($"{address} 需要有效数值。");
                if (kind is WorksheetAdvancedChartKind.Treemap or WorksheetAdvancedChartKind.Sunburst or
                    WorksheetAdvancedChartKind.Pareto or WorksheetAdvancedChartKind.Funnel && value.Number < 0)
                    throw new ArgumentException($"{address} 的数值不能为负。");
                values[i][j] = value.Number;
            }
        }
        var drawing = OpenXmlFormat.AdvancedChartDrawing(sheet, request.ChartId, kind, title, labels, names, values, anchor, options);
        if (Read(drawing)?.Data is null)
            throw new ArgumentException(kind == WorksheetAdvancedChartKind.Stock ?
                "请按最高、最低、收盘或开盘、最高、最低、收盘排列，开盘和收盘须在当日区间内。" : "此数据无法绘制，请检查数值范围和类别。");
        return drawing;

        string Label(CellAddress address)
        {
            var value = calculation.Value(sheet.Id, address);
            string text = value.Display(sheet.Cells.GetValueOrDefault(address)?.Style, CultureInfo.InvariantCulture, workbook.DateSystem);
            if (value.Kind is FormulaValueKind.Blank or FormulaValueKind.Error || string.IsNullOrWhiteSpace(text) || text.Length > 512)
                throw new ArgumentException($"请在 {address} 填写有效的标签，限 512 字。");
            CheckText(text);
            return text;
        }

        static void CheckText(string text)
        {
            try { XmlConvert.VerifyXmlChars(text); }
            catch (XmlException) { throw new ArgumentException("图表文本含有不支持的字符。"); }
        }
    }
}
