using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using static Jalium.Works.Engine.Biff;

namespace Jalium.Works.Engine;

internal static partial class BinaryWorkbook
{
    internal static bool Preview(WorkbookDocument book, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        WorkbookDataTables.ReportMaterialization(book, notices);
        WorkbookScenarios.ReportMaterialization(book, notices);
        var styles = new BinaryWorkbookWriteStyles(book);
        var links = new BiffFormulaLinks(book);
        bool blocked = false;
        long estimatedBytes = 4096 + book.Sheets.Length * 512;
        var texts = new HashSet<string>(StringComparer.Ordinal);
        var lookup = book.Sheets.Select((sheet, index) => (sheet.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index);
        foreach (var name in book.DefinedNames)
        {
            int scope = name.WorksheetId is { } id ? lookup[id] : -1;
            if (WorkbookCalculation.CompileBiff(name.Formula, scope, links, definedName: true) is not { } tokens)
            {
                Add("XLS-BIFF-EXPORT-NAME", name.Name, "此名称的公式超出旧格式能力。请选择较新的工作簿格式。", true);
                break;
            }
            estimatedBytes += 24 + name.Name.Length * 2 + tokens.Length;
        }

        if (book.VbaProject is not null || !book.ExternalLinks.IsEmpty || !book.DataConnections.IsEmpty)
            Add("XLS-BIFF-EXPORT-RESOURCES", "工作簿", "旧格式副本省略 VBA、外部链接源或数据连接。");
        if (!book.NamedCellStyles.IsEmpty || book.FontTheme is not null || book.CellPalette is { ThemeColors.IsDefaultOrEmpty: false })
            Add("XLS-BIFF-EXPORT-THEME", "工作簿", "旧格式副本使用当前解析出的单元格格式和颜色。主题及命名样式定义不会写入。");
        if (!book.AdditionalWindows.IsEmpty || book.PrimaryWindowVisibility != WorkbookWindowVisibility.Visible)
            Add("XLS-BIFF-EXPORT-WINDOWS", "工作簿视图", "旧格式副本只写入当前的主窗口视图。");
        if (book.Protection is { } protection && !LegacyKey(protection.Key))
            Add("XLS-BIFF-EXPORT-PROTECTION", "工作簿保护", "旧格式无法保留当前的密码验证方式。请选择较新的工作簿格式。", true);

        bool unsupportedFormula = false;
        for (int index = 0; index < book.Sheets.Length; index++)
        {
            var sheet = book.Sheets[index];
            if (sheet.IsChartSheet)
                Add("XLS-BIFF-EXPORT-CHART-SHEET", sheet.Name, "旧格式副本目前无法写入独立图表工作表。请选择较新的工作簿格式。", true);
            if (sheet.Cells.Keys.Any(address => !Fits(address)) ||
                sheet.Merges.Any(merge => !Fits(merge.Range)) || sheet.ArrayFormulas.Any(array => !Fits(array.Range)) ||
                sheet.DataTables.Any(table => !Fits(table.Output)) ||
                sheet.ColumnWidths.Keys.Any(column => column >= ColumnLimit) || sheet.ManuallyHiddenColumns.Any(column => column >= ColumnLimit) ||
                sheet.RowHeights.Keys.Any(row => row >= RowLimit) || sheet.ManuallyHiddenRows.Any(row => row >= RowLimit) ||
                sheet.FrozenPane.Rows >= RowLimit || sheet.FrozenPane.Columns >= ColumnLimit)
                Add("XLS-BIFF-EXPORT-CAPACITY", sheet.Name, "工作表内容或行列设置超出 Excel 97–2003 的 65,536 行、256 列范围。", true);
            if (sheet.Viewport is { } viewport && (!Fits(viewport.Origin) || !Fits(viewport.ActiveCell) ||
                viewport.SelectedAreas.Length > 1369 || viewport.SelectedAreas.Any(area => !Fits(area))) ||
                sheet.SplitView is { } split && (split.ColumnSplitTwips > 32767 || split.RowSplitTwips > 32767 ||
                    !Fits(split.UpperLeft) || !Fits(split.LowerRight) ||
                    split.Selections.Any(selection => !Fits(selection.ActiveCell) || selection.Areas.Length > 1369 ||
                        selection.Areas.Any(area => !Fits(area)))))
                Add("XLS-BIFF-EXPORT-VIEW", sheet.Name, "旧式视图会使用有效的起始位置及选区。");
            if (sheet.Protection is { } sheetProtection && !LegacyKey(sheetProtection.Key))
                Add("XLS-BIFF-EXPORT-PROTECTION", sheet.Name, "旧格式无法保留当前的密码验证方式。请选择较新的工作簿格式。", true);
            if (sheet.Protection is { } options && (options.AllowFormatting || options.AllowSort || options.AllowFilter ||
                !options.OtherRestrictions.IsEmpty || !sheet.EditableRanges.IsEmpty))
                Add("XLS-BIFF-EXPORT-EDITABLE-RANGES", sheet.Name, "旧格式副本只写入基础工作表保护。详细权限和可编辑范围保留在工作簿中。");
            if (!sheet.Charts.IsEmpty || !sheet.Drawings.IsEmpty || !sheet.DrawingPassthrough.IsEmpty || !sheet.SparklineGroups.IsEmpty)
                Add("XLS-BIFF-EXPORT-DRAWING", sheet.Name, "旧格式副本省略图表、形状、图片和迷你图。");
            if (!sheet.Tables.IsEmpty || !sheet.PivotTables.IsEmpty || sheet.AutoFilter is not null || sheet.AdvancedFilter is not null ||
                sheet.SortState is not null || sheet.Outline is not null)
                Add("XLS-BIFF-EXPORT-STRUCTURE", sheet.Name, "旧格式副本保留网格数据。表格、透视表、筛选、排序和分组结构保留在工作簿中。");
            if (sheet.Cells.Values.Any(cell => cell.RichText is not null))
                Add("XLS-BIFF-EXPORT-RICH-TEXT", sheet.Name, "旧格式副本保留文字。字符样式可在 XLSX、ODS 或 JWORK 中保留。");
            if (!sheet.Notes.IsEmpty || !sheet.CommentThreads.IsEmpty || !sheet.ConditionalFormats.IsEmpty || !sheet.Validations.IsEmpty)
                Add("XLS-BIFF-EXPORT-ANNOTATION", sheet.Name, "旧格式副本省略备注、批注、条件格式和数据验证。");
            if (sheet.PrintSettings is { } printing)
            {
                if (printing.CustomPaper is not null)
                    Add("XLS-BIFF-EXPORT-CUSTOM-PAPER", sheet.Name, "旧格式副本采用标准纸型。自定义尺寸可随 XLSX、ODS、JWORK 或固定版式输出保存。");
                // The NAME record has a 16-byte header. A union adds 12 bytes per area and two bytes for the token prefix.
                if ((long)printing.PrintAreas.Length * 12 + 18 > PayloadLimit || printing.PrintAreas.Any(area => !Fits(area)) ||
                    printing.RepeatRows is { Last: >= RowLimit } ||
                    printing.RepeatColumns is { Last: >= ColumnLimit } || printing.FirstPageNumber > short.MaxValue ||
                    printing.ManualRowBreaks.Any(index => index >= RowLimit) ||
                    printing.ManualColumnBreaks.Any(index => index >= ColumnLimit) ||
                    printing.Margins.Header >= 49 || printing.Margins.Footer >= 49)
                    Add("XLS-BIFF-EXPORT-PRINT-CAPACITY", sheet.Name, "打印区域、重复标题、分页符或页面设置超出旧格式容量。", true);
                estimatedBytes += (printing.ManualRowBreaks.Length + printing.ManualColumnBreaks.Length) * 6L + 12;
                if (printing.PageBands?.All().Any(band => band is not null &&
                    (band.LeftImage is not null || band.CenterImage is not null || band.RightImage is not null)) == true)
                    Add("XLS-BIFF-EXPORT-PRINT-IMAGE", sheet.Name, "旧格式副本保留页眉页脚文字及字段，页眉页脚图片随当前文件保留。");
            }

            _ = styles.Color(sheet.TabColor, 127);
            estimatedBytes += (long)sheet.Merges.Length * 8 + (long)sheet.ColumnWidths.Count * 16 +
                (long)sheet.ArrayFormulas.Sum(array => array.Range.Count) * 40 +
                sheet.DataTables.Sum(table => table.Output.Count) * 40 +
                (long)sheet.Cells.Keys.Select(address => address.Row).Concat(sheet.RowHeights.Keys).Concat(sheet.ManuallyHiddenRows).Distinct().Count() * 28;
            foreach (var (address, cell) in sheet.Cells)
            {
                estimatedBytes += 18;
                if (styles.OverLimit is null) _ = styles.Index(cell.Style);
                if (cell.IsFormula)
                {
                    if (WorkbookCalculation.CompileBiff(cell.Input, index, links) is { } tokens)
                        estimatedBytes += tokens.Length + 15;
                    else if (!unsupportedFormula)
                    {
                        Add("XLS-BIFF-EXPORT-FORMULA", $"{sheet.Name}!{address}",
                            "旧格式无法保留此公式。请使用较新的格式保存公式，或在独立副本中先将它转换为值。", true);
                        unsupportedFormula = true;
                    }
                }
                else if (FormulaValue.FromCell(cell) is { Kind: FormulaValueKind.Text, Text: { } text })
                {
                    if (text.Length > TextLimit) Add("XLS-BIFF-EXPORT-TEXT", $"{sheet.Name}!{address}", "单元格文本超过旧格式的 32,767 字符限制。", true);
                    if (texts.Add(text)) estimatedBytes += 4 + text.Length * (BiffRecordWriter.IsWide(text) ? 2L : 1L) + text.Length / 4096 * 5;
                }
                else if (cell.ValueKind == CellValueKind.Error && ErrorCode(cell.Input) < 0)
                    Add("XLS-BIFF-EXPORT-ERROR", $"{sheet.Name}!{address}", "此错误类型在 Excel 97–2003 中没有对应值。", true);
            }
        }
        var compatibility = WorkbookFunctionCompatibility.Inspect(book, ExcelFunctionVersion.Excel97To2003);
        foreach (var function in compatibility.Functions)
        {
            if (!function.RequiresNewerVersion && BiffFormula.FindFunction(function.Name, out _)) continue;
            string reason = function.Definition is not { } definition ? "未登记，无法确认旧版支持情况" :
                function.RequiresNewerVersion ? $"要求 {WorkbookFunctionCatalog.VersionLabel(definition.MinimumVersion)} 或更高版本" :
                "当前旧格式写入器不支持此函数";
            notices.Add(new("XLS-BIFF-EXPORT-FUNCTION", function.Location, CompatibilityImpact.PotentialLoss,
                $"{function.Name} 共调用 {function.Calls} 次，{reason}。建议保留 XLSX 副本。"));
        }
        if (!book.LegacyImplicitIntersection && !blocked)
        {
            var calculation = new WorkbookCalculation(book);
            foreach (var sheet in book.Sheets)
                if (calculation.Spills(sheet.Id).Any())
                {
                    Add("XLS-BIFF-EXPORT-SPILL", sheet.Name, "旧格式无法保留动态溢出公式。请选择较新的工作簿格式。", true);
                    break;
                }
        }
        if (styles.OverLimit is { } problem) Add("XLS-BIFF-EXPORT-STYLES", "工作簿格式", problem, true);
        if (estimatedBytes > DocumentStore.MaximumFileBytes * 127L / 128)
            Add("XLS-BIFF-EXPORT-SIZE", "工作簿", "此工作簿预计超过旧格式的 96 MB 写入容量。", true);
        return blocked;

        void Add(string code, string location, string message, bool stop = false)
        {
            blocked |= stop;
            if (notices.All(notice => notice.Code != code))
                notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, message));
        }
    }

    internal static byte[] Write(WorkbookDocument book, DocumentFormat format, CancellationToken token) =>
        new Writer(book, token).Write(format == DocumentFormat.Xlt);

    private static bool Fits(CellAddress address) => address.Row is >= 0 and < RowLimit && address.Column is >= 0 and < ColumnLimit;
    private static bool Fits(CellRange range) => Fits(range.Start) && Fits(range.End);
    private static bool LegacyKey(SpreadsheetProtectionKey? key) => key is null || key.Algorithm is null && key.LegacyHash is not null;
    private static ushort KeyValue(SpreadsheetProtectionKey? key) =>
        ushort.TryParse(key?.LegacyHash, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort value) ? value : (ushort)0;

    private sealed partial class Writer(WorkbookDocument book, CancellationToken token)
    {
        private readonly BinaryWorkbookWriteStyles _styles = new(book);
        private readonly BiffFormulaLinks _links = new(book);
        private readonly Dictionary<string, int> _text = new(StringComparer.Ordinal);
        private readonly List<string> _strings = [];
        private readonly WorkbookCalculation _calculation = new(book);
        private readonly WorksheetTabSelection _tabs = WorksheetTabs.Normalize(book, book.TabSelection);
        private int _textCount;

        internal byte[] Write(bool template)
        {
            foreach (var sheet in book.Sheets)
            {
                _ = _styles.Color(sheet.TabColor, 127);
                foreach (var (_, cell) in sheet.Cells.OrderBy(pair => pair.Key))
                {
                    token.ThrowIfCancellationRequested();
                    _ = _styles.Index(cell.Style);
                    if (!cell.IsFormula && FormulaValue.FromCell(cell) is { Kind: FormulaValueKind.Text, Text: { } text })
                    {
                        if (_text.TryAdd(text, _strings.Count)) _strings.Add(text);
                        _textCount++;
                    }
                }
            }
            if (_styles.OverLimit is { } problem) throw new InvalidDataException(problem);
            using var output = new BiffRecordWriter();
            var offsets = Globals(output, template);
            for (int index = 0; index < book.Sheets.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                output.PatchPosition(offsets[index], output.Position);
                WorksheetStream(output, book.Sheets[index], index, token);
            }
            return CompoundFileWriter.Write("Workbook", output.Bytes, token);
        }

        private int[] Globals(BiffRecordWriter output, bool template)
        {
            output.Begin(5);
            if (template) output.Record(0x0060);
            output.Word(0x00e1, 1200);
            output.Word(0x00c1, 0);
            output.Record(0x00e2);
            output.Record(0x005c, writer =>
            {
                const string author = "Jalium Works";
                writer.Write((ushort)author.Length);
                writer.Write((byte)0);
                BiffRecordWriter.Characters(writer, author.PadRight(109), wide: false);
            });
            output.Word(0x0042, 1200);
            output.Word(0x0161, 0);
            output.Record(0x013d, writer =>
            {
                for (int index = 1; index <= book.Sheets.Length; index++) writer.Write((ushort)index);
            });
            output.Word(0x009c, 14);
            output.Word(0x0019, book.Protection?.LockWindows == true ? 1 : 0);
            output.Word(0x0012, book.Protection?.LockStructure == true ? 1 : 0);
            output.Word(0x0013, KeyValue(book.Protection?.Key));
            output.Word(0x01af, 0);
            output.Word(0x01bc, 0);
            Window(output);
            output.Word(0x0040, 0);
            output.Word(0x008d, 0);
            output.Word(0x0022, book.DateSystem == WorkbookDateSystem.Excel1904 ? 1 : 0);
            output.Word(0x000e, 1);
            output.Word(0x01b7, 0);
            output.Word(0x00da, 0);
            _styles.Write(output);
            output.Word(0x0160, 0);

            int[] offsets = new int[book.Sheets.Length];
            for (int index = 0; index < offsets.Length; index++)
            {
                var sheet = book.Sheets[index];
                offsets[index] = output.Position + 4;
                output.Record(0x0085, writer =>
                {
                    writer.Write(0);
                    writer.Write((byte)sheet.Visibility);
                    writer.Write((byte)0);
                    BiffRecordWriter.ShortString(writer, sheet.Name);
                });
            }
            output.Record(0x008c, writer => { writer.Write((ushort)1); writer.Write((ushort)1); });
            References(output);
            SharedStrings(output);
            output.Record(Eof);
            return offsets;
        }

        private void Window(BiffRecordWriter output)
        {
            int active = DocumentValidation.FindIndex(book.Sheets, sheet => sheet.Id == _tabs.ActiveSheetId);
            var window = book.PrimaryWindowBounds ?? new WorkbookWindowBounds(0, 0, 16320, 10320);
            output.Record(0x003d, writer =>
            {
                writer.Write((short)Math.Clamp(window.Left, short.MinValue, short.MaxValue));
                writer.Write((short)Math.Clamp(window.Top, short.MinValue, short.MaxValue));
                writer.Write((ushort)Math.Clamp(window.Width, 1, 65535));
                writer.Write((ushort)Math.Clamp(window.Height, 1, 65535));
                writer.Write((ushort)0x0038);
                writer.Write((ushort)Math.Max(0, active));
                writer.Write((ushort)0);
                writer.Write((ushort)Math.Max(1, _tabs.SelectedSheetIds.Length));
                writer.Write((ushort)600);
            });
        }

        private void References(BiffRecordWriter output)
        {
            output.Record(0x01ae, writer =>
            {
                writer.Write((ushort)book.Sheets.Length);
                writer.Write((ushort)0x0401);
            });
            output.Record(0x01ae, writer =>
            {
                writer.Write((ushort)0);
                writer.Write((ushort)1);
                writer.Write((ushort)0);
            });
            output.Record(0x0017, writer =>
            {
                writer.Write((ushort)(book.Sheets.Length + 1));
                for (int index = 0; index <= book.Sheets.Length; index++)
                {
                    ushort id = index == book.Sheets.Length ? (ushort)0xfffe : (ushort)index;
                    writer.Write((ushort)(index == book.Sheets.Length ? 1 : 0));
                    writer.Write(id);
                    writer.Write(id);
                }
            });
            var indices = book.Sheets.Select((sheet, index) => (sheet.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index);
            foreach (var name in book.DefinedNames)
            {
                token.ThrowIfCancellationRequested();
                int scope = name.WorksheetId is { } id ? indices[id] : -1;
                var formula = WorkbookCalculation.CompileBiff(name.Formula, scope, _links, definedName: true) ?? throw Invalid("名称公式");
                WriteName(output, name.Name, scope, name.Hidden ? 1 : 0, formula);
            }
            for (int index = 0; index < book.Sheets.Length; index++)
                if (book.Sheets[index].PrintSettings is { } printing) WritePrintNames(output, index, printing);
        }

        private static void WriteName(BiffRecordWriter output, string name, int scope, int flags, byte[] formula) =>
            output.Record(0x0018, writer =>
            {
                writer.Write((ushort)flags);
                writer.Write((byte)0);
                writer.Write((byte)name.Length);
                writer.Write((ushort)formula.Length);
                writer.Write((ushort)0);
                writer.Write((ushort)(scope + 1));
                writer.Write(0);
                bool wide = BiffRecordWriter.IsWide(name);
                writer.Write(wide ? (byte)1 : (byte)0);
                BiffRecordWriter.Characters(writer, name, wide);
                writer.Write(formula);
            });

        private void SharedStrings(BiffRecordWriter output)
        {
            if (_strings.Count == 0) return;
            using var writer = new ContinuedStringWriter(output, 0x00fc);
            writer.Data.Write(_textCount);
            writer.Data.Write(_strings.Count);
            int bucketSize = Math.Max(8, _strings.Count / 128 + 1);
            var buckets = new List<(int Offset, ushort InRecord)>();
            for (int index = 0; index < _strings.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                writer.PrepareString();
                if (index % bucketSize == 0)
                {
                    var position = (ushort)(writer.Data.BaseStream.Position + 4);
                    buckets.Add((output.Position + position, position));
                }
                writer.String(_strings[index]);
            }
            writer.Flush();
            output.Record(0x00ff, record =>
            {
                record.Write((ushort)bucketSize);
                foreach (var (offset, within) in buckets)
                {
                    record.Write(offset);
                    record.Write(within);
                    record.Write((ushort)0);
                }
            });
        }
    }

    private sealed class ContinuedStringWriter : IDisposable
    {
        private readonly BiffRecordWriter _output;
        private readonly MemoryStream _buffer = new(PayloadLimit);
        private ushort _type;
        internal BinaryWriter Data { get; }

        internal ContinuedStringWriter(BiffRecordWriter output, ushort type)
        {
            _output = output;
            _type = type;
            Data = new(_buffer, Encoding.Unicode, leaveOpen: true);
        }

        internal void PrepareString()
        {
            if (PayloadLimit - _buffer.Position < 5) Flush();
        }

        internal void String(string value)
        {
            if (value.Length > TextLimit) throw Invalid("单元格字符串长度");
            bool wide = BiffRecordWriter.IsWide(value);
            Data.Write((ushort)value.Length);
            byte flags = wide ? (byte)1 : (byte)0;
            Data.Write(flags);
            foreach (char character in value)
            {
                if (PayloadLimit - _buffer.Position < (wide ? 2 : 1))
                {
                    Flush();
                    Data.Write(flags);
                }
                if (wide) Data.Write((ushort)character);
                else Data.Write((byte)character);
            }
        }

        internal void Flush()
        {
            if (_buffer.Length == 0) return;
            _output.Record(_type, _buffer.GetBuffer().AsSpan(0, (int)_buffer.Length));
            _buffer.SetLength(0);
            _buffer.Position = 0;
            _type = Continue;
        }

        public void Dispose()
        {
            Data.Dispose();
            _buffer.Dispose();
        }
    }
}
