using System.Text;
using System.Text.RegularExpressions;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial record Function
    {
        private bool IsRegexFunction => Name is "REGEXTEST" or "REGEXEXTRACT" or "REGEXREPLACE";

        // Keep scalar calls out of the workbook-wide array planner.
        private bool RegexMaySpill =>
            Name == "REGEXEXTRACT" && !OmittedTextArgument(2) && Arguments[2] is not Literal { Value.Kind: FormulaValueKind.Number, Value.Number: 0 } ||
            Arguments.Count > 0 && (Arguments[0].MayReturnArray || Arguments[0] is RangeExpression or ComputedRange or
                StructuredTableReference or NameReference or Function { ReturnsReference: true });

        // Accept a bounded common subset. Never fall back to a backtracking engine for imported patterns.
        private ArrayResult RegexText(Evaluation context)
        {
            bool replace = Name == "REGEXREPLACE", extract = Name == "REGEXEXTRACT";
            int caseIndex = replace ? 4 : extract ? 3 : 2;
            if (Arguments.Count > caseIndex + 1 || OmittedTextArgument(0) || OmittedTextArgument(1) ||
                replace && OmittedTextArgument(2)) return ArrayResult.One(InvalidTextArgument);
            var source = Arguments[0].EvaluateArray(context);
            if (ScalarError(source)) return source;
            var options = new FormulaValue[caseIndex + 1];
            for (int index = 1; index <= caseIndex; index++)
            {
                var option = TextOperand(context, index, arrays: true);
                if (option.Rows != 1 || option.Columns != 1) return ArrayResult.One(InvalidTextArgument);
                if (ScalarError(option)) return option;
                options[index] = option.First;
            }
            if (!options[caseIndex].TryNumber(out double insensitive) || insensitive is not (0 or 1))
                return ArrayResult.One(InvalidTextArgument);
            double mode = 0;
            if ((replace || extract) && (!options[caseIndex - 1].TryNumber(out mode) ||
                !double.IsInteger(mode) || Math.Abs(mode) > int.MaxValue || extract && mode is not (0 or 1 or 2)))
                return ArrayResult.One(InvalidTextArgument);
            string pattern = FormulaText(options[1]);
            string replacement = replace ? FormulaText(options[2]) : "";
            if (pattern.Length > 1024 || replacement.Length > MaximumCellTextLength ||
                !context.ChargeArray(pattern.Length + replacement.Length)) return ArrayResult.One(TextCalculationLimit);

            try
            {
                var flags = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
                if (insensitive == 1) flags |= RegexOptions.IgnoreCase;
                var regex = new Regex(pattern, flags, TimeSpan.FromMilliseconds(100));
                if (source.Rows == 1 && source.Columns == 1) return Apply(source.First, true);
                if (extract && mode != 0) return ArrayResult.One(InvalidTextArgument);
                return NewArray(context, source.Rows, source.Columns, (row, column) => Apply(source.At(row, column), false).First);

                ArrayResult Apply(FormulaValue value, bool spill)
                {
                    if (value.Kind == FormulaValueKind.Error) return ArrayResult.One(value);
                    string text = FormulaText(value);
                    if (text.Length > MaximumCellTextLength || !context.ChargeArray(1 + text.Length))
                        return ArrayResult.One(TextCalculationLimit);
                    if (!extract && !replace) return ArrayResult.One(FormulaValue.Boolean(regex.IsMatch(text)));
                    var first = regex.Match(text);
                    if (replace) return ArrayResult.One(ReplaceMatches(context, text, first, replacement, (int)mode));
                    if (!first.Success) return ArrayResult.One(TextNotAvailable);
                    if (!spill || mode == 0) return ArrayResult.One(MatchedText(first));
                    if (mode == 2)
                    {
                        int count = first.Groups.Count - 1;
                        if (count == 0) return ArrayResult.One(TextNotAvailable);
                        return NewArray(context, 1, count, (_, column) =>
                        {
                            var group = first.Groups[column + 1];
                            return context.ChargeArray(group.Length) ? MatchedText(group) : TextCalculationLimit;
                        });
                    }
                    var matches = new List<FormulaValue>();
                    for (var match = first; match.Success; match = match.NextMatch())
                    {
                        if (!context.Charge() || matches.Count >= CellAddress.ColumnCount)
                            return ArrayResult.One(TextCalculationLimit);
                        matches.Add(MatchedText(match));
                    }
                    return ArrayResult.Grid(1, matches.Count, matches.ToArray());
                }
            }
            catch (RegexMatchTimeoutException) { return ArrayResult.One(TextCalculationLimit); }
            catch (NotSupportedException) { return ArrayResult.One(InvalidTextArgument); }
            catch (ArgumentException) { return ArrayResult.One(InvalidTextArgument); }
        }

        private static FormulaValue MatchedText(Group match) =>
            SplitsSurrogate(match) ? InvalidTextArgument : FormulaValue.String(match.Value);

        private static bool SplitsSurrogate(Group match) => match.Length > 0 &&
            (char.IsLowSurrogate(match.ValueSpan[0]) || char.IsHighSurrogate(match.ValueSpan[^1]));

        private static FormulaValue ReplaceMatches(Evaluation context, string text, Match first, string replacement, int occurrence)
        {
            if (!first.Success) return FormulaValue.String(text);
            if (occurrence < 0)
            {
                int count = 0;
                for (var current = first; current.Success; current = current.NextMatch())
                {
                    if (!context.Charge()) return TextCalculationLimit;
                    count++;
                }
                occurrence += count + 1;
                if (occurrence <= 0) return FormulaValue.String(text);
            }

            int number = 0, copied = 0;
            var result = new StringBuilder(text.Length);
            for (var match = first; match.Success; match = match.NextMatch())
            {
                if (!context.Charge()) return TextCalculationLimit;
                if (occurrence != 0 && ++number != occurrence) continue;
                if (SplitsSurrogate(match) || match.Index < text.Length && char.IsLowSurrogate(text[match.Index]))
                    return InvalidTextArgument;
                if (!Append(text.AsSpan(copied, match.Index - copied)) || !context.ChargeArray(replacement.Length))
                    return TextCalculationLimit;
                // Expand only numbered captures and literal dollars, without allocating an unbounded Match.Result.
                for (int index = 0; index < replacement.Length; index++)
                {
                    if (replacement[index] == '$' && index + 1 < replacement.Length)
                    {
                        if (char.IsAsciiDigit(replacement[index + 1]))
                        {
                            int capture = replacement[++index] - '0';
                            while (index + 1 < replacement.Length && char.IsAsciiDigit(replacement[index + 1]))
                            {
                                if (capture >= match.Groups.Count) return InvalidTextArgument;
                                capture = capture * 10 + replacement[++index] - '0';
                            }
                            if (capture >= match.Groups.Count || SplitsSurrogate(match.Groups[capture])) return InvalidTextArgument;
                            if (!Append(match.Groups[capture].ValueSpan)) return TextCalculationLimit;
                            continue;
                        }
                        if (replacement[index + 1] == '$') index++;
                    }
                    if (result.Length >= MaximumCellTextLength) return TextCalculationLimit;
                    result.Append(replacement[index]);
                }
                copied = match.Index + match.Length;
                if (occurrence != 0) break;
            }
            return Append(text.AsSpan(copied)) ? FormulaValue.String(result.ToString()) : TextCalculationLimit;

            bool Append(ReadOnlySpan<char> value)
            {
                if (value.Length > MaximumCellTextLength - result.Length) return false;
                result.Append(value);
                return true;
            }
        }
    }
}
