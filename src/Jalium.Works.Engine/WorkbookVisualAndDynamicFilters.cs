using static Jalium.Works.Engine.WorksheetDynamicFilterKind;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    /// <summary>Finds fill, font or icon choices in the specified column, before applying active filters.</summary>
    public WorksheetFilterVisualOptions GetFilterVisuals(Guid sheetId, CellRange range, int absoluteColumn,
        WorksheetFilterVisualKind kind, int maximumChoices = 1000, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_sheets.TryGetValue(sheetId, out var sheet)) throw new ArgumentException("找不到工作表。", nameof(sheetId));
        if (!range.Start.IsValid || !range.End.IsValid || absoluteColumn < range.Left || absoluteColumn > range.Right ||
            !Enum.IsDefined(kind) || maximumChoices is < 1 or > WorksheetFilters.MaximumValues)
            throw new ArgumentOutOfRangeException(nameof(range));
        return GetVisualChoices(sheet, Enumerable.Range(range.Top + 1, range.Bottom - range.Top)
            .Select(row => new CellAddress(row, absoluteColumn)), kind, maximumChoices, cancellationToken);
    }

    internal WorksheetFilterVisualOptions GetSortVisuals(Guid sheetId, CellRange data, int field,
        WorksheetSortOrientation orientation, WorksheetFilterVisualKind kind, int maximumChoices, CancellationToken token)
    {
        if (!_sheets.TryGetValue(sheetId, out var sheet)) throw new ArgumentException("找不到工作表。", nameof(sheetId));
        bool columns = orientation == WorksheetSortOrientation.Columns;
        if (!WorksheetAdvancedFilters.ValidRange(data) || !Enum.IsDefined(orientation) || !Enum.IsDefined(kind) ||
            maximumChoices is < 1 or > WorksheetFilters.MaximumValues ||
            (columns ? field < data.Top || field > data.Bottom : field < data.Left || field > data.Right))
            throw new ArgumentOutOfRangeException(nameof(data));
        int first = columns ? data.Left : data.Top;
        int count = columns ? data.Right - first + 1 : data.Bottom - first + 1;
        var addresses = Enumerable.Range(first, count).Select(index => columns ? new CellAddress(field, index) : new CellAddress(index, field));
        return GetVisualChoices(sheet, addresses, kind, maximumChoices, token);
    }

    private WorksheetFilterVisualOptions GetVisualChoices(Worksheet sheet, IEnumerable<CellAddress> addresses,
        WorksheetFilterVisualKind kind, int maximumChoices, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var evaluation = new WorkbookCalculation(SourceWorkbook, _evaluationTime);
        evaluation.EnsureSpillPlan();
        evaluation._remaining = WorksheetFilters.MaximumCriteriaApplications * 4;
        var choices = new HashSet<WorksheetFilterCriteria>();
        bool complete = true;
        bool hasNoIcon = false;
        foreach (var address in addresses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var appearance = evaluation.FilterAppearance(sheet, address);
            if (--evaluation._remaining < 0) { complete = false; break; }
            WorksheetFilterCriteria choice;
            if (kind != WorksheetFilterVisualKind.Icon)
                choice = new WorksheetColorFilter(kind, FilterColor(appearance, kind)?.ToUpperInvariant());
            else if (appearance.Icon is { } icon)
                choice = new WorksheetIconFilter(icon.Set, icon.Level);
            else
            {
                hasNoIcon = true;
                continue;
            }
            if (choices.Contains(choice)) continue;
            if (choices.Count >= maximumChoices) { complete = false; break; }
            choices.Add(choice);
        }
        if (kind != WorksheetFilterVisualKind.Icon)
            return new([.. choices.OfType<WorksheetColorFilter>().OrderBy(choice => choice.Color is null)
                .ThenBy(choice => choice.Color, StringComparer.Ordinal)], complete);
        var icons = choices.OfType<WorksheetIconFilter>().OrderBy(choice => choice.Set).ThenByDescending(choice => choice.Index).ToList();
        if (hasNoIcon)
        {
            if (icons.Count == maximumChoices) complete = false;
            else icons.Add(new(icons.Count == 0 ? WorksheetIconSet.Arrows : icons[0].Set, null));
        }
        return new([.. icons], complete);
    }

    private WorksheetCellAppearance FilterAppearance(Worksheet sheet, CellAddress address)
    {
        // The automatic table stripe is decorative. Direct and conditional formats supply filter colors.
        var original = sheet.Cells.GetValueOrDefault(address)?.Style;
        return sheet.ConditionalFormats.IsEmpty ? new(original, null, null) : ConditionalAppearance(sheet, address, original);
    }

    private static string? FilterColor(WorksheetCellAppearance appearance, WorksheetFilterVisualKind target)
    {
        string? color = target == WorksheetFilterVisualKind.FillColor ? appearance.Style?.Fill : appearance.Style?.Color;
        if (WorksheetConditionalFormats.IsColor(color)) return color;
        string? digits = color?.TrimStart('#');
        return digits is { Length: 6 or 8 } && digits.All(char.IsAsciiHexDigit) ? "#" + digits[^6..] : null;
    }

    private static bool MatchesVisualFilter(WorksheetCellAppearance appearance, WorksheetFilterCriteria criterion)
        => criterion switch
        {
            WorksheetColorFilter color => string.Equals(FilterColor(appearance, color.Target), color.Color, StringComparison.OrdinalIgnoreCase),
            WorksheetIconFilter { Index: null } => appearance.Icon is null,
            WorksheetIconFilter icon => appearance.Icon is { } actual && actual.Set == icon.Set && actual.Level == icon.Index,
            _ => false
        };

    private Func<FormulaValue, CellStyle?, bool?> DynamicFilterPredicate(Worksheet sheet, CellRange range, int column,
        WorksheetDynamicFilter rule, CancellationToken token)
    {
        var kind = rule.Kind;
        if (kind is >= Quarter1 and <= December)
            return (value, style) => IsFilterDate(value, style, out var date) &&
                (kind <= Quarter4 ? (date.Month - 1) / 3 == kind - Quarter1 : date.Month - 1 == kind - January);

        bool average = kind is AboveAverage or BelowAverage;
        WorksheetFilterBounds? bounds = _importedDynamicBounds?.TryGetValue(rule, out var imported) == true
            ? imported : average ? AverageBounds() : RelativeDateBounds(kind);
        if (bounds is not { } threshold) return (_, _) => false;
        _filterBounds[(sheet.Id, range, column, rule)] = threshold;
        if (average)
            return (value, _) => value.Kind == FormulaValueKind.Number &&
                (kind == AboveAverage ? value.Number > threshold.Minimum : value.Number < threshold.Minimum);
        return (value, style) => IsFilterDate(value, style, out _) &&
            value.Number >= threshold.Minimum && value.Number < threshold.Maximum;

        WorksheetFilterBounds? AverageBounds()
        {
            var numbers = FilterNumbers(sheet, range, column, token);
            if (numbers.Count == 0) return null;
            double sum = numbers.Sum();
            if (double.IsFinite(sum)) return new(sum / numbers.Count);
            double scale = numbers.Max(value => Math.Abs(value));
            double mean = scale * (numbers.Sum(value => value / scale) / numbers.Count);
            return double.IsFinite(mean) ? new(mean) : null;
        }
    }

    private WorksheetFilterBounds RelativeDateBounds(WorksheetDynamicFilterKind kind)
    {
        var now = DateOnly.FromDateTime(_evaluationTime);
        int today = now.DayNumber;
        int sunday = today - (int)now.DayOfWeek;
        int thisMonth = (now.Year - 1) * 12 + now.Month - 1;
        int thisQuarter = thisMonth - (now.Month - 1) % 3;
        int thisYear = (now.Year - 1) * 12;
        var (start, end) = kind switch
        {
            Today => (today, today + 1),
            Yesterday => (today - 1, today),
            Tomorrow => (today + 1, today + 2),
            LastWeek => (sunday - 7, sunday),
            ThisWeek => (sunday, sunday + 7),
            NextWeek => (sunday + 7, sunday + 14),
            LastMonth => MonthRange(thisMonth - 1, 1),
            ThisMonth => MonthRange(thisMonth, 1),
            NextMonth => MonthRange(thisMonth + 1, 1),
            LastQuarter => MonthRange(thisQuarter - 3, 3),
            ThisQuarter => MonthRange(thisQuarter, 3),
            NextQuarter => MonthRange(thisQuarter + 3, 3),
            LastYear => MonthRange(thisYear - 12, 12),
            ThisYear => MonthRange(thisYear, 12),
            NextYear => MonthRange(thisYear + 12, 12),
            YearToDate => (MonthStart(thisYear), today + 1),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return new(SerialBoundary(start), SerialBoundary(end));

        static (int Start, int End) MonthRange(int first, int count) => (MonthStart(first), MonthStart(first + count));
        static int MonthStart(int monthIndex) => monthIndex < 0 ? 0 :
            monthIndex >= 9999 * 12 ? DateOnly.MaxValue.DayNumber + 1 :
            new DateOnly(monthIndex / 12 + 1, monthIndex % 12 + 1, 1).DayNumber;
        int SerialBoundary(int dayNumber) => dayNumber > DateOnly.MaxValue.DayNumber
            ? WorkbookCalendar.DateSerial(DateOnly.MaxValue, DateSystem) + 1
            : WorkbookCalendar.DateSerial(DateOnly.FromDayNumber(Math.Max(0, dayNumber)), DateSystem);
    }
}
