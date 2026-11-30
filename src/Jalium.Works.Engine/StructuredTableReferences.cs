using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

[Flags]
internal enum TableSection { None = 0, Headers = 1, Data = 2, Totals = 4, ThisRow = 8, All = Headers | Data | Totals }

internal readonly record struct StructuredTableSelection(TableSection Section, string? FirstColumn = null, string? LastColumn = null)
{
    internal static bool TryReadBracket(string source, int start, out int end)
    {
        int depth = 0;
        for (int index = start; index < source.Length; index++)
        {
            char ch = source[index];
            if (ch == '\'' && index + 1 < source.Length && IsEscaped(source[index + 1])) { index++; continue; }
            if (ch == '[') depth++;
            if (ch == ']' && --depth == 0)
            {
                end = index + 1;
                return true;
            }
        }
        end = start;
        return false;
    }

    internal static bool TryParse(string token, out StructuredTableSelection selection)
    {
        selection = default;
        if (token.Length == 0)
        {
            selection = new(TableSection.Data);
            return true;
        }
        string inner = token[1..^1];
        var section = TableSection.None;
        if (inner.StartsWith('@'))
        {
            section = TableSection.ThisRow;
            inner = inner[1..];
            if (inner.Length == 0)
            {
                selection = new(section);
                return true;
            }
        }
        string? first = null, last = null;
        bool columnSpan = false;
        var content = inner.Trim();
        if (content.StartsWith('['))
        {
            int index = 0;
            while (index < content.Length)
            {
                if (content[index] != '[' || !TryReadBracket(content, index, out int end) ||
                    !ReadItem(content[(index + 1)..(end - 1)], ref section, ref first, ref last, columnSpan))
                    return false;
                while (end < content.Length && char.IsWhiteSpace(content[end])) end++;
                if (end == content.Length) break;
                char delimiter = content[end++];
                if (delimiter is not (',' or ':') || delimiter == ':' && (first is null || last is not null))
                    return false;
                columnSpan = delimiter == ':';
                while (end < content.Length && char.IsWhiteSpace(content[end])) end++;
                if (end == content.Length) return false;
                index = end;
            }
        }
        else if (!ReadItem(inner, ref section, ref first, ref last, false))
            return false;
        if (columnSpan && last is null || section.HasFlag(TableSection.ThisRow) && section != TableSection.ThisRow)
            return false;
        selection = new(section == TableSection.None ? TableSection.Data : section, first, last);
        return true;

        static bool ReadItem(string item, ref TableSection section, ref string? first, ref string? last, bool span)
        {
            if (item.Length == 0) return false;
            if (item.StartsWith('#'))
            {
                if (span) return false;
                var component = item.Trim().ToUpperInvariant() switch
                {
                    "#ALL" => TableSection.All, "#HEADERS" => TableSection.Headers, "#DATA" => TableSection.Data,
                    "#TOTALS" => TableSection.Totals, "#THIS ROW" => TableSection.ThisRow, _ => TableSection.None
                };
                if (component == TableSection.None || (section & component) != 0) return false;
                section |= component;
                return true;
            }
            string name = Unescape(item);
            if (span)
            {
                if (last is not null || first is null) return false;
                last = name;
            }
            else
            {
                if (first is not null) return false;
                first = name;
            }
            return true;
        }
    }

    internal CellRange? Resolve(WorkbookTable table, CellAddress? location)
    {
        int left = FirstColumn is null ? table.Range.Left : Column(table, FirstColumn);
        int right = LastColumn is not null ? Column(table, LastColumn) : FirstColumn is not null ? left : table.Range.Right;
        if (left < 0 || right < left) return null;
        if (Section == TableSection.ThisRow)
            return location is { } anchor && anchor.Row >= table.FirstDataRow && anchor.Row <= table.LastDataRow ?
                new CellRange(new CellAddress(anchor.Row, left), new CellAddress(anchor.Row, right)) : null;
        bool headers = (Section & TableSection.Headers) != 0, data = (Section & TableSection.Data) != 0;
        bool totals = (Section & TableSection.Totals) != 0 && table.HasTotalsRow;
        if (!headers && !data && !totals || headers && totals && !data && table.LastDataRow >= table.FirstDataRow)
            return null;
        int top = headers ? table.Range.Top : data && table.FirstDataRow <= table.LastDataRow ? table.FirstDataRow : table.Range.Bottom;
        int bottom = totals ? table.Range.Bottom : data ? table.LastDataRow : table.Range.Top;
        return top <= bottom ? new CellRange(new CellAddress(top, left), new CellAddress(bottom, right)) : null;
    }

    internal string Format(bool toOpenXml = false)
    {
        if (Section == TableSection.Data && FirstColumn is null) return "";
        if (Section == TableSection.Data && LastColumn is null && FirstColumn is { } column) return $"[{Escape(column)}]";
        if (!toOpenXml && Section == TableSection.ThisRow && LastColumn is null)
            return FirstColumn is { } current ? $"[@[{Escape(current)}]]" : "[@]";
        var items = new List<string>();
        if (Section == TableSection.All) items.Add("[#All]");
        else if (Section == TableSection.ThisRow) items.Add("[#This Row]");
        else if (Section != TableSection.Data)
        {
            if (Section.HasFlag(TableSection.Headers)) items.Add("[#Headers]");
            if (Section.HasFlag(TableSection.Data)) items.Add("[#Data]");
            if (Section.HasFlag(TableSection.Totals)) items.Add("[#Totals]");
        }
        if (FirstColumn is { } first)
            items.Add($"[{Escape(first)}]" + (LastColumn is { } last ? $":[{Escape(last)}]" : ""));
        return items.Count == 1 && FirstColumn is null ? items[0] : "[" + string.Join(",", items) + "]";
    }

    private static int Column(WorkbookTable table, string name)
    {
        for (int index = 0; index < table.Columns.Length; index++)
            if (table.Columns[index].Title.Equals(name, StringComparison.OrdinalIgnoreCase))
                return table.Range.Left + index;
        return -1;
    }

    private static bool IsEscaped(char ch) => ch is '[' or ']' or '#' or '\'' or '@';

    internal static string Escape(string title)
    {
        var result = new StringBuilder(title.Length);
        foreach (char ch in title)
        {
            if (IsEscaped(ch)) result.Append('\'');
            result.Append(ch);
        }
        return result.ToString();
    }

    private static string Unescape(string title)
    {
        if (!title.Contains('\'')) return title;
        var result = new StringBuilder(title.Length);
        for (int i = 0; i < title.Length; i++)
        {
            if (title[i] == '\'' && i + 1 < title.Length && IsEscaped(title[i + 1])) i++;
            result.Append(title[i]);
        }
        return result.ToString();
    }
}

internal static partial class WorkbookTables
{
    internal static WorkbookDocument RewriteReferences(WorkbookDocument workbook, Worksheet owner, WorkbookTable previous, WorkbookTable? updated)
    {
        var references = new WorkbookTableReferenceRewriter([new(owner.Id, owner.Name, previous, updated)]);
        if (references.IsEmpty) return workbook;
        var sheets = workbook.Sheets;
        for (int sheetIndex = 0; sheetIndex < sheets.Length; sheetIndex++)
        {
            var sheet = sheets[sheetIndex];
            var cells = sheet.Cells.ToBuilder();
            foreach (var (address, cell) in sheet.Cells)
            {
                if (!cell.IsFormula) continue;
                string formula = references.Rewrite(cell.Input, sheet.Id, address);
                if (formula != cell.Input)
                    cells[address] = cell with { Input = formula, ImportedCache = null, ImportedCacheKind = null };
            }
            var rules = references.RewriteConditions(sheet);
            var validations = references.RewriteValidations(sheet);
            var tables = sheet.Tables.Select(table =>
            {
                if (table.Id == previous.Id && updated is null) return table;
                var columns = table.Columns.Select((column, index) =>
                {
                    var address = new CellAddress(table.FirstDataRow, table.Range.Left + index);
                    return column with
                    {
                        CalculatedFormula = column.CalculatedFormula is { } data ? references.Rewrite(data, address: address, table: table.Id) : null,
                        TotalsFormula = column.TotalsFormula is { } total ?
                            references.Rewrite(total, address: address with { Row = table.Range.Bottom }, table: table.Id) : null
                    };
                }).ToImmutableArray();
                return columns.SequenceEqual(table.Columns) ? table : table with { Columns = columns };
            }).ToImmutableArray();
            var next = cells.ToImmutable();
            var revised = !ReferenceEquals(next, sheet.Cells) || !rules.SequenceEqual(sheet.ConditionalFormats) ||
                !validations.SequenceEqual(sheet.Validations) || !tables.SequenceEqual(sheet.Tables)
                ? sheet with { Cells = next, ConditionalFormats = rules, Validations = validations, Tables = tables } : sheet;
            revised = WorkbookCharts.RewriteSources(revised, formula => references.Rewrite(formula));
            if (!ReferenceEquals(revised, sheet)) sheets = sheets.SetItem(sheetIndex, revised);
        }
        var names = references.RewriteNames(workbook.DefinedNames);
        return workbook with { Sheets = sheets, DefinedNames = names };
    }
}

internal readonly record struct WorkbookTableReferenceChange(Guid Sheet, string SheetName, WorkbookTable Before, WorkbookTable? After);

internal sealed class WorkbookTableReferenceRewriter
{
    private readonly ImmutableArray<ReferenceChange> _changes;
    private readonly IReadOnlyDictionary<string, ReferenceChange> _named;

    internal WorkbookTableReferenceRewriter(IEnumerable<WorkbookTableReferenceChange> changes)
    {
        _changes = [.. changes.Select(change => new ReferenceChange(change, change.After is { } after
            ? change.Before.Columns.Zip(after.Columns).Where(pair => pair.First.Title != pair.Second.Title)
                .ToDictionary(pair => pair.First.Title, pair => pair.Second.Title, StringComparer.OrdinalIgnoreCase) : null))
            .Where(change => change.Change.After is null || change.Change.Before.Name != change.Change.After.Name || change.Titles!.Count > 0)];
        _named = _changes.ToDictionary(change => change.Change.Before.Name, StringComparer.OrdinalIgnoreCase);
    }

    internal bool IsEmpty => _changes.IsEmpty;

    internal ImmutableArray<WorkbookDefinedName> RewriteNames(ImmutableArray<WorkbookDefinedName> names) =>
        [.. names.Select(name =>
        {
            string formula = Rewrite(name.Formula);
            return formula == name.Formula ? name : name with { Formula = formula };
        })];

    internal ImmutableArray<WorksheetConditionalFormat> RewriteConditions(Worksheet sheet) =>
        [.. sheet.ConditionalFormats.Select(rule =>
        {
            var condition = WorksheetConditionalFormats.RewriteFormulas(rule.Condition, formula => Rewrite(formula, sheet.Id, rule.Areas[0].Start));
            return condition == rule.Condition ? rule : rule with { Condition = condition };
        })];

    internal ImmutableArray<WorksheetValidation> RewriteValidations(Worksheet sheet) =>
        [.. sheet.Validations.Select(rule => WorksheetValidationRules.Rewrite(rule,
            formula => Rewrite(formula, sheet.Id, new CellAddress(rule.Range.Top, rule.Range.Left))))];

    internal string Rewrite(string formula, Guid? sheet = null, CellAddress? address = null, Guid? table = null)
    {
        if (IsEmpty) return formula;
        var local = _changes.FirstOrDefault(item => table == item.Change.Before.Id ||
            sheet == item.Change.Sheet && address is { } cell && item.Change.Before.Range.Contains(cell));
        if (local is null && !_named.Keys.Any(name => formula.Contains(name, StringComparison.OrdinalIgnoreCase))) return formula;
        StringBuilder? builder = null;
        int copied = 0;
        for (int cursor = 0; cursor < formula.Length;)
        {
            int start = cursor;
            char ch = formula[cursor++];
            if (ch is '"' or '\'')
            {
                while (cursor < formula.Length)
                {
                    if (formula[cursor++] != ch) continue;
                    if (cursor >= formula.Length || formula[cursor] != ch) break;
                    cursor++;
                }
                continue;
            }
            bool hasName = char.IsLetter(ch) || ch == '_';
            if (hasName)
            {
                while (cursor < formula.Length && (char.IsLetterOrDigit(formula[cursor]) || formula[cursor] is '_' or '.' or '$'))
                    cursor++;
            }
            else if (ch != '[') continue;
            int nameEnd = hasName ? cursor : start;
            ReferenceChange? change = hasName ? _named.GetValueOrDefault(formula[start..nameEnd]) : local;
            if (!hasName) cursor = start;
            int firstBracket = cursor;
            if (cursor < formula.Length && formula[cursor] == '[')
            {
                if (!StructuredTableSelection.TryReadBracket(formula, cursor, out cursor)) break;
            }
            else if (!hasName || change is null || cursor < formula.Length && formula[cursor] is '(' or '!' or '$')
                continue;
            if (change is null || hasName && start >= 1 && formula[start - 1] is ']' or '!' or '$' ||
                !StructuredTableSelection.TryParse(formula[firstBracket..cursor], out var selection))
                continue;
            string replacement;
            var (_, ownerName, previous, updated) = change.Change;
            if (updated is null)
            {
                if (selection.Resolve(previous, address) is { } range)
                {
                    string begin = Absolute(range.Start), end = Absolute(range.End);
                    replacement = $"'{ownerName.Replace("'", "''", StringComparison.Ordinal)}'!{begin}" +
                        (range.Start == range.End ? "" : ":" + end);
                }
                else replacement = "#REF!";
            }
            else
            {
                string? first = selection.FirstColumn, last = selection.LastColumn;
                if (first is not null) first = change.Titles!.GetValueOrDefault(first, first);
                if (last is not null) last = change.Titles!.GetValueOrDefault(last, last);
                if ((!hasName || updated.Name == previous.Name) && first == selection.FirstColumn && last == selection.LastColumn) continue;
                replacement = (hasName ? updated.Name : "") + (first == selection.FirstColumn && last == selection.LastColumn ?
                    formula[firstBracket..cursor] : (selection with { FirstColumn = first, LastColumn = last }).Format());
            }
            builder ??= new StringBuilder(formula.Length);
            builder.Append(formula.AsSpan(copied, start - copied));
            builder.Append(replacement);
            copied = cursor;
        }
        return builder is null ? formula : builder.Append(formula.AsSpan(copied)).ToString();

        static string Absolute(CellAddress cell) => "$" + CellAddress.ColumnLabel(cell.Column) + "$" +
            (cell.Row + 1).ToString(CultureInfo.InvariantCulture);
    }

    private sealed record ReferenceChange(WorkbookTableReferenceChange Change, IReadOnlyDictionary<string, string>? Titles);
}

public static partial class WorkbookReferences
{
    internal static string OpenXmlTableRows(string formula)
    {
        if (!formula.Contains("[@", StringComparison.Ordinal)) return formula;
        var tokens = Scan(formula);
        StringBuilder? result = null;
        int position = 0;
        for (int index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind != ReferenceTokenKind.Bracket || !token.Text.StartsWith("[@", StringComparison.Ordinal) ||
                index + 2 < tokens.Count && tokens[index + 2].Text == "!" ||
                !StructuredTableSelection.TryParse(token.Text, out var selection) || selection.Section != TableSection.ThisRow)
                continue;
            result ??= new StringBuilder(formula.Length);
            result.Append(formula.AsSpan(position, token.Start - position)).Append(selection.Format(toOpenXml: true));
            position = token.End;
        }
        return result is null ? formula : result.Append(formula.AsSpan(position)).ToString();
    }
}
