using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Links a chart to an explicitly selected workbook. The range contains series names in its first row
    /// and category labels in its first column. The linked chart and its offline cache are committed together.</summary>
    public static Task<EditResult> LinkChartWorkbookAsync(WorksSession session, Guid slideId, Guid objectId, string workbookPath,
        string worksheet, CellRange range, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!SlideChartWorkbookRange.ValidSheet(worksheet) || !range.Start.IsValid || !range.End.IsValid ||
            range.Bottom - range.Top is < 1 or > SlideChart.MaximumCategories ||
            range.Right - range.Left is < 1 or > SlideChart.MaximumSeries)
            throw new ArgumentException("请选择包含标题行、类别列和至少一列数值的范围。", nameof(range));
        return ReadChartWorkbookAsync(session, slideId, objectId, workbookPath, (worksheet, range), expectedRevision, cancellationToken);
    }

    /// <summary>Reuses the chart's direct cell references with a workbook explicitly chosen by the caller.</summary>
    public static Task<EditResult> RefreshChartWorkbookAsync(WorksSession session, Guid slideId, Guid objectId, string workbookPath,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        ReadChartWorkbookAsync(session, slideId, objectId, workbookPath, null, expectedRevision, cancellationToken);

    /// <summary>Retains the cached data as editable embedded data and removes the external link in one undoable edit.</summary>
    public static EditResult EmbedChartWorkbook(WorksSession session, Guid slideId, Guid objectId, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var current = GetChart(session, slideId, objectId, snapshot.Revision);
        return SetChart(session, slideId, objectId, current with { WorkbookLink = null }, snapshot.Revision);
    }

    private static async Task<EditResult> ReadChartWorkbookAsync(WorksSession session, Guid slideId, Guid objectId,
        string workbookPath, (string Sheet, CellRange Range)? bind, long? revision, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(workbookPath);
        string path = Path.GetFullPath(workbookPath);
        string name = Path.GetFileName(path);
        string? target = SlideChartWorkbookLink.NormalizeTarget(new Uri(path).AbsoluteUri);
        if (target is null || name.IndexOfAny(['[', ']']) >= 0)
            throw new NotSupportedException("请选择可用于图表链接的 Excel 工作簿。");

        var snapshot = session.GetSnapshot(revision);
        var chart = GetChart(session, slideId, objectId, snapshot.Revision);
        var series = bind is { } binding ? ChartColumns(binding.Sheet, binding.Range) :
            chart.WorkbookLink is { CanRefresh: true } link ? link.Series :
                throw new InvalidOperationException("当前链接需要重新指定工作表和数据范围。");
        if (!chart.HasAxes() && series.Length != 1)
            throw new InvalidOperationException("饼图和环形图只使用一列数值。");
        var existingTarget = bind is null ? chart.WorkbookLink?.Target : null;
        bool sameWorkbook = existingTarget is not null &&
            TextPictureLinks.Resolve(existingTarget, session.SourceInfo.LocalPath) is { IsFile: true } existing &&
            existing.AbsoluteUri == target;

        var updated = await WorksSourceAccess.ReadAsync(session.GetEditorSession(), snapshot, objectId, WorksSourceKind.WorkbookLink,
            SourceTarget.FromFile(path), async cancellationToken =>
            {
                var source = await DocumentStore.OpenFileAsync(path, null, cancellationToken, readOnly: true).ConfigureAwait(false);
                if (source.Snapshot.Document is not WorkbookDocument workbook || source.SourceFormat is not { } format ||
                    !(format.IsWorkbookPackage() || format.IsBinaryWorkbook() || format == DocumentFormat.Xlsb))
                    throw new InvalidDataException("所选文件不是可读取的 Excel 工作簿。");
                return RefreshChartData(chart, series, workbook, sameWorkbook ? existingTarget! : target,
                    sameWorkbook ? null : name, cancellationToken);
            }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return SetChart(session, slideId, objectId, updated, snapshot.Revision);
    }

    private static ImmutableArray<SlideChartWorkbookSeries> ChartColumns(string sheet, CellRange range)
    {
        string Reference(int column, int first, int last) =>
            new SlideChartWorkbookRange(sheet, new(new(first, column), new(last, column))).Reference(null);
        string categories = Reference(range.Left, range.Top + 1, range.Bottom);
        return [.. Enumerable.Range(range.Left + 1, range.Right - range.Left).Select(column => new SlideChartWorkbookSeries(
            Reference(column, range.Top + 1, range.Bottom), categories, Reference(column, range.Top, range.Top)))];
    }

    private static SlideChart RefreshChartData(SlideChart chart, ImmutableArray<SlideChartWorkbookSeries> series,
        WorkbookDocument workbook, string target, string? workbookName, CancellationToken token)
    {
        var calculation = new WorkbookCalculation(workbook, token);
        var result = ImmutableArray.CreateBuilder<SlideChartSeries>(series.Length);
        var bindings = ImmutableArray.CreateBuilder<SlideChartWorkbookSeries>(series.Length);
        ImmutableArray<string> labels = [];
        for (int i = 0; i < series.Length; i++)
        {
            var binding = series[i];
            var numbers = Read(binding.Values, out var valuesFormula)
                .Select(point => point.Value.Kind == FormulaValueKind.Number ? (double?)point.Value.Number : null).ToImmutableArray();
            var categories = Read(binding.Categories, out var categoriesFormula).Select(Label).ToImmutableArray();
            var names = Read(binding.Name, out var nameFormula);
            if (!categories.IsEmpty)
            {
                if (!labels.IsEmpty && !labels.AsSpan().SequenceEqual(categories.AsSpan()))
                    throw new InvalidDataException("图表各系列使用不同的类别。请选择共同的类别列。");
                labels = categories;
            }

            var previous = i < chart.Series.Length ? chart.Series[i] : null;
            string title = names.Length == 1 ? Label(names[0]).Trim() : "";
            if (title.Length == 0) title = previous?.Name ?? $"系列 {i + 1}";
            result.Add(new(title, numbers, previous?.Color));
            bindings.Add(new(valuesFormula, categoriesFormula, nameFormula));
        }

        int count = Math.Max(labels.Length, result.Max(item => item.Values.Length));
        if (labels.IsEmpty) labels = chart.Categories;
        var revised = chart with
        {
            Categories = [.. Enumerable.Range(0, count).Select(index => index < labels.Length
                ? labels[index] : (index + 1).ToString(CultureInfo.InvariantCulture))],
            Series = [.. result.Select(item => item.Values.Length == count ? item : item with
            {
                Values = item.Values.AddRange(Enumerable.Repeat<double?>(null, count - item.Values.Length))
            })],
            WorkbookLink = new(target, bindings.MoveToImmutable(), DateTimeOffset.UtcNow)
        };
        revised.Validate();
        return revised;

        ImmutableArray<(FormulaValue Value, CellStyle? Style)> Read(string? formula, out string? relocated)
        {
            relocated = null;
            if (formula is null) return [];
            if (!SlideChartWorkbookRange.TryRead(formula, out var range) ||
                workbook.Sheets.FirstOrDefault(sheet => !sheet.IsChartSheet &&
                    sheet.Name.Equals(range.Sheet, StringComparison.OrdinalIgnoreCase)) is not { } sheet)
                throw new InvalidDataException("工作簿中找不到链接的工作表或单元格区域。");

            relocated = workbookName is null ? formula : (range with { Sheet = sheet.Name }).Reference(workbookName);
            var values = ImmutableArray.CreateBuilder<(FormulaValue, CellStyle?)>((int)range.Cells.Count);
            for (int row = range.Cells.Top; row <= range.Cells.Bottom; row++)
            for (int column = range.Cells.Left; column <= range.Cells.Right; column++)
            {
                token.ThrowIfCancellationRequested();
                var address = new CellAddress(row, column);
                var value = calculation.Value(sheet.Id, address);
                if (value.Kind == FormulaValueKind.Error)
                    throw new InvalidDataException($"工作表「{sheet.Name}」的 {address} 含公式错误。已保留图表缓存。");
                values.Add((value, sheet.Cells.GetValueOrDefault(address)?.Style));
            }
            return values.MoveToImmutable();
        }

        string Label((FormulaValue Value, CellStyle? Style) point) =>
            point.Value.Display(point.Style, CultureInfo.InvariantCulture, workbook.DateSystem);
    }
}
