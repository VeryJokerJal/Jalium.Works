using System.Collections.Immutable;
using System.Xml.Linq;
using static System.Buffers.Binary.BinaryPrimitives;
using static Jalium.Works.Engine.XlsbRecords;

namespace Jalium.Works.Engine;

internal sealed record XlsbCellChange(CellAddress Address, FormulaValue Value);
internal sealed record XlsbSheetChange(string Name, string Part, ImmutableArray<XlsbCellChange> Cells);
internal sealed record XlsbValueSave(XlsbWorkbookSource Source, ImmutableArray<XlsbSheetChange> Sheets);

internal static partial class OpenXmlFormat
{
    internal static XlsbValueSave? PlanXlsbValueSave(WorkbookDocument source, WorkbookDocument current,
        XlsbWorkbookSource origin, out CompatibilityNotice? blocked)
    {
        blocked = null;
        if (origin.ReservedForWriting || current.Sheets.Length != source.Sheets.Length ||
            current with { Sheets = source.Sheets, CalculationRevision = source.CalculationRevision } != source)
        {
            blocked = Loss("XLSB-STRUCTURE-SAVE", "工作簿", "此 XLSB 保存需要原工作簿的结构和设置。请将当前编辑另存为 XLSX 或 JWORK。");
            return null;
        }
        var changes = ImmutableArray.CreateBuilder<XlsbSheetChange>();
        var recorded = WorkbookCellEdits.Between(source, current)?.ToLookup(edit => edit.SheetId);
        for (int index = 0; index < source.Sheets.Length; index++)
        {
            var prior = source.Sheets[index];
            var next = current.Sheets[index];
            if (prior == next) continue;
            if (next with { Cells = prior.Cells, AutomaticRowHeights = prior.AutomaticRowHeights } != prior ||
                !origin.Worksheets.TryGetValue(prior.Id, out var native) || !native.CanPatch)
            {
                blocked = Loss("XLSB-SHEET-SAVE", prior.Name, "此工作表的布局、对象或保护设置无法原样写回。请另存为 XLSX 或 JWORK。");
                return null;
            }
            var values = ImmutableArray.CreateBuilder<XlsbCellChange>();
            var addresses = recorded is null ? prior.Cells.Keys.Union(next.Cells.Keys) :
                recorded[prior.Id].SelectMany(edit => edit.Addresses).Distinct();
            foreach (var address in addresses.Order())
            {
                var before = prior.Cells.GetValueOrDefault(address);
                var after = next.Cells.GetValueOrDefault(address);
                if (before == after) continue;
                if (!native.Editable.Contains(address) || native.ProtectedRanges.Any(range => range.Contains(address)) || before?.Style != after?.Style ||
                    after is { IsFormula: true } or { RichText: not null } or { RichValue: not null } || !TryXlsbLiteral(after, out var value))
                {
                    blocked = Loss("XLSB-CELL-SAVE", $"{prior.Name}!{address}",
                        "此位置只支持写回现有、可编辑的常量记录，格式及公式修改请另存为 XLSX 或 JWORK。");
                    return null;
                }
                values.Add(new(address, value));
            }
            if (values.Count != 0) changes.Add(new(prior.Name, native.Part, values.ToImmutable()));
        }
        if (origin.HasFormulas && changes.Count != 0 && !origin.HasCalculationProperties)
        {
            blocked = Loss("XLSB-RECALC-SAVE", "计算属性", "源工作簿缺少可更新的重算属性。请将修改另存为 XLSX 或 JWORK。");
            return null;
        }
        return new(origin, changes.ToImmutable());
    }

    private static bool TryXlsbLiteral(Cell? cell, out FormulaValue value)
    {
        value = cell is null || cell.Input.Length == 0 ? FormulaValue.Blank : FormulaValue.FromCell(cell);
        return value.Kind switch
        {
            FormulaValueKind.Blank or FormulaValueKind.Boolean => true,
            FormulaValueKind.Number => double.IsFinite(value.Number),
            FormulaValueKind.Text => value.Text is { Length: <= 32_767 },
            FormulaValueKind.Error => Biff.ErrorCode(value.Text) >= 0,
            _ => false
        };
    }

    internal static bool HasUnresolvedXlsbFormulas(WorkbookDocument book) =>
        book.Sheets.Any(sheet => sheet.Cells.Values.Any(IsUnresolvedXlsbFormula));

    private static bool IsUnresolvedXlsbFormula(Cell cell) =>
        cell is { IsFormula: true, Input: "=", FormulaResultUnverified: true, ImportedCache: not null };

    internal static WorkbookDocument ConvertXlsbFormulaCaches(WorkbookDocument book)
    {
        var sheets = book.Sheets.ToBuilder();
        bool changed = false;
        for (int index = 0; index < sheets.Count; index++)
        {
            var sheet = sheets[index];
            ImmutableDictionary<CellAddress, Cell>.Builder? cells = null;
            foreach (var (address, cell) in sheet.Cells)
                if (IsUnresolvedXlsbFormula(cell))
                    (cells ??= sheet.Cells.ToBuilder())[address] = new(cell.ImportedCache!, cell.ImportedCacheKind ?? CellValueKind.Text, cell.Style);
            if (cells is not null)
            {
                changed = true;
                sheets[index] = sheet with { Cells = cells.ToImmutable() };
            }
        }
        return changed ? book with { Sheets = sheets.MoveToImmutable() } : book;
    }

    internal static byte[] PatchXlsbValues(byte[] original, XlsbValueSave plan, CancellationToken token)
    {
        if (plan.Sheets.IsEmpty) return original;
        using var package = new PackageReader(original, token);
        var binary = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var xml = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        var deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int retiredReferences = 0;
        foreach (var sheet in plan.Sheets)
        {
            var bytes = package.ReadEmbeddedPart(sheet.Part, XlsbPartLimit);
            binary.Add(sheet.Part, PatchXlsbSheet(bytes, sheet, token, ref retiredReferences));
            DropXlsbWorksheetIndex(package, sheet.Part, xml, deleted);
        }
        if (retiredReferences != 0)
        {
            string part = package.Related(plan.Source.Part, "sharedStrings") ?? throw Invalid("共享字符串关系");
            var strings = package.ReadEmbeddedPart(part, XlsbPartLimit);
            var record = XlsbRecords.Read(strings, token).FirstOrDefault();
            if (record.Type != BeginSharedStrings || record.Data.Length != 8) throw Invalid("共享字符串表头");
            uint count = U32(record.Data.Span, 0);
            if (count < retiredReferences) throw Invalid("共享字符串引用数量");
            WriteUInt32LittleEndian(strings.AsSpan(record.Next - record.Data.Length), count - (uint)retiredReferences);
            binary.Add(part, strings);
        }
        if (plan.Source.HasFormulas)
        {
            var book = package.ReadEmbeddedPart(plan.Source.Part, XlsbPartLimit);
            var record = XlsbRecords.Read(book, token).FirstOrDefault(item => item.Type == Calculation);
            if (record.Type != Calculation || record.Data.Length < 26) throw Invalid("重算属性");
            int offset = record.Next - record.Data.Length + 24;
            uint mode = U32(record.Data.Span, 4);
            ushort flags = U16(record.Data.Span, 24);
            WriteUInt16LittleEndian(book.AsSpan(offset), (ushort)(flags | (mode == 0 ? 16 : 17)));
            binary.Add(plan.Source.Part, book);
        }
        return WritePatchedPackage(original, xml, deleted, token, binaryEdits: binary);
    }

    private static byte[] PatchXlsbSheet(byte[] part, XlsbSheetChange sheet, CancellationToken token, ref int retiredReferences)
    {
        var edits = sheet.Cells.ToDictionary(item => item.Address, item => item.Value);
        using var output = new MemoryStream(part.Length);
        bool inSheet = false;
        int row = -1, pending = 0;
        foreach (var record in XlsbRecords.Read(part, token))
        {
            var payload = record.Data.Span;
            if (record.Type == BeginSheetData) inSheet = true;
            else if (record.Type == EndSheetData) inSheet = false;
            else if (inSheet && record.Type == Row) row = XlsbRecords.Address(U32(payload, 0), 0).Row;
            else if (inSheet && record.Type is >= Blank and <= SharedString &&
                edits.Remove(XlsbRecords.Address((uint)row, U32(payload, 0)), out var value))
            {
                if (record.Type == SharedString) retiredReferences++;
                output.Write(part.AsSpan(pending, record.Offset - pending));
                WriteXlsbCell(output, Slice(payload, 0, 8), value);
                pending = record.Next;
                if (output.Length > XlsbPartLimit) throw Invalid("更新后的工作表长度");
            }
        }
        if (edits.Count > 0) throw Invalid($"工作表 {sheet.Name} 的单元格保存位置");
        output.Write(part.AsSpan(pending));
        if (output.Length > XlsbPartLimit) throw Invalid("更新后的工作表长度");
        return output.ToArray();
    }

    private static void WriteXlsbCell(Stream output, ReadOnlySpan<byte> header, FormulaValue value)
    {
        Span<byte> payload = stackalloc byte[16];
        header.CopyTo(payload);
        switch (value.Kind)
        {
            case FormulaValueKind.Blank:
                XlsbRecords.Write(output, Blank, payload[..8]);
                break;
            case FormulaValueKind.Number:
                WriteDoubleLittleEndian(payload[8..], value.Number);
                XlsbRecords.Write(output, Real, payload);
                break;
            case FormulaValueKind.Boolean:
                payload[8] = value.Number == 0 ? (byte)0 : (byte)1;
                XlsbRecords.Write(output, CellBoolean, payload[..9]);
                break;
            case FormulaValueKind.Error:
                payload[8] = checked((byte)Biff.ErrorCode(value.Text));
                XlsbRecords.Write(output, Error, payload[..9]);
                break;
            case FormulaValueKind.Text:
                byte[] text = WriteString(value.Text!);
                byte[] body = new byte[8 + text.Length];
                header.CopyTo(body);
                text.CopyTo(body.AsSpan(8));
                XlsbRecords.Write(output, CellString, body);
                break;
            default: throw Invalid("写入单元格类型");
        }
    }

    private static void DropXlsbWorksheetIndex(PackageReader package, string sheet, Dictionary<string, XElement> xml, HashSet<string> deleted)
    {
        var indexes = package.LocalRelationships().Where(item =>
            item.Owner.Equals(sheet, StringComparison.OrdinalIgnoreCase) && item.Type == XlsbIndexRelationship).ToArray();
        if (indexes.Length == 0) return;
        var relationships = PackageXml(package, xml, WorksheetRelationshipsPath(sheet));
        var types = PackageXml(package, xml, "[Content_Types].xml");
        foreach (var index in indexes)
        {
            if (package.ContentTypeOf(index.Target) != XlsbIndexContentType ||
                !package.CanDetachPart(sheet, index.Target, XlsbIndexRelationship))
                throw Invalid("工作表索引关系");
            relationships.Elements(Relations + "Relationship").Where(element => Attr(element, "Id") == index.Id).Remove();
            types.Elements(Types + "Override").Where(element =>
                string.Equals(Attr(element, "PartName"), "/" + index.Target, StringComparison.OrdinalIgnoreCase)).Remove();
            deleted.Add(index.Target);
        }
    }
}
