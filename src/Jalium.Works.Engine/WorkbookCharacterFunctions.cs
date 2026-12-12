using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial record Function
    {
        private (int Required, int Maximum) CharacterArity => Name switch
        {
            "LEN" or "LENB" or "TRIM" or "CLEAN" or "LOWER" or "UPPER" or "PROPER" or "T" or
            "UNICHAR" or "UNICODE" or "CHAR" or "CODE" => (1, 1),
            "LEFT" or "RIGHT" or "LEFTB" or "RIGHTB" => (1, 2),
            "NUMBERVALUE" => (1, 3),
            "REPT" or "EXACT" or "TEXT" => (2, 2),
            "FIND" or "SEARCH" or "FINDB" or "SEARCHB" => (2, 3),
            "MID" or "MIDB" => (3, 3),
            "SUBSTITUTE" => (3, 4),
            "REPLACE" or "REPLACEB" => (4, 4),
            _ => default
        };

        private bool IsCharacterFunction => CharacterArity.Required != 0;
        private bool HasCharacterArrays => IsCharacterFunction && Arguments.Any(argument => argument.MayReturnArray ||
            argument is RangeExpression or ComputedRange or StructuredTableReference or NameReference or Function { ReturnsReference: true });

        private ArrayResult Characters(Evaluation context, bool arrays)
        {
            var (required, maximum) = CharacterArity;
            if (Arguments.Count < required || Arguments.Count > maximum) return ArrayResult.One(InvalidTextArgument);
            var inputs = new ArrayResult[Arguments.Count];
            var values = new FormulaValue[Arguments.Count];
            int rows = 1, columns = 1;
            for (int i = 0; i < inputs.Length; i++)
            {
                if (i < required && OmittedTextArgument(i)) return ArrayResult.One(InvalidTextArgument);
                var input = TextOperand(context, i, arrays);
                if (IsEvaluationFailure(input)) return input;
                inputs[i] = input;
                rows = Math.Max(rows, input.Rows);
                columns = Math.Max(columns, input.Columns);
            }
            return rows == 1 && columns == 1 ? ArrayResult.One(At(0, 0)) : NewArray(context, rows, columns, At);

            FormulaValue At(int row, int column)
            {
                for (int i = 0; i < inputs.Length; i++)
                {
                    var value = ArrayAt(inputs[i], row, column);
                    if (value.Kind == FormulaValueKind.Error) return value;
                    if (value.Text is { } text && !context.ChargeArray(text.Length)) return TextCalculationLimit;
                    values[i] = value;
                }
                try { return CharacterValue(context, values); }
                catch (EncoderFallbackException) { return InvalidTextArgument; }
                catch (DecoderFallbackException) { return InvalidTextArgument; }
            }
        }

        private FormulaValue CharacterValue(Evaluation context, FormulaValue[] values)
        {
            var first = values[0];
            if (Name == "T") return first.Kind == FormulaValueKind.Text ? first : FormulaValue.String("");
            if (Name == "UNICHAR" || Name == "CHAR") return CharacterFromCode(first, Name == "UNICHAR");
            if (Name == "TEXT") return FormatText(first, FormulaText(values[1]), context.DateSystem);

            string text = FormulaText(first);
            if (text.Length > MaximumCellTextLength) return InvalidTextArgument;
            switch (Name)
            {
                case "LEN": return FormulaValue.Numeric(text.EnumerateRunes().Count());
                case "LENB": return FormulaValue.Numeric(LegacyText.Encoding.GetByteCount(text));
                case "TRIM": return FormulaValue.String(string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
                case "LOWER": return FormulaValue.String(text.ToLowerInvariant());
                case "UPPER": return FormulaValue.String(text.ToUpperInvariant());
                case "PROPER":
                case "CLEAN":
                    var cleaned = new StringBuilder(text.Length);
                    bool initial = true;
                    foreach (var rune in text.EnumerateRunes())
                    {
                        if (Name == "CLEAN")
                        {
                            if (rune.Value >= 32) cleaned.Append(rune.ToString());
                        }
                        else
                        {
                            cleaned.Append((initial ? Rune.ToUpperInvariant(rune) : Rune.ToLowerInvariant(rune)).ToString());
                            initial = !Rune.IsLetter(rune);
                        }
                    }
                    return CheckedText(cleaned.ToString());
                case "UNICODE":
                case "CODE":
                    if (text.Length == 0 || !Rune.TryGetRuneAt(text, 0, out var symbol)) return InvalidTextArgument;
                    if (Name == "UNICODE") return FormulaValue.Numeric(symbol.Value);
                    Span<byte> bytes = stackalloc byte[2];
                    int size = LegacyText.Encoding.GetBytes(text.AsSpan(0, symbol.Utf16SequenceLength), bytes);
                    return FormulaValue.Numeric(size == 1 ? bytes[0] : bytes[0] * 256 + bytes[1]);
                case "EXACT": return FormulaValue.Boolean(text.Equals(FormulaText(values[1]), StringComparison.Ordinal));
                case "NUMBERVALUE":
                    return ParseNumberText(text, OmittedTextArgument(1) ? "." : FormulaText(values[1]),
                        OmittedTextArgument(2) ? "," : FormulaText(values[2]));
                case "REPT":
                    if (!TextCount(values[1], out int repeat)) return InvalidTextArgument;
                    if (text.Length == 0 || repeat == 0) return FormulaValue.String("");
                    if (repeat > MaximumCellTextLength / text.Length) return InvalidTextArgument;
                    if (!context.ChargeArray(text.Length * repeat)) return TextCalculationLimit;
                    var result = new StringBuilder(text.Length * repeat);
                    for (int i = 0; i < repeat; i++) result.Append(text);
                    return FormulaValue.String(result.ToString());
                case "SUBSTITUTE":
                    int occurrence = 0;
                    if (!OmittedTextArgument(3) && (!TextCount(values[3], out occurrence) || occurrence == 0)) return InvalidTextArgument;
                    return SubstituteText(context, text, FormulaText(values[1]), FormulaText(values[2]), occurrence);
                case "FIND":
                case "FINDB":
                case "SEARCH":
                case "SEARCHB":
                    int begin = 1;
                    if (!OmittedTextArgument(2) && (!TextCount(values[2], out begin) || begin < 1)) return InvalidTextArgument;
                    return FindText(context, text, FormulaText(values[1]), begin - 1);
                default:
                    return SliceText(text, values);
            }
        }

        private static FormulaValue CheckedText(string text) =>
            text.Length > MaximumCellTextLength ? InvalidTextArgument : FormulaValue.String(text);

        // Excel truncates fractional position arguments. Saturate huge values before converting to an integer.
        private static bool TextCount(FormulaValue value, out int count)
        {
            count = 0;
            if (!value.TryNumber(out var number) || !double.IsFinite(number) || number < 0) return false;
            count = (int)Math.Min(number, int.MaxValue);
            return true;
        }

        private FormulaValue SliceText(string text, FormulaValue[] values)
        {
            var positions = new TextPositions(text, Name.EndsWith('B'));
            if (Name is "LEFT" or "RIGHT" or "LEFTB" or "RIGHTB")
            {
                int length = 1;
                if (values.Length > 1 && !TextCount(values[1], out length)) return InvalidTextArgument;
                int offset = Name is "LEFT" or "LEFTB" ? 0 : Math.Max(0, positions.Length - length);
                return FormulaValue.String(positions.Slice(offset, length));
            }
            if (!TextCount(values[1], out int start) || start == 0 || !TextCount(values[2], out int count))
                return InvalidTextArgument;
            start = Math.Min(start - 1, positions.Length);
            if (Name is "MID" or "MIDB") return FormulaValue.String(positions.Slice(start, count));
            int after = start + Math.Min(count, positions.Length - start);
            return CheckedText(string.Concat(positions.Slice(0, start), FormulaText(values[3]),
                positions.Slice(after, positions.Length - after)));
        }

        private FormulaValue FindText(Evaluation context, string pattern, string text, int start)
        {
            bool bytes = Name.EndsWith('B');
            var positions = new TextPositions(text, bytes);
            if (start > positions.Length || start == positions.Length && pattern.Length != 0) return InvalidTextArgument;
            if (pattern.Length == 0) return FormulaValue.Numeric(start + 1);
            int from = positions.Offset(start);
            int? index = Name is "SEARCH" or "SEARCHB" ? FindWildcard(context, text, pattern, from) :
                text.IndexOf(pattern, from, StringComparison.Ordinal);
            if (!index.HasValue) return TextCalculationLimit;
            if (index.Value < 0) return InvalidTextArgument;
            int position = positions.Position(index.Value);
            return position < 0 ? InvalidTextArgument : FormulaValue.Numeric(position + 1);
        }

        private static FormulaValue SubstituteText(Evaluation context, string text, string oldValue, string newValue, int occurrence)
        {
            if (oldValue.Length == 0 || text.Length == 0) return FormulaValue.String(text);
            var result = new StringBuilder(text.Length);
            int start = 0, position = 0;
            while ((position = text.IndexOf(oldValue, position, StringComparison.Ordinal)) >= 0)
            {
                if (!context.Charge()) return TextCalculationLimit;
                if (occurrence > 1)
                {
                    occurrence--;
                    position += oldValue.Length;
                    continue;
                }
                if (result.Length + position - start + (long)newValue.Length > MaximumCellTextLength) return InvalidTextArgument;
                result.Append(text, start, position - start).Append(newValue);
                position += oldValue.Length;
                start = position;
                if (occurrence == 1) break;
            }
            if (result.Length + text.Length - start > MaximumCellTextLength) return InvalidTextArgument;
            if (!context.ChargeArray(result.Length)) return TextCalculationLimit;
            return FormulaValue.String(result.Append(text, start, text.Length - start).ToString());
        }

        private static FormulaValue CharacterFromCode(FormulaValue value, bool unicode)
        {
            if (!TextCount(value, out int number) || number == 0) return InvalidTextArgument;
            if (unicode)
            {
                if (number > 0x10ffff) return InvalidTextArgument;
                return Rune.TryCreate(number, out var rune) ? FormulaValue.String(rune.ToString()) : TextNotAvailable;
            }
            if (number > ushort.MaxValue) return InvalidTextArgument;
            Span<byte> bytes = stackalloc byte[2] { (byte)(number >> 8), (byte)number };
            string decoded = LegacyText.Encoding.GetString(number < 256 ? bytes[1..] : bytes);
            return decoded.Length == 1 ? FormulaValue.String(decoded) : InvalidTextArgument;
        }

        private static FormulaValue FormatText(FormulaValue value, string code, WorkbookDateSystem dateSystem)
        {
            if (code.Length == 0) return FormulaValue.String("");
            if (!WorksheetNumberFormatting.SupportsCode(code)) return InvalidTextArgument;
            if (value.Kind == FormulaValueKind.Boolean) return FormulaValue.String(FormulaText(value));
            if (value.TryNumber(out var numeric) && double.IsFinite(numeric)) value = FormulaValue.Numeric(numeric);
            return WorksheetNumberFormatting.TryPresentCode(value, code, CultureInfo.InvariantCulture, dateSystem, out var formatted)
                ? CheckedText(formatted.Text) : value.Kind == FormulaValueKind.Text ? value : InvalidTextArgument;
        }

        private static FormulaValue ParseNumberText(string text, string decimalSeparator, string groupSeparator)
        {
            if (text.Length == 0) return FormulaValue.Numeric(0);
            char point = decimalSeparator.FirstOrDefault(), group = groupSeparator.FirstOrDefault();
            if (point == group && point != '\0') return InvalidTextArgument;
            int last = text.Length, percent = 0;
            while (last > 0 && text[last - 1] is '%' or ' ')
            {
                if (text[--last] == '%') percent++;
            }
            if (last == 0) return percent == 0 ? FormulaValue.Numeric(0) : InvalidTextArgument;
            var clean = new StringBuilder(last);
            bool fraction = false;
            foreach (char character in text.AsSpan(0, last))
            {
                if (character == point)
                {
                    if (fraction) return InvalidTextArgument;
                    fraction = true;
                    clean.Append('.');
                }
                else if (character == group)
                {
                    if (fraction) return InvalidTextArgument;
                }
                else if (character == ' ') continue;
                else if (char.IsAsciiDigit(character) || character is '-' or '+' or 'E' or 'e') clean.Append(character);
                else return InvalidTextArgument;
            }
            if (!double.TryParse(clean.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double result))
                return InvalidTextArgument;
            if (!double.IsFinite(result)) return FormulaValue.Error("#NUM!");
            while (percent-- > 0 && result != 0) result /= 100;
            return FormulaValue.Numeric(result);
        }
    }
}
