using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

internal sealed record WorksheetQuickFillInference(ImmutableArray<WorksheetQuickFillPattern> Patterns, bool Exhausted);

internal sealed record WorksheetQuickFillPattern(string Description, Func<ImmutableArray<string?>, string?> Apply);

internal static class WorksheetQuickFillRules
{
    private const int MaximumExtracts = 4;
    private const int MaximumSeparatorElements = 6;
    private const int MaximumPatterns = 2_048;
    private const int WorkBudget = 600_000;
    private static readonly LetterCase[] Cases = [LetterCase.AsWritten, LetterCase.Upper, LetterCase.Lower, LetterCase.Title];

    internal static WorksheetQuickFillInference Infer(ImmutableArray<ImmutableArray<string?>> inputs, ImmutableArray<string> outputs,
        ImmutableArray<int> sourceColumns, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (inputs.IsDefaultOrEmpty || outputs.IsDefaultOrEmpty || inputs.Length != outputs.Length || sourceColumns.IsDefaultOrEmpty ||
            inputs.Any(row => row.IsDefault || row.Length != sourceColumns.Length))
            return new([], false);

        try
        {
            return new Inference(inputs, outputs, sourceColumns, cancellationToken).FindPatterns();
        }
        catch (InferenceLimitException)
        {
            return new([], true);
        }
    }

    private sealed class Inference(ImmutableArray<ImmutableArray<string?>> inputs, ImmutableArray<string> outputs,
        ImmutableArray<int> sourceColumns, CancellationToken cancellationToken)
    {
        private readonly List<AtomFamily> _families = [];
        private readonly Dictionary<ImmutableArray<string>, AtomFamily> _equivalent = new(TrainingValueComparer.Instance);
        private readonly Dictionary<char, List<AtomFamily>> _byInitial = [];
        private readonly List<AtomFamily> _emptyFirstValue = [];
        private readonly ImmutableArray<WorksheetQuickFillPattern>.Builder _patterns = ImmutableArray.CreateBuilder<WorksheetQuickFillPattern>();
        private readonly Piece[] _pieces = new Piece[MaximumExtracts];
        private readonly bool[][] _boundaries = outputs.Select(Boundaries).ToArray();
        private int _budget = WorkBudget;
        private int _bestLiteralLength = int.MaxValue;

        internal WorksheetQuickFillInference FindPatterns()
        {
            for (int column = 0; column < sourceColumns.Length; column++)
            {
                if (inputs.Any(row => string.IsNullOrEmpty(row[column]))) continue;
                var examples = inputs.Select(row => new TextElements(row[column]!)).ToArray();
                var atom = new Atom(column);
                AddSlices(atom, examples);
                var separators = new SortedSet<string>(StringComparer.Ordinal);
                bool whitespace = false;
                foreach (var example in examples)
                {
                    whitespace |= example.Value.Any(char.IsWhiteSpace);
                    DiscoverSeparators(example, separators);
                }
                if (whitespace) AddTokens(atom, examples, null);
                foreach (string separator in separators) AddTokens(atom, examples, separator);
            }

            foreach (var family in _families)
            {
                var first = family.Values[0];
                if (first.Length == 0) _emptyFirstValue.Add(family);
                else
                {
                    char initial = first[0];
                    if (!_byInitial.TryGetValue(initial, out var group)) _byInitial.Add(initial, group = []);
                    group.Add(family);
                }
            }
            if (_families.Count != 0)
            {
                var positions = new int[outputs.Length];
                for (int components = 1; components <= MaximumExtracts; components++)
                {
                    Search(positions, 0, components, 0, collect: false);
                    if (_bestLiteralLength == int.MaxValue) continue;
                    Search(positions, 0, components, 0, collect: true);
                    break;
                }
            }
            return new(_patterns.ToImmutable(), false);
        }

        private void DiscoverSeparators(TextElements text, SortedSet<string> separators)
        {
            int index = 0;
            while (index < text.Starts.Length)
            {
                Spend();
                if (!IsSeparator(text.Value, text.Starts[index]))
                {
                    index++;
                    continue;
                }
                int start = index++;
                while (index < text.Starts.Length && IsSeparator(text.Value, text.Starts[index]))
                {
                    Spend();
                    index++;
                }
                for (int first = start; first < index; first++)
                    for (int end = first + 1; end <= Math.Min(index, first + MaximumSeparatorElements); end++)
                    {
                        Spend();
                        separators.Add(text.Value[text.Starts[first]..text.Boundary(end)]);
                    }
            }
        }

        private void AddTokens(Atom atom, TextElements[] inputs, string? separator)
        {
            var split = inputs.Select(input =>
            {
                Spend(1 + input.Value.Length / 32);
                return input.Split(separator).Select(token => new TextElements(token)).ToArray();
            }).ToArray();
            int maximum = split.Min(tokens => tokens.Length);
            for (int offset = 0; offset < maximum; offset++)
            {
                AddSlices(atom with { Separator = separator, Token = offset }, split.Select(tokens => tokens[offset]).ToArray());
                AddSlices(atom with { Separator = separator, Token = offset, ReverseToken = true }, split.Select(tokens => tokens[^(offset + 1)]).ToArray());
            }
        }

        private void AddSlices(Atom atom, TextElements[] examples)
        {
            AddMatchingCases(atom, [.. examples.Select(text => text.Value)]);
            int maximum = examples.Min(text => text.Starts.Length);
            for (int length = 1; length <= maximum; length++)
            {
                Spend(1 + (long)length * examples.Length / 32);
                AddMatchingCases(atom with { Length = length }, [.. examples.Select(text => text.Take(length, reverse: false))]);
                AddMatchingCases(atom with { Length = length, ReverseSlice = true }, [.. examples.Select(text => text.Take(length, reverse: true))]);
            }
        }

        private void AddMatchingCases(Atom atom, ImmutableArray<string> raw)
        {
            if (raw.All(value => value.Length == 0)) return;
            bool hasLetters = raw.Any(value =>
            {
                Spend(1 + value.Length / 32);
                return value.ToUpperInvariant() != value.ToLowerInvariant();
            });
            foreach (var style in Cases)
            {
                if (style != LetterCase.AsWritten && !hasLetters) break;
                var values = ImmutableArray.CreateBuilder<string>(raw.Length);
                for (int row = 0; row < raw.Length; row++)
                {
                    Spend(1 + (raw[row].Length + (long)outputs[row].Length) / 32);
                    string value = ChangeCase(raw[row], style);
                    if (!outputs[row].Contains(value, StringComparison.Ordinal)) break;
                    values.Add(value);
                }
                if (values.Count != raw.Length) continue;
                var vector = values.MoveToImmutable();
                if (!_equivalent.TryGetValue(vector, out var family))
                {
                    family = new(vector);
                    _equivalent.Add(vector, family);
                    _families.Add(family);
                }
                family.Atoms.Add(atom with { Style = style });
            }
        }

        // Rank matching rules by source fragments, then by the amount of hard-coded text.
        // Evaluate every rule in the best tier against the whole destination range.
        private void Search(int[] positions, int count, int components, int literalLength, bool collect)
        {
            if ((!collect && _bestLiteralLength == 0) || literalLength > _bestLiteralLength) return;
            int common = CommonLiteral(positions);
            string first = outputs[0];
            if (count == components)
            {
                int cost = literalLength + common;
                if (cost > _bestLiteralLength) return;
                for (int row = 0; row < outputs.Length; row++)
                    if (outputs[row].Length - positions[row] != common) return;
                if (collect) Expand(count, first[positions[0]..]);
                else _bestLiteralLength = cost;
                return;
            }

            var next = new int[positions.Length];
            for (int length = 0; length <= common && length <= _bestLiteralLength - literalLength; length++)
            {
                Spend(positions.Length);
                int firstPosition = positions[0] + length;
                var group = firstPosition < first.Length ? _byInitial.GetValueOrDefault(first[firstPosition]) : null;
                if (group is null && _emptyFirstValue.Count == 0 || !AtBoundaries(length)) continue;
                Spend(1 + length / 32);
                string literal = first[positions[0]..firstPosition];
                if (group is not null) TryAtoms(group, length, literal);
                TryAtoms(_emptyFirstValue, length, literal);
            }

            bool AtBoundaries(int offset)
            {
                for (int row = 0; row < positions.Length; row++)
                    if (!_boundaries[row][positions[row] + offset]) return false;
                return true;
            }

            void TryAtoms(List<AtomFamily> families, int offset, string literal)
            {
                foreach (var family in families)
                {
                    bool matches = true;
                    for (int row = 0; row < positions.Length; row++)
                    {
                        string value = family.Values[row];
                        int position = positions[row] + offset;
                        int end = position + value.Length;
                        Spend(1 + value.Length / 32);
                        if (end > outputs[row].Length || !_boundaries[row][end] ||
                            !outputs[row].AsSpan(position, value.Length).SequenceEqual(value.AsSpan()))
                        {
                            matches = false;
                            break;
                        }
                        next[row] = end;
                    }
                    if (!matches) continue;
                    _pieces[count] = new(literal, family);
                    Search(next, count + 1, components, literalLength + offset, collect);
                    if (!collect && _bestLiteralLength == 0) return;
                }
            }
        }

        private int CommonLiteral(int[] positions)
        {
            int length = outputs[0].Length - positions[0];
            for (int row = 1; row < positions.Length && length > 0; row++)
            {
                int limit = Math.Min(length, outputs[row].Length - positions[row]);
                var left = outputs[0].AsSpan(positions[0], limit);
                var right = outputs[row].AsSpan(positions[row], limit);
                Spend(1 + limit / 32);
                length = 0;
                while (length < limit && left[length] == right[length]) length++;
            }
            return length;
        }

        private void Expand(int count, string trailing)
        {
            var terms = new Term[count];
            Choose(0);

            void Choose(int index)
            {
                Spend();
                if (index == count)
                {
                    if (_patterns.Count == MaximumPatterns) throw new InferenceLimitException();
                    var captured = terms.ToImmutableArray();
                    _patterns.Add(new(Describe(captured, trailing, sourceColumns), row => Evaluate(captured, trailing, row)));
                    return;
                }
                var piece = _pieces[index];
                Spend(1 + piece.Literal.Length / 32);
                foreach (var atom in piece.Family.Atoms)
                {
                    terms[index] = new(piece.Literal, atom);
                    Choose(index + 1);
                }
            }
        }

        private void Spend(long cost = 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cost > _budget) throw new InferenceLimitException();
            _budget -= (int)cost;
        }
    }

    private static bool[] Boundaries(string value)
    {
        var result = new bool[value.Length + 1];
        foreach (int start in StringInfo.ParseCombiningCharacters(value)) result[start] = true;
        result[^1] = true;
        return result;
    }

    private static bool IsSeparator(string text, int start) =>
        Rune.TryGetRuneAt(text, start, out var rune) && (Rune.IsWhiteSpace(rune) ||
            Rune.GetUnicodeCategory(rune) is UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or
            UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation or
            UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.OtherPunctuation or UnicodeCategory.MathSymbol or
            UnicodeCategory.CurrencySymbol or UnicodeCategory.ModifierSymbol or UnicodeCategory.OtherSymbol);

    private static string ChangeCase(string value, LetterCase style) => style switch
    {
        LetterCase.Upper => value.ToUpperInvariant(),
        LetterCase.Lower => value.ToLowerInvariant(),
        LetterCase.Title => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(value.ToLowerInvariant()),
        _ => value
    };

    private static string? Evaluate(ImmutableArray<Term> terms, string trailing, ImmutableArray<string?> row)
    {
        var result = new StringBuilder();
        foreach (var term in terms)
        {
            if (term.Atom.Apply(row) is not { } text) return null;
            result.Append(term.Literal).Append(text);
        }
        return result.Append(trailing).ToString();
    }

    private static string Describe(ImmutableArray<Term> terms, string trailing, ImmutableArray<int> columns)
    {
        var parts = new List<string>();
        foreach (var term in terms)
        {
            AddLiteral(term.Literal);
            parts.Add(term.Atom.Describe(columns[term.Atom.Column]));
        }
        AddLiteral(trailing);
        return string.Join(" + ", parts);

        void AddLiteral(string text)
        {
            if (text.Length > 0) parts.Add(DisplayLiteral(text));
        }
    }

    private static string DisplayLiteral(string text)
    {
        var elements = new TextElements(text);
        var sample = elements.Starts.Length > 12 ? elements.Take(12, reverse: false) + "…" : text;
        return "“" + sample.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal).Replace(" ", "\u00b7", StringComparison.Ordinal) + "”";
    }

    private sealed class TextElements(string value)
    {
        private int[]? _starts;
        internal string Value { get; } = value;
        internal int[] Starts => _starts ??= StringInfo.ParseCombiningCharacters(Value);
        internal int Boundary(int index) => index == Starts.Length ? Value.Length : Starts[index];

        internal string Take(int count, bool reverse) =>
            reverse ? Value[Boundary(Starts.Length - count)..] : Value[..Boundary(count)];

        internal string[] Split(string? separator)
        {
            if (separator is null) return Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var tokens = new List<string>();
            int start = 0, search = 0;
            int found;
            while ((found = Value.IndexOf(separator, search, StringComparison.Ordinal)) >= 0)
            {
                int end = found + separator.Length;
                if (Array.BinarySearch(Starts, found) >= 0 && (end == Value.Length || Array.BinarySearch(Starts, end) >= 0))
                {
                    tokens.Add(Value[start..found]);
                    start = search = end;
                }
                else search = found + 1;
            }
            tokens.Add(Value[start..]);
            return tokens.ToArray();
        }
    }

    private readonly record struct Atom(int Column, string? Separator = null, int Token = -1, bool ReverseToken = false,
        int Length = 0, bool ReverseSlice = false, LetterCase Style = LetterCase.AsWritten)
    {
        internal string? Apply(ImmutableArray<string?> cells)
        {
            if ((uint)Column >= (uint)cells.Length || string.IsNullOrEmpty(cells[Column])) return null;
            string value = cells[Column]!;
            if (Token >= 0)
            {
                var tokens = new TextElements(value).Split(Separator);
                if (Token >= tokens.Length) return null;
                value = tokens[ReverseToken ? tokens.Length - 1 - Token : Token];
            }
            if (Length > 0)
            {
                var elements = new TextElements(value);
                if (Length > elements.Starts.Length) return null;
                value = elements.Take(Length, ReverseSlice);
            }
            return ChangeCase(value, Style);
        }

        internal string Describe(int sourceColumn)
        {
            string name = $"{CellAddress.ColumnLabel(sourceColumn)} 列";
            if (Token >= 0)
                name += $"按{(Separator is null ? "空白" : DisplayLiteral(Separator))}分列后{(ReverseToken ? "倒数" : "第")} {Token + 1} 段";
            if (Length > 0) name += $"的{(ReverseSlice ? "末" : "前")} {Length} 个字符";
            if (Length == 0 && Token < 0) name += "全文";
            return Style switch
            {
                LetterCase.Upper => name + "转大写",
                LetterCase.Lower => name + "转小写",
                LetterCase.Title => name + "转标题大小写",
                _ => name
            };
        }
    }

    private enum LetterCase { AsWritten, Upper, Lower, Title }
    private readonly record struct Term(string Literal, Atom Atom);
    private readonly record struct Piece(string Literal, AtomFamily Family);

    private sealed class AtomFamily(ImmutableArray<string> values)
    {
        internal ImmutableArray<string> Values { get; } = values;
        internal List<Atom> Atoms { get; } = [];
    }

    private sealed class TrainingValueComparer : IEqualityComparer<ImmutableArray<string>>
    {
        internal static readonly TrainingValueComparer Instance = new();
        public bool Equals(ImmutableArray<string> x, ImmutableArray<string> y) => x.AsSpan().SequenceEqual(y.AsSpan());

        public int GetHashCode(ImmutableArray<string> values)
        {
            var hash = new HashCode();
            foreach (string value in values) hash.Add(value, StringComparer.Ordinal);
            return hash.ToHashCode();
        }
    }

    private sealed class InferenceLimitException : Exception { }
}
