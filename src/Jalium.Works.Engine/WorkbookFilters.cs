using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private readonly Dictionary<Guid, WorksheetRowVisibility> _rowVisibility = [];
    private readonly Dictionary<Guid, WorksheetColumnVisibility> _columnVisibility = [];
    private readonly Dictionary<(Guid Sheet, CellRange Range, int Column, WorksheetFilterCriteria Rule), WorksheetFilterBounds> _filterBounds = [];
    private readonly IReadOnlyDictionary<WorksheetDynamicFilter, WorksheetFilterBounds>? _importedDynamicBounds;
    private readonly bool _ignoreFilters;
    private WorkbookCalculation? _filterCalculation;

    private WorkbookCalculation(WorkbookDocument source, DateTime evaluationTime,
        IReadOnlyDictionary<WorksheetDynamicFilter, WorksheetFilterBounds>? importedDynamicBounds = null) : this(source)
    {
        _evaluationTime = evaluationTime;
        _ignoreFilters = true;
        _importedDynamicBounds = importedDynamicBounds;
    }

    internal WorkbookCalculation(WorkbookDocument source, IReadOnlyDictionary<WorksheetDynamicFilter, WorksheetFilterBounds> importedDynamicBounds)
        : this(source) => _importedDynamicBounds = importedDynamicBounds;

    public WorksheetRowVisibility GetRowVisibility(Guid sheetId)
        => GetRowVisibility(sheetId, default);

    public WorksheetColumnVisibility GetColumnVisibility(Guid sheetId)
    {
        lock (_gate)
        {
            if (_columnVisibility.TryGetValue(sheetId, out var existing)) return existing;
            return _sheets.TryGetValue(sheetId, out var sheet)
                ? _columnVisibility[sheetId] = WorksheetColumnVisibility.For(sheet) : WorksheetColumnVisibility.All;
        }
    }

    internal WorksheetRowVisibility GetRowVisibility(Guid sheetId, CancellationToken token)
    {
        lock (_gate)
        {
            return _sheets.TryGetValue(sheetId, out var sheet) ? GetRowVisibility(sheet, token) : WorksheetRowVisibility.All;
        }
    }

    private WorksheetRowVisibility GetRowVisibility(Worksheet sheet, CancellationToken token = default)
    {
        if (_rowVisibility.TryGetValue(sheet.Id, out var existing)) return existing;
        var collapsed = sheet.Outline?.CollapsedPositions(WorksheetAxis.Row) ?? [];
        var slices = _ignoreFilters ? [] : WorkbookSlicers.TableFilters(SourceWorkbook, sheet);
        if (_ignoreFilters || !WorksheetFilters.HasColumnFilters(sheet) && slices.IsEmpty)
        {
            var excluded = !_ignoreFilters && sheet.AdvancedFilter is { IsActive: true } active ? active.FilteredRows : [];
            return _rowVisibility[sheet.Id] = excluded.IsEmpty && sheet.ManuallyHiddenRows.IsEmpty && collapsed.IsEmpty ? WorksheetRowVisibility.All :
                new WorksheetRowVisibility(excluded, sheet.ManuallyHiddenRows, true, collapsed);
        }

        var evaluator = _filterCalculation ??= new WorkbookCalculation(SourceWorkbook, _evaluationTime, _importedDynamicBounds)
        {
            _goalSeekObservation = _goalSeekObservation,
            _scenarioSpillCandidates = _scenarioSpillCandidates
        };
        evaluator.EnsureSpillPlan();
        evaluator._remaining = WorksheetFilters.MaximumCriteriaApplications * 4;
        return _rowVisibility[sheet.Id] = evaluator.ProjectFilters(sheet, collapsed, slices, token);
    }

    internal WorksheetFilterBounds? GetFilterBounds(Guid sheetId, CellRange range, int column, WorksheetFilterCriteria rule)
    {
        lock (_gate)
        {
            _ = GetRowVisibility(sheetId);
            return _filterCalculation is not null && _filterCalculation._filterBounds.TryGetValue((sheetId, range, column, rule), out var value)
                ? value : null;
        }
    }

    private WorksheetRowVisibility ProjectFilters(Worksheet sheet, ImmutableArray<int> collapsed,
        ImmutableArray<WorksheetFilter> slices, CancellationToken token)
    {
        var comparison = new Evaluation(this, sheet);
        var advanced = sheet.AdvancedFilter is { IsActive: true } state ? state.FilteredRows : [];
        var hidden = advanced.ToHashSet();
        foreach (var filter in WorksheetFilters.Active(sheet).Concat(slices))
        {
            var columns = filter.Columns.Select(column => (Column: filter.Range.Left + column.Column, Test: Predicate(filter.Range, column))).ToArray();
            if (_remaining < 0) return Incomplete();
            for (int row = filter.Range.Top + 1; row <= filter.Range.Bottom; row++)
            {
                token.ThrowIfCancellationRequested();
                if (hidden.Contains(row)) continue;
                foreach (var (column, accept) in columns)
                {
                    var result = accept(new(row, column));
                    if (_remaining < 0 || result is null) return Incomplete();
                    if (result.Value) continue;
                    hidden.Add(row);
                    break;
                }
            }
        }
        return new WorksheetRowVisibility([.. hidden.Order()], sheet.ManuallyHiddenRows, true, collapsed);

        WorksheetRowVisibility Incomplete() => new(advanced, sheet.ManuallyHiddenRows, false, collapsed);

        Func<CellAddress, bool?> Predicate(CellRange range, WorksheetFilterColumn column)
        {
            if (column.Criteria is WorksheetColorFilter or WorksheetIconFilter)
                return address => MatchesVisualFilter(FilterAppearance(sheet, address), column.Criteria);
            var test = ValuePredicate(range, column);
            return address =>
            {
                var (value, style) = FilterCell(sheet, address);
                return _remaining < 0 ? null : test(value, style);
            };
        }

        Func<FormulaValue, CellStyle?, bool?> ValuePredicate(CellRange range, WorksheetFilterColumn column)
        {
            if (column.Criteria is WorksheetSlicerFilter slice)
            {
                var predicate = WorkbookSlicers.Compile(slice.Criteria, DateSystem);
                return (value, _) => predicate(value);
            }
            if (column.Criteria is WorksheetValueFilter filterValues)
            {
                var values = filterValues.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var groups = filterValues.DateGroups.ToHashSet();
                var levels = filterValues.DateGroups.Select(group => group.Level).Distinct().ToArray();
                return (value, style) => value.Kind == FormulaValueKind.Blank || value is { Kind: FormulaValueKind.Text, Text.Length: 0 }
                    ? filterValues.IncludeBlank
                    : values.Count > 0 && (values.Contains(value.Display(culture: CultureInfo.InvariantCulture)) ||
                      style is not null && values.Contains(value.Display(style, CultureInfo.InvariantCulture, DateSystem))) ||
                      groups.Count > 0 && TryFilterDate(value, style, out var date) && levels.Any(level => groups.Contains(AtLevel(date, level)));
            }
            if (column.Criteria is WorksheetRankFilter rank)
            {
                var threshold = RankThreshold(sheet, range, column.Column, rank, token);
                return (value, _) => threshold is { } edge && value.Kind == FormulaValueKind.Number &&
                    (rank.Top ? value.Number >= edge : value.Number <= edge);
            }
            if (column.Criteria is WorksheetDynamicFilter dynamic)
                return DynamicFilterPredicate(sheet, range, column.Column, dynamic, token);

            var filterComparison = (WorksheetComparisonFilter)column.Criteria;
            var tests = filterComparison.Comparisons.Select(item => Condition.Parse(FormulaValue.String(
                WorksheetFilterSymbol(item.Operator) + item.Value))).ToArray();
            return (value, _) =>
            {
                foreach (var test in tests)
                {
                    var result = test.Matches(comparison, value.Kind == FormulaValueKind.Blank ? FormulaValue.String("") : value);
                    if (result is null || result.Value != filterComparison.MatchAll) return result;
                }
                return filterComparison.MatchAll;
            };
        }
    }

    private (FormulaValue Value, CellStyle? Style) FilterCell(Worksheet sheet, CellAddress address)
    {
        var value = EvaluateCell(sheet, address);
        var cell = sheet.Cells.GetValueOrDefault(address);
        if (value.Kind == FormulaValueKind.Error && value.Text is "#NAME?" or "#PARSE!" && cell?.ImportedCache is { } cache)
            value = FormulaValue.FromCell(new Cell(cache, cell.ImportedCacheKind ?? CellValueKind.Auto));
        return (value, cell?.Style);
    }

    private double? RankThreshold(Worksheet sheet, CellRange range, int column, WorksheetRankFilter rank, CancellationToken token)
    {
        var numbers = FilterNumbers(sheet, range, column, token);
        if (numbers.Count == 0) return null;
        numbers.Sort();
        int count = rank.Percent ? Math.Max(1, numbers.Count * rank.Count / 100) : Math.Min(numbers.Count, rank.Count);
        double threshold = numbers[rank.Top ? numbers.Count - count : count - 1];
        _filterBounds[(sheet.Id, range, column, rank)] = new(threshold);
        return threshold;
    }

    private List<double> FilterNumbers(Worksheet sheet, CellRange range, int column, CancellationToken token)
    {
        var numbers = new List<double>();
        for (int row = range.Top + 1; row <= range.Bottom; row++)
        {
            token.ThrowIfCancellationRequested();
            var (value, _) = FilterCell(sheet, new(row, range.Left + column));
            if (_remaining < 0) return [];
            if (value.Kind == FormulaValueKind.Number) numbers.Add(value.Number);
        }
        return numbers;
    }

    /// <summary>Finds date groups represented in a filter column, using the workbook date system and cell formats.</summary>
    public WorksheetFilterDateOptions GetFilterDates(Guid sheetId, CellRange range, int absoluteColumn, WorksheetFilterDateLevel level,
        int maximumGroups = 1000, CancellationToken cancellationToken = default)
    {
        if (!_sheets.TryGetValue(sheetId, out var sheet)) throw new ArgumentException("找不到工作表。", nameof(sheetId));
        if (!range.Start.IsValid || !range.End.IsValid || absoluteColumn < range.Left || absoluteColumn > range.Right ||
            !Enum.IsDefined(level) || maximumGroups is < 1 or > WorksheetFilters.MaximumValues)
            throw new ArgumentOutOfRangeException(nameof(range));
        if (range.Top == range.Bottom) return new([], true);
        lock (_gate)
        {
            EnsureSpillPlan();
            _remaining = EvaluationBudget;
            bool complete = true;
            var groups = new HashSet<WorksheetFilterDateGroup>();
            var source = new CellRange(new(range.Top + 1, absoluteColumn), new(range.Bottom, absoluteColumn));
            foreach (var address in RangeAddresses(sheet, source))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (value, style) = FilterCell(sheet, address);
                if (_remaining < 0) { complete = false; break; }
                if (!TryFilterDate(value, style, out var date) || level >= WorksheetFilterDateLevel.Day && date.Day == 0) continue;
                var group = AtLevel(date, level);
                if (groups.Contains(group)) continue;
                if (groups.Count == maximumGroups) { complete = false; break; }
                groups.Add(group);
            }
            return new([.. groups.OrderBy(group => group.Year).ThenBy(group => group.Month).ThenBy(group => group.Day)
                .ThenBy(group => group.Hour).ThenBy(group => group.Minute).ThenBy(group => group.Second)], complete);
        }
    }

    private bool TryFilterDate(FormulaValue value, CellStyle? style, out WorksheetFilterDateGroup group)
    {
        group = default;
        if (!IsFilterDate(value, style, out var date)) return false;
        int seconds = Math.Clamp((int)Math.Floor((value.Number - Math.Floor(value.Number)) * 86400 + 0.0001), 0, 86399);
        group = new(date.Year, date.Month, date.Day, seconds / 3600, seconds / 60 % 60, seconds % 60);
        return true;
    }

    private bool IsFilterDate(FormulaValue value, CellStyle? style, out (int Year, int Month, int Day) date)
    {
        date = default;
        return value.Kind == FormulaValueKind.Number && style?.NumberFormat is CellNumberFormat.Date or CellNumberFormat.DateTime &&
            WorkbookCalendar.TryDateParts(value.Number, DateSystem, out date);
    }

    private static WorksheetFilterDateGroup AtLevel(WorksheetFilterDateGroup group, WorksheetFilterDateLevel level) => new(
        group.Year, level >= WorksheetFilterDateLevel.Month ? group.Month : null, level >= WorksheetFilterDateLevel.Day ? group.Day : null,
        level >= WorksheetFilterDateLevel.Hour ? group.Hour : null, level >= WorksheetFilterDateLevel.Minute ? group.Minute : null,
        level >= WorksheetFilterDateLevel.Second ? group.Second : null);

    private static string WorksheetFilterSymbol(WorksheetFilterOperator operation) => operation switch
    {
        WorksheetFilterOperator.Equal => "=",
        WorksheetFilterOperator.NotEqual => "<>",
        WorksheetFilterOperator.Less => "<",
        WorksheetFilterOperator.LessOrEqual => "<=",
        WorksheetFilterOperator.Greater => ">",
        _ => ">="
    };

    private IEnumerable<FormulaValue> SubtotalValues(Worksheet sheet, CellRange range, bool excludeManual)
    {
        TrackRange(sheet.Id, range);
        if (WorksheetFilters.HasActive(sheet) && _trace is { } trace) trace.Filter = true;
        var visibility = GetRowVisibility(sheet);
        if (!visibility.IsComplete || range.Count > RangeBudget)
        {
            yield return FormulaValue.Error("#LIMIT!");
            yield break;
        }
        for (int row = range.Top; row <= range.Bottom; row++)
        {
            if (--_remaining < 0)
            {
                yield return FormulaValue.Error("#LIMIT!");
                yield break;
            }
            if (excludeManual ? !visibility.IsVisible(row) : visibility.FilteredRows.BinarySearch(row) >= 0)
                continue;
            for (int column = range.Left; column <= range.Right; column++)
            {
                var address = new CellAddress(row, column);
                if (sheet.Cells.GetValueOrDefault(address) is { IsFormula: true } cell && WorkbookReferences.HasSubtotal(cell.Input))
                    continue;
                var value = EvaluateCell(sheet, address, track: false);
                yield return value;
                if (value is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" }) yield break;
            }
        }
    }

    private sealed partial record Function
    {
        private FormulaValue Subtotal(Evaluation context)
        {
            if (Arguments.Count < 2) return FormulaValue.Error("#VALUE!");
            var selector = Arguments[0].Evaluate(context);
            if (selector.Kind == FormulaValueKind.Error) return selector;
            if (!selector.TryNumber(out double number) || number != Math.Truncate(number) || number is < 1 or > 111)
                return FormulaValue.Error("#VALUE!");
            bool excludeManual = number >= 101;
            int operation = (int)(excludeManual ? number - 100 : number);
            if (operation is < 1 or > 11) return FormulaValue.Error("#VALUE!");
            int numericCount = 0, presentCount = 0;
            double sum = 0, min = double.PositiveInfinity, max = double.NegativeInfinity, product = 1, mean = 0, varianceTotal = 0;
            for (int i = 1; i < Arguments.Count; i++)
            {
                var result = ResolveReferences(Arguments[i], context);
                if (result.AreaCount == 0)
                    return result.Value.Kind == FormulaValueKind.Error ? result.Value : FormulaValue.Error("#VALUE!");
                foreach (var area in result.Areas())
                foreach (var value in context.SubtotalValues(area, excludeManual))
                {
                    if (value.Kind == FormulaValueKind.Blank) continue;
                    if (value.Kind == FormulaValueKind.Error && (value.Text is "#LIMIT!" or "#CYCLE!" || operation is not (2 or 3)))
                        return value;
                    presentCount++;
                    if (value.Kind != FormulaValueKind.Number) continue;
                    numericCount++;
                    double n = value.Number;
                    sum += n;
                    min = Math.Min(min, n);
                    max = Math.Max(max, n);
                    product *= n;
                    double difference = n - mean;
                    mean += difference / numericCount;
                    varianceTotal += difference * (n - mean);
                }
            }
            if (numericCount == 0 && operation is 1 or 7 or 8 or 10 or 11 ||
                numericCount == 1 && operation is 7 or 10)
                return FormulaValue.Error("#DIV/0!");

            return FormulaValue.Numeric(operation switch
            {
                1 => sum / numericCount, 2 => numericCount, 3 => presentCount,
                4 => numericCount == 0 ? 0 : max, 5 => numericCount == 0 ? 0 : min, 6 => numericCount == 0 ? 0 : product,
                7 => Math.Sqrt(varianceTotal / (numericCount - 1)), 8 => Math.Sqrt(varianceTotal / numericCount),
                9 => sum, 10 => varianceTotal / (numericCount - 1), _ => varianceTotal / numericCount
            });
        }
    }
}

public static partial class WorkbookReferences
{
    internal static bool HasSubtotal(string formula)
    {
        if (!formula.Contains("SUBTOTAL", StringComparison.OrdinalIgnoreCase)) return false;
        var tokens = Scan(formula);
        for (int position = 0; position + 1 < tokens.Count; position++)
            if (tokens[position].Kind == ReferenceTokenKind.Word && tokens[position + 1].Text == "(" &&
                (tokens[position].Text.Equals("SUBTOTAL", StringComparison.OrdinalIgnoreCase) ||
                 tokens[position].Text.Equals("_xlfn.SUBTOTAL", StringComparison.OrdinalIgnoreCase)))
                return true;
        return false;
    }
}
