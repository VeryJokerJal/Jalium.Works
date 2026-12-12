using System.Text;
using static Jalium.Works.Engine.Biff;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    internal static byte[]? CompileBiff(string input, int sheet, BiffFormulaLinks links, bool definedName = false)
    {
        if (input is not { Length: > 1 and <= WorkbookNames.MaximumFormulaLength } || input[0] != '=') return null;
        // The name parser records the relative axes for both ends of a reference.
        if (ReadAuditExpression(input, definedName: true) is not { } expression) return null;
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.Unicode, leaveOpen: true);
        var compiler = new BiffExpressionWriter(writer, sheet, links, definedName);
        bool success = compiler.Write(expression, definedName && expression is Reference or RangeExpression or NameReference or
            ReferenceUnion or ReferenceIntersection or ComputedRange);
        return success && bytes.Length is > 0 and <= BiffFormula.MaximumWriteTokens ? bytes.ToArray() : null;
    }

    private sealed class BiffExpressionWriter(BinaryWriter writer, int sheet, BiffFormulaLinks links, bool definedName)
    {
        internal bool Write(Expression expression, bool reference)
        {
            if (writer.BaseStream.Position > BiffFormula.MaximumWriteTokens) return false;
            int valueClass = reference ? 0 : 0x20;
            switch (expression)
            {
                case Literal literal: return WriteLiteral(literal);
                case Reference cell:
                    if (!Link(cell.Sheet, out int target) || !Coordinate(cell.Address, cell.RelativeAxes, out var row, out var column))
                        return false;
                    AddressToken(0x24, 0x3a, valueClass, target);
                    writer.Write(row);
                    writer.Write(column);
                    return true;
                case RangeExpression range:
                    if (!Link(range.Sheet, out int rangeSheet)) return false;
                    var first = range.RelativeBounds?.Start ?? range.Range.Start;
                    var last = range.RelativeBounds?.End ?? range.Range.End;
                    if (range.WholeAxis == WorksheetAxis.Row) last = last with { Column = ColumnLimit - 1 };
                    if (range.WholeAxis == WorksheetAxis.Column) last = last with { Row = RowLimit - 1 };
                    if (!Coordinate(first, range.RelativeBounds?.FirstAxes ?? RelativeNameAxes.None, out var fromRow, out var fromColumn) ||
                        !Coordinate(last, range.RelativeBounds?.LastAxes ?? RelativeNameAxes.None, out var toRow, out var toColumn))
                        return false;
                    AddressToken(0x25, 0x3b, valueClass, rangeSheet);
                    writer.Write(fromRow);
                    writer.Write(toRow);
                    writer.Write(fromColumn);
                    writer.Write(toColumn);
                    return true;
                case NameReference name:
                    if (links.FindName(sheet, name.Sheet, name.Name) is not { } nameIndex) return false;
                    writer.Write((byte)(0x23 + valueClass));
                    writer.Write((uint)nameIndex);
                    return true;
                case Unary unary:
                    int unaryCode = unary.Operator switch { "+" => 0x12, "-" => 0x13, "%" => 0x14, _ => 0 };
                    if (unaryCode == 0 || !Write(unary.Operand, reference: false)) return false;
                    writer.Write((byte)unaryCode);
                    return true;
                case Binary binary:
                    int binaryCode = BiffFormula.BinaryCode(binary.Operator);
                    if (binaryCode is < 3 or > 14 || !Write(binary.Left, reference: false) || !Write(binary.Right, reference: false))
                        return false;
                    writer.Write((byte)binaryCode);
                    return true;
                case Function function:
                    if (!BiffFormula.FindFunction(function.Name, out var native) || function.Arguments.Count < native.Minimum ||
                        function.Arguments.Count > native.Maximum) return false;
                    for (int index = 0; index < function.Arguments.Count; index++)
                    {
                        var argument = function.Arguments[index];
                        if (!Write(argument, ReferenceArgument(function.Name, index, argument))) return false;
                    }
                    writer.Write((byte)((native.Fixed ? 0x21 : 0x22) + valueClass));
                    if (!native.Fixed) writer.Write((byte)function.Arguments.Count);
                    writer.Write(native.Code);
                    return true;
                case ReferenceUnion union:
                    return WriteReferenceOperation(union.Parts, 0x10);
                case ReferenceIntersection intersection:
                    return WriteReferenceOperation([intersection.Left, intersection.Right], 0x0f);
                case ComputedRange computed:
                    return WriteReferenceOperation([computed.First, computed.Last], 0x11);
                default: return false;
            }
        }

        private static bool ReferenceArgument(string name, int index, Expression argument)
        {
            if (argument is not (Reference or RangeExpression or NameReference or ReferenceUnion or ReferenceIntersection or
                ComputedRange or Function { ReturnsReference: true }))
                return false;
            return name switch
            {
                "ROW" or "COLUMN" or "ROWS" or "COLUMNS" or "AREAS" or "ISREF" or "COUNTBLANK" or "SUMPRODUCT" or
                "SUM" or "AVERAGE" or "MIN" or "MAX" or "COUNT" or "COUNTA" or "PRODUCT" or "MEDIAN" or "FREQUENCY" or
                "STDEV" or "STDEVP" or "VARP" or "AVEDEV" or "MMULT" or "MINVERSE" or "TRANSPOSE" or "MDETERM" => true,
                "MATCH" or "VLOOKUP" or "HLOOKUP" => index == 1,
                "LOOKUP" => index > 0,
                "OFFSET" or "INDEX" or "COUNTIF" => index == 0,
                "SUMIF" => index != 1,
                "IF" or "CHOOSE" or "SUBTOTAL" => index > 0,
                _ => false
            };
        }

        private bool WriteReferenceOperation(IReadOnlyList<Expression> parts, byte operation)
        {
            writer.Write((byte)0x29);
            long lengthPosition = writer.BaseStream.Position;
            writer.Write((ushort)0);
            for (int index = 0; index < parts.Count; index++)
            {
                if (!Write(parts[index], reference: true)) return false;
                if (index != 0) writer.Write(operation);
            }
            long end = writer.BaseStream.Position;
            writer.BaseStream.Position = lengthPosition;
            writer.Write((ushort)(end - lengthPosition - 2));
            writer.BaseStream.Position = end;
            return true;
        }

        private bool Link(string? name, out int target)
        {
            target = name is null ? definedName ? sheet : -1 : links.Sheet(name);
            return name is null || target >= 0;
        }

        private void AddressToken(int local, int crossSheet, int valueClass, int target)
        {
            if (definedName && target < 0)
            {
                writer.Write((byte)(crossSheet + valueClass));
                writer.Write((ushort)links.CurrentSheetReference);
            }
            else if (target < 0) writer.Write((byte)(local + valueClass));
            else
            {
                writer.Write((byte)(crossSheet + valueClass));
                writer.Write((ushort)target);
            }
        }

        private bool Coordinate(CellAddress coordinate, RelativeNameAxes relative, out ushort row, out ushort column)
        {
            bool rowRelative = (relative & RelativeNameAxes.Row) != 0;
            bool columnRelative = (relative & RelativeNameAxes.Column) != 0;
            int r = coordinate.Row, c = coordinate.Column;
            if (definedName)
            {
                if (rowRelative && r >= CellAddress.RowCount / 2) r -= CellAddress.RowCount;
                if (columnRelative && c >= CellAddress.ColumnCount / 2) c -= CellAddress.ColumnCount;
            }
            row = (ushort)r;
            column = (ushort)((c & 255) | (rowRelative ? 0x8000 : 0) | (columnRelative ? 0x4000 : 0));
            return (definedName && rowRelative ? r is >= short.MinValue and <= short.MaxValue : r is >= 0 and < RowLimit) &&
                (definedName && columnRelative ? c is >= sbyte.MinValue and <= sbyte.MaxValue : c is >= 0 and < ColumnLimit);
        }

        private bool WriteLiteral(Literal literal)
        {
            var value = literal.Value;
            switch (value.Kind)
            {
                case FormulaValueKind.Blank when literal.IsOmitted:
                    writer.Write((byte)0x16);
                    return true;
                case FormulaValueKind.Number when value.Number is >= 0 and <= ushort.MaxValue && Math.Truncate(value.Number) == value.Number:
                    writer.Write((byte)0x1e);
                    writer.Write((ushort)value.Number);
                    return true;
                case FormulaValueKind.Number:
                    writer.Write((byte)0x1f);
                    writer.Write(value.Number);
                    return true;
                case FormulaValueKind.Boolean:
                    writer.Write((byte)0x1d);
                    writer.Write(value.Number != 0);
                    return true;
                case FormulaValueKind.Error when ErrorCode(value.Text) is int code and >= 0:
                    writer.Write((byte)0x1c);
                    writer.Write((byte)code);
                    return true;
                case FormulaValueKind.Text when value.Text is { Length: <= 255 } text:
                    writer.Write((byte)0x17);
                    BiffRecordWriter.ShortString(writer, text);
                    return true;
                default: return false;
            }
        }
    }
}

internal sealed class BiffFormulaLinks(WorkbookDocument book)
{
    private readonly Dictionary<string, int> _sheets = book.Sheets.Select((sheet, index) => (sheet, index))
        .ToDictionary(item => item.sheet.Name, item => item.index, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(Guid? Scope, string Name), int> _names = book.DefinedNames.Select((name, index) => (name, index))
        .ToDictionary(item => WorkbookNames.Key(item.name.WorksheetId, item.name.Name), item => item.index + 1);

    internal int CurrentSheetReference => book.Sheets.Length;
    internal int Sheet(string name) => _sheets.GetValueOrDefault(name, -1);

    internal int? FindName(int sheet, string? qualified, string name)
    {
        if (qualified != WorkbookNames.WorkbookQualifier)
        {
            if (qualified is not null) sheet = Sheet(qualified);
            if (sheet >= 0 && _names.TryGetValue(WorkbookNames.Key(book.Sheets[sheet].Id, name), out int local)) return local;
        }
        return (qualified is null or WorkbookNames.WorkbookQualifier) && _names.TryGetValue(WorkbookNames.Key(null, name), out int global)
            ? global : null;
    }
}
