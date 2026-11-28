namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private readonly Dictionary<(Guid Sheet, CellAddress Address), WorksheetCellAppearance> _formatCache = [];
    private readonly Dictionary<(Guid Sheet, Guid Rule), ConditionalStatistics> _formatStatistics = [];

    public CellStyle? DisplayStyle(Guid sheetId, CellAddress address) => GetCellAppearance(sheetId, address).Style;

    public WorksheetCellAppearance GetCellAppearance(Guid sheetId, CellAddress address)
    {
        if (!_sheets.TryGetValue(sheetId, out var sheet) || !address.IsValid) return default;
        var original = WorkbookTables.DisplayStyle(sheet, address, sheet.Cells.GetValueOrDefault(address)?.Style);
        original = WorkbookPivots.DisplayStyle(sheet, address, original);
        if (sheet.ConditionalFormats.IsEmpty) return new(original, null, null);
        lock (_gate)
            return ConditionalAppearance(sheet, address, original);
    }

    private WorksheetCellAppearance ConditionalAppearance(Worksheet sheet, CellAddress address, CellStyle? original)
    {
        var key = (sheet.Id, address);
        if (_formatCache.TryGetValue(key, out var cached)) return cached;
        if (!_ignoreFilters)
        {
            EnsureSpillPlan();
            _remaining = EvaluationBudget;
        }
        FormulaValue? value = null;
        string? fill = null, color = null;
        bool? bold = null, italic = null;
        WorksheetDataBar? bar = null;
        WorksheetCellIcon? icon = null;
        bool iconAssigned = false, suppressIconValue = false;
        foreach (var rule in sheet.ConditionalFormats)
        {
            if (_ignoreFilters && --_remaining < 0) return default;
            if (!rule.Areas.Any(area => area.Contains(address))) continue;
            var current = value ??= _ignoreFilters ? FilterCell(sheet, address).Value : EvaluateCell(sheet, address);
            switch (rule.Condition)
            {
                case ColorScaleCondition scale:
                    if (current.Kind != FormulaValueKind.Number || ConditionalScale(sheet, rule, scale, current.Number) is not { } scaled) continue;
                    fill ??= scaled;
                    break;
                case DataBarCondition bars:
                    if (current.Kind != FormulaValueKind.Number || ConditionalBar(sheet, rule, bars, current.Number) is not { } drawn) continue;
                    bar ??= drawn;
                    break;
                case IconSetCondition icons:
                    if (current.Kind != FormulaValueKind.Number || ConditionalIcon(sheet, rule, icons, current.Number) is not { } drawnIcon) continue;
                    if (!iconAssigned)
                    {
                        iconAssigned = true;
                        icon = drawnIcon.Icon;
                        suppressIconValue = !drawnIcon.ShowValue;
                    }
                    break;
                default:
                    if (!ConditionMatches(sheet, address, current, rule)) continue;
                    break;
            }
            fill ??= rule.Format.Fill;
            color ??= rule.Format.Color;
            bold ??= rule.Format.Bold;
            italic ??= rule.Format.Italic;
            if (rule.StopIfTrue) break;
        }
        var style = original;
        if (fill is not null || color is not null || bold.HasValue || italic.HasValue)
        {
            style = (original ?? new CellStyle()) with
            {
                Fill = fill ?? original?.Fill, Color = color ?? original?.Color,
                Bold = bold ?? original?.Bold ?? false, Italic = italic ?? original?.Italic ?? false
            };
        }
        var appearance = new WorksheetCellAppearance(style, bar, icon) { SuppressIconValue = suppressIconValue };
        if (_remaining >= 0 && _formatCache.Count < 100_000) _formatCache.Add(key, appearance);
        return appearance;
    }

    private bool ConditionMatches(Worksheet sheet, CellAddress address, FormulaValue value, WorksheetConditionalFormat rule)
        => rule.Condition switch
        {
            CellValueCondition number => value.Kind == FormulaValueKind.Number &&
                WorksheetNumberComparison.Matches(value.Number, number.Operator, number.First, number.Second),
            CellTextCondition text => TextMatches(value, text),
            DuplicateValueCondition duplicate => CountedValue(value) &&
                (Statistics(sheet, rule).Counts?.GetValueOrDefault(Bucket(value)) is { } count && count > 0 &&
                    (duplicate.Duplicates ? count > 1 : count == 1)),
            RankedValueCondition rank => value.Kind == FormulaValueKind.Number && Statistics(sheet, rule).Threshold is { } limit &&
                (rank.Bottom ? value.Number <= limit : value.Number >= limit),
            AverageValueCondition average => value.Kind == FormulaValueKind.Number && Statistics(sheet, rule).Threshold is { } mean &&
                ((average.Below ? value.Number < mean : value.Number > mean) || average.Inclusive && value.Number == mean),
            FormulaCondition formula => FormatFormulaMatches(sheet, address, rule.Areas[0], formula.Formula),
            _ => false
        };

    private static bool TextMatches(FormulaValue value, CellTextCondition condition)
    {
        if (value is not { Kind: FormulaValueKind.Text, Text: { } text }) return false;
        return condition.Mode switch
        {
            CellTextConditionMode.BeginsWith => text.StartsWith(condition.Text, StringComparison.OrdinalIgnoreCase),
            CellTextConditionMode.EndsWith => text.EndsWith(condition.Text, StringComparison.OrdinalIgnoreCase),
            CellTextConditionMode.NotContains => !text.Contains(condition.Text, StringComparison.OrdinalIgnoreCase),
            _ => text.Contains(condition.Text, StringComparison.OrdinalIgnoreCase)
        };
    }

    private bool FormatFormulaMatches(Worksheet sheet, CellAddress address, CellRange firstArea, string formula)
    {
        var shifted = WorkbookReferences.Relocate(formula, address.Row - firstArea.Top, address.Column - firstArea.Left);
        if (!_ignoreFilters) _remaining = EvaluationBudget;
        try
        {
            var result = new FormulaParser(shifted[1..]).Parse().Evaluate(new Evaluation(this, sheet, address));
            return result.Kind is FormulaValueKind.Boolean or FormulaValueKind.Number && result.Number != 0;
        }
        catch (FormulaSyntaxException)
        {
            return false;
        }
    }

    private ConditionalStatistics Statistics(Worksheet sheet, WorksheetConditionalFormat rule)
    {
        var key = (sheet.Id, rule.Id);
        if (_formatStatistics.TryGetValue(key, out var cached)) return cached;
        if (!_ignoreFilters) _remaining = EvaluationBudget;
        var values = new List<FormulaValue>();
        foreach (var address in sheet.Cells.Keys)
        {
            if (_ignoreFilters && --_remaining < 0) return new(null, null);
            if (!rule.Areas.Any(area => area.Contains(address))) continue;
            var value = EvaluateCell(sheet, address);
            if (_remaining < 0)
                return _formatStatistics[key] = new(null, null);
            if (CountedValue(value)) values.Add(value);
        }
        if (rule.Condition is DuplicateValueCondition)
        {
            var counts = new Dictionary<FormulaValue, int>();
            foreach (var value in values)
            {
                var bucket = Bucket(value);
                counts[bucket] = counts.GetValueOrDefault(bucket) + 1;
            }
            return _formatStatistics[key] = new(null, counts);
        }
        var numbers = values.Where(value => value.Kind == FormulaValueKind.Number).Select(value => value.Number).ToArray();
        double? threshold = null;
        if (numbers.Length != 0)
        {
            if (rule.Condition is RankedValueCondition rank)
            {
                Array.Sort(numbers);
                int count = rank.Percent ? (int)Math.Ceiling(numbers.Length * (rank.Rank / 100d)) : Math.Min(numbers.Length, rank.Rank);
                threshold = numbers[rank.Bottom ? count - 1 : numbers.Length - count];
            }
            else
                threshold = numbers.Sum(number => number / numbers.Length);
        }
        return _formatStatistics[key] = new(threshold, null);
    }

    private static bool CountedValue(FormulaValue value) => value.Kind is FormulaValueKind.Boolean or FormulaValueKind.Number ||
        value.Kind == FormulaValueKind.Text && value.Text is { Length: > 0 };

    private static FormulaValue Bucket(FormulaValue value)
        => value.Kind == FormulaValueKind.Text ? value with { Text = value.Text!.ToUpperInvariant() } : value;

    private sealed record ConditionalStatistics(double? Threshold, Dictionary<FormulaValue, int>? Counts);
}
