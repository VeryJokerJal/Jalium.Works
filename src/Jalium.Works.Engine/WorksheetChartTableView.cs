using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

/// <summary>Read-only, culture-specific chart table over a single calculated revision. No copied cell values.</summary>
public sealed class WorksheetChartTableView
{
    private readonly WorksheetChartProjection _view;
    private readonly CultureInfo _culture;
    public ImmutableArray<int> PointIndices { get; }
    public int SeriesCount => _view.Series.Length;
    public int CategoryCount => PointIndices.Length;

    internal WorksheetChartTableView(WorksheetChartProjection view, CultureInfo culture)
    {
        if (!view.Chart.Kind.SupportsDataTable()) throw new InvalidOperationException("此图表类型不支持数据表。");
        _view = view;
        _culture = culture;
        var visible = ImmutableArray.CreateBuilder<int>();
        int count = view.Series.IsEmpty ? 0 : view.Series.Max(s => s.Values.Points.Length);
        for (int point = 0; point < count; point++)
        {
            if (view.Series.Any(s => Visible(s, point))) visible.Add(point);
        }
        if (view.Chart.Formatting?.CategoryAxis?.Reversed == true) visible.Reverse();
        PointIndices = visible.ToImmutable();
    }

    public string SeriesName(int series) => _view.Series[series].Name;

    public string Category(int column)
    {
        int point = PointIndices[column];
        foreach (var series in _view.Series)
        {
            if (!Visible(series, point) || GetCategory(series, point) is not { } label) continue;
            string text = _view.Chart.DateAxis && label.Value.Kind == FormulaValueKind.Number
                ? ChartNumberFormatting.Format(label.Value.Number, label.SourceFormatCode ?? "yyyy-mm-dd", _culture, _view.DateSystem)
                : label.Value.Display(culture: _culture);
            if (text.Length != 0) return text;
        }
        return (point + 1).ToString(_culture);
    }

    public string Value(int series, int column)
    {
        int point = PointIndices[column];
        var source = _view.Series[series];
        if (!Visible(source, point)) return "";
        var item = source.Values.Points[point];
        var value = item.Value;
        if (value.Kind == FormulaValueKind.Blank && _view.Chart.Blanks == WorksheetChartBlankMode.Zero)
            value = FormulaValue.Numeric(0);
        if (value.Kind != FormulaValueKind.Number) return value.Display(culture: _culture);
        string? code = item.SourceFormatCode ?? (item.SourceFormat is null ? source.Values.FormatCode : null);
        return ChartNumberFormatting.Format(value.Number, code, _culture, _view.DateSystem, item.SourceFormat);
    }

    private bool Visible(WorksheetChartSeriesProjection series, int point) => point < series.Values.Points.Length &&
        _view.IsVisible(series.Values.Points[point], GetCategory(series, point));

    private static WorksheetChartPoint? GetCategory(WorksheetChartSeriesProjection series, int point) =>
        series.Categories is { } categories && point < categories.Points.Length ? categories.Points[point] : null;
}
