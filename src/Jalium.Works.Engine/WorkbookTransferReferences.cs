using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

internal readonly record struct WorkbookTransferReference(string? Key, string? Sheet, CellRange Range, bool WholeAxis, bool Absolute);

public static partial class WorkbookReferences
{
    internal static string RewriteWorkbookTransfer(string formula, Func<WorkbookTransferReference, WorkbookTransferReference> relocate,
        bool crossing)
    {
        if (!formula.StartsWith('=')) return formula;

        var tokens = Scan(formula);
        StringBuilder? output = null;
        int copied = 0;
        var usedQualifiers = crossing ? new HashSet<int>() : null;
        for (int index = 0; index < tokens.Count; index++)
        {
            var firstQualifier = Qualifier(index);
            bool ranged = index + 2 < tokens.Count && tokens[index + 1].Text == ":";
            if (!TryStructureAddress(tokens, index, ranged, out var first)) continue;

            var last = first;
            var lastQualifier = (Start: -1, Key: (string?)null, Sheet: (string?)null);
            if (ranged)
            {
                int lastIndex = index + 2;
                if (lastIndex + 2 < tokens.Count && tokens[lastIndex + 1].Text == "!") lastIndex += 2;
                else if (lastIndex + 3 < tokens.Count && tokens[lastIndex].Kind == ReferenceTokenKind.Bracket &&
                    tokens[lastIndex + 2].Text == "!") lastIndex += 3;
                lastQualifier = Qualifier(lastIndex, rangeEnd: true);
                if (!TryStructureAddress(tokens, lastIndex, true, out last) || first.Kind != last.Kind) continue;
                index = lastIndex;
            }
            if (firstQualifier.Sheet?.Contains(':') == true ||
                lastQualifier.Start >= 0 && (!SameSheet(firstQualifier.Sheet, lastQualifier.Sheet) ||
                    !StringComparer.OrdinalIgnoreCase.Equals(firstQualifier.Key, lastQualifier.Key)))
            {
                if (crossing) throw new InvalidOperationException("跨工作簿移动暂不支持三维或多工作表混合引用。");
                continue;
            }
            if (usedQualifiers is not null)
            {
                if (firstQualifier.Start >= 0) usedQualifiers.Add(firstQualifier.Start);
                if (lastQualifier.Start >= 0) usedQualifiers.Add(lastQualifier.Start);
            }

            var bounds = new CellRange(first.Cell, last.Cell);
            if (first.Kind == StructureAddressKind.Row)
                bounds = new(bounds.Start, bounds.End with { Column = CellAddress.ColumnCount - 1 });
            else if (first.Kind == StructureAddressKind.Column)
                bounds = new(bounds.Start, bounds.End with { Row = CellAddress.RowCount - 1 });
            var reference = new WorkbookTransferReference(firstQualifier.Key, firstQualifier.Sheet, bounds,
                first.Kind != StructureAddressKind.Cell, IsAbsolute(first) && IsAbsolute(last));
            var moved = relocate(reference);
            if (moved == reference) continue;

            bool changedQualifier = moved.Key != reference.Key || moved.Sheet != reference.Sheet;
            string prefix = changedQualifier ? FormatQualifier(moved.Key, moved.Sheet) :
                firstQualifier.Start >= 0 ? formula[tokens[firstQualifier.Start].Start..first.Token.Start] : "";
            string text = prefix + FormatAddress(first, moved.Range.Start);
            if (ranged)
            {
                string separator = lastQualifier.Start >= 0 && changedQualifier
                    ? formula[first.Token.End..tokens[lastQualifier.Start].Start] + FormatQualifier(moved.Key, moved.Sheet)
                    : formula[first.Token.End..last.Token.Start];
                text += separator + FormatAddress(last, moved.Range.End);
            }
            int start = firstQualifier.Start >= 0 ? tokens[firstQualifier.Start].Start : first.Token.Start;
            (output ??= new StringBuilder(formula.Length + 24)).Append(formula.AsSpan(copied, start - copied)).Append(text);
            copied = last.Token.End;
        }

        if (usedQualifiers is not null)
            for (int index = 0; index < tokens.Count; index++)
            {
                var token = tokens[index];
                if (usedQualifiers.Contains(index)) continue;
                if (token.Kind == ReferenceTokenKind.Bracket &&
                    (token.Text != WorkbookNames.WorkbookQualifier || index + 1 == tokens.Count || tokens[index + 1].Text != "!") ||
                    token.Kind == ReferenceTokenKind.Sheet &&
                    (token.Text.Contains('[') || token.Text.Contains(':')) && index + 1 < tokens.Count && tokens[index + 1].Text == "!")
                    throw new InvalidOperationException("跨工作簿移动暂不支持此结构化或外部名称引用。");
            }

        return output is null ? formula : output.Append(formula.AsSpan(copied)).ToString();

        (int Start, string? Key, string? Sheet) Qualifier(int addressIndex, bool rangeEnd = false)
        {
            int index = addressIndex - 2;
            if (index < 0 || tokens[index + 1].Text != "!") return (-1, null, null);
            var token = tokens[index];
            string sheet = DecodeSheet(token);
            if (index > 0 && tokens[index - 1].Kind == ReferenceTokenKind.Bracket)
                sheet = tokens[--index].Text + sheet;
            if (WorkbookExternalLinks.TryQualifier(sheet, out var key, out string externalSheet))
                return (index, key, externalSheet);
            // A colon preceding the sheet and outside the reference separates sheets in a 3-D qualifier.
            if (!rangeEnd && index >= 2 && tokens[index - 1].Text == ":" && tokens[index - 2].Kind is ReferenceTokenKind.Word or ReferenceTokenKind.Sheet &&
                (index < 3 || tokens[index - 3].Text != "!"))
                sheet = tokens[index - 2].Text + ":" + sheet;
            return (index, null, sheet);
        }

        static bool IsAbsolute(StructureAddress address) => address.Token.Text.StartsWith('$') &&
            (address.Kind != StructureAddressKind.Cell || address.Token.Text.IndexOf('$', 1) >= 0);

        static string FormatAddress(StructureAddress address, CellAddress value)
        {
            if (address.Kind != StructureAddressKind.Cell || address.Cell == value) return address.Token.Text;
            string original = address.Token.Text;
            bool columnAbsolute = original.StartsWith('$');
            return (columnAbsolute ? "$" : "") + CellAddress.ColumnLabel(value.Column) +
                (original.IndexOf('$', columnAbsolute ? 1 : 0) >= 0 ? "$" : "") +
                (value.Row + 1).ToString(CultureInfo.InvariantCulture);
        }

        static string FormatQualifier(string? key, string? sheet)
        {
            if (sheet is null) return "";
            if (key is null && (char.IsAsciiLetter(sheet[0]) || sheet[0] == '_') &&
                sheet.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.'))
                return sheet + "!";
            string name = key is null ? sheet : "[" + key + "]" + sheet;
            return "'" + name.Replace("'", "''", StringComparison.Ordinal) + "'!";
        }
    }

    internal static string RelinkTransferNames(string formula, IReadOnlySet<string> candidates, Func<ClipboardNameReference, string?> import)
    {
        StringBuilder? output = null;
        int copied = 0;
        foreach (var reference in ClipboardNameReferences(formula, candidates))
        {
            if (import(reference) is not { } name) continue;
            (output ??= new StringBuilder(formula.Length + 16)).Append(formula.AsSpan(copied, reference.Start - copied)).Append(name);
            copied = reference.End;
        }
        return output is null ? formula : output.Append(formula.AsSpan(copied)).ToString();
    }
}
