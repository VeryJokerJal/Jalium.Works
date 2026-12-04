using System.Collections.Immutable;
using System.Globalization;
using static Jalium.Works.Engine.Biff;

namespace Jalium.Works.Engine;

internal static partial class BinaryWorkbook
{
    private static SpreadsheetProtectionKey? ProtectionKey(ushort hash) =>
        hash == 0 ? null : new(LegacyHash: hash.ToString("X4", CultureInfo.InvariantCulture));

    private sealed partial class Reader
    {
        private Worksheet? ReadWorksheet(SheetEntry entry, int scope)
        {
            int end = _sheetEntries.Where(sheet => sheet.Offset > entry.Offset)
                .Select(sheet => sheet.Offset).DefaultIfEmpty(_stream.Length).Min();
            var records = _stream[..end];
            var beginning = Record(records, entry.Offset);
            if (beginning.Type != Bof || beginning.U16(0) != 0x0600 || beginning.U16(2) != 0x0010)
                throw Invalid("工作表流");
            var builder = new SheetBuilder(this, entry);
            int cursor = beginning.Next, depth = 0;
            for (;;)
            {
                if ((cursor & 255) == 0 || depth == 0) _token.ThrowIfCancellationRequested();
                var record = Record(records, cursor);
                cursor = record.Next;
                if (record.Type == Eof)
                {
                    if (depth == 0) return builder.Build(scope);
                    depth--;
                }
                else if (record.Type == Bof)
                {
                    depth++;
                    builder.Loss("XLS-BIFF-DRAWING", "旧式图表和绘图对象随原文件保留。");
                }
                else if (depth == 0 && record.Type == 0x0081 && (record.U16(0) & 0x0010) != 0)
                {
                    builder.Loss("XLS-BIFF-SHEET", "旧式对话框工作表随原文件保留。");
                    return null;
                }
                else if (depth == 0) builder.Add(record, ref cursor, end);
            }
        }

        private void PutCell(ImmutableDictionary<CellAddress, Cell>.Builder cells, CellAddress address, Cell cell)
        {
            if (!cells.TryAdd(address, cell)) throw Invalid("重复单元格");
            if (++_totalCells > DocumentValidation.MaximumCells) throw Invalid("单元格数量");
        }

        private static CellAddress Address(int row, int column) =>
            row is >= 0 and < RowLimit && column is >= 0 and < ColumnLimit ? new(row, column) : throw Invalid("单元格地址");

        private static CellRange SmallRange(BiffRecord record, int offset) =>
            Range(record.U16(offset), record.U16(offset + 2), record.Byte(offset + 4), record.Byte(offset + 5));

        private static CellRange Range(int firstRow, int lastRow, int firstColumn, int lastColumn)
        {
            if (firstRow > lastRow || firstColumn > lastColumn) throw Invalid("单元格区域");
            return new(Address(firstRow, firstColumn), Address(lastRow, lastColumn));
        }

        private static Cell Rk(uint bits)
        {
            double value = (bits & 2) != 0 ? unchecked((int)bits) >> 2
                : BitConverter.Int64BitsToDouble((long)(bits & 0xfffffffcU) << 32);
            return Number((bits & 1) != 0 ? value / 100 : value);
        }

        private sealed partial class SheetBuilder(Reader reader, SheetEntry entry)
        {
            private readonly ImmutableDictionary<CellAddress, Cell>.Builder _cells =
                ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
            private readonly ImmutableArray<WorksheetMerge>.Builder _merges = ImmutableArray.CreateBuilder<WorksheetMerge>();
            private readonly ImmutableDictionary<int, double>.Builder _rows = ImmutableDictionary.CreateBuilder<int, double>();
            private readonly ImmutableDictionary<int, double>.Builder _rowEstimates = ImmutableDictionary.CreateBuilder<int, double>();
            private readonly ImmutableDictionary<int, double>.Builder _columns = ImmutableDictionary.CreateBuilder<int, double>();
            private readonly SortedSet<int> _hiddenRows = [], _hiddenColumns = [];
            private readonly Dictionary<CellAddress, NativeFormula> _formulas = [];
            private readonly Dictionary<CellAddress, FormulaGroup> _groups = [];
            private readonly Dictionary<WorksheetPane, WorksheetPaneSelection> _selections = [];
            private CellAddress? _lastFormula, _pendingString;
            private CellAddress _origin, _paneOrigin;
            private double? _defaultHeight;
            private string? _tabColor;
            private int _views, _paneX, _paneY, _zoom = 100;
            private WorksheetPane _active;
            private bool _frozen, _rtl, _protected;
            private ushort _password;

            internal void Loss(string code, string message) => reader.Loss(code, entry.Name, message);

            internal void Add(BiffRecord record, ref int cursor, int end)
            {
                if (_pendingString is { } previous && record.Type is not (0x0207 or 0x0221 or 0x04bc or 0x0236))
                {
                    Loss("XLS-BIFF-FORMULA-CACHE", $"单元格 {previous} 的公式缺少文本缓存。");
                    _pendingString = null;
                }
                switch (record.Type)
                {
                    case 0x0201: SetCell(record, new("")); break;
                    case 0x0203: SetCell(record, Number(Double(record.Data.Span, 6))); break;
                    case 0x027e: SetCell(record, Rk(record.U32(6))); break;
                    case 0x00bd: AddRuns(record, true); break;
                    case 0x00be: AddRuns(record, false); break;
                    case 0x0205:
                        SetCell(record, record.Byte(7) != 0 ? ErrorCell(record.Byte(6)) :
                            new(record.Byte(6) == 0 ? "FALSE" : "TRUE", CellValueKind.Boolean));
                        break;
                    case 0x00fd:
                        uint index = record.U32(6);
                        if (index >= reader._strings.Length) throw Invalid("共享字符串索引");
                        SetCell(record, new(reader._strings[index], CellValueKind.Text));
                        break;
                    case 0x0204:
                    case 0x00d6:
                        var label = new BiffStringReader(reader.Continued(record, ref cursor, end), 6);
                        SetCell(record, new(label.String(), CellValueKind.Text));
                        if (record.Type == 0x00d6)
                            Loss("XLS-BIFF-RICH-TEXT", "单元格内部富文本保留文字内容，字符级格式随源文件保留。");
                        break;
                    case 0x0006:
                        var address = CellAddressOf(record);
                        var formula = ReadFormula(record);
                        if (!_formulas.TryAdd(address, formula) || _formulas.Count + reader._totalCells > DocumentValidation.MaximumCells)
                            throw Invalid("公式数量或地址");
                        _lastFormula = address;
                        _pendingString = formula.NeedsString ? address : null;
                        break;
                    case 0x0207:
                        if (_pendingString is not { } target) break;
                        var strings = new BiffStringReader(reader.Continued(record, ref cursor, end));
                        _formulas[target] = _formulas[target] with { Cache = new(strings.String(), CellValueKind.Text) };
                        _pendingString = null;
                        break;
                    case 0x0221: case 0x04bc:
                        if (_lastFormula is not { } anchor || !_groups.TryAdd(anchor, ReadFormulaGroup(record)))
                            throw Invalid("批量公式");
                        _lastFormula = null;
                        break;
                    case 0x0208: ReadRow(record); break;
                    case 0x007d: ReadColumns(record); break;
                    case 0x0225:
                        if (record.Data.Length >= 4)
                        {
                            double height = record.U16(2) / 20d;
                            if (WorksheetGridLayout.ValidHeight(height)) _defaultHeight = height;
                            if ((record.U16(0) & 2) != 0) Loss("XLS-BIFF-DEFAULT-HIDDEN", "旧式默认隐藏行设置随原文件保留。");
                        }
                        break;
                    case 0x00e5: ReadMerges(record); break;
                    case 0x023e: ReadWindow(record); break;
                    case 0x00a0 when _views == 1:
                        int denominator = record.U16(2);
                        if (denominator > 0) _zoom = Zoom(record.U16(0) * 100 / denominator);
                        break;
                    case 0x0041 when _views == 1:
                        _paneX = record.U16(0);
                        _paneY = record.U16(2);
                        _paneOrigin = Address(record.U16(4), record.U16(6));
                        _active = Pane(record.Byte(8));
                        break;
                    case 0x001d when _views == 1: ReadSelection(record); break;
                    case 0x0862:
                        int color = record.Byte(16) & 127;
                        if (color is >= 8 and < 64) _tabColor = reader.Color(color);
                        break;
                    case 0x0012: _protected = record.U16(0) != 0; break;
                    case 0x0013: _password = record.U16(0); break;
                    case 0x0026: case 0x0027: case 0x0028: case 0x0029:
                    case 0x002a: case 0x002b: case 0x0081: case 0x0083: case 0x0084: case 0x00a1:
                    case 0x0014: case 0x0015: case 0x004d: case 0x089c:
                        ReadPrinting(record);
                        break;
                    case 0x001a: case 0x001b:
                        if (record.U16(0) != 0) Loss("XLS-BIFF-PAGE-BREAKS", "手动分页线随原文件保留。");
                        break;
                    case 0x01b8:
                        Loss("XLS-BIFF-HYPERLINK", "单元格文字已导入，旧式超链接随原文件保留。");
                        break;
                    case 0x0866:
                        Loss("XLS-BIFF-PRINT-IMAGE", "旧式页眉页脚图片随原文件保留。");
                        break;
                    case 0x00ec: case 0x005d: case 0x01b6:
                        Loss("XLS-BIFF-DRAWING", "旧式图表和绘图对象随原文件保留。");
                        break;
                    case 0x001c:
                        Loss("XLS-BIFF-NOTE", "旧式单元格备注随原文件保留。");
                        break;
                    case 0x01b0: case 0x01b2: case 0x0879:
                        Loss("XLS-BIFF-RULES", "旧式条件格式和数据验证随原文件保留。");
                        break;
                    case 0x009e: case 0x00b0:
                        Loss("XLS-BIFF-DATA", "旧式筛选、数据透视表和外部数据设置随原文件保留。");
                        break;
                }
            }

            internal Worksheet Build(int scope)
            {
                if (_pendingString.HasValue) Loss("XLS-BIFF-FORMULA-CACHE", "部分公式缺少文本缓存。");
                var merges = _merges.ToImmutable();
                var arrays = reader.ResolveFormulas(entry, scope, _formulas, _groups, _cells, merges);
                var viewport = Viewport(out var frozen, out var split);
                double? defaultHeight = _defaultHeight;
                var estimates = _rowEstimates.Where(pair => pair.Value != defaultHeight).ToImmutableDictionary();
                if (_rows.Count + estimates.Count > WorksheetGridLayout.MaximumRowHeights)
                {
                    estimates = estimates.OrderBy(pair => pair.Key).Take(Math.Max(0, WorksheetGridLayout.MaximumRowHeights - _rows.Count))
                        .ToImmutableDictionary();
                    Loss("XLS-BIFF-ROW-HEIGHTS", "部分自动测量的旧行高由编辑器重新测量。");
                }
                return new(entry.Id, entry.Name, _cells.ToImmutable())
                {
                    Visibility = entry.Visibility, RightToLeft = _rtl, Viewport = viewport, FrozenPane = frozen, SplitView = split, TabColor = _tabColor,
                    DefaultRowHeight = defaultHeight, RowHeights = _rows.ToImmutable(), AutomaticRowHeights = estimates.IsEmpty ? null : estimates,
                    ColumnWidths = _columns.ToImmutable(), ManuallyHiddenRows = [.. _hiddenRows], ManuallyHiddenColumns = [.. _hiddenColumns],
                    Merges = merges, ArrayFormulas = arrays, Protection = _protected ? new(ProtectionKey(_password)) : null,
                    PrintSettings = BuildPrinting(reader, entry, scope)
                };
            }

            private static CellAddress CellAddressOf(BiffRecord record) => Address(record.U16(0), record.U16(2));

            private void SetCell(BiffRecord record, Cell cell) => SetCell(CellAddressOf(record), record.U16(4), cell);

            private void SetCell(CellAddress address, int index, Cell cell)
            {
                var style = reader.Style(index);
                if (cell.Input.Length > 0 || cell.ValueKind != CellValueKind.Auto || style is not null)
                    reader.PutCell(_cells, address, cell with { Style = style });
            }

            private void AddRuns(BiffRecord record, bool numbers)
            {
                int row = record.U16(0), first = record.U16(2), last = record.U16(record.Data.Length - 2);
                int size = numbers ? 6 : 2;
                if (first > last || last >= ColumnLimit || record.Data.Length != 6 + (last - first + 1) * size)
                    throw Invalid("连续单元格记录");
                for (int index = 0; index < last - first + 1; index++)
                {
                    int offset = 4 + index * size;
                    SetCell(new(row, first + index), record.U16(offset), numbers ? Rk(record.U32(offset + 2)) : new(""));
                }
            }

            private void ReadRow(BiffRecord record)
            {
                int row = record.U16(0), flags = record.U16(12);
                if ((flags & 0x0020) != 0) _hiddenRows.Add(row);
                if ((flags & 0x0017) != 0) Loss("XLS-BIFF-OUTLINE", "已导入隐藏行列，旧式分组与折叠结构随原文件保留。");
                if ((flags & 0x0080) != 0) Loss("XLS-BIFF-AXIS-STYLE", "单元格格式已导入，整行或整列的默认格式随原文件保留。");
                double height = (record.U16(6) & 0x7fff) / 20d;
                if (!WorksheetGridLayout.ValidHeight(height)) return;
                if ((flags & 0x0040) != 0)
                {
                    if (_rows.Count >= WorksheetGridLayout.MaximumRowHeights && !_rows.ContainsKey(row))
                        throw Invalid("自定义行高数量");
                    _rows[row] = height;
                }
                else _rowEstimates[row] = height;
            }

            private void ReadColumns(BiffRecord record)
            {
                int first = record.U16(0), last = record.U16(2), flags = record.U16(8);
                if (first > last || last > ColumnLimit) throw Invalid("列宽记录");
                double width = record.U16(4) / 256d;
                if ((flags & 0x1700) != 0) Loss("XLS-BIFF-OUTLINE", "已导入隐藏行列，旧式分组与折叠结构随原文件保留。");
                if (record.U16(6) is not (0 or 15)) Loss("XLS-BIFF-AXIS-STYLE", "单元格格式已导入，整行或整列的默认格式随原文件保留。");
                for (int column = first; column <= Math.Min(last, ColumnLimit - 1); column++)
                {
                    _columns[column] = width;
                    if ((flags & 1) != 0 || width == 0) _hiddenColumns.Add(column);
                }
            }

            private void ReadMerges(BiffRecord record)
            {
                int count = record.U16(0);
                if (_merges.Count + count > WorksheetMerges.MaximumMerges || record.Data.Length != 2 + count * 8)
                    throw Invalid("合并区域数量");
                for (int index = 0; index < count; index++)
                {
                    int offset = 2 + index * 8;
                    var range = Range(record.U16(offset), record.U16(offset + 2), record.U16(offset + 4), record.U16(offset + 6));
                    _merges.Add(new(StableIds.From(entry.Id.ToString("N"), $"merge:{range.Start}"), range));
                }
            }

            private void ReadWindow(BiffRecord record)
            {
                if (_views++ != 0) return;
                int flags = record.U16(0);
                _frozen = (flags & 0x0008) != 0;
                _rtl = (flags & 0x0040) != 0;
                entry.Selected = (flags & 0x0200) != 0;
                _origin = Address(record.U16(2), record.U16(4));
                if (record.Data.Length >= 14) _zoom = Zoom(record.U16(12));
            }

            private static int Zoom(int percent) => percent == 0 ? 100 : Math.Clamp(percent, 10, 400);

            private static WorksheetPane Pane(byte value) => value switch
            {
                0 => WorksheetPane.BottomRight, 1 => WorksheetPane.TopRight, 2 => WorksheetPane.BottomLeft, _ => WorksheetPane.TopLeft
            };

            private void ReadSelection(BiffRecord record)
            {
                var pane = Pane(record.Byte(0));
                var address = Address(record.U16(1), record.U16(3));
                int count = record.U16(7);
                if (record.Data.Length != 9 + count * 6) throw Invalid("选区数量");
                var areas = ImmutableArray.CreateBuilder<CellRange>(count);
                for (int index = 0; index < count; index++) areas.Add(SmallRange(record, 9 + index * 6));
                _selections[pane] = new(pane, address, areas.Any(area => area.Contains(address)) ? areas.ToImmutable() : [new(address, address)]);
            }

            private WorksheetViewportState? Viewport(out FrozenWorksheetPane frozen, out WorksheetSplitView? split)
            {
                frozen = default;
                split = null;
                var selection = _selections.GetValueOrDefault(_active);
                if (_views == 0) return null;
                if (_frozen && _paneX < ColumnLimit)
                    frozen = new(_paneY, _paneX);
                else if (!_frozen && (_paneX != 0 || _paneY != 0))
                {
                    var view = new WorksheetSplitView(_paneX, _paneY) { UpperLeft = _origin, LowerRight = _paneOrigin };
                    split = view with
                    {
                        ActivePane = view.Panes.Contains(_active) ? _active : WorksheetPane.TopLeft,
                        Selections = [.. _selections.Values.Where(item => view.Panes.Contains(item.Pane))]
                    };
                }
                return new(_zoom, frozen.IsActive ? _paneOrigin : _origin, selection?.ActiveCell ?? default, selection?.Areas ?? []);
            }
        }
    }
}
