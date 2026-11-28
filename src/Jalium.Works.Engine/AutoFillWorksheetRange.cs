using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public enum WorksheetFillMode { Automatic, CopyCells, Linear, Growth, CalendarDays, Weekdays, Months, Years }

/// <summary>Extends a sample vertically or horizontally, preserving the sample cells.</summary>
public sealed record AutoFillWorksheetRange(Guid SheetId, CellRange Sample, CellRange Area,
    WorksheetFillMode Mode = WorksheetFillMode.Automatic, bool VisibleOnly = false) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document) => document is WorkbookDocument workbook
        ? ApplyTo(workbook) : throw new InvalidOperationException("当前文档不是工作簿。");

    internal WorkbookDocument ApplyTo(WorkbookDocument workbook, ICollection<WorksheetValidationIssue>? preview = null)
        => Prepare(workbook).ApplyTo(workbook, preview);

    internal SetCells Prepare(WorkbookDocument workbook, WorkbookCalculation? calculation = null)
    {
        if (!Sample.Start.IsValid || !Sample.End.IsValid || !Area.Start.IsValid || !Area.End.IsValid || Area.Count > 20_000 ||
            !Area.Contains(new(Sample.Top, Sample.Left)) || !Area.Contains(new(Sample.Bottom, Sample.Right)) || !Enum.IsDefined(Mode))
            throw new InvalidDataException("填充区域必须包含样本，且一次最多包含 20,000 个单元格。");
        bool vertical = Sample.Left == Area.Left && Sample.Right == Area.Right;
        if (!vertical && (Sample.Top != Area.Top || Sample.Bottom != Area.Bottom))
            throw new InvalidDataException("请选择沿一条轴扩展的填充范围。");
        var sheet = workbook.Sheets[DocumentValidation.IndexOf(workbook.Sheets, item => item.Id == SheetId)];
        var rows = WorksheetRowVisibility.All;
        var columns = WorksheetColumnVisibility.All;
        if (VisibleOnly)
        {
            calculation ??= new WorkbookCalculation(workbook);
            rows = calculation.GetRowVisibility(SheetId);
            columns = calculation.GetColumnVisibility(SheetId);
            if (!rows.IsComplete) throw new InvalidOperationException("无法计算筛选后的可见填充区域。");
        }
        WorksheetAxisVisibility axis = vertical ? rows : columns;
        WorksheetAxisVisibility across = vertical ? columns : rows;
        int first = axis.CountBefore(vertical ? Area.Top : Area.Left);
        int end = axis.CountBefore((vertical ? Area.Bottom : Area.Right) + 1);
        int sampleFirst = axis.CountBefore(vertical ? Sample.Top : Sample.Left);
        int sampleEnd = axis.CountBefore((vertical ? Sample.Bottom : Sample.Right) + 1);
        int acrossFirst = across.CountBefore(vertical ? Area.Left : Area.Top);
        int acrossEnd = across.CountBefore((vertical ? Area.Right : Area.Bottom) + 1);
        int sampleLength = sampleEnd - sampleFirst;
        if (sampleLength == 0 || acrossFirst == acrossEnd)
            throw new InvalidOperationException("填充样本中没有可见单元格。");
        if (first == sampleFirst && end == sampleEnd) return new(SheetId, ImmutableDictionary<CellAddress, Cell?>.Empty);

        var changes = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        for (int lane = acrossFirst; lane < acrossEnd; lane++)
        {
            int position = across.IndexAt(lane);
            var samples = new Cell?[sampleLength];
            for (int index = 0; index < sampleLength; index++)
            {
                var address = Address(axis.IndexAt(sampleFirst + index), position);
                var source = sheet.Cells.GetValueOrDefault(address);
                if (source is { IsFormula: true } && !WorksheetProtectionPolicy.CanShowFormula(sheet, address))
                    throw new SpreadsheetProtectionException($"{address} 的公式已隐藏，不能作为填充样本。", SheetId, address);
                if ((source is null or { Input.Length: 0 }) && (sheet.ArrayFormulaAt(address) is not null || sheet.PivotAt(address) is not null ||
                    (calculation ??= new WorkbookCalculation(workbook)).IsSpillDestination(SheetId, address)))
                    source = (calculation ??= new WorkbookCalculation(workbook)).Value(SheetId, address).ToCell(source?.Style);
                samples[index] = source;
            }
            var series = WorksheetFillSeries.Create(samples, Mode, workbook.DateSystem);
            for (int index = first; index < end; index++)
            {
                if (index >= sampleFirst && index < sampleEnd) continue;
                int offset = index - sampleFirst;
                int slot = WorksheetFillSeries.Wrap(offset, sampleLength);
                var source = samples[slot];
                var address = Address(axis.IndexAt(index), position);
                var previous = sheet.Cells.GetValueOrDefault(address);
                var style = sheet.Protection is { AllowFormatting: false } ? previous?.Style :
                    WorksheetFillSeries.LocalStyle(source?.Style, previous?.Style);
                var result = series is not null ? series(offset).ToCell(style) : Copy();
                if (result != previous) changes.Add(address, result);

                Cell? Copy()
                {
                    if (source is null) return style is null ? null : new("", Style: style);
                    if (!source.IsFormula) return source with { Style = style };
                    var origin = Address(axis.IndexAt(sampleFirst + slot), position);
                    string formula = WorkbookReferences.Relocate(source.Input, address.Row - origin.Row, address.Column - origin.Column);
                    return source with { Input = formula, Style = style, ImportedCache = null, ImportedCacheKind = null };
                }
            }
        }
        return new(SheetId, changes.ToImmutable());

        CellAddress Address(int along, int other) => vertical ? new(along, other) : new(other, along);
    }
}

internal static class WorksheetFillSeries
{
    private static readonly string[][] CalendarNames =
    [
        CultureInfo.InvariantCulture.DateTimeFormat.MonthNames[..12], CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedMonthNames[..12],
        CultureInfo.InvariantCulture.DateTimeFormat.DayNames, CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedDayNames,
        ["一月", "二月", "三月", "四月", "五月", "六月", "七月", "八月", "九月", "十月", "十一月", "十二月"],
        ["1月", "2月", "3月", "4月", "5月", "6月", "7月", "8月", "9月", "10月", "11月", "12月"],
        ["星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"],
        ["周日", "周一", "周二", "周三", "周四", "周五", "周六"]
    ];

    internal static Func<int, FormulaValue>? Create(Cell?[] cells, WorksheetFillMode mode, WorkbookDateSystem calendar)
    {
        if (mode == WorksheetFillMode.CopyCells) return null;
        var values = cells.Select(cell => cell is null || cell.IsFormula ? FormulaValue.Blank : FormulaValue.FromCell(cell)).ToArray();
        if (values.All(value => value.Kind == FormulaValueKind.Number))
        {
            double[] numbers = values.Select(value => value.Number).ToArray();
            bool dates = cells.All(cell => cell?.Style?.NumberFormat is CellNumberFormat.Date or CellNumberFormat.DateTime);
            if (mode is WorksheetFillMode.Weekdays or WorksheetFillMode.Months or WorksheetFillMode.Years)
                return CalendarSeries(numbers, mode, calendar);
            if (mode == WorksheetFillMode.Growth)
            {
                if (numbers.Any(number => number <= 0)) throw new InvalidDataException("增长序列的样本必须是正数。");
                var trend = Trend(numbers.Select(number => Math.Log(number)).ToArray(), 0);
                return index => FormulaValue.Numeric(Math.Exp(trend(index)));
            }
            if (mode == WorksheetFillMode.CalendarDays && numbers.Any(number => !WorkbookCalendar.IsDateSerial(number, calendar)))
                throw new InvalidDataException("日期序列的样本包含无效日期。");
            if (numbers.Length == 1 && mode == WorksheetFillMode.Automatic && !dates) return null;
            var line = Trend(numbers, 1);
            return index => (dates || mode == WorksheetFillMode.CalendarDays) && !WorkbookCalendar.IsDateSerial(line(index), calendar)
                ? FormulaValue.Error("#NUM!") : FormulaValue.Numeric(line(index));
        }
        if (mode != WorksheetFillMode.Automatic) throw new InvalidDataException("此填充方式需要数值或日期样本。");
        if (!values.All(value => value.Kind == FormulaValueKind.Text)) return null;
        string[] texts = values.Select(value => value.Text ?? "").ToArray();
        return NamedSeries(texts) ?? NumberedTextSeries(texts);
    }

    private static Func<int, double> Trend(double[] numbers, double singleStep)
    {
        double start = numbers[0];
        if (numbers.Length == 1) return index => start + singleStep * index;
        double step = (numbers[^1] - start) / (numbers.Length - 1);
        if (double.IsFinite(step) && numbers.Select((value, index) => Math.Abs(value - (start + step * index)))
            .All(error => error <= Math.Abs(step) * 1e-12))
            return index => start + step * index;

        double scale = numbers.Max(Math.Abs);
        double center = (numbers.Length - 1) / 2d;
        double sum = 0, covariance = 0, variance = 0;
        for (int index = 0; index < numbers.Length; index++)
        {
            double position = index - center;
            double normalized = numbers[index] / scale;
            sum += normalized;
            covariance += normalized * position;
            variance += position * position;
        }
        double mean = sum / numbers.Length;
        step = covariance / variance;
        return index => (mean + step * (index - center)) * scale;
    }

    private static Func<int, FormulaValue> CalendarSeries(double[] numbers, WorksheetFillMode mode, WorkbookDateSystem calendar)
    {
        var dates = numbers.Select(number =>
        {
            if (!WorkbookCalendar.TryDateParts(number, calendar, out var parts) || parts.Day < 1 ||
                parts.Day > DateTime.DaysInMonth(parts.Year, parts.Month))
                throw new InvalidDataException("此填充方式需要实际日历中的日期。");
            return new DateOnly(parts.Year, parts.Month, parts.Day);
        }).ToArray();
        var first = dates[0];
        double fraction = numbers[0] - Math.Floor(numbers[0]);
        var units = dates.Select(date => mode switch
        {
            WorksheetFillMode.Months => (double)(12 * date.Year + date.Month),
            WorksheetFillMode.Years => date.Year,
            _ => WorkdayRank(date)
        }).ToArray();
        var line = Trend(units, 1);
        return index =>
        {
            double distance = Math.Round(line(index) - units[0], MidpointRounding.AwayFromZero);
            if (Math.Abs(distance) > DateOnly.MaxValue.DayNumber) return FormulaValue.Error("#NUM!");
            int delta = (int)distance;
            try
            {
                var next = mode switch
                {
                    WorksheetFillMode.Months => first.AddMonths(delta),
                    WorksheetFillMode.Years => first.AddYears(delta),
                    _ => AddWorkdays(first, delta)
                };
                double serial = WorkbookCalendar.DateSerial(next, calendar) + fraction;
                return WorkbookCalendar.IsDateSerial(serial, calendar) ? FormulaValue.Numeric(serial) : FormulaValue.Error("#NUM!");
            }
            catch (ArgumentOutOfRangeException) { return FormulaValue.Error("#NUM!"); }
        };
    }

    private static double WorkdayRank(DateOnly date) => date.DayNumber / 7 * 5 + Math.Min(4, date.DayNumber % 7);

    private static DateOnly AddWorkdays(DateOnly date, int days)
    {
        if (days == 0) return date;
        int direction = Math.Sign(days), remaining = Math.Abs(days);
        if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            do { date = date.AddDays(direction); } while (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
            remaining--;
        }
        date = date.AddDays(remaining / 5 * 7 * direction);
        for (int rest = remaining % 5; rest > 0;)
        {
            date = date.AddDays(direction);
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) rest--;
        }
        return date;
    }

    private static Func<int, FormulaValue>? NamedSeries(string[] texts)
    {
        foreach (var names in CalendarNames)
        {
            var positions = texts.Select(text => Array.FindIndex(names, name => name.Equals(text, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (positions.Any(position => position < 0)) continue;
            int start = positions[0], step = positions.Length > 1 ? positions[1] - start : 1;
            if (positions.Select((position, index) => position == Wrap(start + step * index, names.Length)).Any(match => !match)) continue;
            return index => FormulaValue.String(MatchCase(names[Wrap(start + step * index, names.Length)], texts[0]));
        }
        return null;
    }

    private static string MatchCase(string value, string sample)
    {
        if (sample.All(character => !char.IsLetter(character) || char.IsLower(character))) return value.ToLowerInvariant();
        return sample.All(character => !char.IsLetter(character) || char.IsUpper(character)) ? value.ToUpperInvariant() : value;
    }

    private static Func<int, FormulaValue>? NumberedTextSeries(string[] texts)
    {
        var parts = texts.Select(NumberedText.Parse).ToArray();
        if (parts[0] is not { } first || parts.Any(part => part is null || part.Value.Prefix != first.Prefix || part.Value.Suffix != first.Suffix))
            return null;
        decimal step = parts.Length > 1 ? parts[1]!.Value.Number - first.Number : 1;
        if (parts.Select((part, index) => part!.Value.Number == first.Number + step * index).Any(equal => !equal)) return null;
        int padding = parts.Max(part => part!.Value.Digits);
        return index => FormulaValue.String(first.Prefix + (first.Number + step * index).ToString(new string('0', padding), CultureInfo.InvariantCulture) + first.Suffix);
    }

    private readonly record struct NumberedText(string Prefix, decimal Number, string Suffix, int Digits)
    {
        internal static NumberedText? Parse(string text)
        {
            int end = text.Length;
            while (end > 0 && !char.IsAsciiDigit(text[end - 1])) end--;
            int start = end;
            while (start > 0 && char.IsAsciiDigit(text[start - 1])) start--;
            return end - start is >= 1 and <= 18 && decimal.TryParse(text.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? new(text[..start], number, text[end..], text[start] == '0' ? end - start : 1) : null;
        }
    }

    internal static int Wrap(int number, int count) => (number % count + count) % count;

    internal static CellStyle? LocalStyle(CellStyle? source, CellStyle? destination)
    {
        if (source is null && destination is not { Locked: not null } and not { HiddenFormula: true }) return null;
        return (source ?? new CellStyle()) with { Locked = destination?.Locked, HiddenFormula = destination?.HiddenFormula ?? false };
    }

}
