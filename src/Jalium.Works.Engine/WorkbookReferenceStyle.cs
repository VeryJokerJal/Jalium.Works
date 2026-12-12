using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

public enum WorkbookReferenceStyle { A1, R1C1 }

public sealed record SetWorkbookReferenceStyle(WorkbookReferenceStyle Style) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        if (!Enum.IsDefined(Style)) throw new ArgumentOutOfRangeException(nameof(Style));
        return workbook.ReferenceStyle == Style ? workbook : workbook with { ReferenceStyle = Style };
    }
}

public static partial class WorkbookReferences
{
    internal static string AbsoluteR1C1(CellAddress address) => FormattableString.Invariant($"R{address.Row + 1}C{address.Column + 1}");

    internal static string FormatColumnLabel(int column, WorkbookReferenceStyle style) => style == WorkbookReferenceStyle.R1C1
        ? (column + 1).ToString(CultureInfo.InvariantCulture) : CellAddress.ColumnLabel(column);

    /// <summary>Formats worksheet references relative to the cell that contains the formula.</summary>
    public static string ToR1C1(string formula, CellAddress origin) => ToR1C1(formula, origin, german: false);

    /// <summary>Converts R1C1 references into canonical A1 references at the supplied formula cell.</summary>
    public static bool TryFromR1C1(string formula, CellAddress origin, out string canonical) =>
        TryFromR1C1(formula, origin, german: false, out canonical);

    internal static string ToR1C1(string formula, CellAddress origin, bool german)
    {
        ValidateReferenceInput(formula, origin);
        if (!formula.StartsWith('=')) return formula;
        var tokens = Scan(formula);
        StringBuilder? output = null;
        int copied = 0;
        for (int index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (TryWholeAxisRange(tokens, index, out var first, out var last))
            {
                string start = FormatAxis(first);
                string end = FormatAxis(last);
                AppendPrefix(token.Start);
                output!.Append(start);
                if (start != end)
                    output.Append(formula.AsSpan(token.End, last.Token.Start - token.End)).Append(end);
                copied = last.Token.End;
                index += 2;
            }
            else if (IsAddress(tokens, index, out var cell))
            {
                bool columnAbsolute = token.Text[0] == '$';
                bool rowAbsolute = token.Text.IndexOf('$', columnAbsolute ? 1 : 0) >= 0;
                AppendPrefix(token.Start);
                output!.Append(FormatCoordinate(german ? 'Z' : 'R', cell.Row, origin.Row, rowAbsolute))
                    .Append(FormatCoordinate(german ? 'S' : 'C', cell.Column, origin.Column, columnAbsolute));
                copied = token.End;
            }
        }
        return output?.Append(formula.AsSpan(copied)).ToString() ?? formula;

        void AppendPrefix(int position)
        {
            output ??= new StringBuilder(formula.Length);
            output.Append(formula.AsSpan(copied, position - copied));
        }

        string FormatAxis(StructureAddress address) => address.Kind == StructureAddressKind.Row
            ? FormatCoordinate(german ? 'Z' : 'R', address.Cell.Row, origin.Row, address.Token.Text[0] == '$')
            : FormatCoordinate(german ? 'S' : 'C', address.Cell.Column, origin.Column, address.Token.Text[0] == '$');
    }

    private static string FormatCoordinate(char marker, int index, int origin, bool absolute) => absolute
        ? FormattableString.Invariant($"{marker}{index + 1}")
        : index == origin ? marker.ToString() : FormattableString.Invariant($"{marker}[{index - origin}]");

    // Only diagnostics need the mapping. Normal reference conversion does not allocate a trace.
    internal sealed class FormulaSourceMap
    {
        private readonly List<(int Start, int End, int OutputStart, int OutputEnd)> _changes = [];
        internal WorksheetFormulaDiagnostic? InvalidReference { get; private set; }

        internal void Reject(int start, int end) =>
            InvalidReference = new(WorksheetFormulaIssue.InvalidReferenceStyle, start, end - start);

        internal void Record(int start, int end, int outputStart, int outputEnd) =>
            _changes.Add((start, end, outputStart, outputEnd));

        internal void RestoreRange(ref int start, ref int end)
        {
            start = Restore(start, false);
            end = Restore(end, true);
        }

        private int Restore(int position, bool trailing)
        {
            int delta = 0;
            foreach (var change in _changes)
            {
                if (position <= change.OutputStart) break;
                if (position < change.OutputEnd) return trailing ? change.End : change.Start;
                delta = change.End - change.OutputEnd;
            }
            return position + delta;
        }
    }

    internal static bool TryFromR1C1(string formula, CellAddress origin, bool german, out string canonical,
        FormulaSourceMap? map = null)
    {
        ValidateReferenceInput(formula, origin);
        canonical = formula;
        if (!formula.StartsWith('=')) return true;
        var tokens = Scan(formula, source => R1C1TokenLength(source, origin, german));
        StringBuilder? output = null;
        int copied = 0;
        for (int index = 0; index < tokens.Count; index++)
        {
            if (IsReferenceQualifier(tokens, index)) continue;
            var token = tokens[index];
            if (!TryEndpoint(token, out var first))
            {
                if (token.Kind == ReferenceTokenKind.R1C1 || IsAddress(tokens, index, out _) || TryWholeAxisRange(tokens, index, out _, out _))
                {
                    map?.Reject(token.Start, token.End);
                    return false;
                }
                continue;
            }

            output ??= new StringBuilder(formula.Length);
            output.Append(formula.AsSpan(copied, token.Start - copied));
            int outputStart = output.Length;
            output.Append(first.ToA1());
            copied = token.End;
            if (first.HasBothAxes)
            {
                map?.Record(token.Start, token.End, outputStart, output.Length);
                continue;
            }
            int next = index + 2;
            if (next < tokens.Count && tokens[index + 1].Text == ":" &&
                TryEndpoint(tokens[next], out var last) && !IsReferenceQualifier(tokens, next))
            {
                if (!first.HasSameAxes(last))
                {
                    map?.Reject(tokens[next].Start, tokens[next].End);
                    return false;
                }
                map?.Record(token.Start, token.End, outputStart, output.Length);
                output.Append(formula.AsSpan(token.End, tokens[next].Start - token.End));
                outputStart = output.Length;
                token = tokens[next];
                output.Append(last.ToA1());
                copied = tokens[next].End;
                index = next;
            }
            else output.Append(':').Append(first.ToA1());
            map?.Record(token.Start, token.End, outputStart, output.Length);
        }
        canonical = output?.Append(formula.AsSpan(copied)).ToString() ?? formula;
        return true;

        bool TryEndpoint(ReferenceToken token, out R1C1Endpoint endpoint)
        {
            endpoint = default;
            if (token.Kind != ReferenceTokenKind.R1C1) return false;
            var source = token.Text.AsSpan();
            return ReadR1C1Endpoint(ref source, origin, german, wrap: true, out endpoint) && source.IsEmpty;
        }
    }

    private static bool IsReferenceQualifier(List<ReferenceToken> tokens, int index) =>
        index + 1 < tokens.Count && tokens[index + 1].Text == "!" || StartsFunctionCall(tokens, index) ||
        index + 3 < tokens.Count && tokens[index + 1].Text == ":" && tokens[index + 3].Text == "!" &&
        (index == 0 || tokens[index - 1].Text != "!");

    private static int R1C1TokenLength(ReadOnlySpan<char> source, CellAddress origin, bool german)
    {
        var remaining = source;
        bool valid = ReadR1C1Endpoint(ref remaining, origin, german, wrap: true, out _);
        int length = source.Length - remaining.Length;
        if (length == 0 || !remaining.IsEmpty && (char.IsLetterOrDigit(remaining[0]) || remaining[0] is '_' or '.' or '$' or '\\' or '['))
            return 0;
        // An out-of-bounds bracketed offset is an attempted reference. Unbracketed words can be defined names.
        int bracket = source[..length].IndexOf('[');
        return valid || bracket >= 0 && bracket + 1 < length && (char.IsAsciiDigit(source[bracket + 1]) || source[bracket + 1] is '+' or '-')
            ? length : 0;
    }

    internal static bool TryReadR1C1Range(ReadOnlySpan<char> text, CellAddress origin, out CellRange range)
    {
        range = default;
        if (!ReadR1C1Endpoint(ref text, origin, german: false, wrap: false, out var first)) return false;
        var last = first;
        if (!text.IsEmpty)
        {
            if (text[0] != ':') return false;
            text = text[1..];
            if (!ReadR1C1Endpoint(ref text, origin, german: false, wrap: false, out last) ||
                !text.IsEmpty || !first.HasSameAxes(last))
                return false;
        }
        range = new(new(first.Row?.Index ?? 0, first.Column?.Index ?? 0),
            new(last.Row?.Index ?? CellAddress.RowCount - 1, last.Column?.Index ?? CellAddress.ColumnCount - 1));
        return true;
    }

    private static bool ReadR1C1Endpoint(ref ReadOnlySpan<char> text, CellAddress origin, bool german, bool wrap,
        out R1C1Endpoint endpoint)
    {
        endpoint = default;
        bool valid = true;
        ReferenceCoordinate? row = null, column = null;
        if (!text.IsEmpty && char.ToUpperInvariant(text[0]) == (german ? 'Z' : 'R'))
        {
            text = text[1..];
            valid = ReadCoordinate(ref text, origin.Row, CellAddress.RowCount, wrap, out var coordinate);
            row = coordinate;
        }
        if (!text.IsEmpty && char.ToUpperInvariant(text[0]) == (german ? 'S' : 'C'))
        {
            text = text[1..];
            valid &= ReadCoordinate(ref text, origin.Column, CellAddress.ColumnCount, wrap, out var coordinate);
            column = coordinate;
        }
        endpoint = new(row, column);
        return valid && (row is not null || column is not null);
    }

    private static bool ReadCoordinate(ref ReadOnlySpan<char> text, int origin, int count, bool wrap,
        out ReferenceCoordinate coordinate)
    {
        coordinate = new(origin, false);
        if (!text.IsEmpty && text[0] == '[')
        {
            int end = text.IndexOf(']');
            if (end < 0) return false;
            var offsetText = text[1..end];
            text = text[(end + 1)..];
            if (!int.TryParse(offsetText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int offset) ||
                offset <= -count || offset >= count)
                return false;
            int index = origin + offset;
            if (wrap) index = (index + count) % count;
            coordinate = new(index, false);
            return (uint)index < count;
        }
        int length = 0;
        while (length < text.Length && char.IsAsciiDigit(text[length])) length++;
        if (length == 0) return true;
        var number = text[..length];
        text = text[length..];
        if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int absolute) || absolute < 1 || absolute > count)
            return false;
        coordinate = new(absolute - 1, true);
        return true;
    }

    private static void ValidateReferenceInput(string formula, CellAddress origin)
    {
        ArgumentNullException.ThrowIfNull(formula);
        if (!origin.IsValid) throw new ArgumentOutOfRangeException(nameof(origin));
    }

    private readonly record struct ReferenceCoordinate(int Index, bool Absolute)
    {
        internal string Prefix => Absolute ? "$" : "";
    }

    private readonly record struct R1C1Endpoint(ReferenceCoordinate? Row, ReferenceCoordinate? Column)
    {
        internal bool HasBothAxes => Row is not null && Column is not null;
        internal bool HasSameAxes(R1C1Endpoint other) => Row.HasValue == other.Row.HasValue && Column.HasValue == other.Column.HasValue;

        internal string ToA1()
        {
            string column = Column is { } x ? x.Prefix + CellAddress.ColumnLabel(x.Index) : "";
            string row = Row is { } y ? y.Prefix + (y.Index + 1).ToString(CultureInfo.InvariantCulture) : "";
            return column + row;
        }
    }
}
