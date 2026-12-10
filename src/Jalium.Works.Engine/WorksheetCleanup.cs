using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

public enum WorksheetTextEncoding { Utf8, Utf16LittleEndian, Utf16BigEndian, Gb18030, Windows1252 }
public enum WorksheetTextInference { PreserveText, SafeTypes }
public sealed record WorksheetSplitOptions(char Delimiter = ',', WorksheetTextInference Inference = WorksheetTextInference.PreserveText,
    bool Overwrite = false);
/// <summary>Compares the given zero-based worksheet columns. Empty keys compare all columns in the range.</summary>
public sealed record WorksheetDuplicateOptions(ImmutableArray<int> KeyColumns = default, bool FirstRowIsHeader = true,
    bool MatchCase = false, bool FindOnly = false);

public sealed record WorksheetCleanupCell(CellAddress Address, string Before, string After, string? Note);
/// <summary>A bounded sample and an optional atomic edit. DuplicateRows contains original zero-based worksheet row indexes.</summary>
public sealed record WorksheetCleanupPreview(Guid DocumentId, long Revision, Guid SheetId, CellRange AffectedRange,
    int ChangedCells, int Overwrites, int InferredValues, int AmbiguousValues,
    ImmutableArray<int> DuplicateRows, ImmutableArray<WorksheetCleanupCell> Sample, SetCells? Command)
{
    public bool CanApply => Command is not null;
}

/// <summary>Builds an exact cell-edit plan for a specific worksheet revision.</summary>
public static partial class WorksheetCleanup
{
    public const int MaximumSourceBytes = 4 * 1024 * 1024;
    private const int MaximumCells = 20_000;
    private const int MaximumSample = 36;

    /// <summary>Splits one text column and previews the values at the selected destination.</summary>
    public static WorksheetCleanupPreview PreviewTextToColumns(DocumentSnapshot snapshot, Guid sheetId, CellRange source,
        CellAddress destination, WorksheetSplitOptions options)
    {
        var (workbook, sheet) = Resolve(snapshot, sheetId);
        ValidateRange(source);
        ValidateSplit(options);
        if (source.Left != source.Right)
            throw new ArgumentException("分列需要一列源数据。", nameof(source));
        if (!destination.IsValid) throw new ArgumentOutOfRangeException(nameof(destination));
        CheckMerges(sheet, source);
        var visibility = new WorkbookCalculation(workbook).GetRowVisibility(sheetId);
        if (!visibility.IsComplete || visibility.CountBefore(source.Bottom + 1) - visibility.CountBefore(source.Top) != source.Count)
            throw new InvalidOperationException("分列需要连续可见的源数据。请展开隐藏行或清除筛选后重试。");
        var builder = new PlanBuilder(snapshot, workbook, sheet, destination);
        int sourceLength = 0;
        for (int row = source.Top; row <= source.Bottom; row++)
        {
            var address = new CellAddress(row, source.Left);
            if (sheet.Cells.GetValueOrDefault(address) is not { Input.Length: > 0 } cell) continue;
            if (cell.IsFormula || cell.ValueKind is CellValueKind.Error)
                throw new InvalidOperationException($"源单元格 {address} 需要文本或常量。请先检查公式和错误值。");
            string text = cell is { ValueKind: CellValueKind.Auto } && cell.Input[0] == '\'' ? cell.Input[1..] : cell.Input;
            sourceLength += text.Length;
            if (sourceLength > MaximumSourceBytes) throw new InvalidDataException("分列文本超出输入预算。");
            foreach (var (record, column, value) in DelimitedText.Read(text, options.Delimiter))
            {
                if (record != 0) throw new InvalidDataException($"{address} 含多个记录。分列要求每个源单元格只含一条记录。");
                builder.WriteField(new CellAddress(destination.Row + row - source.Top, destination.Column + column), value,
                    options.Inference, address);
            }
        }
        return builder.Complete(options.Overwrite);
    }

    /// <summary>Decodes delimited records with the chosen encoding and previews their worksheet values.</summary>
    public static WorksheetCleanupPreview PreviewDelimitedBytes(DocumentSnapshot snapshot, Guid sheetId, CellAddress destination,
        ReadOnlyMemory<byte> bytes, WorksheetTextEncoding encoding, WorksheetSplitOptions options)
    {
        var (workbook, sheet) = Resolve(snapshot, sheetId);
        ValidateSplit(options);
        if (!destination.IsValid) throw new ArgumentOutOfRangeException(nameof(destination));
        string text = DecodeSource(bytes.Span, encoding);
        var builder = new PlanBuilder(snapshot, workbook, sheet, destination);
        foreach (var (row, column, value) in DelimitedText.Read(text, options.Delimiter))
            builder.WriteField(new CellAddress(destination.Row + row, destination.Column + column), value, options.Inference, null);
        return builder.Complete(options.Overwrite);
    }

    internal static string DecodeSource(ReadOnlySpan<byte> data, WorksheetTextEncoding encoding)
    {
        if (data.Length > MaximumSourceBytes) throw new InvalidDataException("文本文件超出 4 MiB 输入预算。");
        var decoder = TextCodec(encoding);
        var preamble = decoder.Preamble;
        if (data.StartsWith(new byte[] { 0xff, 0xfe, 0, 0 }) || data.StartsWith(new byte[] { 0, 0, 0xfe, 0xff }))
            throw new InvalidDataException("请选择受支持的文本编码。文件使用 UTF-32。");
        if (!preamble.IsEmpty && data.StartsWith(preamble)) data = data[preamble.Length..];
        else if (data.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) || data.StartsWith(new byte[] { 0xff, 0xfe }) ||
                 data.StartsWith(new byte[] { 0xfe, 0xff }))
            throw new InvalidDataException("文件的字节顺序标记与所选编码不一致。");
        string text = decoder.GetString(data);
        if (text.Contains('\0')) throw new InvalidDataException("文本文件含空字符，请检查所选编码。");
        return text;
    }

    private static Encoding TextCodec(WorksheetTextEncoding encoding) => encoding switch
    {
        WorksheetTextEncoding.Utf8 => new UTF8Encoding(true, true),
        WorksheetTextEncoding.Utf16LittleEndian => new UnicodeEncoding(false, true, true),
        WorksheetTextEncoding.Utf16BigEndian => new UnicodeEncoding(true, true, true),
        WorksheetTextEncoding.Gb18030 => CodePage(54936),
        WorksheetTextEncoding.Windows1252 => CodePage(1252),
        _ => throw new ArgumentOutOfRangeException(nameof(encoding))
    };

    private static Encoding CodePage(int code) => CodePagesEncodingProvider.Instance.GetEncoding(code,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback) ??
        throw new NotSupportedException("当前运行环境不支持所选字符集。");

    /// <summary>Finds duplicate records or plans to compact the selected range while keeping each first occurrence.</summary>
    public static WorksheetCleanupPreview PreviewRemoveDuplicates(DocumentSnapshot snapshot, Guid sheetId, CellRange range,
        WorksheetDuplicateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var (workbook, sheet) = Resolve(snapshot, sheetId);
        ValidateRange(range);
        if (!options.FindOnly) CheckMerges(sheet, range);
        if (!options.FindOnly && sheet.Tables.Any(table => table.Range.Intersects(range)))
            throw new InvalidOperationException("当前去重在普通区域内压缩记录。请先将结构化表格转换为区域。");
        int first = range.Top + (options.FirstRowIsHeader ? 1 : 0);
        int count = Math.Max(0, range.Bottom - first + 1);
        var keys = options.KeyColumns.IsDefaultOrEmpty
            ? Enumerable.Range(range.Left, range.Right - range.Left + 1).ToImmutableArray() : options.KeyColumns;
        if (keys.Any(column => column < range.Left || column > range.Right) || keys.Distinct().Count() != keys.Length)
            throw new ArgumentException("去重列必须位于选区内且互不重复。", nameof(options));

        var calculation = new WorkbookCalculation(workbook);
        var visible = calculation.GetRowVisibility(sheetId);
        if (!visible.IsComplete || visible.CountBefore(range.Bottom + 1) - visible.CountBefore(first) != count)
            throw new InvalidOperationException("请先展开隐藏行或清除选区内的筛选，再预览去重。");
        var keysAddresses = Enumerable.Range(first, count)
            .SelectMany(row => keys.Select(column => new CellAddress(row, column))).ToArray();
        var evaluated = calculation.EvaluateBatch(sheet, keysAddresses);
        var seen = new HashSet<ImmutableArray<FormulaValue>>(new KeyComparer(options.MatchCase ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase));
        var kept = new List<int>(count);
        var duplicates = ImmutableArray.CreateBuilder<int>();
        for (int physical = first; physical <= range.Bottom; physical++)
        {
            var row = ImmutableArray.CreateBuilder<FormulaValue>(keys.Length);
            for (int column = 0; column < keys.Length; column++)
            {
                int index = (physical - first) * keys.Length + column;
                var value = evaluated[index];
                if (value is { Kind: FormulaValueKind.Error, Text: "#PARSE!" or "#NAME?" or "#CYCLE!" or "#LIMIT!" } &&
                    sheet.Cells.GetValueOrDefault(keysAddresses[index]) is { IsFormula: true })
                    throw new InvalidOperationException($"无法用 {keysAddresses[index]} 的未计算公式判断重复。");
                row.Add(value);
            }
            if (seen.Add(row.MoveToImmutable())) kept.Add(physical);
            else duplicates.Add(physical);
        }

        var builder = new PlanBuilder(snapshot, workbook, sheet, new CellAddress(range.Top, range.Left));
        if (options.FindOnly)
            return new WorksheetCleanupPreview(workbook.Id, snapshot.Revision, sheet.Id, range, 0, 0, 0, 0,
                duplicates.ToImmutable(), [], null);
        for (int row = first; row <= range.Bottom; row++)
        {
            int origin = row - first < kept.Count ? kept[row - first] : -1;
            if (origin == row) continue;
            for (int column = range.Left; column <= range.Right; column++)
            {
                var address = new CellAddress(row, column);
                var source = origin >= 0 ? sheet.Cells.GetValueOrDefault(new CellAddress(origin, column)) : null;
                var target = sheet.Cells.GetValueOrDefault(address);
                var moved = source is { IsFormula: true }
                    ? source with { Input = WorkbookReferences.Relocate(source.Input, row - origin, 0), ImportedCache = null, ImportedCacheKind = null }
                    : source;
                if (sheet.Protection is { AllowFormatting: false })
                    moved = moved is null ? target?.Style is { } style ? new Cell("", Style: style) : null
                        : moved with { Style = target?.Style };
                builder.Write(address, moved, overwrites: false, inferred: false, ambiguous: false,
                    moved is { IsFormula: true } ? "相对引用随记录移动" : origin < 0 ? "清除原尾部" : null);
            }
        }
        return builder.Complete(allowOverwrite: true, duplicates.ToImmutable(), range);
    }

    private static (WorkbookDocument Workbook, Worksheet Sheet) Resolve(DocumentSnapshot snapshot, Guid sheetId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("此修订不是工作簿。", nameof(snapshot));
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == sheetId);
        return (workbook, workbook.Sheets[index]);
    }

    private static void ValidateRange(CellRange range)
    {
        if (!range.Start.IsValid || !range.End.IsValid || range.Count > MaximumCells)
            throw new InvalidDataException("一次数据整理最多处理 20,000 个有效单元格。");
    }

    private static void ValidateSplit(WorksheetSplitOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Delimiter is '"' or '\r' or '\n' || char.IsSurrogate(options.Delimiter) ||
            char.IsControl(options.Delimiter) && options.Delimiter != '\t' || !Enum.IsDefined(options.Inference))
            throw new ArgumentException("请选择有效的单字符分隔符与类型转换方式。", nameof(options));
    }

    private static void CheckMerges(Worksheet sheet, CellRange range)
    {
        if (sheet.Merges.FirstOrDefault(merge => merge.Range.Intersects(range)) is { } merge)
            throw new WorksheetMergeException(merge.Range, "整理范围包含合并单元格。请先解除合并。");
    }

    private static (Cell? Cell, bool Inferred, bool Ambiguous, string? Note) ConvertField(string value,
        WorksheetTextInference inference, CellStyle? style, WorkbookDateSystem dateSystem)
    {
        if (value.Length == 0) return (style is null ? null : new Cell("", Style: style), false, false, null);
        int sign = value[0] is '-' or '+' ? 1 : 0;
        var digits = value.AsSpan(sign);
        var text = new Cell(value, CellValueKind.Text, style);
        var culture = CultureInfo.InvariantCulture;
        bool isNumber = double.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, culture, out double number) &&
            double.IsFinite(number);
        if (digits.Length > 1 && digits[0] == '0' && char.IsAsciiDigit(digits[1]) && isNumber)
            return (text, false, true, "保留前导零");
        if (value[0] is '=' or '@') return (text, false, true, "按文本保留");
        if (inference == WorksheetTextInference.PreserveText) return (text, false, false, null);

        if (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase))
            return (text with { ValueKind = CellValueKind.Boolean }, true, false, "布尔值");
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", culture, DateTimeStyles.None, out var date) &&
            WorkbookCalendar.TryGetSerial(date, default, dateSystem, out double serial))
            return (new Cell(serial.ToString(culture), CellValueKind.Number,
                (style ?? new CellStyle()) with { NumberFormat = CellNumberFormat.Date, NumberFormatCode = null, BuiltInNumberFormatId = null }),
                true, false, "ISO 日期");
        if (isNumber)
        {
            if (value.Count(char.IsAsciiDigit) > 15) return (text, false, true, "保留超过 15 位的数字");
            return (text with { ValueKind = CellValueKind.Number }, true, false, "数值");
        }
        if (value.Any(char.IsAsciiDigit) && value.All(character => char.IsAsciiDigit(character) || character is '-' or '/' or ':' or ' ') &&
            value.IndexOfAny(['-', '/', ':']) > 0)
            return (text, false, true, "日期或时间有歧义，保留文本");
        return (text, false, false, null);
    }

    private sealed class KeyComparer(StringComparer textComparer) : IEqualityComparer<ImmutableArray<FormulaValue>>
    {
        public bool Equals(ImmutableArray<FormulaValue> a, ImmutableArray<FormulaValue> b)
        {
            if (a.Length != b.Length) return false;
            for (int index = 0; index < a.Length; index++)
                if (a[index].Kind != b[index].Kind || a[index].Number != b[index].Number ||
                    !textComparer.Equals(a[index].Text, b[index].Text))
                    return false;
            return true;
        }

        public int GetHashCode(ImmutableArray<FormulaValue> row)
        {
            var hash = new HashCode();
            foreach (var value in row)
            {
                hash.Add(value.Kind);
                hash.Add(value.Number);
                hash.Add(value.Text, textComparer);
            }
            return hash.ToHashCode();
        }
    }

    private sealed class PlanBuilder(DocumentSnapshot snapshot, WorkbookDocument workbook, Worksheet sheet, CellAddress first,
        int maximumFields = MaximumCells)
    {
        private readonly ImmutableDictionary<CellAddress, Cell?>.Builder _edits = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        private readonly List<WorksheetCleanupCell> _sample = [];
        private int _fields, _overwriteCount, _inferred, _ambiguous, _bottom = first.Row, _right = first.Column;

        internal void WriteField(CellAddress address, string value, WorksheetTextInference inference, CellAddress? source)
        {
            var existing = sheet.Cells.GetValueOrDefault(address);
            var result = ConvertField(value, inference, existing?.Style, workbook.DateSystem);
            WriteField(address, result.Cell, result.Inferred, result.Ambiguous, result.Note, source);
        }

        internal void WriteField(CellAddress address, Cell? cell, bool inferred, bool ambiguous, string? note, CellAddress? source = null)
        {
            if (!address.IsValid || ++_fields > maximumFields)
                throw new InvalidDataException($"文本结果超出工作表边界或 {maximumFields:N0} 个单元格预算。");
            _bottom = Math.Max(_bottom, address.Row);
            _right = Math.Max(_right, address.Column);
            var existing = sheet.Cells.GetValueOrDefault(address);
            Write(address, cell, source != address && existing is { Input.Length: > 0 }, inferred, ambiguous, note);
        }

        internal void Write(CellAddress address, Cell? cell, bool overwrites, bool inferred, bool ambiguous, string? note)
        {
            var existing = sheet.Cells.GetValueOrDefault(address);
            if (existing != cell && sheet.Protection is not null)
                cell = WorksheetProtectionPolicy.CheckCellChange(sheet, address, cell);
            if (ambiguous) _ambiguous++;
            if (inferred) _inferred++;
            bool changed = existing != cell;
            if (changed)
            {
                _edits[address] = cell;
                if (overwrites) _overwriteCount++;
            }
            if ((changed || ambiguous) && _sample.Count < MaximumSample)
                _sample.Add(new WorksheetCleanupCell(address, Describe(existing), Describe(cell),
                    overwrites && changed ? note is null ? "覆盖已有值" : note + " · 覆盖已有值" : note));
        }

        internal WorksheetCleanupPreview Complete(bool allowOverwrite, ImmutableArray<int> duplicateRows = default,
            CellRange? area = null, bool allowTableData = false)
        {
            var range = area ?? new CellRange(first, new CellAddress(_bottom, _right));
            CheckMerges(sheet, range);
            if (!allowTableData && _edits.Count != 0 && sheet.Tables.Any(table => _edits.Keys.Any(table.Range.Contains)))
                throw new InvalidOperationException("数据整理需要普通单元格区域。请调整目标范围。");
            SetCells? command = null;
            if (_edits.Count != 0 && (allowOverwrite || _overwriteCount == 0))
            {
                var plan = new SetCells(sheet.Id, _edits.ToImmutable());
                var revised = (WorkbookDocument)plan.Apply(workbook);
                var result = revised.Sheets.First(item => item.Id == sheet.Id);
                if (!result.Tables.SequenceEqual(sheet.Tables) || result.Cells.Count !=
                    sheet.Cells.Count + _edits.Count(edit => edit.Value is not null && !sheet.Cells.ContainsKey(edit.Key)) -
                    _edits.Count(edit => edit.Value is null && sheet.Cells.ContainsKey(edit.Key)) ||
                    _edits.Any(edit => result.Cells.GetValueOrDefault(edit.Key) != edit.Value))
                    throw new InvalidOperationException("结果还会改变结构化表格或受保护的格式。请调整整理区域。");
                command = plan;
            }
            return new WorksheetCleanupPreview(workbook.Id, snapshot.Revision, sheet.Id, range, _edits.Count, _overwriteCount,
                _inferred, _ambiguous, duplicateRows.IsDefault ? [] : duplicateRows, [.. _sample], command);
        }

        private string Describe(Cell? cell)
        {
            if (cell is null) return "";
            if (cell.IsFormula && sheet.Protection is not null) return "公式";
            if (cell is { ValueKind: CellValueKind.Number, Style.NumberFormat: CellNumberFormat.Date })
                return FormulaValue.FromCell(cell).Display(cell.Style, CultureInfo.InvariantCulture, workbook.DateSystem);
            return cell.Input.Length > 160 ? cell.Input[..160] + "…" : cell.Input;
        }
    }
}
