using System.Collections.Immutable;
using System.Globalization;
using Operator = Jalium.Works.Engine.WorkbookPivotFilterOperator;

namespace Jalium.Works.Engine;

public static partial class WorkbookPivots
{
    private sealed record FilteredPivotRecords(ImmutableArray<WorkbookPivotSourceRecord> Rows,
        ImmutableArray<WorkbookPivotSourceRecord> Columns, ImmutableArray<WorkbookPivotSourceRecord> Values,
        PivotMissingAxis? RowDomain, PivotMissingAxis? ColumnDomain);

    private static FilteredPivotRecords ApplyPivotFilters(WorkbookPivotDefinition definition, WorkbookPivotCache cache, WorkbookPivotCache raw,
        PivotCalculatedFields calculations, ImmutableArray<PivotItemFormula> items, WorkbookPivotNativeView? view,
        ImmutableArray<WorkbookSlicerCriterion> slicerCriteria)
    {
        var options = definition.AxisOptions;
        var labels = options?.LabelFilters.Select(filter => (filter.Field, Match: LabelMatcher(filter))).ToArray();
        var hidden = options?.HiddenMembers.GroupBy(item => item.Field)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Value).ToHashSet(Members));
        var activeFields = definition.RowFields.Concat(definition.ColumnFields).ToHashSet();
        var slicers = WorkbookSlicers.PivotTests(definition, cache, raw, slicerCriteria);
        var source = cache.Records.Where(record => record.Values.AsSpan().ContainsAnyValue() && PassesFilters(record, definition.Filters) &&
            slicers.All(filter => !filter.UsesRawDate && activeFields.Contains(filter.Field) || filter.Matches(record)));
        var initial = source.Where(record => MatchesLabels(record) && slicers.All(filter => filter.Matches(record))).ToImmutableArray();
        if (!items.IsEmpty)
            initial = initial.AddRange(ProjectCalculatedItemRecords(definition, cache, [.. source], items, calculations, view, Visible));
        var filtered = new FilteredPivotRecords(initial, initial, initial,
            MissingAxis(definition.RowFields), MissingAxis(definition.ColumnFields));
        if (options is null || options.ValueFilters.IsEmpty) return filtered;

        var measures = definition.Measures.ToDictionary(measure => Caption(measure, cache.Fields), StringComparer.OrdinalIgnoreCase);
        foreach (var rule in options.ValueFilters)
        {
            bool row = definition.RowFields.Contains(rule.Field);
            var axis = row ? definition.RowFields : definition.ColumnFields;
            var fields = axis[..(axis.IndexOf(rule.Field) + 1)];
            var scores = PivotScores(filtered.Values, fields, calculations.Measure(measures[rule.Measure]));
            var domain = row ? filtered.Rows : filtered.Columns;
            var missing = row ? filtered.RowDomain : filtered.ColumnDomain;
            if (missing is not null)
                foreach (var key in missing.Paths(fields.Length)) scores.TryAdd(key, FormulaValue.Blank);
            else if (domain != filtered.Values)
                foreach (var record in domain) scores.TryAdd(PivotKey(record, fields), FormulaValue.Blank);
            var accepted = AcceptedPivotItems(scores, rule);
            missing?.Restrict(fields.Length, accepted);
            bool Allowed(WorkbookPivotSourceRecord record) => accepted.Contains(PivotKey(record, fields));
            // Axis items surviving their own rules can have no contributing records on the opposite axis.
            filtered = filtered with
            {
                Rows = row && missing is null ? [.. filtered.Rows.Where(Allowed)] : filtered.Rows,
                Columns = !row && missing is null ? [.. filtered.Columns.Where(Allowed)] : filtered.Columns,
                Values = [.. filtered.Values.Where(Allowed)]
            };
        }
        return filtered;

        PivotMissingAxis? MissingAxis(ImmutableArray<int> fields) =>
            options is not null && fields.Any(options.ShowItemsWithoutData.Contains)
                ? new(fields, options.ShowItemsWithoutData, cache, initial, Visible) : null;

        bool MatchesLabels(WorkbookPivotSourceRecord record)
        {
            if (hidden is not null && hidden.Any(item => item.Value.Contains(record.Values[item.Key]))) return false;
            if (labels is not null && labels.Any(item => !item.Match(record.Values[item.Field]))) return false;
            return options is null || options.DateFilters.All(filter => DateMatches(record.Values[filter.Field], filter, cache.DateSystem));
        }

        bool Visible(int field, FormulaValue member) =>
            slicers.All(filter => filter.Field != field || filter.UsesRawDate || filter.Accept(member)) &&
            (hidden is null || !hidden.TryGetValue(field, out var removed) || !removed.Contains(member)) &&
            (labels is null || labels.All(item => item.Field != field || item.Match(member))) &&
            (options is null || options.DateFilters.All(filter => filter.Field != field || DateMatches(member, filter, cache.DateSystem)));
    }

    private static HashSet<ImmutableArray<FormulaValue>> AcceptedPivotItems(
        Dictionary<ImmutableArray<FormulaValue>, FormulaValue> scores, WorkbookPivotValueFilter rule)
    {
        var candidates = scores.Where(item => item.Value.Kind == FormulaValueKind.Blank ||
            item.Value.Kind == FormulaValueKind.Number && double.IsFinite(item.Value.Number));
        if (IsComparisonOperator(rule.Operator))
            return candidates.Where(item => Compare(rule.Operator, item.Value.Number.CompareTo(rule.Value),
                rule.Upper is { } upper ? item.Value.Number.CompareTo(upper) : 0)).Select(item => item.Key).ToHashSet(Members);

        bool top = rule.Operator is Operator.TopCount or Operator.TopPercent or Operator.TopSum;
        bool count = rule.Operator is Operator.TopCount or Operator.BottomCount;
        bool percent = rule.Operator is Operator.TopPercent or Operator.BottomPercent;
        var result = new HashSet<ImmutableArray<FormulaValue>>(Members);
        foreach (var siblings in candidates.GroupBy(item => item.Key.RemoveAt(item.Key.Length - 1), Members))
        {
            var ordered = (top ? siblings.OrderByDescending(item => item.Value.Number) : siblings.OrderBy(item => item.Value.Number)).ToArray();
            double rankTotal = percent ? ordered.Sum(item => item.Value.Number) : 0;
            if (percent && rankTotal == 0)
            {
                result.UnionWith(ordered.Select(item => item.Key));
                continue;
            }

            double threshold = percent ? rankTotal * (rule.Value / 100) : rule.Value;
            double sum = 0;
            for (int index = 0; index < ordered.Length; index++)
            {
                var item = ordered[index];
                result.Add(item.Key);
                sum += item.Value.Number;
                bool reached = count ? index + 1 >= threshold :
                    percent && rankTotal < 0 ? sum <= threshold : sum >= threshold;
                if (reached && (index == ordered.Length - 1 || ordered[index + 1].Value.Number != item.Value.Number)) break;
            }
        }
        return result;
    }

    private static Dictionary<ImmutableArray<FormulaValue>, int>? PivotSortRanks(WorkbookPivotDefinition definition, PivotDateLayout dates,
        GroupAxis axis, ImmutableArray<int> fields, ImmutableArray<int> opposite, ImmutableArray<WorkbookPivotSourceRecord> records,
        PivotCalculatedFields calculations, ImmutableArray<string> captions)
    {
        if (definition.AxisOptions is not { Sorts.IsEmpty: false } options) return null;
        var ranks = new Dictionary<ImmutableArray<FormulaValue>, int>(Members);
        foreach (var sort in options.Sorts)
        {
            int depth = fields.IndexOf(sort.Field) + 1;
            if (depth == 0) continue;
            var keys = axis.Groups.Where(group => group.Key.Length >= depth).Select(group => group.Key[..depth]).Distinct(Members).ToArray();
            var dateField = dates.Fields.FirstOrDefault(field => field.Index == sort.Field);
            var chronological = dateField?.Members.Labels.Select((label, index) => (label, index))
                .ToDictionary(item => item.label, item => item.index, StringComparer.OrdinalIgnoreCase);
            Dictionary<ImmutableArray<FormulaValue>, FormulaValue>? values = null;
            if (sort.Measure is { } name)
            {
                var measure = definition.Measures.First(measure => string.Equals(Caption(measure, captions), name, StringComparison.OrdinalIgnoreCase));
                var scope = sort.OppositeAxisPath;
                values = PivotScores(scope.IsEmpty ? records : records.Where(record => Members.Equals(scope, record, opposite)),
                    fields[..depth], calculations.Measure(measure));
            }
            Array.Sort(keys, CompareKeys);
            for (int index = 0; index < keys.Length; index++) ranks.Add(keys[index], index);

            int CompareKeys(ImmutableArray<FormulaValue> a, ImmutableArray<FormulaValue> b)
            {
                bool descending = sort.Direction == WorkbookPivotSortDirection.Descending;
                if (values is not null)
                {
                    var left = values.GetValueOrDefault(a);
                    var right = values.GetValueOrDefault(b);
                    bool hasLeft = left.Kind == FormulaValueKind.Number, hasRight = right.Kind == FormulaValueKind.Number;
                    if (hasLeft != hasRight) return hasLeft ? -1 : 1;
                    if (hasLeft && left.Number != right.Number)
                        return descending ? right.Number.CompareTo(left.Number) : left.Number.CompareTo(right.Number);
                    descending = false;
                }
                var x = a[^1];
                var y = b[^1];
                if (x.Kind == FormulaValueKind.Blank || y.Kind == FormulaValueKind.Blank)
                    return (x.Kind == FormulaValueKind.Blank).CompareTo(y.Kind == FormulaValueKind.Blank);
                int compared = chronological is not null && x.Text is { } xLabel && y.Text is { } yLabel &&
                    chronological.TryGetValue(xLabel, out int xRank) && chronological.TryGetValue(yLabel, out int yRank)
                    ? xRank.CompareTo(yRank) : CompareMembers(x, y);
                return descending ? -compared : compared;
            }
        }
        return ranks.Count == 0 ? null : ranks;
    }

    private static int CompareMembers(FormulaValue left, FormulaValue right) => left.Kind != right.Kind
        ? left.Kind.CompareTo(right.Kind)
        : left.Kind is FormulaValueKind.Text or FormulaValueKind.Error ? CompareLabels(left.Text, right.Text)
        : left.Number.CompareTo(right.Number);

    private static Dictionary<ImmutableArray<FormulaValue>, FormulaValue> PivotScores(IEnumerable<WorkbookPivotSourceRecord> records,
        ImmutableArray<int> fields, PivotCalculatedFields.MeasurePlan evaluator)
    {
        var scores = new Dictionary<ImmutableArray<FormulaValue>, MeasureSummary>(Members);
        foreach (var record in records)
        {
            var key = PivotKey(record, fields);
            var value = scores.GetValueOrDefault(key);
            evaluator.Add(ref value, record);
            scores[key] = value;
        }
        return scores.ToDictionary(item => item.Key, item => evaluator.Result(item.Value), Members);
    }

    private static ImmutableArray<FormulaValue> PivotKey(WorkbookPivotSourceRecord record, ImmutableArray<int> fields)
    {
        var values = ImmutableArray.CreateBuilder<FormulaValue>(fields.Length);
        foreach (int field in fields) values.Add(record.Values[field]);
        return values.MoveToImmutable();
    }

    internal static string? PivotLabelPattern(WorkbookPivotLabelFilter filter) => filter.Operator switch
    {
        Operator.BeginsWith or Operator.NotBeginsWith => filter.Value + "*",
        Operator.EndsWith or Operator.NotEndsWith => "*" + filter.Value,
        Operator.Contains or Operator.NotContains => "*" + filter.Value + "*",
        Operator.Equal or Operator.NotEqual when filter.Value.IndexOfAny(['*', '?', '~']) >= 0 => filter.Value,
        _ => null
    };

    private static Predicate<FormulaValue> LabelMatcher(WorkbookPivotLabelFilter filter)
    {
        var wildcard = PivotLabelPattern(filter) is { } pattern ? WorkbookCalculation.WildcardMatcher(pattern) : null;
        bool negate = filter.Operator is Operator.NotEqual or Operator.NotBeginsWith or Operator.NotEndsWith or Operator.NotContains;
        var evaluated = new Dictionary<FormulaValue, bool>(Members);
        return value =>
        {
            if (evaluated.TryGetValue(value, out bool result)) return result;
            string caption = value.Kind == FormulaValueKind.Blank ? "(blank)" : value.Display(culture: CultureInfo.InvariantCulture);
            var lower = filter.Value;
            if (value.Kind == FormulaValueKind.Blank && lower is "(空白)" or "（空白）") lower = "(blank)";
            result = wildcard is not null ? wildcard(caption) != negate :
                Compare(filter.Operator, CompareLabels(caption, lower), filter.Upper is { } upper ? CompareLabels(caption, upper) : 0);
            evaluated.Add(value, result);
            return result;
        };
    }

    private static bool DateMatches(FormulaValue value, WorkbookPivotDateFilter rule, WorkbookDateSystem system)
    {
        if (value.Kind != FormulaValueKind.Number || !TryPivotDate(value.Number, system, out var date)) return false;
        if (rule.WholeDays) date = date.Date;
        return Compare(rule.Operator, date.CompareTo(rule.Value), rule.Upper is { } end ? date.CompareTo(end) : 0);
    }

    private static bool Compare(Operator comparison, int lower, int upper) => comparison switch
    {
        Operator.Equal => lower == 0, Operator.NotEqual => lower != 0,
        Operator.Less => lower < 0, Operator.LessOrEqual => lower <= 0, Operator.Greater => lower > 0, Operator.GreaterOrEqual => lower >= 0,
        Operator.Between => lower >= 0 && upper <= 0, Operator.NotBetween => lower < 0 || upper > 0,
        _ => false
    };
}
