using System.Globalization;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private readonly Dictionary<(Guid Sheet, CellAddress Address), ConditionalAppearanceEntry> _formatCache = [];
    private readonly Dictionary<(Guid Sheet, Guid Rule), ConditionalMetric<ConditionalStatistics>> _formatStatistics = [];
    private readonly Dictionary<WorksheetDatePeriod, WorksheetFilterBounds> _datePeriods = [];

    public CellStyle? DisplayStyle(Guid sheetId, CellAddress address) => GetCellAppearance(sheetId, address).Style;
    public WorkbookCellPalette CellPalette => document.CellPalette ?? WorkbookCellPalette.Default;

    /// <summary>Resolves a cell's named style, theme font and colors before conditional or table formatting.</summary>
    public CellStyle? BaseCellStyle(Guid sheetId, CellAddress address) =>
        _sheets.TryGetValue(sheetId, out var sheet) ? ResolveStoredStyle(sheet.Cells.GetValueOrDefault(address)?.Style) : null;

    private CellStyle? ResolveStoredStyle(CellStyle? style)
    {
        if (style?.NamedStyle is { } link)
            style = WorksheetNamedStyles.Resolve(style, _namedCellStyles.GetValueOrDefault(link.Name));
        if (style?.PatternFill is { } pattern && pattern.BaseColor(CellPalette) is { } fill && style.Fill != fill)
            style = style with { Fill = fill };
        if (style?.FontDetails is { } font && FontTheme.Resolve(font.Theme, font.ThemeScript) is { } family && family != style.FontFamily)
            style = style with { FontFamily = family };
        var reference = style?.FontDetails?.Color ?? (style?.Color is null ? document.GridFont?.Color : null);
        if (reference is { } color)
        {
            string? rgb = color.Source == WorksheetColorSource.Automatic && color.Tint == 0 ? null : CellPalette.Resolve(color);
            if (rgb != style?.Color) style = (style ?? new CellStyle()) with { Color = rgb };
        }
        return style;
    }

    public WorksheetCellAppearance GetCellAppearance(Guid sheetId, CellAddress address)
    {
        if (!_sheets.TryGetValue(sheetId, out var sheet) || !address.IsValid) return default;
        var original = sheet.Cells.TryGetValue(address, out var cell) ? ResolveStoredStyle(cell.Style) : null;
        original = WorkbookTables.DisplayStyle(sheet, address, original);
        original = WorkbookPivots.DisplayStyle(sheet, address, original);
        if (sheet.ConditionalFormats.IsEmpty) return new(original, null, null);
        lock (_gate)
            return ConditionalAppearance(sheet, address, original);
    }

    private WorksheetCellAppearance ConditionalAppearance(Worksheet sheet, CellAddress address, CellStyle? original)
    {
        var key = (sheet.Id, address);
        if (_formatCache.TryGetValue(key, out var cached)) return cached.Appearance;
        if (!_ignoreFilters)
        {
            EnsureSpillPlan();
            _remaining = EvaluationBudget;
        }
        var previous = _trace;
        var trace = !_ignoreFilters && _formatCache.Count < 100_000 ? new FormulaTrace() : null;
        if (trace is not null) _trace = trace;
        try
        {
            var appearance = EvaluateConditionalAppearance(sheet, address, original, out var metrics, out bool dateSensitive);
            if (_remaining >= 0 && _formatCache.Count < 100_000)
            {
                var tracked = RetainConditionalTrace(trace, metrics?.Count ?? 0);
                _formatCache.Add(key, new(appearance, tracked, tracked is null ? [] : metrics?.ToArray() ?? [], dateSensitive));
            }
            return appearance;
        }
        finally { _trace = previous; }
    }

    private WorksheetCellAppearance EvaluateConditionalAppearance(Worksheet sheet, CellAddress address, CellStyle? original,
        out List<Guid>? metrics, out bool dateSensitive)
    {
        metrics = null;
        dateSensitive = false;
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
            if (NeedsConditionalMetric(rule.Condition, current)) (metrics ??= []).Add(rule.Id);
            dateSensitive |= rule.Condition is DatePeriodCondition;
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
                PatternFill = fill is null ? original?.PatternFill : null,
                Bold = bold ?? original?.Bold ?? false, Italic = italic ?? original?.Italic ?? false
            };
        }
        return new WorksheetCellAppearance(style, bar, icon) { SuppressIconValue = suppressIconValue, ConditionalColor = color };
    }

    private static bool NeedsConditionalMetric(WorksheetCondition condition, FormulaValue value) => condition switch
    {
        DuplicateValueCondition => CountedValue(value),
        RankedValueCondition or AverageValueCondition or ColorScaleCondition or DataBarCondition or IconSetCondition =>
            value.Kind == FormulaValueKind.Number,
        _ => false
    };

    private bool ConditionMatches(Worksheet sheet, CellAddress address, FormulaValue value, WorksheetConditionalFormat rule)
        => rule.Condition switch
        {
            CellValueCondition number => value.Kind == FormulaValueKind.Number &&
                WorksheetNumberComparison.Matches(value.Number, number.Operator, number.First, number.Second),
            CellTextCondition text => TextMatches(value, text),
            DatePeriodCondition date => DateMatches(value, date.Period),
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

    private bool DateMatches(FormulaValue value, WorksheetDatePeriod period)
    {
        if (value.Kind is not (FormulaValueKind.Number or FormulaValueKind.Text) ||
            !value.TryNumber(out double serial) &&
            !(value.Text is { } input && WorkbookCalendar.TryParseInput(input, CellNumberFormat.DateTime,
                DateSystem, CultureInfo.InvariantCulture, out serial)) ||
            !WorkbookCalendar.IsDateSerial(serial, DateSystem))
            return false;
        if (!_datePeriods.TryGetValue(period, out var bounds))
        {
            bounds = RelativeDateBounds(period switch
            {
                WorksheetDatePeriod.Yesterday => WorksheetDynamicFilterKind.Yesterday,
                WorksheetDatePeriod.Tomorrow => WorksheetDynamicFilterKind.Tomorrow,
                WorksheetDatePeriod.LastWeek => WorksheetDynamicFilterKind.LastWeek,
                WorksheetDatePeriod.ThisWeek => WorksheetDynamicFilterKind.ThisWeek,
                WorksheetDatePeriod.NextWeek => WorksheetDynamicFilterKind.NextWeek,
                WorksheetDatePeriod.LastMonth => WorksheetDynamicFilterKind.LastMonth,
                WorksheetDatePeriod.ThisMonth => WorksheetDynamicFilterKind.ThisMonth,
                WorksheetDatePeriod.NextMonth => WorksheetDynamicFilterKind.NextMonth,
                _ => WorksheetDynamicFilterKind.Today
            });
            if (period == WorksheetDatePeriod.LastSevenDays)
                bounds = bounds with { Minimum = bounds.Minimum - 6 };
            _datePeriods.Add(period, bounds);
        }
        return serial >= bounds.Minimum && serial < bounds.Maximum;
    }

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

    private ConditionalStatistics Statistics(Worksheet sheet, WorksheetConditionalFormat rule) =>
        ReadConditionalMetric(_formatStatistics, sheet, rule, static (book, data, condition) => book.CalculateConditionalStatistics(data, condition));

    private ConditionalStatistics CalculateConditionalStatistics(Worksheet sheet, WorksheetConditionalFormat rule)
    {
        if (!_ignoreFilters) _remaining = EvaluationBudget;
        var values = new List<FormulaValue>();
        foreach (var address in ConditionalSampleAddresses(sheet))
        {
            if (_ignoreFilters && --_remaining < 0) return new(null, null);
            if (!rule.Areas.Any(area => area.Contains(address))) continue;
            var value = EvaluateCell(sheet, address, track: false);
            if (_remaining < 0)
                return new(null, null);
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
            return new(null, counts);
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
        return new(threshold, null);
    }

    private IEnumerable<CellAddress> ConditionalSampleAddresses(Worksheet sheet) =>
        sheet.Cells.Keys.Concat(CalculatedDestinations(sheet.Id).Where(address => !sheet.Cells.ContainsKey(address)));

    private static bool CountedValue(FormulaValue value) => value.Kind is FormulaValueKind.Boolean or FormulaValueKind.Number ||
        value.Kind == FormulaValueKind.Text && value.Text is { Length: > 0 };

    private static FormulaValue Bucket(FormulaValue value)
        => value.Kind == FormulaValueKind.Text ? value with { Text = value.Text!.ToUpperInvariant() } : value;

    private sealed record ConditionalStatistics(double? Threshold, Dictionary<FormulaValue, int>? Counts);
}
