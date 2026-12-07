using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum WorkbookPivotSortDirection { Ascending, Descending }

public enum WorkbookPivotFilterOperator
{
    Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual, Between, NotBetween,
    BeginsWith, NotBeginsWith, EndsWith, NotEndsWith, Contains, NotContains,
    TopCount, BottomCount, TopPercent, BottomPercent, TopSum, BottomSum
}

/// <summary>Orders siblings in an axis by their labels or by a named value field.</summary>
public sealed record WorkbookPivotSort(int Field, WorkbookPivotSortDirection Direction)
{
    public string? Measure { get; init; }
    /// <summary>The prefix of an item on the opposite axis. An empty prefix uses the axis total.</summary>
    public ImmutableArray<FormulaValue> OppositeAxisPath { get; init; } = [];
}

public sealed record WorkbookPivotLabelFilter(int Field, WorkbookPivotFilterOperator Operator, string Value, string? Upper = null);

public sealed record WorkbookPivotDateFilter(int Field, WorkbookPivotFilterOperator Operator, DateTime Value, DateTime? Upper = null)
{
    public bool WholeDays { get; init; }
}

public sealed record WorkbookPivotValueFilter(int Field, string Measure, WorkbookPivotFilterOperator Operator, double Value, double? Upper = null);

/// <summary>Sorting and filtering of placed row and column fields. Value filters run in array order.</summary>
public sealed record WorkbookPivotAxisOptions
{
    public ImmutableArray<WorkbookPivotSort> Sorts { get; init; } = [];
    public ImmutableArray<WorkbookPivotLabelFilter> LabelFilters { get; init; } = [];
    public ImmutableArray<WorkbookPivotDateFilter> DateFilters { get; init; } = [];
    public ImmutableArray<WorkbookPivotValueFilter> ValueFilters { get; init; } = [];
    public ImmutableArray<WorkbookPivotMember> HiddenMembers { get; init; } = [];
    /// <summary>Row and column fields that display members without matching records.</summary>
    public ImmutableArray<int> ShowItemsWithoutData { get; init; } = [];

    internal bool IsEmpty => Sorts.IsEmpty && LabelFilters.IsEmpty && DateFilters.IsEmpty && ValueFilters.IsEmpty &&
        HiddenMembers.IsEmpty && ShowItemsWithoutData.IsEmpty;
}

public static partial class WorkbookPivots
{
    private static bool ValidAxisOptions(WorkbookPivotDefinition definition, PivotDateLayout dates)
    {
        if (definition.AxisOptions is not { } options) return true;
        var cache = dates.Values;
        var grouped = dates.Fields.ToDictionary(field => field.Index, field => field.Members);
        if (options.Sorts.IsDefault || options.LabelFilters.IsDefault || options.DateFilters.IsDefault || options.ValueFilters.IsDefault ||
            options.HiddenMembers.IsDefault || options.HiddenMembers.Length > MaximumCacheCells) return false;

        var axis = definition.RowFields.Concat(definition.ColumnFields).ToHashSet();
        if (options.ShowItemsWithoutData.IsDefault || options.ShowItemsWithoutData.Length > axis.Count ||
            options.ShowItemsWithoutData.Distinct().Count() != options.ShowItemsWithoutData.Length ||
            options.ShowItemsWithoutData.Any(field => !axis.Contains(field))) return false;
        var names = definition.Measures.Select(measure => Caption(measure, cache.Fields)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fields = new HashSet<int>();
        foreach (var sort in options.Sorts)
        {
            if (sort is null || !axis.Contains(sort.Field) || !fields.Add(sort.Field) || !Enum.IsDefined(sort.Direction) ||
                sort.OppositeAxisPath.IsDefault || sort.Measure is null && !sort.OppositeAxisPath.IsEmpty ||
                sort.Measure is { } measure && !names.Contains(measure)) return false;
            var opposite = definition.RowFields.Contains(sort.Field) ? definition.ColumnFields : definition.RowFields;
            if (sort.OppositeAxisPath.Length > opposite.Length ||
                sort.OppositeAxisPath.Where((value, index) => !ValidValue(value) || !ValidAxisMember(opposite[index], value)).Any())
                return false;
        }
        fields.Clear();
        foreach (var filter in options.LabelFilters)
            if (filter is null || !axis.Contains(filter.Field) || !fields.Add(filter.Field) ||
                filter.Operator is < WorkbookPivotFilterOperator.Equal or > WorkbookPivotFilterOperator.NotContains ||
                !ValidLabelCriterion(filter.Value) || IsRangeOperator(filter.Operator) != (filter.Upper is not null) ||
                filter.Upper is { } upper && (!ValidLabelCriterion(upper) || CompareLabels(filter.Value, upper) > 0))
                return false;
        foreach (var filter in options.DateFilters)
            if (filter is null || !axis.Contains(filter.Field) || !cache.DateFields.Contains(filter.Field) ||
                cache.GroupedMembers.ContainsKey(filter.Field) || !fields.Add(filter.Field) || !IsComparisonOperator(filter.Operator) ||
                !ValidDateBound(filter.Value, cache.DateSystem) || IsRangeOperator(filter.Operator) != (filter.Upper is not null) ||
                filter.Upper is { } upper && (!ValidDateBound(upper, cache.DateSystem) || upper < filter.Value) ||
                filter.WholeDays && (filter.Value.TimeOfDay != TimeSpan.Zero || filter.Upper?.TimeOfDay > TimeSpan.Zero))
                return false;
        fields.Clear();
        foreach (var filter in options.ValueFilters)
            if (filter is null || !axis.Contains(filter.Field) || !fields.Add(filter.Field) || !names.Contains(filter.Measure) ||
                !double.IsFinite(filter.Value) || !IsComparisonOperator(filter.Operator) && !ValidRankThreshold(filter.Operator, filter.Value) ||
                IsRangeOperator(filter.Operator) != (filter.Upper is not null) ||
                filter.Upper is { } upper && (!double.IsFinite(upper) || upper < filter.Value))
                return false;

        var hidden = new Dictionary<int, HashSet<FormulaValue>>();
        foreach (var item in options.HiddenMembers)
        {
            if (item is null || !axis.Contains(item.Field) || !ValidValue(item.Value) || !ValidAxisMember(item.Field, item.Value)) return false;
            if (!hidden.TryGetValue(item.Field, out var values)) hidden.Add(item.Field, values = new(Members));
            if (!values.Add(item.Value)) return false;
        }
        return true;

        bool ValidAxisMember(int field, FormulaValue value) => !grouped.TryGetValue(field, out var labels) ||
            value is { Kind: FormulaValueKind.Text, Text: { } label } && labels.Labels.Contains(label, StringComparer.OrdinalIgnoreCase);
    }

    internal static bool IsComparisonOperator(WorkbookPivotFilterOperator op) =>
        op is >= WorkbookPivotFilterOperator.Equal and <= WorkbookPivotFilterOperator.NotBetween;

    internal static bool IsRangeOperator(WorkbookPivotFilterOperator op) =>
        op is WorkbookPivotFilterOperator.Between or WorkbookPivotFilterOperator.NotBetween;

    private static bool ValidRankThreshold(WorkbookPivotFilterOperator op, double value) => op switch
    {
        WorkbookPivotFilterOperator.TopCount or WorkbookPivotFilterOperator.BottomCount =>
            value is >= 1 and <= MaximumCacheCells && value == Math.Truncate(value),
        WorkbookPivotFilterOperator.TopPercent or WorkbookPivotFilterOperator.BottomPercent => value is > 0 and <= 100,
        WorkbookPivotFilterOperator.TopSum or WorkbookPivotFilterOperator.BottomSum => value >= 0,
        _ => false
    };

    private static bool ValidLabelCriterion(string? text) => text is { Length: <= 255 } && !text.Any(char.IsControl);

    internal static int CompareLabels(string? left, string? right) => StringComparer.OrdinalIgnoreCase.Compare(left, right);

    private static bool EqualAxisOptions(WorkbookPivotAxisOptions? left, WorkbookPivotAxisOptions? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || left.IsEmpty) return right is null || right.IsEmpty;
        if (right is null || left.Sorts.Length != right.Sorts.Length) return false;
        for (int index = 0; index < left.Sorts.Length; index++)
        {
            var a = left.Sorts[index];
            var b = right.Sorts[index];
            if (a with { OppositeAxisPath = [] } != b with { OppositeAxisPath = [] } ||
                !a.OppositeAxisPath.SequenceEqual(b.OppositeAxisPath, Members)) return false;
        }
        return left.LabelFilters.SequenceEqual(right.LabelFilters) && left.DateFilters.SequenceEqual(right.DateFilters) &&
            left.ValueFilters.SequenceEqual(right.ValueFilters) && left.HiddenMembers.SequenceEqual(right.HiddenMembers) &&
            left.ShowItemsWithoutData.SequenceEqual(right.ShowItemsWithoutData);
    }

    private static WorkbookPivotAxisOptions? RetainGroupedAxisMembers(WorkbookPivotDefinition definition, PivotDateLayout dates)
    {
        if (definition.AxisOptions is not { } options || dates.Fields.IsEmpty) return definition.AxisOptions;
        var labels = dates.Fields.ToDictionary(field => field.Index, field => field.Members.Labels.ToHashSet(StringComparer.OrdinalIgnoreCase));
        var retained = options with
        {
            HiddenMembers = [.. options.HiddenMembers.Where(item => item is not null && Exists(item.Field, item.Value))],
            Sorts = [.. options.Sorts.Select(sort =>
            {
                if (sort is null || sort.OppositeAxisPath.IsDefaultOrEmpty) return sort!;
                var opposite = definition.RowFields.Contains(sort.Field) ? definition.ColumnFields : definition.RowFields;
                if (sort.OppositeAxisPath.Length > opposite.Length) return sort;
                return sort.OppositeAxisPath.Where((value, position) => !Exists(opposite[position], value)).Any()
                    ? sort with { OppositeAxisPath = [] } : sort;
            })]
        };
        return EqualAxisOptions(options, retained) ? options : retained.IsEmpty ? null : retained;

        bool Exists(int field, FormulaValue value) =>
            !labels.TryGetValue(field, out var entries) || value.Text is { } text && entries.Contains(text);
    }

    internal static WorkbookPivotAxisOptions? RetainAxisOptions(WorkbookPivotDefinition before, WorkbookPivotDefinition after,
        WorkbookPivotCache cache, Func<int, int>? destination = null)
    {
        if (before.AxisOptions is not { } settings) return null;
        destination ??= static index => index;
        var rows = after.RowFields.ToHashSet();
        var columns = after.ColumnFields.ToHashSet();
        var names = after.Measures.Where(measure => measure is not null && (uint)measure.Field < (uint)cache.Fields.Length)
            .Select(measure => Caption(measure, cache.Fields)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Placed(int field) => rows.Contains(destination(field)) || columns.Contains(destination(field));
        var retained = settings with
        {
            Sorts = [.. settings.Sorts.Where(sort => Placed(sort.Field) && (sort.Measure is null || names.Contains(sort.Measure)))
                .Select(RetainSort)],
            LabelFilters = [.. settings.LabelFilters.Where(filter => Placed(filter.Field))
                .Select(filter => filter with { Field = destination(filter.Field) })],
            DateFilters = [.. settings.DateFilters.Where(filter => Placed(filter.Field) && cache.DateFields.Contains(destination(filter.Field)) &&
                !cache.GroupedMembers.ContainsKey(destination(filter.Field))).Select(filter => filter with { Field = destination(filter.Field) })],
            ValueFilters = [.. settings.ValueFilters.Where(filter => Placed(filter.Field) && names.Contains(filter.Measure))
                .Select(filter => filter with { Field = destination(filter.Field) })],
            HiddenMembers = [.. settings.HiddenMembers.Where(item => Placed(item.Field))
                .Select(item => item with { Field = destination(item.Field) })],
            ShowItemsWithoutData = [.. settings.ShowItemsWithoutData.Where(Placed).Select(destination)]
        };
        return retained.IsEmpty ? null : retained;

        WorkbookPivotSort RetainSort(WorkbookPivotSort sort)
        {
            int field = destination(sort.Field);
            var oldOpposite = before.RowFields.Contains(sort.Field) ? before.ColumnFields : before.RowFields;
            var newOpposite = rows.Contains(field) ? after.ColumnFields : after.RowFields;
            var path = sort.OppositeAxisPath;
            if (!path.IsEmpty && (path.Length > newOpposite.Length ||
                !oldOpposite.Take(path.Length).Select(destination).SequenceEqual(newOpposite.Take(path.Length))))
                path = [];
            return sort with { Field = field, OppositeAxisPath = path };
        }
    }
}
