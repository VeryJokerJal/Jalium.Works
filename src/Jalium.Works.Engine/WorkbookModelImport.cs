using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public static partial class WorkbookModels
{
    private static readonly string[] ModelDatePatterns =
        ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF"];

    /// <summary>Reads a delimited source directly into typed model columns with the first record as headings.</summary>
    public static WorkbookModelTable ImportDelimited(string name, string text, char separator = ',',
        ImmutableArray<WorkbookModelType> types = default, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(text);
        if (separator is '\0' or '\r' or '\n' or '"') throw new ArgumentOutOfRangeException(nameof(separator));
        var headings = new List<string>();
        var observed = new List<WorkbookModelType>();
        int lastRow = 0, fields = 0;
        foreach (var (row, column, value) in DelimitedText.Read(text, separator))
        {
            if (column == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (lastRow > 0 && fields != headings.Count) throw RaggedRow(lastRow);
                fields = 0;
                lastRow = row;
            }
            fields++;
            if (row == 0)
            {
                headings.Add(value.Trim());
                observed.Add(WorkbookModelType.Blank);
                continue;
            }
            if (column >= headings.Count) throw RaggedRow(row);
            if (types.IsDefaultOrEmpty && value.Length != 0)
                observed[column] = CommonType(observed[column], InferDelimited(value));
        }
        if (headings.Count == 0) throw new InvalidDataException("文本缺少列名记录。");
        if (lastRow > 0 && fields != headings.Count) throw RaggedRow(lastRow);
        ValidateHeadings(headings);
        if (!types.IsDefaultOrEmpty && types.Length != headings.Count)
            throw new ArgumentException("模型列类型数量必须与列名一致。", nameof(types));
        var builders = observed.Select((type, index) => new WorkbookModelColumnBuilder(
            types.IsDefaultOrEmpty ? StorageType(type) : types[index])).ToArray();
        foreach (var (row, column, value) in DelimitedText.Read(text, separator))
        {
            if (column == 0) cancellationToken.ThrowIfCancellationRequested();
            if (row == 0) continue;
            var type = types.IsDefaultOrEmpty ? StorageType(observed[column]) : types[column];
            try { builders[column].Add(ParseLiteral(type, value)); }
            catch (Exception error) when (error is FormatException or ArgumentException or ArithmeticException)
            {
                throw new InvalidDataException($"文本第 {row + 1} 行的列 {headings[column]} 无法读取。{error.Message}", error);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(Guid.NewGuid(), name, [.. builders.Select((builder, index) => builder.Build(Guid.NewGuid(), headings[index]))]);
    }

    /// <summary>Copies the current calculated values in a worksheet range to an independent model table.</summary>
    public static WorkbookModelTable ImportRange(WorkbookDocument workbook, Guid sheetId, CellRange source, string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var sheet = workbook.Sheets.FirstOrDefault(item => item.Id == sheetId && !item.IsChartSheet) ??
            throw new ArgumentException("找不到数据工作表。", nameof(sheetId));
        if (!source.Start.IsValid || !source.End.IsValid) throw new ArgumentOutOfRangeException(nameof(source));
        var calculator = new WorkbookCalculation(workbook);
        var headings = new string[source.Right - source.Left + 1];
        for (int column = source.Left; column <= source.Right; column++)
            headings[column - source.Left] = Read(source.Top, column).ToString().Trim();
        ValidateHeadings(headings);

        var columns = ImmutableArray.CreateBuilder<WorkbookModelColumn>(headings.Length);
        for (int column = source.Left; column <= source.Right; column++)
        {
            WorkbookModelType type = WorkbookModelType.Blank;
            for (int row = source.Top + 1; row <= source.Bottom; row++)
            {
                if ((row & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                type = CommonType(type, Read(row, column).Type);
            }
            type = StorageType(type);
            var builder = new WorkbookModelColumnBuilder(type);
            for (int row = source.Top + 1; row <= source.Bottom; row++)
            {
                if ((row & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                builder.Add(ConvertColumnValue(Read(row, column), type));
            }
            columns.Add(builder.Build(Guid.NewGuid(), headings[column - source.Left]));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(Guid.NewGuid(), name, columns.MoveToImmutable());

        WorkbookModelValue Read(int row, int column)
        {
            var address = new CellAddress(row, column);
            var value = calculator.Value(sheet.Id, address);
            return value.Kind switch
            {
                FormulaValueKind.Blank => default,
                FormulaValueKind.Text => WorkbookModelValue.FromText(value.Text ?? ""),
                FormulaValueKind.Boolean => WorkbookModelValue.FromBoolean(value.Number != 0),
                FormulaValueKind.Number => ReadRangeNumber(value.Number, sheet.Cells.GetValueOrDefault(address)?.Style, workbook.DateSystem),
                _ => throw new InvalidDataException($"单元格 {address} 含计算错误 {value.Text}。")
            };
        }
    }

    private static WorkbookModelValue ReadRangeNumber(double value, CellStyle? style, WorkbookDateSystem dateSystem)
    {
        if (style?.NumberFormat is CellNumberFormat.Date or CellNumberFormat.DateTime &&
            WorkbookCalendar.TryDateParts(value, dateSystem, out var date))
        {
            if (date.Day == 0 || date is (1900, 2, 29))
                return WorkbookModelValue.FromText(WorkbookCalendar.Format(value, style.NumberFormat, dateSystem));
            long ticks = Math.Min(TimeSpan.TicksPerDay - 1,
                (long)Math.Round((value - Math.Floor(value)) * TimeSpan.TicksPerDay));
            return WorkbookModelValue.FromDateTime(new DateTime(date.Year, date.Month, date.Day).AddTicks(ticks));
        }
        if (style?.NumberFormat == CellNumberFormat.Currency &&
            value >= (double)(long.MinValue / 10_000m) && value <= (double)(long.MaxValue / 10_000m))
        {
            decimal money = (decimal)value;
            if (money is >= long.MinValue / 10_000m and <= long.MaxValue / 10_000m)
                return WorkbookModelValue.FromCurrency(money);
        }
        return value == Math.Truncate(value) && value >= long.MinValue && value < (double)long.MaxValue
            ? WorkbookModelValue.FromInteger((long)value) : WorkbookModelValue.FromNumber(value);
    }

    public static WorkbookModelValue ParseLiteral(WorkbookModelType type, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0) return default;
        return type switch
        {
            WorkbookModelType.Text => WorkbookModelValue.FromText(text),
            WorkbookModelType.WholeNumber => WorkbookModelValue.FromInteger(long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture)),
            WorkbookModelType.DecimalNumber => WorkbookModelValue.FromNumber(double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)),
            WorkbookModelType.Currency => WorkbookModelValue.FromCurrency(decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)),
            WorkbookModelType.Boolean => WorkbookModelValue.FromBoolean(bool.Parse(text)),
            WorkbookModelType.DateTime => WorkbookModelValue.FromDateTime(DateTime.ParseExact(text, ModelDatePatterns,
                CultureInfo.InvariantCulture, DateTimeStyles.None)),
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
    }

    private static WorkbookModelType InferDelimited(string text)
    {
        if (bool.TryParse(text, out _)) return WorkbookModelType.Boolean;
        if (DateTime.TryParseExact(text, ModelDatePatterns, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return WorkbookModelType.DateTime;
        var digits = text.AsSpan();
        if (!digits.IsEmpty && digits[0] is '-' or '+') digits = digits[1..];
        if (digits.Length > 1 && digits[0] == '0' && char.IsAsciiDigit(digits[1])) return WorkbookModelType.Text;
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            return WorkbookModelType.WholeNumber;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number))
        {
            if (!text.Any(character => character is '.' or 'E' or 'e') &&
                decimal.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                return WorkbookModelType.Text;
            return WorkbookModelType.DecimalNumber;
        }
        return WorkbookModelType.Text;
    }

    private static WorkbookModelType CommonType(WorkbookModelType previous, WorkbookModelType current)
    {
        if (previous == WorkbookModelType.Blank) return current;
        if (current == WorkbookModelType.Blank || current == previous) return previous;
        if (current is WorkbookModelType.WholeNumber or WorkbookModelType.DecimalNumber &&
            previous is WorkbookModelType.WholeNumber or WorkbookModelType.DecimalNumber)
            return WorkbookModelType.DecimalNumber;
        return WorkbookModelType.Text;
    }

    private static WorkbookModelType StorageType(WorkbookModelType type) =>
        type == WorkbookModelType.Blank ? WorkbookModelType.Text : type;

    private static void ValidateHeadings(IEnumerable<string> headings)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in headings)
        {
            if (!ValidName(name)) throw new InvalidDataException("模型输入的首行需要有效列名。");
            if (!names.Add(name)) throw new InvalidDataException($"模型输入的列名 {name} 重复。");
        }
    }

    private static InvalidDataException RaggedRow(int row) =>
        new($"文本的第 {row + 1} 行与列名的字段数不同。");
}
