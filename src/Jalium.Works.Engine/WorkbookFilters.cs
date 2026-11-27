using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private readonly Dictionary<Guid, WorksheetRowVisibility> _rowVisibility = [];
    private readonly Dictionary<Guid, WorksheetColumnVisibility> _columnVisibility = [];
    private readonly bool _ignoreFilters;
    private WorkbookCalculation? _filterCalculation;

    private WorkbookCalculation(WorkbookDocument source, DateTime evaluationTime) : this(source)
    {
        _evaluationTime = evaluationTime;
        _ignoreFilters = true;
    }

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
        if (_ignoreFilters || sheet.AutoFilter is not { Columns.IsEmpty: false } filter)
            return _rowVisibility[sheet.Id] = sheet.ManuallyHiddenRows.IsEmpty && collapsed.IsEmpty ? WorksheetRowVisibility.All :
                new WorksheetRowVisibility([], sheet.ManuallyHiddenRows, true, collapsed);

        var evaluator = _filterCalculation ??= new WorkbookCalculation(SourceWorkbook, _evaluationTime)
        {
            _goalSeekObservation = _goalSeekObservation,
            _scenarioSpillCandidates = _scenarioSpillCandidates
        };
        evaluator.EnsureSpillPlan();
        evaluator._remaining = WorksheetFilters.MaximumCriteriaApplications * 4;
        return _rowVisibility[sheet.Id] = evaluator.ProjectFilter(sheet, filter, collapsed, token);
    }

    private WorksheetRowVisibility ProjectFilter(Worksheet sheet, WorksheetFilter filter, ImmutableArray<int> collapsed, CancellationToken token)
    {
        var comparison = new Evaluation(this, sheet);
        var columns = filter.Columns.Select(column => (Column: filter.Range.Left + column.Column, Test: Predicate(column.Criteria))).ToArray();
        var hidden = ImmutableArray.CreateBuilder<int>();
        for (int row = filter.Range.Top + 1; row <= filter.Range.Bottom; row++)
        {
            token.ThrowIfCancellationRequested();
            foreach (var (column, accept) in columns)
            {
                var address = new CellAddress(row, column);
                var value = EvaluateCell(sheet, address);
                if (_remaining < 0)
                    return new WorksheetRowVisibility([], sheet.ManuallyHiddenRows, false, collapsed);
                var cell = sheet.Cells.GetValueOrDefault(address);
                if (value.Kind == FormulaValueKind.Error && value.Text is "#NAME?" or "#PARSE!" && cell?.ImportedCache is { } cache)
                    value = FormulaValue.FromCell(new Cell(cache, cell.ImportedCacheKind ?? CellValueKind.Auto));
                var result = accept(value, cell?.Style);
                if (result is null)
                    return new WorksheetRowVisibility([], sheet.ManuallyHiddenRows, false, collapsed);
                if (result.Value) continue;
                hidden.Add(row);
                break;
            }
        }
        return new WorksheetRowVisibility(hidden.ToImmutable(), sheet.ManuallyHiddenRows, true, collapsed);

        Func<FormulaValue, CellStyle?, bool?> Predicate(WorksheetFilterCriteria criteria)
        {
            if (criteria is WorksheetValueFilter filterValues)
            {
                var values = filterValues.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
                return (value, style) => value.Kind == FormulaValueKind.Blank || value is { Kind: FormulaValueKind.Text, Text.Length: 0 }
                    ? filterValues.IncludeBlank
                    : values.Contains(value.Display(culture: CultureInfo.InvariantCulture)) ||
                      style is not null && values.Contains(value.Display(style, CultureInfo.InvariantCulture, DateSystem));
            }

            var filterComparison = (WorksheetComparisonFilter)criteria;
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
        if (sheet.AutoFilter is { Columns.IsEmpty: false } && _trace is { } trace) trace.Filter = true;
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
                var result = ResolveArea(Arguments[i], context);
                if (result.Area is not { } area) return result.Error;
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
