using System.Globalization;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private readonly record struct CellArea(CellRange Range, string? Sheet)
    {
        internal int Rows => Range.Bottom - Range.Top + 1;
        internal int Columns => Range.Right - Range.Left + 1;
        internal bool IsVector => Rows == 1 || Columns == 1;
        internal int Length => Math.Max(Rows, Columns);
        internal FormulaValue At(Evaluation context, int row, int column, bool track = true)
            => context.Cell(new CellAddress(Range.Top + row, Range.Left + column), Sheet, track);
        internal FormulaValue VectorAt(Evaluation context, int index)
            => Rows == 1 ? At(context, 0, index) : At(context, index, 0);
    }

    private readonly record struct AreaResult(CellArea? Area, FormulaValue Error)
    {
        internal static AreaResult Reference(CellArea area) => new(area, default);
        internal static AreaResult Failure(string code) => new(null, FormulaValue.Error(code));
    }

    private readonly record struct LookupResult(int Index, FormulaValue Error)
    {
        internal static LookupResult Hit(int index) => new(index, default);
        internal static LookupResult Missing => new(-1, default);
        internal static LookupResult Failure(string code) => new(-1, FormulaValue.Error(code));
    }

    private sealed partial record Function
    {
        internal static bool IsReferenceFunction(string name) => name is "INDEX" or "OFFSET" or "INDIRECT" or "XLOOKUP";
        internal bool ReturnsReference => IsReferenceFunction(Name);

        private bool IndexMayReturnArray => Name == "INDEX" && Arguments.Count is 2 or 3 &&
            (IndexUsesArrayInput || Arguments[0] is ComputedRange or ReferenceIntersection or Function { Name: "XLOOKUP" });

        private bool IndexUsesArrayInput => Arguments[0] is not (Reference or RangeExpression or ComputedRange or ReferenceIntersection or
            StructuredTableReference or NameReference or ReferenceUnion or SheetSpanReference or SpillReference or
            Function { ReturnsReference: true });

        private LookupOperand EvaluateIndex(Evaluation context, bool allowSpill)
        {
            if (Arguments.Count is < 2 or > 4) return LookupOperand.Failure("#VALUE!");
            var indexed = Arguments.Count < 4 && IndexUsesArrayInput
                ? new NameResolution(null, default, Arguments[0].EvaluateArray(context))
                : ResolveReferences(Arguments[0], context);
            if (indexed.AreaCount != 0)
            {
                var indexError = ReadInteger(context, 3, 1, out int index);
                if (indexError.Kind == FormulaValueKind.Error) return LookupOperand.Scalar(indexError);
                if (index < 1 || index > indexed.AreaCount) return LookupOperand.Failure("#REF!");
                var selected = IndexArea(context, indexed.Area ?? indexed.Union[index - 1]);
                return selected.Area is { } area ? LookupOperand.Reference(area) : LookupOperand.Scalar(selected.Error);
            }
            if (Arguments.Count == 4 || indexed.Result is not { Callable: null } input)
                return indexed.Value.Kind == FormulaValueKind.Error ? LookupOperand.Scalar(indexed.Value) : LookupOperand.Failure("#VALUE!");
            if (ScalarError(input)) return LookupOperand.Scalar(input.First);
            var error = ReadIndexPosition(context, input.Rows, input.Columns, out int row, out int column);
            if (error.Kind == FormulaValueKind.Error) return LookupOperand.Scalar(error);
            int rows = row == 0 ? input.Rows : 1;
            int columns = column == 0 ? input.Columns : 1;
            int top = Math.Max(row - 1, 0), left = Math.Max(column - 1, 0);
            return !allowSpill || rows == 1 && columns == 1
                ? LookupOperand.Scalar(ResolvedValue(input.At(top, left)))
                : new(null, NewArray(context, rows, columns, (y, x) => ResolvedValue(input.At(top + y, left + x))));
        }

        private FormulaValue ReferenceValue(Evaluation context)
        {
            var result = Name == "INDEX" ? EvaluateIndex(context, allowSpill: false).Resolved() : ResolveLookupOrReference(context);
            return result.Area is not { } area ? result.Value : ResolvedValue(context.ScalarReference(area));
        }

        private AreaResult IndirectOrOffsetArea(Evaluation context)
        {
            if (Name == "INDIRECT")
                return IndirectArea(context);
            if (Arguments.Count is < 3 or > 5)
                return AreaResult.Failure("#VALUE!");
            var reference = ResolveArea(Arguments[0], context);
            return reference.Area is { } area ? OffsetArea(context, area) : reference;
        }

        private AreaResult IndexArea(Evaluation context, CellArea area)
        {
            var error = ReadIndexPosition(context, area.Rows, area.Columns, out int row, out int column);
            return error.Kind == FormulaValueKind.Error ? new(null, error)
                : Subarea(area, Math.Max(row - 1, 0), Math.Max(column - 1, 0),
                    row == 0 ? area.Rows : 1, column == 0 ? area.Columns : 1);
        }

        private FormulaValue ReadIndexPosition(Evaluation context, int rows, int columns, out int row, out int column)
        {
            column = 0;
            var error = ReadInteger(context, 1, 0, out row);
            if (error.Kind == FormulaValueKind.Error) return error;
            error = ReadInteger(context, 2, 0, out column);
            if (error.Kind == FormulaValueKind.Error) return error;
            if (rows == 1 && columns > 1 && !IsPresent(2)) (row, column) = (1, row);
            return row < 0 || column < 0 || row > rows || column > columns ? FormulaValue.Error("#REF!") : default;
        }

        private AreaResult OffsetArea(Evaluation context, CellArea area)
        {
            var error = ReadInteger(context, 1, 0, out int row);
            if (error.Kind == FormulaValueKind.Error) return new(null, error);
            error = ReadInteger(context, 2, 0, out int column);
            if (error.Kind == FormulaValueKind.Error) return new(null, error);
            error = ReadInteger(context, 3, area.Rows, out int height);
            if (error.Kind == FormulaValueKind.Error) return new(null, error);
            error = ReadInteger(context, 4, area.Columns, out int width);
            if (error.Kind == FormulaValueKind.Error) return new(null, error);
            return Subarea(area, row, column, height, width);
        }

        private AreaResult IndirectArea(Evaluation context)
        {
            if (Arguments.Count is < 1 or > 2) return AreaResult.Failure("#VALUE!");
            var value = Arguments[0].Evaluate(context);
            if (value.Kind == FormulaValueKind.Error) return new(null, value);
            if (value.Kind != FormulaValueKind.Text || value.Text is not { Length: > 0 and <= 1024 } text)
                return AreaResult.Failure("#REF!");
            var style = IsPresent(1) ? Arguments[1].Evaluate(context) : FormulaValue.Boolean(true);
            if (style.Kind == FormulaValueKind.Error) return new(null, style);
            if (!style.TryNumber(out double a1)) return AreaResult.Failure("#REF!");
            if (a1 == 0 && TryR1C1Area(text, context.Address ?? new CellAddress(0, 0), out var r1c1))
                return !WorkbookExternalLinks.TryQualifier(r1c1.Sheet, out _, out _) && context.HasSheet(r1c1.Sheet)
                    ? AreaResult.Reference(r1c1) : AreaResult.Failure("#REF!");
            try
            {
                var input = new FormulaParser(text).Parse();
                if (input is not (Reference or RangeExpression or NameReference or StructuredTableReference))
                    return AreaResult.Failure("#REF!");
                if (a1 == 0 && input is Reference or RangeExpression) return AreaResult.Failure("#REF!");
                // External workbooks are always closed in this evaluator, as in Excel's INDIRECT semantics.
                if (input is Reference externalCell && WorkbookExternalLinks.TryQualifier(externalCell.Sheet, out _, out _) ||
                    input is RangeExpression externalRange && WorkbookExternalLinks.TryQualifier(externalRange.Sheet, out _, out _))
                    return AreaResult.Failure("#REF!");
                var reference = ResolveArea(input, context);
                return reference.Area is null && reference.Error.Text is "#NAME?" or "#VALUE!" ? AreaResult.Failure("#REF!") : reference;
            }
            catch (FormulaSyntaxException) { return AreaResult.Failure("#REF!"); }
        }

        private static AreaResult Subarea(CellArea area, int row, int column, int height, int width)
        {
            if (height < 1 || width < 1) return AreaResult.Failure("#REF!");
            long top = (long)area.Range.Top + row, left = (long)area.Range.Left + column;
            long bottom = top + height - 1, right = left + width - 1;
            return top < 0 || left < 0 || bottom >= CellAddress.RowCount || right >= CellAddress.ColumnCount
                ? AreaResult.Failure("#REF!") : AreaResult.Reference(new CellArea(
                    new CellRange(new CellAddress((int)top, (int)left), new CellAddress((int)bottom, (int)right)), area.Sheet));
        }

        internal static AreaResult ResolveArea(Expression expression, Evaluation context)
        {
            if (expression is SpillReference or ReferenceIntersection) return expression.ArrayArea(context);
            if (expression is StructuredTableReference table)
                return table.Resolve(context);
            if (expression is ComputedRange computed)
                return computed.Resolve(context);
            if (expression is Function { ReturnsReference: true } function && !context.TryBinding(function.Name, out _))
            {
                var selected = function.ResolveLookupOrReference(context);
                return selected.Area is { } reference ? AreaResult.Reference(reference) :
                    selected.Value.Kind == FormulaValueKind.Error ? new(null, selected.Value) : AreaResult.Failure("#VALUE!");
            }
            if (expression is NameReference named)
            {
                var reference = context.ResolveName(named.Name, named.Sheet);
                return reference.Area is { } namedArea ? AreaResult.Reference(namedArea)
                    : reference.Value.Kind == FormulaValueKind.Error ? new(null, reference.Value) : AreaResult.Failure("#VALUE!");
            }
            CellArea? candidate = expression switch
            {
                Reference reference => reference.AreaAt(context.Address),
                RangeExpression range => range.AreaAt(context.Address),
                _ => null
            };
            if (candidate is { } area)
                return context.HasSheet(area.Sheet) ? AreaResult.Reference(area) : AreaResult.Failure("#REF!");
            var value = expression.Evaluate(context);
            return value.Kind == FormulaValueKind.Error ? new(null, value) : AreaResult.Failure("#VALUE!");
        }

        private bool IsPresent(int index) => index < Arguments.Count && Arguments[index] is not Literal { Value.Kind: FormulaValueKind.Blank };

        private FormulaValue ReadInteger(Evaluation context, int index, int fallback, out int value, bool exact = false)
        {
            value = fallback;
            if (!IsPresent(index)) return default;
            var input = Arguments[index].Evaluate(context);
            if (input.Kind == FormulaValueKind.Error) return input;
            if (!input.TryNumber(out double number) || !double.IsFinite(number) || number < int.MinValue || number > int.MaxValue ||
                (exact && Math.Truncate(number) != number))
                return FormulaValue.Error("#VALUE!");
            value = (int)number;
            return default;
        }

        internal static FormulaValue ResolvedValue(FormulaValue value) => value.Kind == FormulaValueKind.Blank ? FormulaValue.Numeric(0) : value;
    }

    private static LookupResult Search(Evaluation context, FormulaValue key, LookupOperand source, bool vertical,
        int matchMode, int searchMode, bool lastExact)
    {
        if (searchMode is not (-2 or -1 or 1 or 2) || (matchMode == 2 && searchMode is -2 or 2))
            return LookupResult.Failure("#VALUE!");
        int count = vertical ? source.Rows : source.Columns;
        if (searchMode is -2 or 2)
            return BinarySearch(key, count, index => context.Charge()
                ? source.At(context, vertical ? index : 0, vertical ? 0 : index) : FormulaValue.Error("#LIMIT!"),
                matchMode, searchMode > 0, lastExact);
        if (count > RangeBudget)
            return LookupResult.Failure("#LIMIT!");

        var pattern = matchMode == 2 && key.Kind == FormulaValueKind.Text ? ParseWildcard(key.Text ?? "") : null;
        int best = -1;
        FormulaValue bestValue = default;
        int scanned = 0;
        try
        {
            while (scanned < count)
            {
                if (!context.Charge()) return LookupResult.Failure("#LIMIT!");
                int index = searchMode > 0 ? scanned : count - scanned - 1;
                scanned++;
                var candidate = source.At(context, vertical ? index : 0, vertical ? 0 : index, track: false);
                if (IsBlockingError(candidate)) return LookupResult.Failure(candidate.Text!);
                if (candidate.Kind != key.Kind || candidate.Kind == FormulaValueKind.Error) continue;
                if (pattern is not null)
                {
                    bool? matches = MatchesWildcard(context, pattern, candidate.Text ?? "");
                    if (matches is null) return LookupResult.Failure("#LIMIT!");
                    if (matches.Value) return LookupResult.Hit(index);
                    continue;
                }
                int compare = CompareLookup(candidate, key);
                if (compare == 0) return LookupResult.Hit(index);
                if ((matchMode < 0 && compare < 0 && (best < 0 || CompareLookup(candidate, bestValue) > 0)) ||
                    (matchMode == 1 && compare > 0 && (best < 0 || CompareLookup(candidate, bestValue) < 0)))
                {
                    best = index;
                    bestValue = candidate;
                }
            }
            return LookupResult.Hit(best);
        }
        finally
        {
            if (source.Area is { } area && scanned > 0)
            {
                int first = searchMode > 0 ? 0 : count - scanned;
                int last = searchMode > 0 ? scanned - 1 : count - 1;
                var start = new CellAddress(area.Range.Top + (vertical ? first : 0), area.Range.Left + (vertical ? 0 : first));
                var end = new CellAddress(area.Range.Top + (vertical ? last : 0), area.Range.Left + (vertical ? 0 : last));
                context.TrackArea(new CellArea(new(start, end), area.Sheet));
            }
        }
    }

    private static LookupResult BinarySearch(FormulaValue key, int count, Func<int, FormulaValue> read, int matchMode,
        bool ascending, bool lastExact)
    {
        int low = 0, high = count - 1, exact = -1;
        int before = -1, after = -1;
        while (low <= high)
        {
            int middle = low + (high - low) / 2;
            var value = read(middle);
            if (IsBlockingError(value)) return LookupResult.Failure(value.Text!);
            int compare = CompareLookup(value, key);
            int ordered = ascending ? compare : -compare;
            if (ordered == 0)
            {
                if (!lastExact) return LookupResult.Hit(middle);
                exact = middle;
                low = middle + 1;
            }
            else if (ordered < 0)
            {
                if (value.Kind == key.Kind) before = middle;
                low = middle + 1;
            }
            else
            {
                if (value.Kind == key.Kind) after = middle;
                high = middle - 1;
            }
        }
        if (exact >= 0) return LookupResult.Hit(exact);
        return matchMode switch
        {
            -1 => LookupResult.Hit(ascending ? before : after),
            1 => LookupResult.Hit(ascending ? after : before),
            _ => LookupResult.Missing
        };
    }

    private static bool IsBlockingError(FormulaValue value) => value.Kind == FormulaValueKind.Error && value.Text is "#CYCLE!" or "#LIMIT!" or "#REF!";

    private static int CompareLookup(FormulaValue left, FormulaValue right) => left.Kind != right.Kind
        ? left.Kind.CompareTo(right.Kind)
        : left.Kind == FormulaValueKind.Text ? string.Compare(left.Text, right.Text, StringComparison.OrdinalIgnoreCase)
        : left.Number.CompareTo(right.Number);

    private enum WildcardKind { Literal, Single, Multiple }
    private readonly record struct WildcardAtom(WildcardKind Kind, char Character = default);

    private static List<WildcardAtom> ParseWildcard(string text)
    {
        var result = new List<WildcardAtom>(text.Length);
        for (int index = 0; index < text.Length; index++)
        {
            char character = text[index];
            if (character == '~' && index + 1 < text.Length && text[index + 1] is '*' or '?' or '~')
                result.Add(new(WildcardKind.Literal, char.ToUpperInvariant(text[++index])));
            else if (character == '*')
            {
                if (result.Count == 0 || result[^1].Kind != WildcardKind.Multiple)
                    result.Add(new(WildcardKind.Multiple));
            }
            else if (character == '?') result.Add(new(WildcardKind.Single));
            else result.Add(new(WildcardKind.Literal, char.ToUpperInvariant(character)));
        }
        return result;
    }

    internal static Predicate<string> WildcardMatcher(string pattern)
    {
        var compiled = ParseWildcard(pattern);
        return text => MatchesWildcard(null, compiled, text) == true;
    }

    private static bool? MatchesWildcard(Evaluation? context, List<WildcardAtom> pattern, string text)
    {
        int entry = 0, offset = 0, star = -1, restart = 0;
        while (offset < text.Length)
        {
            if (context?.Charge() == false) return null;
            if (entry < pattern.Count && pattern[entry].Kind == WildcardKind.Multiple)
            {
                star = entry++;
                restart = offset;
            }
            else if (entry < pattern.Count && (pattern[entry].Kind == WildcardKind.Single ||
                pattern[entry].Character == char.ToUpperInvariant(text[offset])))
            {
                entry++;
                offset++;
            }
            else if (star >= 0)
            {
                entry = star + 1;
                offset = ++restart;
            }
            else return false;
        }
        return entry == pattern.Count || entry + 1 == pattern.Count && pattern[entry].Kind == WildcardKind.Multiple;
    }
}
