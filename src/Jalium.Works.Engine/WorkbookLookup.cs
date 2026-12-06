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
        internal bool ReturnsReference => Name is "INDEX" or "OFFSET" or "INDIRECT";

        private FormulaValue Lookup(Evaluation context)
        {
            var (minimum, maximum) = Name switch
            {
                "XLOOKUP" => (3, 6), "XMATCH" => (2, 4), "MATCH" or "LOOKUP" => (2, 3), _ => (3, 4)
            };
            if (Arguments.Count < minimum || Arguments.Count > maximum)
                return FormulaValue.Error("#VALUE!");
            var key = Arguments[0].Evaluate(context);
            if (key.Kind == FormulaValueKind.Error)
                return key;
            var reference = ResolveArea(Arguments[1], context);
            if (reference.Area is not { } area)
                return reference.Error;

            return Name switch
            {
                "VLOOKUP" or "HLOOKUP" => TableLookup(context, key, area),
                "LOOKUP" => ApproximateLookup(context, key, area),
                _ => VectorLookup(context, key, area)
            };
        }

        private FormulaValue VectorLookup(Evaluation context, FormulaValue key, CellArea source)
        {
            if (!source.IsVector)
                return FormulaValue.Error("#VALUE!");
            bool legacy = Name == "MATCH", returnsValue = Name == "XLOOKUP";
            var modeError = ReadInteger(context, returnsValue ? 4 : 2, legacy ? 1 : 0, out int matchMode, exact: true);
            if (modeError.Kind == FormulaValueKind.Error)
                return modeError;
            if (matchMode < -1 || matchMode > (legacy ? 1 : 2))
                return FormulaValue.Error("#VALUE!");

            int searchMode = 1;
            if (legacy)
            {
                if (matchMode == 0)
                    matchMode = key.Kind == FormulaValueKind.Text ? 2 : 0;
                else
                {
                    searchMode = matchMode > 0 ? 2 : -2;
                    matchMode = -matchMode;
                }
            }
            else
            {
                var searchError = ReadInteger(context, returnsValue ? 5 : 3, 1, out searchMode, exact: true);
                if (searchError.Kind == FormulaValueKind.Error)
                    return searchError;
            }

            CellArea result = default;
            if (returnsValue)
            {
                var target = ResolveArea(Arguments[2], context);
                if (target.Area is not { } targetArea)
                    return target.Error;
                if (source.Rows != targetArea.Rows || source.Columns != targetArea.Columns)
                    return FormulaValue.Error("#VALUE!");
                result = targetArea;
            }

            var hit = Search(context, key, source, source.Columns == 1, matchMode, searchMode, legacy);
            if (hit.Error.Kind == FormulaValueKind.Error)
                return hit.Error;
            if (hit.Index >= 0)
                return returnsValue ? ResolvedValue(result.VectorAt(context, hit.Index)) : FormulaValue.Numeric(hit.Index + 1);
            return returnsValue && IsPresent(3) ? Arguments[3].Evaluate(context) : FormulaValue.Error("#N/A");
        }

        private FormulaValue TableLookup(Evaluation context, FormulaValue key, CellArea source)
        {
            var indexError = ReadInteger(context, 2, 0, out int index);
            if (indexError.Kind == FormulaValueKind.Error) return indexError;
            bool vertical = Name == "VLOOKUP";
            if (index < 1) return FormulaValue.Error("#VALUE!");
            if (index > (vertical ? source.Columns : source.Rows)) return FormulaValue.Error("#REF!");
            var approximation = IsPresent(3) ? Arguments[3].Evaluate(context) : FormulaValue.Boolean(true);
            if (approximation.Kind == FormulaValueKind.Error) return approximation;
            if (!approximation.TryNumber(out var approximate)) return FormulaValue.Error("#VALUE!");

            int matchMode = approximate != 0 ? -1 : key.Kind == FormulaValueKind.Text ? 2 : 0;
            int searchMode = approximate != 0 ? 2 : 1;
            var hit = Search(context, key, source, vertical, matchMode, searchMode, lastExact: true);
            if (hit.Error.Kind == FormulaValueKind.Error) return hit.Error;
            return hit.Index < 0 ? FormulaValue.Error("#N/A") : ResolvedValue(vertical
                ? source.At(context, hit.Index, index - 1) : source.At(context, index - 1, hit.Index));
        }

        private FormulaValue ApproximateLookup(Evaluation context, FormulaValue key, CellArea source)
        {
            bool vertical = source.Rows >= source.Columns;
            if (IsPresent(2))
            {
                var target = ResolveArea(Arguments[2], context);
                if (target.Area is not { } result) return target.Error;
                if (!source.IsVector || !result.IsVector || source.Length != result.Length)
                    return FormulaValue.Error("#VALUE!");
                var position = Search(context, key, source, source.Columns == 1, -1, 2, lastExact: true);
                if (position.Error.Kind == FormulaValueKind.Error) return position.Error;
                return position.Index < 0 ? FormulaValue.Error("#N/A") : ResolvedValue(result.VectorAt(context, position.Index));
            }
            if (source.IsVector)
            {
                var position = Search(context, key, source, source.Columns == 1, -1, 2, lastExact: true);
                if (position.Error.Kind == FormulaValueKind.Error) return position.Error;
                return position.Index < 0 ? FormulaValue.Error("#N/A") : ResolvedValue(source.VectorAt(context, position.Index));
            }
            var hit = Search(context, key, source, vertical, -1, 2, lastExact: true);
            if (hit.Error.Kind == FormulaValueKind.Error) return hit.Error;
            return hit.Index < 0 ? FormulaValue.Error("#N/A") : ResolvedValue(vertical
                ? source.At(context, hit.Index, source.Columns - 1) : source.At(context, source.Rows - 1, hit.Index));
        }

        private bool HasArrayIndexInput => Name == "INDEX" && Arguments.Count is 2 or 3 &&
            Arguments[0] is not (Reference or RangeExpression or StructuredTableReference or NameReference or ReferenceUnion or
                SpillReference or Function { ReturnsReference: true });

        private ArrayResult IndexArray(Evaluation context, bool allowSpill)
        {
            var input = Arguments[0].EvaluateArray(context);
            if (input.Callable is not null) return ArrayResult.Failure("#VALUE!");
            if (ScalarError(input)) return input;
            var error = ReadIndexPosition(context, input.Rows, input.Columns, out int row, out int column);
            if (error.Kind == FormulaValueKind.Error) return ArrayResult.One(error);
            int rows = row == 0 ? input.Rows : 1;
            int columns = column == 0 ? input.Columns : 1;
            int top = Math.Max(row - 1, 0), left = Math.Max(column - 1, 0);
            return !allowSpill || rows == 1 && columns == 1
                ? ArrayResult.One(ResolvedValue(input.At(top, left)))
                : NewArray(context, rows, columns, (y, x) => ResolvedValue(input.At(top + y, left + x)));
        }

        private FormulaValue ReferenceValue(Evaluation context)
        {
            if (HasArrayIndexInput) return IndexArray(context, allowSpill: false).First;
            var result = ReferenceArea(context);
            return result.Area is not { } area ? result.Error : ResolvedValue(context.ScalarReference(area));
        }

        internal AreaResult ReferenceArea(Evaluation context)
        {
            if (Name == "INDIRECT")
                return IndirectArea(context);
            if (Name == "INDEX")
            {
                if (Arguments.Count is < 2 or > 4) return AreaResult.Failure("#VALUE!");
                var indexed = ResolveReferences(Arguments[0], context);
                if (indexed.AreaCount == 0)
                    return indexed.Value.Kind == FormulaValueKind.Error ? new(null, indexed.Value) : AreaResult.Failure("#VALUE!");
                var error = ReadInteger(context, 3, 1, out int index);
                if (error.Kind == FormulaValueKind.Error) return new(null, error);
                if (index < 1 || index > indexed.AreaCount) return AreaResult.Failure("#REF!");
                return IndexArea(context, indexed.Area ?? indexed.Union[index - 1]);
            }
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
            if (!style.TryNumber(out double a1) || a1 == 0) return AreaResult.Failure("#REF!");
            try
            {
                var input = new FormulaParser(text).Parse();
                if (input is not (Reference or RangeExpression or NameReference or StructuredTableReference))
                    return AreaResult.Failure("#REF!");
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
            if (expression is SpillReference spill) return spill.ArrayArea(context);
            if (expression is StructuredTableReference table)
                return table.Resolve(context);
            if (expression is Function { ReturnsReference: true } function && !context.TryBinding(function.Name, out _))
                return function.ReferenceArea(context);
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

        private static FormulaValue ResolvedValue(FormulaValue value) => value.Kind == FormulaValueKind.Blank ? FormulaValue.Numeric(0) : value;
    }

    private static LookupResult Search(Evaluation context, FormulaValue key, CellArea source, bool vertical,
        int matchMode, int searchMode, bool lastExact)
    {
        if (searchMode is not (-2 or -1 or 1 or 2) || (matchMode == 2 && searchMode is -2 or 2))
            return LookupResult.Failure("#VALUE!");
        int count = vertical ? source.Rows : source.Columns;
        if (searchMode is -2 or 2)
            return BinarySearch(key, count, index => source.At(context, vertical ? index : 0, vertical ? 0 : index),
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
            int first = searchMode > 0 ? 0 : count - scanned;
            int last = searchMode > 0 ? scanned - 1 : count - 1;
            var start = new CellAddress(source.Range.Top + (vertical ? first : 0), source.Range.Left + (vertical ? 0 : first));
            var end = new CellAddress(source.Range.Top + (vertical ? last : 0), source.Range.Left + (vertical ? 0 : last));
            context.TrackArea(new CellArea(new(start, end), source.Sheet));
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
