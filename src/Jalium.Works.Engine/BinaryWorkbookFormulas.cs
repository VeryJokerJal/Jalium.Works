using System.Collections.Immutable;
using System.Globalization;
using static Jalium.Works.Engine.Biff;

namespace Jalium.Works.Engine;

internal static partial class BinaryWorkbook
{
    private sealed partial class Reader
    {
        private readonly List<SupportingBook> _supportingBooks = [];
        private readonly List<(int Book, int First, int Last)> _sheetReferences = [];
        private readonly List<LegacyName?> _names = [];
        private readonly HashSet<(int Scope, string Name)> _nameKeys = [];

        private void AddSupBook(BiffRecord record)
        {
            int type = record.U16(2);
            var kind = type == 0x0401 ? SupportingBook.Internal :
                type == 1 && record.U16(0) == 0 && Unicode(record.Data.Span, 5, 1, (record.Byte(4) & 1) != 0) == "\0"
                    ? SupportingBook.SameSheet : SupportingBook.External;
            _supportingBooks.Add(kind);
            if (kind == SupportingBook.External)
                Loss("XLS-BIFF-LINK", "工作簿", "旧式外部链接和加载项的来源随原文件保留。");
        }

        private void AddSheetReferences(BiffRecord record, ref int cursor)
        {
            var data = new BiffStringReader(Continued(record, ref cursor));
            int count = data.Word();
            if (_sheetReferences.Count + count > ushort.MaxValue) throw Invalid("外部工作表引用数量");
            for (int index = 0; index < count; index++)
                _sheetReferences.Add((data.Word(), data.Word(), data.Word()));
        }

        private string? SheetReference(int index)
        {
            if ((uint)index >= _sheetReferences.Count) return null;
            var (book, first, last) = _sheetReferences[index];
            if (book >= _supportingBooks.Count || first != last) return null;
            var kind = _supportingBooks[book];
            if (first == 0xfffe && kind == SupportingBook.SameSheet) return "";
            return kind == SupportingBook.Internal && first < _sheetEntries.Count && _sheetEntries[first].Type == 0
                ? _sheetEntries[first].Name : null;
        }

        private void AddName(BiffRecord record)
        {
            if (_names.Count == WorkbookNames.MaximumNames + 2 * WorksheetManagement.MaximumSheets) throw Invalid("名称数量");
            int flags = record.U16(0), count = record.Byte(3), tokenCount = record.U16(4), scope = record.U16(8);
            bool wide = (record.Byte(14) & 1) != 0;
            string name = Unicode(record.Data.Span, 15, count, wide);
            var formula = Slice(record.Data, 15 + count * (wide ? 2 : 1), tokenCount);
            if ((flags & 0x20) != 0 && name is "\u0006" or "\u0007")
            {
                _names.Add(null);
                _printNames.Add(new(scope, name[0] == 6, formula));
                return;
            }
            if ((flags & 0x2e) != 0 || !WorkbookNames.ValidName(name) || !_nameKeys.Add((scope, name.ToUpperInvariant())))
            {
                _names.Add(null);
                Loss("XLS-BIFF-NAME", "定义名称", "内置、宏或其他不受支持的名称随原文件保留。");
                return;
            }
            _names.Add(new(name, scope, (flags & 1) != 0, formula));
        }

        private string? NameReference(int index, int scope)
        {
            if (index < 1 || index > _names.Count || _names[index - 1] is not { } name) return null;
            if (name.Scope == 0)
                return _nameKeys.Contains((scope, name.Name.ToUpperInvariant())) && scope != 0
                    ? WorkbookNames.WorkbookQualifier + "!" + name.Name : name.Name;
            if (name.Scope == scope) return name.Name;
            return name.Scope <= _sheetEntries.Count && _sheetEntries[name.Scope - 1].Type == 0
                ? BiffFormula.QuoteSheet(_sheetEntries[name.Scope - 1].Name) + name.Name : null;
        }

        private ImmutableArray<WorkbookDefinedName> ReadDefinedNames()
        {
            var result = ImmutableArray.CreateBuilder<WorkbookDefinedName>();
            for (int index = 0; index < _names.Count; index++)
            {
                if (_names[index] is not { } name) continue;
                string? formula = BiffFormula.Read(name.Tokens.Span, default, SheetReference, i => NameReference(i, name.Scope), definedName: true);
                if (name.Scope > _sheetEntries.Count || formula is not { Length: > 0 and < WorkbookNames.MaximumFormulaLength })
                {
                    _names[index] = null;
                    Loss("XLS-BIFF-NAME", name.Name, "无法转换的名称随原文件保留。");
                    continue;
                }
                result.Add(new(Id("name", index), name.Name, name.Scope == 0 ? null : _sheetEntries[name.Scope - 1].Id, "=" + formula, name.Hidden));
            }
            return result.ToImmutable();
        }

        private static NativeFormula ReadFormula(BiffRecord record)
        {
            var tokens = Slice(record.Data, 22, record.U16(20));
            var cache = record.U16(12) != 0xffff
                ? Number(Double(record.Data.Span, 6))
                : record.Byte(6) switch
                {
                    0 or 3 => new Cell("", CellValueKind.Text),
                    1 => new Cell(record.Byte(8) != 0 ? "TRUE" : "FALSE", CellValueKind.Boolean),
                    2 => ErrorCell(record.Byte(8)),
                    _ => throw Invalid("公式缓存类型")
                };
            return new(record.U16(4), tokens, cache, record.U16(12) == 0xffff && record.Byte(6) == 0);
        }

        private static FormulaGroup ReadFormulaGroup(BiffRecord record)
        {
            bool array = record.Type == 0x0221;
            int start = array ? 14 : 10;
            return new(SmallRange(record, 0), Slice(record.Data, start, record.U16(start - 2)), array);
        }

        private ImmutableArray<WorksheetArrayFormula> ResolveFormulas(SheetEntry entry, int scope,
            Dictionary<CellAddress, NativeFormula> formulas, Dictionary<CellAddress, FormulaGroup> groups,
            ImmutableDictionary<CellAddress, Cell>.Builder cells, ImmutableArray<WorksheetMerge> merges)
        {
            var arrays = ImmutableArray.CreateBuilder<WorksheetArrayFormula>();
            var arrayReferences = new Dictionary<CellAddress, bool>();
            foreach (var (origin, array) in groups.Where(pair => pair.Value.Array))
            {
                _token.ThrowIfCancellationRequested();
                var range = array.Range;
                string? formula = Decode(array.Tokens, origin);
                bool supported = origin == range.Start && WorkbookLegacyArrays.IsRange(range) &&
                    _arrayCount < WorkbookLegacyArrays.MaximumArrays &&
                    _arrayCells + range.Count <= WorkbookLegacyArrays.MaximumWorkbookArrayCells &&
                    !merges.Any(merge => merge.Range.Intersects(range)) &&
                    !arrays.Any(other => other.Range.Intersects(range)) &&
                    formula is { Length: > 0 and < WorkbookNames.MaximumFormulaLength } &&
                    WorkbookCalculation.ParsesArrayFormula("=" + formula);
                if (supported)
                {
                    var members = ImmutableDictionary.CreateBuilder<CellAddress, FormulaValue>();
                    foreach (var address in WorkbookLegacyArrays.Addresses(range))
                    {
                        if (!formulas.TryGetValue(address, out var member) || GroupOrigin(member.Tokens) != origin)
                        {
                            supported = false;
                            break;
                        }
                        members.Add(address, FormulaValue.FromCell(member.Cache));
                    }
                    if (supported)
                    {
                        _arrayCells += (int)range.Count;
                        _arrayCount++;
                        var id = StableIds.From(entry.Id.ToString("N"), $"array:{origin}");
                        arrays.Add(new(id, range) { ImportedResults = members.ToImmutable() });
                        PutCell(cells, origin, FormulaCell(formula!, formulas[origin]));
                        arrayReferences[origin] = true;
                    }
                }
                if (!supported) arrayReferences[origin] = false;
            }

            foreach (var (address, native) in formulas)
            {
                _token.ThrowIfCancellationRequested();
                string? formula;
                if (GroupOrigin(native.Tokens) is { } origin)
                {
                    if (!groups.TryGetValue(origin, out var group) || !group.Range.Contains(address)) formula = null;
                    else if (!group.Array) formula = Decode(group.Tokens, address);
                    else if (arrayReferences.GetValueOrDefault(origin))
                    {
                        if (address != origin && Style(native.Style) is { } style) PutCell(cells, address, new("", Style: style));
                        continue;
                    }
                    else formula = null;
                }
                else formula = Decode(native.Tokens, address);

                if (formula is { Length: > 0 and < WorkbookNames.MaximumFormulaLength })
                    PutCell(cells, address, FormulaCell(formula, native));
                else
                {
                    PutCell(cells, address, native.Cache with { Style = Style(native.Style) });
                    Loss("XLS-BIFF-FORMULA", $"{entry.Name}!{address}", "无法转换的旧公式保留已缓存的结果，公式随原文件保留。");
                }
            }
            return arrays.ToImmutable();

            string? Decode(ReadOnlyMemory<byte> tokens, CellAddress address) =>
                BiffFormula.Read(tokens.Span, address, SheetReference, index => NameReference(index, scope));
        }

        private int _arrayCells, _arrayCount;

        private Cell FormulaCell(string formula, NativeFormula native) =>
            new("=" + formula, Style: Style(native.Style), ImportedCache: native.Cache.Input)
            { ImportedCacheKind = native.Cache.ValueKind };

        private static CellAddress? GroupOrigin(ReadOnlyMemory<byte> tokens) =>
            tokens.Length == 5 && tokens.Span[0] == 1 ? new(U16(tokens.Span, 1), U16(tokens.Span, 3)) : null;

        private static Cell Number(double value) => double.IsFinite(value)
            ? new(value.ToString("R", CultureInfo.InvariantCulture), CellValueKind.Number) : new("#NUM!", CellValueKind.Error);

        private static Cell ErrorCell(byte code) => new(Error(code) ?? "#VALUE!", CellValueKind.Error);

        private sealed record LegacyName(string Name, int Scope, bool Hidden, ReadOnlyMemory<byte> Tokens);
        private sealed record NativeFormula(int Style, ReadOnlyMemory<byte> Tokens, Cell Cache, bool NeedsString);
        private sealed record FormulaGroup(CellRange Range, ReadOnlyMemory<byte> Tokens, bool Array);
        private enum SupportingBook { Internal, SameSheet, External }
    }
}
