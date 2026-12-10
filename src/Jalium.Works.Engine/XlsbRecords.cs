using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Engine;

internal readonly record struct XlsbRecord(int Type, int Offset, ReadOnlyMemory<byte> Data, int Next);

// XLSB uses variable-length record headers and UTF-16 strings, distinct from the older XLS stream.
internal static class XlsbRecords
{
    internal const int Row = 0, Blank = 1, Rk = 2, Error = 3, CellBoolean = 4, Real = 5, CellString = 6, SharedString = 7,
        FormulaString = 8, FormulaNumber = 9, FormulaBoolean = 10, FormulaError = 11,
        SharedStringItem = 19, DefinedName = 39, Font = 43, Format = 44, Xf = 47, CellMetadata = 49,
        ValueMetadata = 50, Column = 60, RichString = 62, BeginSheet = 129, EndSheet = 130,
        BeginBook = 131, EndBook = 132, SheetView = 137, BeginSheetData = 145, EndSheetData = 146,
        SheetProperties = 147, Dimension = 148, Pane = 151, Selection = 152, BookProperties = 153,
        BundleSheet = 156, Calculation = 157, BookView = 158, BeginSharedStrings = 159, EndSharedStrings = 160,
        Merge = 176, ExternalSelf = 357, ExternalSame = 358, ExternalBook = 355, ExternalAddIn = 667,
        ExternalSheets = 362, ArrayFormula = 426, SharedFormula = 427, DataTable = 428, DefaultDimensions = 485,
        BookProtection = 534, SheetProtection = 535, RangeProtection = 536, FileSharing = 548,
        Drawing = 550, BeginValidations = 573, BeginCellXfs = 617, EndCellXfs = 618,
        FileSharingIso = 676, BookProtectionIso = 677, SheetProtectionIso = 678, BeginValidations14 = 1054;

    internal static IEnumerable<XlsbRecord> Read(ReadOnlyMemory<byte> part, CancellationToken token)
    {
        int offset = 0, count = 0;
        while (offset < part.Length)
        {
            token.ThrowIfCancellationRequested();
            if (++count > 4_000_000) throw Invalid("记录数量");
            yield return ReadRecord(part, ref offset);
        }
    }

    private static XlsbRecord ReadRecord(ReadOnlyMemory<byte> part, ref int offset)
    {
        var span = part.Span;
        int start = offset;
        int type = ReadVariable(span, ref offset, 2);
        int length = ReadVariable(span, ref offset, 4);
        if (offset > part.Length - length) throw Invalid("记录长度");
        var data = part.Slice(offset, length);
        offset += length;
        return new(type, start, data, offset);
    }

    private static int ReadVariable(ReadOnlySpan<byte> part, ref int cursor, int maximum)
    {
        int value = 0;
        for (int index = 0; index < maximum; index++)
        {
            int next = At(part, cursor++);
            value |= (next & 0x7f) << (index * 7);
            if ((next & 0x80) == 0) return value;
        }
        throw Invalid("记录头");
    }

    internal static void Write(Stream output, int type, ReadOnlySpan<byte> data)
    {
        WriteVariable(output, type);
        WriteVariable(output, data.Length);
        output.Write(data);
    }

    private static void WriteVariable(Stream output, int value)
    {
        while (value >= 0x80)
        {
            output.WriteByte((byte)((value & 0x7f) | 0x80));
            value >>= 7;
        }
        output.WriteByte((byte)value);
    }

    internal static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> data, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > data.Length - length) throw Invalid("字段长度");
        return data.Slice(offset, length);
    }

    internal static byte At(ReadOnlySpan<byte> data, int offset) => Slice(data, offset, 1)[0];
    internal static ushort U16(ReadOnlySpan<byte> data, int offset) => ReadUInt16LittleEndian(Slice(data, offset, 2));
    internal static uint U32(ReadOnlySpan<byte> data, int offset) => ReadUInt32LittleEndian(Slice(data, offset, 4));
    internal static double Double(ReadOnlySpan<byte> data, int offset) => ReadDoubleLittleEndian(Slice(data, offset, 8));

    internal static string? ReadString(ReadOnlySpan<byte> data, ref int cursor, int maximum = 32_767, bool nullable = false)
    {
        uint length = U32(data, cursor);
        cursor += 4;
        if (nullable && length == uint.MaxValue) return null;
        if (length > maximum) throw Invalid("字符串长度");
        var value = Encoding.Unicode.GetString(Slice(data, cursor, (int)length * 2));
        cursor += (int)length * 2;
        return value;
    }

    internal static byte[] WriteString(string text)
    {
        byte[] output = new byte[4 + Encoding.Unicode.GetByteCount(text)];
        WriteUInt32LittleEndian(output, (uint)text.Length);
        Encoding.Unicode.GetBytes(text.AsSpan(), output.AsSpan(4));
        return output;
    }

    internal static CellAddress Address(uint row, uint column)
    {
        if (row >= CellAddress.RowCount || column >= CellAddress.ColumnCount) throw Invalid("单元格坐标");
        return new((int)row, (int)column);
    }

    internal static CellRange Range(ReadOnlySpan<byte> data, int offset = 0)
    {
        var first = Address(U32(data, offset), U32(data, offset + 8));
        var last = Address(U32(data, offset + 4), U32(data, offset + 12));
        if (first.Row > last.Row || first.Column > last.Column) throw Invalid("单元格范围");
        return new(first, last);
    }

    internal static InvalidDataException Invalid(string field) => new($"XLSB 的{field}无效或超出容量。");
}
