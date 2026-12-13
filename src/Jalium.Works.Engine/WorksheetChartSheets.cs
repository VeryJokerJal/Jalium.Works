using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

/// <summary>Moves a chart to a new chart sheet or to an existing grid sheet while keeping its identity and data sources.</summary>
public sealed record MoveWorksheetChart(Guid SourceSheetId, Guid ChartId, Guid DestinationSheetId,
    string? NewChartSheetName = null, WorksheetChartAnchor? Anchor = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SourceSheetId, ChartId, DestinationSheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var workbook = WorksheetManagement.Workbook(document);
        int sourceIndex = WorksheetManagement.Index(workbook, SourceSheetId);
        var source = workbook.Sheets[sourceIndex];
        var chart = source.Charts.FirstOrDefault(item => item.Id == ChartId) ??
            throw new InvalidOperationException("找不到要移动的图表。");
        if (source.Protection is not null || source.ChartSheetProtection is { Content: true } or { Objects: true })
            throw new SpreadsheetProtectionException("请先取消图表所在工作表的保护。", source.Id);

        if (NewChartSheetName is { } name)
        {
            if (source.IsChartSheet) throw new InvalidOperationException("请直接重命名或移动此图表工作表。");
            var bound = WorksheetChartSheets.BindGridSources(workbook, source, chart);
            var chartSheet = WorksheetChartSheets.Create(DestinationSheetId, name, bound);
            var candidate = workbook with
            {
                Sheets = workbook.Sheets.SetItem(sourceIndex, source with { Charts = source.Charts.Remove(chart) })
                    .Insert(sourceIndex, chartSheet)
            };
            DocumentValidation.Sheets(candidate.Sheets);
            return candidate;
        }

        var destination = workbook.Sheets[WorksheetManagement.Index(workbook, DestinationSheetId)];
        if (source.Id == destination.Id || destination.IsChartSheet || !destination.IsVisible)
            throw new InvalidOperationException("请选择另一张可见的数据工作表。");
        if (destination.Protection is not null)
            throw new SpreadsheetProtectionException("请先取消目标工作表的保护。", destination.Id);

        if (source.IsChartSheet && (!source.Drawings.IsEmpty || !source.DrawingPassthrough.IsEmpty ||
            WorksheetChartSheets.UsesLocalNames(workbook, source, chart)))
            throw new InvalidOperationException("此图表工作表包含独立绘图或图表依赖本页名称。请先调整图表数据和附属绘图。");
        var remaining = source.IsChartSheet
            ? (WorkbookDocument)new DeleteWorksheet(source.Id).ApplyChecked(workbook)
            : workbook with { Sheets = workbook.Sheets.SetItem(sourceIndex, source with { Charts = source.Charts.Remove(chart) }) };
        var moved = (source.IsChartSheet ? chart : WorksheetChartSheets.BindGridSources(workbook, source, chart)) with
        {
            Anchor = Anchor ?? new WorksheetChartAnchor(new WorksheetChartMarker(new CellAddress(1, 1))),
            NativeNonvisualId = 0,
            DrawingOrder = destination.Charts.Select(item => item.DrawingOrder)
                .Concat(destination.Drawings.Select(item => item.DrawingOrder))
                .Concat(destination.DrawingPassthrough.Select(item => item.DrawingOrder)).DefaultIfEmpty(-1).Max() + 1
        };
        return new SetWorksheetChart(destination.Id, chart.Id, moved).ApplyChecked(remaining);
    }
}

internal static class WorksheetChartSheets
{
    internal static readonly WorksheetChartAnchor PageAnchor = new(default, Width: 9_144_000, Height: 5_943_600, Absolute: new(0, 0));
    internal static readonly WorksheetPrintSettings DefaultPrinting = new() { Orientation = WorksheetPageOrientation.Landscape };

    internal static Worksheet Create(Guid id, string name, WorksheetChart chart, WorksheetPrintSettings? print = null) =>
        new(id, name, ImmutableDictionary<CellAddress, Cell>.Empty)
        {
            Kind = WorksheetKind.ChartSheet,
            Charts = [chart with { Anchor = PageAnchor, DrawingOrder = 0, NativeNonvisualId = 0 }],
            PrintSettings = print ?? DefaultPrinting
        };

    internal static void Validate(Worksheet sheet)
    {
        if (!Enum.IsDefined(sheet.Kind) || !sheet.IsChartSheet &&
            (sheet.ChartSheetView is not null || sheet.ChartSheetProtection is not null))
            throw new InvalidDataException("工作表类型或图表视图无效。");
        if (!sheet.IsChartSheet) return;
        if (sheet.ChartSheetView is { ZoomPercent: < 10 or > 400 } || sheet.Charts.IsDefault || sheet.Charts.Length > 1 ||
            !sheet.Cells.IsEmpty || !sheet.Tables.IsEmpty || !sheet.Merges.IsEmpty || !sheet.Validations.IsEmpty ||
            !sheet.ArrayFormulas.IsEmpty || !sheet.PivotTables.IsEmpty || !sheet.SparklineGroups.IsEmpty ||
            !sheet.ConditionalFormats.IsEmpty || !sheet.Notes.IsEmpty || !sheet.CommentThreads.IsEmpty ||
            sheet.Outline is not null || sheet.DefaultRowHeight is not null || !sheet.RowHeights.IsEmpty ||
            sheet.AutomaticRowHeights is { Count: > 0 } || !sheet.ColumnWidths.IsEmpty ||
            !sheet.ManuallyHiddenRows.IsEmpty || !sheet.ManuallyHiddenColumns.IsEmpty || sheet.FrozenPane.IsActive ||
            sheet.SplitView is not null || sheet.RightToLeft ||
            !sheet.EditableRanges.IsEmpty || sheet.Protection is not null || sheet.AutoFilter is not null ||
            sheet.AdvancedFilter is not null || sheet.SortState is not null || !ValidPrintSettings(sheet.PrintSettings))
            throw new InvalidDataException("图表工作表不能包含网格数据、网格保护或网格页面设置。");
        WorksheetProtectionPolicy.Validate(sheet.ChartSheetProtection?.Key);
    }

    internal static bool ValidPrintSettings(WorksheetPrintSettings? settings) => settings is null or
    {
        PrintAreas.IsEmpty: true, RepeatRows: null, RepeatColumns: null, PrintHeadings: false, PrintGridLines: false,
        ManualRowBreaks.IsEmpty: true, ManualColumnBreaks.IsEmpty: true,
        CenterHorizontally: false, CenterVertically: false, FitToPages: false, ScalePercent: 100, Draft: false,
        FitWidth: 1, FitHeight: 1, PageOrder: WorksheetPageOrder.DownThenOver
    };

    internal static WorksheetChart BindGridSources(WorkbookDocument book, Worksheet sheet, WorksheetChart chart)
    {
        var names = LocalNames(book, sheet);
        return chart with
        {
            Series = [.. chart.Series.Select(series => series with
            {
                Values = Bind(series.Values)!, Categories = Bind(series.Categories), NameSource = Bind(series.NameSource),
                BubbleSizes = Bind(series.BubbleSizes)
            })]
        };

        WorksheetChartSource? Bind(WorksheetChartSource? source) => source?.Formula is { } formula
            ? source with { Formula = WorkbookReferences.QualifyChartSource(formula, names, sheet.Name) } : source;
    }

    internal static bool UsesLocalNames(WorkbookDocument book, Worksheet sheet, WorksheetChart chart)
    {
        var names = LocalNames(book, sheet);
        return chart.Series.Any(series => Depends(series.Values) || Depends(series.Categories) || Depends(series.NameSource) ||
            Depends(series.BubbleSizes));

        bool Depends(WorksheetChartSource? source) => source?.Formula is { } formula &&
            (WorkbookReferences.CopiedNameDependencies(formula, names).Any() ||
                WorkbookReferences.Rename(formula, sheet.Name, null) != formula);
    }

    private static HashSet<string> LocalNames(WorkbookDocument book, Worksheet sheet) => book.DefinedNames
        .Where(name => name.WorksheetId == sheet.Id).Select(name => name.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
}

public static partial class WorkbookReferences
{
    internal static string QualifyChartSource(string formula, IReadOnlySet<string> names, string sheet)
    {
        formula = QualifyCopiedNames(formula, names, sheet);
        var tokens = Scan(formula);
        string qualifier = "'" + sheet.Replace("'", "''", StringComparison.Ordinal) + "'!";
        StringBuilder? rewritten = null;
        int start = 0;
        for (int index = 0; index < tokens.Count; index++)
        {
            bool cell = IsAddress(tokens, index, out _);
            bool range = TryWholeAxisRange(tokens, index, out _, out _) ||
                cell && index + 2 < tokens.Count && tokens[index + 1].Text == ":" && IsAddress(tokens, index + 2, out _);
            if (!range && !cell) continue;
            if (index == 0 || tokens[index - 1].Text is not ("!" or ":"))
            {
                int position = tokens[index].Start;
                (rewritten ??= new StringBuilder(formula.Length)).Append(formula.AsSpan(start, position - start)).Append(qualifier);
                start = position;
            }
            if (range) index += 2;
        }
        return rewritten is null ? formula : rewritten.Append(formula.AsSpan(start)).ToString();
    }
}
