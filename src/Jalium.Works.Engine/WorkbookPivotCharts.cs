using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

[Flags]
public enum WorksheetPivotChartButtons
{
    None = 0,
    ReportFilters = 1,
    Categories = 2,
    Series = 4,
    Values = 8,
    All = ReportFilters | Categories | Series | Values
}

public sealed record WorksheetPivotChartColumnMember(string Field, FormulaValue Value);

public sealed record WorksheetPivotChartSeriesStyle(string Measure, string SourceField,
    ImmutableArray<WorksheetPivotChartColumnMember> Columns, WorksheetChartSeriesFormatting Formatting);

/// <summary>A chart's link to the report that owns its fields and filters.</summary>
public sealed record WorksheetPivotChartBinding(Guid SheetId, Guid PivotId,
    WorksheetPivotChartButtons Buttons = WorksheetPivotChartButtons.All)
{
    public bool ShowExpandCollapse { get; init; } = true;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AggregateCaption { get; init; }

    /// <summary>Appearance keyed by the value field and the typed column group.</summary>
    public ImmutableDictionary<Guid, WorksheetPivotChartSeriesStyle> SeriesStyles { get; init; } =
        ImmutableDictionary<Guid, WorksheetPivotChartSeriesStyle>.Empty;

    [JsonIgnore]
    public bool IsLinked => SheetId != Guid.Empty && PivotId != Guid.Empty;
}

public sealed record WorkbookPivotChartMember(FormulaValue Value, bool Selected);

public static class WorkbookPivotCharts
{
    internal const int MaximumSeries = 255;
    internal const int MaximumPoints = WorkbookPivots.MaximumOutputCells;
    private const int MaximumStyles = 4096;

    internal sealed record Category(int Row, ImmutableArray<string> Levels)
    {
        internal string Caption => Levels.IsEmpty ? "总计" : string.Join(" ", Levels);
    }

    internal sealed record ValueSeries(int Column, int Measure, ImmutableArray<FormulaValue> Members, string Caption, Guid Key);

    internal sealed record Data(WorkbookPivots.ProjectionState State, ImmutableArray<Category> Categories,
        ImmutableArray<ValueSeries> Series);

    public static WorkbookPivotTable GetReport(WorkbookDocument workbook, WorksheetChart chart)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        ArgumentNullException.ThrowIfNull(chart);
        return chart.Pivot is { } link && Resolve(workbook, link) is { } source
            ? source.Table : throw new WorksheetPivotException("找不到透视图关联的数据透视表。");
    }

    public static WorksheetChart FromPivot(WorkbookDocument workbook, Guid sheetId, Guid pivotId,
        WorksheetChartKind kind = WorksheetChartKind.Column, string? title = null, WorksheetChartAnchor? anchor = null)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        var pivot = WorkbookPivots.Find(workbook, sheetId, pivotId);
        var position = new CellAddress(pivot.Output.Top, Math.Min(pivot.Output.Right + 2, CellAddress.ColumnCount - 1));
        var chart = new WorksheetChart(Guid.NewGuid(), title ?? pivot.Definition.Name, kind,
            anchor ?? new(new(position), Width: 5_715_000, Height: 3_429_000), [])
        {
            Pivot = new(sheetId, pivotId)
        };
        return Prepare(workbook, chart);
    }

    public static ImmutableArray<WorkbookPivotChartMember> Members(WorkbookPivotTable table, int field)
    {
        ArgumentNullException.ThrowIfNull(table);
        var definition = table.Definition;
        var page = definition.Filters.FirstOrDefault(item => item.Field == field);
        if (page is null && !definition.RowFields.Contains(field) && !definition.ColumnFields.Contains(field))
            throw new WorksheetPivotException("所选源字段不在透视图的分类、系列或报表筛选中。");
        var cache = WorkbookPivots.LayoutCache(definition, table.Cache);
        var comparer = new WorkbookPivots.MemberComparer();
        var hidden = definition.AxisOptions?.HiddenMembers.Where(item => item.Field == field).Select(item => item.Value)
            .ToHashSet(comparer);
        var members = WorkbookPivots.MembersFor(cache, field, includeMissing: true);
        return [.. members.Select(value => new WorkbookPivotChartMember(value, page is not null
            ? page.AllMembers || comparer.Equals(page.Member, value) : hidden?.Contains(value) != true))];
    }

    internal static WorkbookPivotDefinition SelectMembers(WorkbookPivotTable table, int field, ImmutableArray<FormulaValue> selected)
    {
        if (selected.IsDefault) throw new ArgumentException("请提供有效的项目数组。", nameof(selected));
        var members = Members(table, field);
        var comparer = new WorkbookPivots.MemberComparer();
        var requested = selected.ToHashSet(comparer);
        var available = members.Select(item => item.Value).ToHashSet(comparer);
        if (!requested.IsSubsetOf(available))
            throw new WorksheetPivotException("所选项目已不在透视缓存中。");
        var definition = table.Definition;
        if (definition.Filters.FirstOrDefault(item => item.Field == field) is { } page)
        {
            if (requested.Count > 1) throw new WorksheetPivotException("每个报表筛选请选择一个项目或全部。");
            var next = page with { AllMembers = selected.IsEmpty, Member = selected.IsEmpty ? FormulaValue.Blank : selected[0] };
            return definition with { Filters = definition.Filters.Replace(page, next) };
        }

        var options = definition.AxisOptions ?? new WorkbookPivotAxisOptions();
        var hidden = options.HiddenMembers.Where(item => item.Field != field);
        if (!selected.IsEmpty)
            hidden = hidden.Concat(members.Where(item => !requested.Contains(item.Value)).Select(item => new WorkbookPivotMember(field, item.Value)));
        var changed = options with { HiddenMembers = [.. hidden] };
        return definition with { AxisOptions = changed.IsEmpty ? null : changed };
    }

    internal static (Worksheet Sheet, WorkbookPivotTable Table)? Resolve(WorkbookDocument workbook, WorksheetPivotChartBinding link)
    {
        if (!link.IsLinked) return null;
        var sheet = workbook.Sheets.FirstOrDefault(item => item.Id == link.SheetId);
        return sheet?.PivotTables.FirstOrDefault(item => item.Definition.Id == link.PivotId) is { } table ? (sheet, table) : null;
    }

    internal static bool Valid(WorksheetPivotChartBinding link)
    {
        return (link.SheetId == Guid.Empty) == (link.PivotId == Guid.Empty) &&
            (link.Buttons & ~WorksheetPivotChartButtons.All) == 0 &&
            (link.AggregateCaption is null || WorkbookSlicers.ValidLabel(link.AggregateCaption)) &&
            link.SeriesStyles is { Count: <= MaximumStyles } &&
            link.SeriesStyles.All(pair => pair.Key != Guid.Empty && pair.Value is { Formatting: not null } style &&
                WorkbookSlicers.ValidLabel(style.Measure) && WorkbookSlicers.ValidLabel(style.SourceField) &&
                !style.Columns.IsDefault && style.Columns.Length <= 32 &&
                style.Columns.All(member => member is not null && WorkbookSlicers.ValidLabel(member.Field)));
    }

    internal static WorksheetChart Prepare(WorkbookDocument workbook, WorksheetChart chart)
    {
        if (chart.Pivot is not { IsLinked: true } link) return chart;
        if (!Valid(link) || chart.Kind.UsesNumericX() || chart.Kind == WorksheetChartKind.Combo || chart.DateAxis)
            throw new WorksheetPivotException("透视图需要支持的分类图表类型和字段设置。");
        if (Resolve(workbook, link) is not { } source)
            throw new WorksheetPivotException("找不到透视图关联的数据透视表。");
        return Build(chart, source.Table, Describe(source.Table));
    }

    internal static Data Describe(WorkbookPivotTable table)
    {
        var definition = table.Definition;
        var state = WorkbookPivots.Project(definition, table.Cache, table.NativeView, slicerCriteria: table.SlicerCriteria);
        int first = state.FilterRows + state.HeaderRows;
        var categories = state.RowLines.Select((item, index) => (item, index))
            .Where(entry => entry.item.Kind == WorkbookPivots.PivotRowKind.Detail)
            .Select(entry => new Category(first + entry.index,
                Labels(entry.item.Key, definition.RowFields, state.LayoutCache))).ToImmutableArray();
        var values = ImmutableArray.CreateBuilder<ValueSeries>();
        for (int column = 0; column < state.ColumnGroups.Length; column++)
        {
            var members = state.ColumnGroups[column].Key;
            var labels = Labels(members, definition.ColumnFields, state.LayoutCache);
            for (int measure = 0; measure < definition.Measures.Length; measure++)
            {
                var field = definition.Measures[measure];
                string name = WorkbookPivots.Caption(field, state.LayoutCache.Fields);
                string caption = string.Join(" - ", labels);
                if (labels.IsEmpty) caption = name;
                else if (definition.Measures.Length > 1) caption += " - " + name;
                values.Add(new(state.LabelColumns + column * definition.Measures.Length + measure, measure, members,
                    FitCaption(caption), SeriesKey(definition, state.LayoutCache, members, field, name)));
            }
        }
        return new(state, categories, values.ToImmutable());
    }

    internal static WorksheetChart Build(WorksheetChart chart, WorkbookPivotTable table, Data data, bool import = false)
    {
        var link = chart.Pivot!;
        int count = chart.Kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut ? Math.Min(1, data.Series.Length) : data.Series.Length;
        if (count > MaximumSeries)
            throw new WorksheetPivotException("当前布局超过透视图支持的 255 个系列。", table.Output.Start);

        var styles = link.SeriesStyles;
        foreach (var prior in chart.Series)
            if (prior is { PivotKey: { } key, Formatting: null })
                styles = styles.Remove(key);
        var categories = new WorksheetChartSource(null, WorksheetChartDataKind.Labels)
        {
            Cache = [.. data.Categories.Select(category => FormulaValue.String(category.Caption))]
        };
        var series = ImmutableArray.CreateBuilder<WorksheetChartSeries>(count);
        var definitions = table.Definition.Measures;
        for (int index = 0; index < count; index++)
        {
            var band = data.Series[index];
            string name = definitions.Length == 1 && table.Definition.ColumnFields.IsEmpty
                ? link.AggregateCaption ?? band.Caption : band.Caption;
            var old = chart.Series.FirstOrDefault(item => item.PivotKey == band.Key);
            if (old is null && import)
                old = chart.Series.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)) ??
                    (index < chart.Series.Length ? chart.Series[index] : null);
            var appearance = old?.Formatting ?? styles.GetValueOrDefault(band.Key)?.Formatting;
            if (appearance is not null)
                styles = styles.SetItem(band.Key, SeriesStyle(table.Definition, data.State.LayoutCache, band.Measure, band.Members, appearance));
            var measure = definitions[band.Measure];
            var format = measure.NumberFormatCode ?? (measure.BuiltInNumberFormatId is { } id ? WorksheetNumberFormatting.BuiltInCode(id) :
                ChartNumberFormatting.SourceCode(measure.ValueNumberStyle().NumberFormat));
            var values = new WorksheetChartSource(null)
            {
                Cache = [.. data.Categories.Select(category => data.State.Projection.Rows[category.Row][band.Column])],
                FormatCode = format ?? "General"
            };
            series.Add(new(old?.Id ?? StableIds.From(chart.Id.ToString("N"), band.Key.ToString("N")), name, values, categories)
            {
                PivotKey = band.Key,
                Formatting = appearance
            });
        }
        var result = chart with { Series = series.MoveToImmutable(), Pivot = link with { SeriesStyles = styles } };
        if (!WorkbookCharts.Valid(result))
            throw new WorksheetPivotException("透视图系列、格式或缓存超出支持范围。", table.Output.Start);
        return result;
    }

    internal static WorkbookDocument AfterCommand(WorkbookDocument before, WorkbookDocument after)
    {
        if (ReferenceEquals(before, after) || !after.Sheets.Any(sheet => sheet.Charts.Any(chart => chart.Pivot is { IsLinked: true })))
            return after;
        var sheets = after.Sheets;
        var data = new Dictionary<Guid, Data>();
        for (int index = 0; index < sheets.Length; index++)
        {
            var sheet = sheets[index];
            var charts = sheet.Charts;
            var previous = before.Sheets.FirstOrDefault(item => item.Id == sheet.Id);
            for (int position = 0; position < charts.Length; position++)
            {
                var chart = charts[position];
                if (chart.Pivot is not { IsLinked: true } link) continue;
                if (Resolve(after, link) is not { } source)
                {
                    charts = charts.SetItem(position, chart with { Pivot = link with { SheetId = Guid.Empty, PivotId = Guid.Empty } });
                    continue;
                }

                var prior = previous?.Charts.FirstOrDefault(item => item.Id == chart.Id);
                if (prior?.Pivot == link && ReferenceEquals(Resolve(before, link)?.Table, source.Table)) continue;
                if (!data.TryGetValue(link.PivotId, out var projection))
                    data.Add(link.PivotId, projection = Describe(source.Table));
                charts = charts.SetItem(position, Build(chart, source.Table, projection));
            }
            if (charts != sheet.Charts) sheets = sheets.SetItem(index, sheet with { Charts = charts });
        }
        return sheets == after.Sheets ? after : after with { Sheets = sheets };
    }

    private static ImmutableArray<string> Labels(ImmutableArray<FormulaValue> key, ImmutableArray<int> fields, WorkbookPivotCache cache)
    {
        return [.. key.Select((value, index) => value.Kind == FormulaValueKind.Blank ? "（空白）" :
            cache.DateFields.Contains(fields[index]) && WorkbookSlicers.CalendarDate(value, cache.DateSystem) is { } date
                ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : value.Display(culture: CultureInfo.InvariantCulture))];
    }

    internal static WorksheetPivotChartSeriesStyle SeriesStyle(WorkbookPivotDefinition definition, WorkbookPivotCache cache,
        int measureIndex, ImmutableArray<FormulaValue> values, WorksheetChartSeriesFormatting style)
    {
        var measure = definition.Measures[measureIndex];
        var columns = values.Select((value, index) => new WorksheetPivotChartColumnMember(cache.Fields[definition.ColumnFields[index]], value));
        return new(WorkbookPivots.Caption(measure, cache.Fields), cache.Fields[measure.Field], [.. columns], style);
    }

    internal static Guid SeriesKey(WorkbookPivotDefinition definition, WorkbookPivotCache cache, ImmutableArray<FormulaValue> members,
        WorkbookPivotMeasure measure, string caption)
    {
        var token = new StringBuilder();
        Add(cache.Fields[measure.Field].ToUpperInvariant());
        Add(caption.ToUpperInvariant());
        for (int index = 0; index < members.Length; index++)
        {
            var member = members[index];
            Add(cache.Fields[definition.ColumnFields[index]].ToUpperInvariant());
            Add(((int)member.Kind).ToString(CultureInfo.InvariantCulture));
            Add(member.Text?.ToUpperInvariant() ?? (member.Number == 0 ? "0" : member.Number.ToString("R", CultureInfo.InvariantCulture)));
        }
        return StableIds.From("worksheet-pivot-chart-series", token.ToString());

        void Add(string value) => token.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
    }

    private static string FitCaption(string caption)
    {
        if (caption.Length <= 255) return caption;
        int length = char.IsHighSurrogate(caption[254]) ? 254 : 255;
        return caption[..length];
    }
}
