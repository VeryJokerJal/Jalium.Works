using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Jalium.Works.Engine;

public enum WorksheetDelimitedColumnType { Text, Automatic, Number, Date, Boolean, Formula }

/// <summary>A type override for a zero-based column in the text file.</summary>
public sealed record WorksheetDelimitedColumnChoice(int Column, WorksheetDelimitedColumnType Type);

/// <summary>Chooses how to decode and interpret a text file. Only an explicit Formula column interprets leading equals signs.</summary>
public sealed record WorksheetDelimitedImportOptions(WorksheetTextEncoding? Encoding = null, char? Delimiter = null,
    string CultureName = "", bool FirstRowIsHeader = true, WorksheetDelimitedColumnType DefaultType = WorksheetDelimitedColumnType.Text,
    ImmutableArray<WorksheetDelimitedColumnChoice> Columns = default, bool Overwrite = false);

public sealed record WorksheetDelimitedColumnPreview(int Column, string Heading, string Example, WorksheetDelimitedColumnType Type);
public sealed record WorksheetDelimitedImportRecord(Guid Id, Guid SheetId, string SheetName, CellAddress Destination,
    string SourceName, string Sha256, DateTimeOffset ImportedAt, WorksheetTextEncoding Encoding, bool HasBom,
    char Delimiter, int RowCount, int ColumnCount, WorksheetDelimitedImportOptions Options, int FormulaCount, int KeptTextCount);

/// <summary>A sample and an exact import at the source revision. The record describes the bytes and choices used.</summary>
public sealed class WorksheetDelimitedImportPreview
{
    internal WorksheetDelimitedImportPreview(DocumentSnapshot basis, WorksheetCleanupPreview changes, WorksheetDelimitedImportRecord record,
        ImmutableArray<WorksheetDelimitedColumnPreview> columns)
    {
        Basis = basis;
        Changes = changes;
        Record = record;
        Columns = columns;
    }

    public WorksheetCleanupPreview Changes { get; }
    public WorksheetDelimitedImportRecord Record { get; }
    public ImmutableArray<WorksheetDelimitedColumnPreview> Columns { get; }
    public bool CanApply => Changes.CanApply;
    internal DocumentSnapshot Basis { get; }
    internal DocumentEdit? CreateEdit() => Changes.Command is { } cells ? new ImportWorksheetDelimitedText(cells, Record) : null;
}

public sealed record WorksheetDelimitedExportOptions(char Delimiter = ',', WorksheetTextEncoding Encoding = WorksheetTextEncoding.Utf8,
    bool WriteBom = true, string CultureName = "", bool WriteFormulas = false, bool ProtectFormulaLikeText = true);

public static partial class WorksheetCleanup
{
    public const int MaximumImportFields = 200_000;
    internal const int MaximumImportRecords = 32;
    internal const int MaximumRecordedColumnChoices = 32_768;
    private static readonly char[] DelimiterCandidates = [',', '\t', ';', '|'];

    /// <summary>Previews a typed import into ordinary worksheet cells without accessing a path or reevaluating imported formula text.</summary>
    public static WorksheetDelimitedImportPreview PreviewDelimitedImport(DocumentSnapshot snapshot, Guid sheetId, CellAddress destination,
        ReadOnlyMemory<byte> bytes, string sourceName, WorksheetDelimitedImportOptions options,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateImportOptions(options);
        var (workbook, sheet) = Resolve(snapshot, sheetId);
        if (!destination.IsValid) throw new ArgumentOutOfRangeException(nameof(destination));
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        sourceName = sourceName.Split(['/', '\\'])[^1];
        if (sourceName.Length is 0 or > 255 || sourceName.Any(char.IsControl) || !TextNotes.SafeBody(sourceName))
            throw new ArgumentException("文本文件名无效。", nameof(sourceName));

        var encoding = options.Encoding ?? EncodingFromBom(bytes.Span);
        string text;
        try { text = DecodeSource(bytes.Span, encoding); }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("文本无法用当前编码解码。请核对文件编码或手动选择后重新预览。", error);
        }
        if (!TextNotes.SafeBody(text)) throw new InvalidDataException("文本包含无法保存到单元格的字符。");
        char delimiter = options.Delimiter ?? DetectDelimiter(text, cancellationToken);
        var culture = CultureInfo.GetCultureInfo(options.CultureName);
        var datePatterns = culture.DateTimeFormat.GetAllDateTimePatterns('d').Where(pattern => pattern.Contains("yyyy", StringComparison.Ordinal))
            .Prepend("yyyy-MM-dd").Distinct().ToArray();
        var rules = options.Columns.IsDefault ? [] : options.Columns;
        var overrides = rules.ToDictionary(choice => choice.Column, choice => choice.Type);
        var previews = new List<DelimitedColumnSample>();
        var builder = new PlanBuilder(snapshot, workbook, sheet, destination, MaximumImportFields);
        int rows = 0, formulas = 0, preserved = 0;

        foreach (var (row, column, value) in DelimitedText.Read(text, delimiter))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var address = new CellAddress(destination.Row + row, destination.Column + column);
            if (!address.IsValid) throw new InvalidDataException("导入结果超出工作表边界。");
            if (column == previews.Count)
                previews.Add(new(column, overrides.GetValueOrDefault(column, options.DefaultType)));
            var preview = previews[column];
            bool header = options.FirstRowIsHeader && row == 0;
            var existingStyle = sheet.Cells.GetValueOrDefault(address)?.Style;
            var parsed = ParseDelimitedField(value, header ? WorksheetDelimitedColumnType.Text : preview.Type,
                existingStyle, workbook.DateSystem, culture, datePatterns);
            rows = row + 1;
            if (parsed.Cell is { IsFormula: true }) formulas++;
            if (parsed.Ambiguous) preserved++;
            preview.Observe(value, parsed, header);
            builder.WriteField(address, parsed.Cell, parsed.Inferred, parsed.Ambiguous, parsed.Note);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (rows == 0) throw new InvalidDataException("文本文件没有可导入的记录。");
        if (rules.Any(choice => choice.Column >= previews.Count))
            throw new ArgumentException("指定的列超出了当前分隔方式读到的列数。", nameof(options));

        var changes = builder.Complete(options.Overwrite);
        var record = new WorksheetDelimitedImportRecord(Guid.NewGuid(), sheet.Id, sheet.Name, destination, sourceName,
            Convert.ToHexStringLower(SHA256.HashData(bytes.Span)), DateTimeOffset.UtcNow, encoding, HasBom(bytes.Span, encoding),
            delimiter, rows, previews.Count, options with { CultureName = culture.Name, Columns = [.. rules.OrderBy(item => item.Column)] },
            formulas, preserved);
        return new(snapshot, changes, record, [.. previews.Select(column => column.ToPreview())]);
    }

    internal static WorksheetTextEncoding EncodingFromBom(ReadOnlySpan<byte> data) =>
        data.StartsWith(new byte[] { 0xff, 0xfe }) ? WorksheetTextEncoding.Utf16LittleEndian :
        data.StartsWith(new byte[] { 0xfe, 0xff }) ? WorksheetTextEncoding.Utf16BigEndian : WorksheetTextEncoding.Utf8;

    private static bool HasBom(ReadOnlySpan<byte> data, WorksheetTextEncoding encoding)
    {
        var preamble = TextCodec(encoding).Preamble;
        return !preamble.IsEmpty && data.StartsWith(preamble);
    }

    internal static void ValidateDelimitedHistory(ImmutableArray<WorksheetDelimitedImportRecord> history)
    {
        if (history.IsDefault || history.Length > MaximumImportRecords || history.Select(record => record?.Id).Distinct().Count() != history.Length)
            throw new InvalidDataException("文本导入记录无效或超过保留数量。");
        foreach (var record in history) ValidateImportRecord(record);
        if (history.Sum(record => record.Options.Columns.IsDefault ? 0 : record.Options.Columns.Length) > MaximumRecordedColumnChoices)
            throw new InvalidDataException("文本导入记录的列设置超出预算。");
    }

    internal static void ValidateImportRecord(WorksheetDelimitedImportRecord? record)
    {
        if (record is null || record.Id == Guid.Empty || record.SheetId == Guid.Empty ||
            record.SheetName is not { Length: > 0 and <= 31 } || !TextNotes.SafeBody(record.SheetName) ||
            record.SourceName is not { Length: > 0 and <= 255 } || !TextNotes.SafeBody(record.SourceName) ||
            record.SourceName.Any(ch => char.IsControl(ch) || ch is '/' or '\\') ||
            record.Sha256 is not { Length: 64 } || !record.Sha256.All(char.IsAsciiHexDigit) ||
            record.ImportedAt == default || !record.Destination.IsValid || !Enum.IsDefined(record.Encoding) || !ValidSeparator(record.Delimiter) ||
            record.RowCount < 1 || record.ColumnCount < 1 || record.RowCount > CellAddress.RowCount - record.Destination.Row ||
            record.ColumnCount > CellAddress.ColumnCount - record.Destination.Column ||
            record.FormulaCount is < 0 or > MaximumImportFields || record.KeptTextCount is < 0 or > MaximumImportFields)
            throw new InvalidDataException("文本导入记录含无效的数据位置或读取选项。");
        ValidateImportOptions(record.Options);
        if (record.Options.Encoding is { } encoding && record.Encoding != encoding ||
            record.Options.Delimiter is { } delimiter && record.Delimiter != delimiter ||
            !record.Options.Columns.IsDefaultOrEmpty && record.Options.Columns.Any(choice => choice.Column >= record.ColumnCount))
            throw new InvalidDataException("文本导入记录中的实际读取方式或列设置不匹配。");
    }

    private static void ValidateImportOptions(WorksheetDelimitedImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Encoding is { } encoding && !Enum.IsDefined(encoding) ||
            options.Delimiter is { } separator && !ValidSeparator(separator) ||
            options.CultureName is null || options.CultureName.Length > 64 || options.DefaultType == WorksheetDelimitedColumnType.Formula ||
            !Enum.IsDefined(options.DefaultType) ||
            !options.Columns.IsDefault && (options.Columns.Length > CellAddress.ColumnCount ||
                options.Columns.Any(column => column is null || column.Column is < 0 or >= CellAddress.ColumnCount || !Enum.IsDefined(column.Type)) ||
                options.Columns.Select(column => column.Column).Distinct().Count() != options.Columns.Length))
            throw new ArgumentException("文本导入选项无效。公式只能为具体列单独启用。", nameof(options));
        _ = CultureInfo.GetCultureInfo(options.CultureName);
    }

    private static bool ValidSeparator(char separator) => separator is not ('"' or '\r' or '\n') &&
        !char.IsSurrogate(separator) && (!char.IsControl(separator) || separator == '\t');

    private static char DetectDelimiter(string text, CancellationToken token)
    {
        int bestRows = 0, bestWidth = 1;
        char result = ',';
        foreach (char candidate in DelimiterCandidates)
        {
            token.ThrowIfCancellationRequested();
            var widths = new int[24];
            try
            {
                foreach (var (row, column, value) in DelimitedText.Read(text, candidate))
                {
                    if (row >= widths.Length) break;
                    if (column != 0 || value.Length != 0) widths[row] = column + 1;
                }
            }
            catch (InvalidDataException) { continue; }

            var freq = widths.Where(width => width != 0).GroupBy(width => width)
                .OrderByDescending(group => group.Count()).ThenByDescending(group => group.Key).FirstOrDefault();
            if (freq is null || freq.Key <= 1) continue;
            int count = freq.Count();
            if (count < bestRows || count == bestRows && freq.Key <= bestWidth) continue;
            result = candidate;
            bestRows = count;
            bestWidth = freq.Key;
        }
        return result;
    }

    private static DelimitedField ParseDelimitedField(string value, WorksheetDelimitedColumnType type, CellStyle? style,
        WorkbookDateSystem system, CultureInfo culture, string[] datePatterns)
    {
        if (value.Length == 0) return new(style is null ? null : new Cell("", Style: style));
        var text = new Cell(value, CellValueKind.Text, style);
        if (type == WorksheetDelimitedColumnType.Formula)
            return value.StartsWith('=') && !string.IsNullOrWhiteSpace(value[1..]) ? new(text with { ValueKind = CellValueKind.Auto }, true, false, "公式")
                : new(text, false, true, "没有公式起始符，保留文本");
        if (type == WorksheetDelimitedColumnType.Text) return new(text);
        var numberLike = value.AsSpan().TrimStart();
        if (numberLike is ['=' or '@', ..]) return new(text, false, true, "保留公式样式文本");
        bool automatic = type == WorksheetDelimitedColumnType.Automatic;
        if ((automatic || type == WorksheetDelimitedColumnType.Boolean) && bool.TryParse(value, out bool flag))
            return new(text with { Input = flag ? "TRUE" : "FALSE", ValueKind = CellValueKind.Boolean }, true, false, "逻辑值");

        if (type is WorksheetDelimitedColumnType.Date or WorksheetDelimitedColumnType.Automatic &&
            (automatic ? DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                : DateOnly.TryParseExact(value, datePatterns, culture, DateTimeStyles.None, out date)) &&
            WorkbookCalendar.TryGetSerial(date, default, system, out double serial))
            return new(new Cell(serial.ToString(CultureInfo.InvariantCulture), CellValueKind.Number,
                (style ?? new CellStyle()) with { NumberFormat = CellNumberFormat.Date, NumberFormatCode = null, BuiltInNumberFormatId = null }), true, false, "日期");

        if ((automatic || type == WorksheetDelimitedColumnType.Number) && double.TryParse(value,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, culture, out double number) &&
            double.IsFinite(number))
        {
            var digits = value.AsSpan().TrimStart('+').TrimStart('-');
            int exponent = digits.IndexOfAny('E', 'e');
            if (exponent >= 0) digits = digits[..exponent];
            if (digits is ['0', var next, ..] && char.IsAsciiDigit(next))
                return new(text, false, true, "有前导零，保留文本");
            int precision = 0;
            foreach (char ch in digits) if (char.IsAsciiDigit(ch)) precision++;
            if (precision > 15) return new(text, false, true, "超过 15 位数字，保留文本");
            return new(text with { Input = number.ToString("G", CultureInfo.InvariantCulture), ValueKind = CellValueKind.Number }, true, false, "数值");
        }
        if (!automatic) return new(text, false, true, "无法转换为所选类型，保留文本");
        return numberLike is ['+' or '-', ..] ? new(text, false, true, "保留公式样式文本") : new(text);
    }

    private sealed record DelimitedField(Cell? Cell, bool Inferred = false, bool Ambiguous = false, string? Note = null);

    private sealed class DelimitedColumnSample(int column, WorksheetDelimitedColumnType type)
    {
        private string? _heading;
        private string _example = "";
        internal WorksheetDelimitedColumnType Type { get; } = type;

        internal void Observe(string raw, DelimitedField parsed, bool header)
        {
            if (header) _heading = Clip(raw);
            else if (_example.Length == 0 && raw.Length != 0)
                _example = Clip(raw) + (parsed.Note is { } note ? " · " + note : "");
        }

        internal WorksheetDelimitedColumnPreview ToPreview() => new(column,
            string.IsNullOrWhiteSpace(_heading) ? CellAddress.ColumnLabel(column) : _heading, _example, Type);

        private static string Clip(string text)
        {
            const int limit = 72;
            if (text.Length > limit) text = text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)] + "…";
            return text.ReplaceLineEndings(" ↵ ");
        }
    }

    /// <summary>Exports exactly one visible data sheet with an explicit encoding, delimiter and formula policy.</summary>
    public static byte[] ExportDelimited(WorkbookDocument workbook, Guid sheetId, WorksheetDelimitedExportOptions options,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        ArgumentNullException.ThrowIfNull(options);
        if (!ValidSeparator(options.Delimiter)) throw new ArgumentException("请选择有效的导出分隔符。", nameof(options));
        var sheet = workbook.Sheets.FirstOrDefault(item => item.Id == sheetId && item.IsVisible && !item.IsChartSheet)
            ?? throw new ArgumentException("请选择可见的数据工作表。", nameof(sheetId));
        var encoding = TextCodec(options.Encoding);
        byte[] preamble = options.WriteBom ? encoding.GetPreamble() : [];
        if (options.WriteBom && preamble.Length == 0)
            throw new ArgumentException("所选编码不使用字节顺序标记。", nameof(options));
        var culture = CultureInfo.GetCultureInfo(options.CultureName);
        token.ThrowIfCancellationRequested();
        string text = DelimitedText.Write(workbook, sheet, options.Delimiter, culture, options.WriteFormulas, options.ProtectFormulaLikeText, token);
        token.ThrowIfCancellationRequested();
        int length = checked(encoding.GetByteCount(text) + preamble.Length);
        if (length > DocumentStore.MaximumFileBytes) throw new InvalidDataException("导出的分隔文本超出文件容量。");
        var bytes = new byte[length];
        preamble.CopyTo(bytes, 0);
        encoding.GetBytes(text.AsSpan(), bytes.AsSpan(preamble.Length));
        return bytes;
    }
}

internal sealed record ImportWorksheetDelimitedText(SetCells Cells, WorksheetDelimitedImportRecord Record) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Cells.Targets;

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        WorksheetCleanup.ValidateImportRecord(Record);
        if (document is not WorkbookDocument workbook || Cells.SheetId != Record.SheetId)
            throw new InvalidDataException("文本导入记录与目标工作表不一致。");
        var edited = (WorkbookDocument)Cells.ApplyChecked(workbook);
        var history = edited.DelimitedImports;
        if (history.Length == WorksheetCleanup.MaximumImportRecords) history = history.RemoveAt(0);
        int choices = Record.Options.Columns.IsDefault ? 0 : Record.Options.Columns.Length;
        while (history.Sum(item => item.Options.Columns.IsDefault ? 0 : item.Options.Columns.Length) + choices > WorksheetCleanup.MaximumRecordedColumnChoices)
            history = history.RemoveAt(0);
        var recorded = edited with { DelimitedImports = history.Add(Record) };
        WorkbookCellEdits.Record(workbook, recorded, Cells.SheetId, Cells.Values);
        return recorded;
    }
}
