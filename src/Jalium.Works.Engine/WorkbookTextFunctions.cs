using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial record Function
    {
        private const int MaximumCellTextLength = 32_767;
        private static readonly FormulaValue InvalidTextArgument = FormulaValue.Error("#VALUE!");
        private static readonly FormulaValue TextNotAvailable = FormulaValue.Error("#N/A");
        private static readonly FormulaValue TextCalculationLimit = FormulaValue.Error("#LIMIT!");

        private bool IsTextExtractionFunction => Name is "TEXTBEFORE" or "TEXTAFTER";

        private bool HasTextExtractionArrayArguments => IsTextExtractionFunction && Arguments.Where((_, index) => index != 1).Any(argument =>
            argument.MayReturnArray || argument is RangeExpression or ComputedRange or StructuredTableReference or NameReference or
            Function { ReturnsReference: true });

        private ArrayResult ExtractText(Evaluation context, bool arrays)
        {
            if (Arguments.Count is < 2 or > 6 || OmittedTextArgument(0) || OmittedTextArgument(1))
                return ArrayResult.One(InvalidTextArgument);
            var source = TextOperand(context, 0, arrays);
            var delimiterError = ReadTextDelimiters(context, 1, out var delimiters);
            var instance = TextOperand(context, 2, arrays, FormulaValue.Numeric(1));
            var matchMode = TextOperand(context, 3, arrays);
            var matchEnd = TextOperand(context, 4, arrays);
            var fallback = arrays ? TextOperand(context, 5, true, TextNotAvailable) : ArrayResult.One(TextNotAvailable);
            int rows = Math.Max(source.Rows, Math.Max(Math.Max(instance.Rows, matchMode.Rows), Math.Max(matchEnd.Rows, fallback.Rows)));
            int columns = Math.Max(source.Columns, Math.Max(Math.Max(instance.Columns, matchMode.Columns), Math.Max(matchEnd.Columns, fallback.Columns)));
            bool before = Name == "TEXTBEFORE";
            bool emptyDelimiter = Array.IndexOf(delimiters, "") >= 0;
            return rows == 1 && columns == 1 ? ArrayResult.One(At(0, 0)) : NewArray(context, rows, columns, At);

            FormulaValue At(int row, int column)
            {
                var input = ArrayAt(source, row, column);
                var occurrence = ArrayAt(instance, row, column);
                var mode = ArrayAt(matchMode, row, column);
                var boundary = ArrayAt(matchEnd, row, column);
                if (input.Kind == FormulaValueKind.Error) return input;
                if (delimiterError.Kind == FormulaValueKind.Error) return delimiterError;
                if (occurrence.Kind == FormulaValueKind.Error) return occurrence;
                if (mode.Kind == FormulaValueKind.Error) return mode;
                if (boundary.Kind == FormulaValueKind.Error) return boundary;
                if (!occurrence.TryNumber(out double number) || !double.IsFinite(number) || Math.Truncate(number) == 0 ||
                    !mode.TryNumber(out double ignoreCase) || ignoreCase is not (0 or 1) ||
                    !boundary.TryNumber(out double includeEnd) || includeEnd is not (0 or 1))
                    return InvalidTextArgument;

                string text = FormulaText(input);
                bool fromEnd = number < 0;
                if (emptyDelimiter) return FormulaValue.String(before == fromEnd ? text : "");
                if (before && text.Length == 0) return FormulaValue.String("");
                double requested = Math.Abs(Math.Truncate(number));
                if (text.Length > MaximumCellTextLength || requested > text.Length ||
                    requested > 1 && requested > text.EnumerateRunes().Count())
                    return InvalidTextArgument;
                int remaining = (int)requested;
                var comparison = ignoreCase == 0 ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                int edge = fromEnd ? text.Length : 0;
                while (fromEnd ? edge > 0 : edge < text.Length)
                {
                    int length = MatchTextDelimiter(context, text, edge, fromEnd, comparison, delimiters);
                    if (length < 0) return TextCalculationLimit;
                    if (length != 0 && --remaining == 0)
                    {
                        int start = fromEnd ? edge - length : edge;
                        return FormulaValue.String(before ? text[..start] : text[(start + length)..]);
                    }
                    edge += (fromEnd ? -1 : 1) * Math.Max(length, 1);
                }
                if (includeEnd != 0 && remaining == 1)
                    return FormulaValue.String(before != fromEnd ? text : "");
                return arrays ? ArrayAt(fallback, row, column) : TextOperand(context, 5, false, TextNotAvailable).First;
            }
        }

        private ArrayResult SplitText(Evaluation context)
        {
            if (Arguments.Count is < 2 or > 6 || OmittedTextArgument(0)) return ArrayResult.One(InvalidTextArgument);
            var source = Arguments[0].EvaluateArray(context);
            if (ScalarError(source)) return source;
            var columnError = ReadTextDelimiters(context, 1, out var columnDelimiters);
            if (columnError.Kind == FormulaValueKind.Error) return ArrayResult.One(columnError);
            var rowError = ReadTextDelimiters(context, 2, out var rowDelimiters);
            if (rowError.Kind == FormulaValueKind.Error) return ArrayResult.One(rowError);
            if (columnDelimiters.Length == 0 && rowDelimiters.Length == 0 ||
                Array.IndexOf(columnDelimiters, "") >= 0 || Array.IndexOf(rowDelimiters, "") >= 0)
                return ArrayResult.One(InvalidTextArgument);

            var empty = TextOperand(context, 3, false).First;
            var mode = TextOperand(context, 4, false).First;
            if (empty.Kind == FormulaValueKind.Error) return ArrayResult.One(empty);
            if (mode.Kind == FormulaValueKind.Error) return ArrayResult.One(mode);
            if (!TryTextBoolean(empty, out bool ignoreEmpty) || !mode.TryNumber(out double ignoreCase) || ignoreCase is not (0 or 1))
                return ArrayResult.One(InvalidTextArgument);
            var comparison = ignoreCase == 0 ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            FormulaValue? pad = null;
            // Excel keeps the first split piece for each cell of a multi-cell source.
            return source.Rows == 1 && source.Columns == 1
                ? Split(source.First, firstOnly: false)
                : NewArray(context, source.Rows, source.Columns, (row, column) => Split(source.At(row, column), firstOnly: true).First);

            ArrayResult Split(FormulaValue value, bool firstOnly)
            {
                if (value.Kind == FormulaValueKind.Error) return ArrayResult.One(value);
                string text = FormulaText(value);
                if (text.Length is 0 or > MaximumCellTextLength) return ArrayResult.One(InvalidTextArgument);
                var pieces = new List<FormulaValue>();
                var rowEnds = new List<int>();
                int from = 0, widest = 0, rowStart = 0;
                for (int offset = 0; offset < text.Length;)
                {
                    int length = MatchTextDelimiter(context, text, offset, false, comparison, columnDelimiters);
                    if (length < 0) return ArrayResult.One(TextCalculationLimit);
                    bool rowBreak = false;
                    if (length == 0)
                    {
                        length = MatchTextDelimiter(context, text, offset, false, comparison, rowDelimiters);
                        if (length < 0) return ArrayResult.One(TextCalculationLimit);
                        rowBreak = length > 0;
                    }
                    if (length == 0)
                    {
                        offset++;
                        continue;
                    }
                    if (!ignoreEmpty || from != offset)
                    {
                        var piece = FormulaValue.String(text[from..offset]);
                        if (firstOnly) return ArrayResult.One(piece);
                        pieces.Add(piece);
                    }
                    if (rowBreak) FinishRow();
                    offset += length;
                    from = offset;
                }
                if (!ignoreEmpty || from != text.Length)
                {
                    var piece = FormulaValue.String(text[from..]);
                    if (firstOnly) return ArrayResult.One(piece);
                    pieces.Add(piece);
                }
                FinishRow();
                return NewArray(context, rowEnds.Count, widest, (row, column) =>
                {
                    int start = row == 0 ? 0 : rowEnds[row - 1];
                    if (column < rowEnds[row] - start) return pieces[start + column];
                    pad ??= TextOperand(context, 5, false, TextNotAvailable).First;
                    return pad.Value;
                });

                void FinishRow()
                {
                    if (pieces.Count == rowStart) return;
                    widest = Math.Max(widest, pieces.Count - rowStart);
                    rowEnds.Add(pieces.Count);
                    rowStart = pieces.Count;
                }
            }
        }

        private FormulaValue JoinText(Evaluation context)
        {
            if (Arguments.Count is < 3 or > 254 || OmittedTextArgument(0)) return InvalidTextArgument;
            var error = ReadTextDelimiters(context, 0, out var delimiters);
            if (error.Kind == FormulaValueKind.Error) return error;
            var option = TextOperand(context, 1, false).First;
            if (option.Kind == FormulaValueKind.Error) return option;
            if (!TryTextBoolean(option, out bool ignoreEmpty)) return InvalidTextArgument;

            var result = new StringBuilder();
            bool hasItem = false;
            int nextDelimiter = 0;
            foreach (var (value, _) in Values(context, 2, retainBlanks: !ignoreEmpty))
            {
                if (value.Kind == FormulaValueKind.Error) return value;
                if (!context.Charge()) return TextCalculationLimit;
                string item = FormulaText(value);
                if (ignoreEmpty && item.Length == 0) continue;
                string separator = hasItem ? delimiters[nextDelimiter] : "";
                if ((long)result.Length + separator.Length + item.Length > MaximumCellTextLength)
                    return InvalidTextArgument;
                result.Append(separator).Append(item);
                if (hasItem && ++nextDelimiter == delimiters.Length) nextDelimiter = 0;
                hasItem = true;
            }
            return FormulaValue.String(result.ToString());
        }

        private bool OmittedTextArgument(int index) => index >= Arguments.Count || Arguments[index] is Literal { IsOmitted: true };

        private ArrayResult TextOperand(Evaluation context, int index, bool arrays, FormulaValue fallback = default)
        {
            if (OmittedTextArgument(index)) return ArrayResult.One(fallback);
            return arrays ? Arguments[index].EvaluateArray(context) : ArrayResult.One(Arguments[index].Evaluate(context));
        }

        private FormulaValue ReadTextDelimiters(Evaluation context, int index, out string[] values)
        {
            values = [];
            if (OmittedTextArgument(index)) return default;
            var input = Arguments[index].EvaluateArray(context);
            if (input.Values is not { } items)
            {
                if (input.First.Kind == FormulaValueKind.Error) return input.First;
                values = [FormulaText(input.First)];
                return default;
            }
            values = new string[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                if (items[i].Kind == FormulaValueKind.Error) return items[i];
                values[i] = FormulaText(items[i]);
            }
            return default;
        }

        private static bool TryTextBoolean(FormulaValue value, out bool result)
        {
            if (value.TryNumber(out double number) && double.IsFinite(number))
            {
                result = number != 0;
                return true;
            }
            return bool.TryParse(value.Text, out result);
        }

        private static string FormulaText(FormulaValue value) => value.Display(culture: CultureInfo.InvariantCulture);

        // Zero means no delimiter at the current edge. A negative return signals the calculation budget.
        private static int MatchTextDelimiter(Evaluation context, string text, int edge, bool fromEnd, StringComparison comparison,
            string[] delimiters)
        {
            foreach (string delimiter in delimiters)
            {
                if (!context.Charge()) return -1;
                int start = fromEnd ? edge - delimiter.Length : edge;
                if (start < 0 || start > text.Length - delimiter.Length) continue;
                var candidate = text.AsSpan(start, delimiter.Length);
                bool analyzePair = comparison == StringComparison.OrdinalIgnoreCase &&
                    char.IsSurrogate(candidate[0]) && char.IsSurrogate(delimiter[0]);
                if (!analyzePair && !candidate[..1].Equals(delimiter.AsSpan(0, 1), comparison)) continue;
                if (!context.ChargeArray(delimiter.Length - 1)) return -1;
                if (candidate.Equals(delimiter.AsSpan(), comparison)) return delimiter.Length;
            }
            return 0;
        }
    }
}
