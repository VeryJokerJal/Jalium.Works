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

    internal string Format()
    {
        if (Section == TableSection.Data && FirstColumn is null) return "";
        if (Section == TableSection.Data && LastColumn is null && FirstColumn is { } column) return $"[{Escape(column)}]";
        if (Section == TableSection.ThisRow && LastColumn is null)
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
        var titles = updated is null ? null : previous.Columns.Zip(updated.Columns)
            .Where(pair => pair.First.Title != pair.Second.Title)
            .ToDictionary(pair => pair.First.Title, pair => pair.Second.Title, StringComparer.OrdinalIgnoreCase);
        bool nameChanged = updated is not null && updated.Name != previous.Name;
        if (updated is not null && !nameChanged && titles!.Count == 0) return workbook;
        var sheets = workbook.Sheets;
        for (int sheetIndex = 0; sheetIndex < sheets.Length; sheetIndex++)
        {
            var sheet = sheets[sheetIndex];
            bool local = sheet.Id == owner.Id;
            var cells = sheet.Cells.ToBuilder();
            foreach (var (address, cell) in sheet.Cells)
            {
                if (!cell.IsFormula) continue;
                string formula = Rewrite(cell.Input, local && previous.Range.Contains(address), address);
                if (formula != cell.Input)
                    cells[address] = cell with { Input = formula, ImportedCache = null, ImportedCacheKind = null };
            }
            var rules = sheet.ConditionalFormats.Select(rule =>
            {
                if (rule.Condition is not FormulaCondition condition) return rule;
                var leading = rule.Areas[0].Start;
                string formula = Rewrite(condition.Formula, local && previous.Range.Contains(leading), leading);
                return formula == condition.Formula ? rule : rule with { Condition = condition with { Formula = formula } };
            }).ToImmutableArray();
            var validations = sheet.Validations.Select(rule =>
            {
                var leading = new CellAddress(rule.Range.Top, rule.Range.Left);
                return WorksheetValidationRules.Rewrite(rule, formula => Rewrite(formula, local && previous.Range.Contains(leading), leading));
            }).ToImmutableArray();
            var tables = sheet.Tables.Select(table =>
            {
                bool self = table.Id == previous.Id;
                if (self && updated is null) return table;
                var columns = table.Columns.Select((column, index) =>
                {
                    var address = new CellAddress(table.FirstDataRow, table.Range.Left + index);
                    return column with
                    {
                        CalculatedFormula = column.CalculatedFormula is { } data ? Rewrite(data, self, address) : null,
                        TotalsFormula = column.TotalsFormula is { } total ? Rewrite(total, self, address with { Row = table.Range.Bottom }) : null
                    };
                }).ToImmutableArray();
                return columns.SequenceEqual(table.Columns) ? table : table with { Columns = columns };
            }).ToImmutableArray();
            var next = cells.ToImmutable();
            var revised = !ReferenceEquals(next, sheet.Cells) || !rules.SequenceEqual(sheet.ConditionalFormats) ||
                !validations.SequenceEqual(sheet.Validations) || !tables.SequenceEqual(sheet.Tables)
                ? sheet with { Cells = next, ConditionalFormats = rules, Validations = validations, Tables = tables } : sheet;
            revised = WorkbookCharts.RewriteSources(revised, formula => Rewrite(formula, false, null));
            if (!ReferenceEquals(revised, sheet)) sheets = sheets.SetItem(sheetIndex, revised);
        }
        var names = workbook.DefinedNames.Select(name =>
        {
            string formula = Rewrite(name.Formula, false, null);
            return formula == name.Formula ? name : name with { Formula = formula };
        }).ToImmutableArray();
        return workbook with { Sheets = sheets, DefinedNames = names };

        string Rewrite(string formula, bool local, CellAddress? address)
        {
            if (!local && !formula.Contains(previous.Name, StringComparison.OrdinalIgnoreCase)) return formula;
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
                bool named = hasName && formula.AsSpan(start, nameEnd - start).Equals(previous.Name, StringComparison.OrdinalIgnoreCase);
                if (!hasName) cursor = start;
                int firstBracket = cursor;
                if (cursor < formula.Length && formula[cursor] == '[')
                {
                    if (!StructuredTableSelection.TryReadBracket(formula, cursor, out cursor)) break;
                }
                else if (!named || cursor < formula.Length && formula[cursor] is '(' or '!' or '$')
                    continue;
                if (!(named || !hasName && local) || hasName && start >= 1 && formula[start - 1] is ']' or '!' or '$' ||
                    !StructuredTableSelection.TryParse(formula[firstBracket..cursor], out var selection))
                    continue;
                string replacement;
                if (updated is null)
                {
                    if (selection.Resolve(previous, address) is { } range)
                    {
                        string begin = Absolute(range.Start), end = Absolute(range.End);
                        replacement = $"'{owner.Name.Replace("'", "''", StringComparison.Ordinal)}'!{begin}" +
                            (range.Start == range.End ? "" : ":" + end);
                    }
                    else replacement = "#REF!";
                }
                else
                {
                    string? first = selection.FirstColumn, last = selection.LastColumn;
                    if (first is not null) first = titles!.GetValueOrDefault(first, first);
                    if (last is not null) last = titles!.GetValueOrDefault(last, last);
                    if ((!named || !nameChanged) && first == selection.FirstColumn && last == selection.LastColumn) continue;
                    replacement = (named ? updated.Name : "") + (first == selection.FirstColumn && last == selection.LastColumn ?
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
    }
}
