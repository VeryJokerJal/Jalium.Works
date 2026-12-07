using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

public enum FillDirection { Down, Right }

public sealed record SetFrozenPane(Guid SheetId, FrozenWorksheetPane Pane) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        if (!Pane.IsValid)
            throw new ArgumentOutOfRangeException(nameof(Pane), "冻结位置超出工作表范围。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        if (sheet.FrozenPane == Pane) return workbook;
        var replacement = sheet with { FrozenPane = Pane, SplitView = Pane.IsActive ? null : sheet.SplitView };
        return workbook with { Sheets = workbook.Sheets.SetItem(index, replacement) };
    }
}

public sealed record FillRange(Guid SheetId, CellRange Range, FillDirection Direction) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document) => document is WorkbookDocument workbook
        ? Prepare(workbook).ApplyTo(workbook) : throw new InvalidOperationException("当前文档不是工作簿。");

    internal SetCells Prepare(WorkbookDocument workbook)
    {
        if (!Range.Start.IsValid || !Range.End.IsValid || Range.Count > 20_000 || !Enum.IsDefined(Direction))
            throw new InvalidDataException("一次填充最多支持 20,000 个有效单元格。");
        var sheet = workbook.Sheets[DocumentValidation.IndexOf(workbook.Sheets, candidate => candidate.Id == SheetId)];
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        for (int row = Range.Top; row <= Range.Bottom; row++)
        for (int column = Range.Left; column <= Range.Right; column++)
        {
            var target = new CellAddress(row, column);
            var source = Direction == FillDirection.Down ? new CellAddress(Range.Top, column) : new CellAddress(row, Range.Left);
            if (source == target)
                continue;
            var cell = sheet.Cells.GetValueOrDefault(source);
            var result = cell is { IsFormula: true }
                ? cell with { Input = WorkbookReferences.Relocate(cell.Input, target.Row - source.Row, target.Column - source.Column), ImportedCache = null, ImportedCacheKind = null }
                : cell;
            if (result is not null && sheet.Protection is { AllowFormatting: false })
                result = result with { Style = sheet.Cells.GetValueOrDefault(target)?.Style };
            cells[target] = result;
        }
        return new(SheetId, cells.ToImmutable());
    }
}

public sealed record RenameWorksheet(Guid SheetId, string Name) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        var index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var source = workbook.Sheets[index];
        if (source.Name == Name)
            return workbook;
        var sheets = workbook.Sheets.SetItem(index, source with { Name = Name });
        DocumentValidation.Sheets(sheets);
        var renamed = workbook with
        {
            Sheets = WorkbookReferences.RewriteSheets(sheets, source.Name, Name),
            DefinedNames = WorkbookReferences.RewriteNameFormulas(workbook.DefinedNames, source, Name)
        };
        WorkbookStructureEdits.Record(workbook, renamed, new WorkbookSheetRename(SheetId, source.Name, Name));
        return renamed;
    }
}

public sealed record DeleteWorksheet(Guid SheetId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        if (workbook.Sheets.Length == 1)
            throw new InvalidOperationException("工作簿必须保留至少一张工作表。");
        var index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var removed = workbook.Sheets[index];
        var remaining = workbook.Sheets.RemoveAt(index);
        if (!remaining.Any(sheet => sheet.IsVisible))
            throw new InvalidOperationException("工作簿必须保留一张可见工作表。");
        if (workbook.Sheets.Any(sheet => sheet.Id != SheetId &&
            sheet.PivotTables.Any(pivot => pivot.Definition.Source.SheetId == SheetId)))
            throw new WorksheetPivotException("其他工作表的数据透视表仍在使用此源工作表。");
        if (workbook.Sheets.Any(sheet => sheet.Id != SheetId &&
            sheet.SparklineGroups.Any(group => group.Members.Any(member => member.SourceSheetId == SheetId))))
            throw new InvalidDataException("其他工作表的迷你图仍在使用此源工作表。请先删除或调整迷你图。");
        return workbook with {
            Sheets = WorkbookReferences.RewriteSheets(remaining, removed.Name, null)
                .Select(sheet => WorksheetAdvancedFilters.WithoutSheet(sheet, SheetId)).ToImmutableArray(),
            DefinedNames = WorkbookReferences.RewriteNameFormulas(workbook.DefinedNames, removed, null),
            DataConnections = workbook.DataConnections.RemoveAll(item => item.Definition.WorksheetId == SheetId)
        };
    }
}

public static partial class WorkbookReferences
{
    private const string FutureFunctionPrefix = "_xlfn.";
    private static readonly HashSet<string> FutureFunctionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "XLOOKUP", "XMATCH", "FILTER", "SORT", "SORTBY", "UNIQUE", "SEQUENCE", "RANDARRAY",
        "TAKE", "DROP", "HSTACK", "VSTACK", "TOROW", "TOCOL", "LET", "LAMBDA", "MAP", "REDUCE", "SCAN", "ISOMITTED",
        "COVARIANCE.P", "COVARIANCE.S", "FORECAST.LINEAR", "VAR.P", "VAR.S", "STDEV.P", "STDEV.S",
        "NORM.DIST", "NORM.S.DIST", "NORM.INV", "NORM.S.INV", "DAYS"
    };

    internal static string FutureFunctions(string formula, bool toOpenXml)
    {
        formula = WorkbookCalculation.ConvertArrayReferences(formula, toOpenXml);
        if (toOpenXml) formula = OpenXmlTableRows(formula);
        if (!formula.Contains('(')) return formula;
        var tokens = Scan(formula);
        var output = new StringBuilder(formula.Length);
        int position = 0;
        for (int index = 0; index + 1 < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind != ReferenceTokenKind.Word || tokens[index + 1].Text != "(")
                continue;
            bool prefixed = token.Text.StartsWith(FutureFunctionPrefix, StringComparison.OrdinalIgnoreCase);
            if (prefixed == toOpenXml)
                continue;
            string name = prefixed ? token.Text[FutureFunctionPrefix.Length..] : token.Text;
            if (name.StartsWith("_xlws.", StringComparison.OrdinalIgnoreCase)) name = name[6..];
            if (!FutureFunctionNames.Contains(name)) continue;
            name = name.ToUpperInvariant();
            output.Append(formula.AsSpan(position, token.Start - position));
            if (toOpenXml)
            {
                output.Append(FutureFunctionPrefix);
                if (name is "FILTER" or "SORT") output.Append("_xlws.");
            }
            output.Append(name);
            position = token.End;
        }
        if (position == 0) return formula;
        output.Append(formula.AsSpan(position));
        return output.ToString();
    }

    public static string Relocate(string formula, int rowDelta, int columnDelta)
    {
        if (rowDelta == 0 && columnDelta == 0) return formula;
        return RewriteCopyAddresses(formula, rowDelta, columnDelta, null);
    }

    /// <summary>Transposes fully relative references around the original and destination formula cells.</summary>
    public static string Transpose(string formula, CellAddress source, CellAddress destination)
    {
        if (!source.IsValid) throw new ArgumentOutOfRangeException(nameof(source));
        if (!destination.IsValid) throw new ArgumentOutOfRangeException(nameof(destination));
        return RewriteCopyAddresses(formula, 0, 0, (source, destination));
    }

    internal static string RelocateProjected(string formula, CellAddress source, CellAddress destination, bool transpose,
        Func<CellAddress, CellAddress?> project) => RewriteCopyAddresses(formula, destination.Row - source.Row,
            destination.Column - source.Column, transpose ? (source, destination) : null, project);

    /// <summary>Displays a defined name at a different anchor, preserving mixed and wrapped relative addresses.</summary>
    public static string RebaseDefinedNameFormula(string formula, CellAddress from, CellAddress to)
    {
        ArgumentNullException.ThrowIfNull(formula);
        if (!from.IsValid) throw new ArgumentOutOfRangeException(nameof(from));
        if (!to.IsValid) throw new ArgumentOutOfRangeException(nameof(to));
        return from == to ? formula : RewriteCopyAddresses(formula, to.Row - from.Row, to.Column - from.Column, null, wrap: true);
    }

    private static string RewriteCopyAddresses(string formula, int rowDelta, int columnDelta,
        (CellAddress Source, CellAddress Destination)? transpose, Func<CellAddress, CellAddress?>? project = null, bool wrap = false,
        List<ReferenceToken>? prepared = null)
    {
        if (formula.Length == 0 || formula[0] != '=') return formula;
        var tokens = prepared ?? Scan(formula);
        var output = new StringBuilder(formula.Length);
        int position = 0;
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (TryWholeAxisRange(tokens, i, out var firstAxis, out var lastAxis))
            {
                output.Append(formula.AsSpan(position, token.Start - position));
                if (transpose is { } pivot)
                    output.Append(TransposeAxes(formula, firstAxis, lastAxis, pivot.Source, pivot.Destination));
                else
                    AppendRange(ShiftAxis(firstAxis, rowDelta, columnDelta), ShiftAxis(lastAxis, rowDelta, columnDelta),
                        token.End, lastAxis.Token.Start);
                i += 2;
                position = lastAxis.Token.End;
                continue;
            }
            if (!IsAddress(tokens, i, out var address))
                continue;
            bool local = i == 0 || tokens[i - 1].Text != "!";
            output.Append(formula.AsSpan(position, token.Start - position));
            if (i + 2 < tokens.Count && tokens[i + 1].Text == ":" && IsAddress(tokens, i + 2, out var last))
            {
                var end = tokens[i + 2];
                bool rotateRange = !token.Text.Contains('$') || !end.Text.Contains('$');
                AppendRange(Adjust(token.Text, address, rotateRange, local), Adjust(end.Text, last, rotateRange, local), token.End, end.Start);
                i += 2;
            }
            else output.Append(Adjust(token.Text, address, !token.Text.Contains('$'), local));
            position = tokens[i].End;
        }
        if (position == 0) return formula;
        output.Append(formula.AsSpan(position));
        return output.ToString();

        string Adjust(string original, CellAddress address, bool rotate, bool local)
        {
            if (project is not null && local && !original.Contains('$') && project(address) is { } projected)
                return projected.ToString();
            if (transpose is not { } pivot) return Shift(original, address, rowDelta, columnDelta, wrap);
            if (!rotate) return original;
            var rotated = new CellAddress(pivot.Destination.Row + address.Column - pivot.Source.Column,
                pivot.Destination.Column + address.Row - pivot.Source.Row);
            if (!rotated.IsValid) return "#REF!";
            bool lockRow = original[0] == '$', lockColumn = original.IndexOf('$', lockRow ? 1 : 0) >= 0;
            return FormattableString.Invariant($"{(lockColumn ? "$" : "")}{CellAddress.ColumnLabel(rotated.Column)}{(lockRow ? "$" : "")}{rotated.Row + 1}");
        }

        void AppendRange(string first, string last, int separatorStart, int separatorEnd)
        {
            if (first == "#REF!" || last == "#REF!") output.Append("#REF!");
            else output.Append(first).Append(formula.AsSpan(separatorStart, separatorEnd - separatorStart)).Append(last);
        }

        string ShiftAxis(StructureAddress address, int rows, int columns)
        {
            if (address.Token.Text.StartsWith('$')) return address.Token.Text;
            bool row = address.Kind == StructureAddressKind.Row;
            long shifted = row ? (long)address.Cell.Row + rows : (long)address.Cell.Column + columns;
            int limit = row ? CellAddress.RowCount : CellAddress.ColumnCount;
            if (wrap) shifted = (shifted + limit) % limit;
            if (shifted < 0 || shifted >= limit) return "#REF!";
            if (shifted == (row ? address.Cell.Row : address.Cell.Column)) return address.Token.Text;
            return row ? (shifted + 1).ToString(CultureInfo.InvariantCulture) : CellAddress.ColumnLabel((int)shifted);
        }
    }

    internal static Func<int, int, string> PrepareSharedFormula(string formula)
    {
        var tokens = Scan(formula);
        return (rows, columns) => rows == 0 && columns == 0 ? formula :
            RewriteCopyAddresses(formula, rows, columns, null, prepared: tokens);
    }

    private static string TransposeAxes(string formula, StructureAddress first, StructureAddress last, CellAddress source, CellAddress destination)
    {
        if (first.Token.Text.StartsWith('$') || last.Token.Text.StartsWith('$'))
            return formula[first.Token.Start..last.Token.End];
        if (first.Kind == StructureAddressKind.Column)
        {
            int top = destination.Row + first.Cell.Column - source.Column;
            int bottom = destination.Row + last.Cell.Column - source.Column;
            int left = Math.Max(0, destination.Column - source.Row);
            if (!new CellAddress(top, left).IsValid || !new CellAddress(bottom, left).IsValid) return "#REF!";
            return $"${new CellAddress(top, left)}:${new CellAddress(bottom, CellAddress.ColumnCount - 1)}";
        }
        int leftColumn = destination.Column + first.Cell.Row - source.Row;
        int rightColumn = destination.Column + last.Cell.Row - source.Row;
        int topRow = Math.Max(0, destination.Row - source.Column);
        if (!new CellAddress(topRow, leftColumn).IsValid || !new CellAddress(topRow, rightColumn).IsValid) return "#REF!";
        return FormattableString.Invariant($"{CellAddress.ColumnLabel(leftColumn)}${topRow + 1}:{CellAddress.ColumnLabel(rightColumn)}${CellAddress.RowCount}");
    }

    private static bool IsAddress(List<ReferenceToken> tokens, int index, out CellAddress address)
    {
        address = default;
        var token = tokens[index];
        if (token.Kind != ReferenceTokenKind.Word || index + 1 < tokens.Count && (tokens[index + 1].Text is "!" or "(" || tokens[index + 1].Text.StartsWith('['))
            || index > 0 && (tokens[index - 1].Kind == ReferenceTokenKind.Bracket || tokens[index - 1].Text is "[" or "]"))
            return false;
        return CellAddress.TryParse(token.Text, out address);
    }

    private static string Shift(string original, CellAddress address, int rowDelta, int columnDelta, bool wrap = false)
    {
        bool absoluteColumn = original[0] == '$';
        bool absoluteRow = original.IndexOf('$', absoluteColumn ? 1 : 0) >= 0;
        var row = absoluteRow ? address.Row : (long)address.Row + rowDelta;
        var column = absoluteColumn ? address.Column : (long)address.Column + columnDelta;
        if (wrap)
        {
            row = (row + CellAddress.RowCount) % CellAddress.RowCount;
            column = (column + CellAddress.ColumnCount) % CellAddress.ColumnCount;
        }
        if (row is < 0 or >= CellAddress.RowCount || column is < 0 or >= CellAddress.ColumnCount)
            return "#REF!";
        return (absoluteColumn ? "$" : "") + CellAddress.ColumnLabel((int)column)
            + (absoluteRow ? "$" : "") + (row + 1).ToString(CultureInfo.InvariantCulture);
    }

    internal static ImmutableArray<Worksheet> RewriteSheets(ImmutableArray<Worksheet> sheets, string from, string? to) =>
        [.. sheets.Select(sheet => RewriteWorksheetFormulas(sheet, formula => Rename(formula, from, to)))];

    internal static ImmutableDictionary<CellAddress, Cell> RewriteCellFormulas(ImmutableDictionary<CellAddress, Cell> cells,
        Func<string, string> rewrite)
    {
        var result = cells.ToBuilder();
        foreach (var (address, cell) in cells)
        {
            if (!cell.IsFormula) continue;
            string next = rewrite(cell.Input);
            if (next != cell.Input)
                result[address] = cell with { Input = next, ImportedCache = null, ImportedCacheKind = null };
        }
        return result.ToImmutable();
    }

    internal static Worksheet RewriteWorksheetFormulas(Worksheet sheet, Func<string, string> rewrite)
    {
        var updated = RewriteCellFormulas(sheet.Cells, rewrite);
        var rules = sheet.ConditionalFormats.Select(rule =>
        {
            var condition = WorksheetConditionalFormats.RewriteFormulas(rule.Condition, rewrite);
            return condition == rule.Condition ? rule : rule with { Condition = condition };
        }).ToImmutableArray();
        var validations = sheet.Validations.Select(rule => WorksheetValidationRules.Rewrite(rule, rewrite)).ToImmutableArray();
        var tables = sheet.Tables.Select(table =>
        {
            var columns = table.Columns.Select(column => column with
            {
                CalculatedFormula = column.CalculatedFormula is { } data ? rewrite(data) : null,
                TotalsFormula = column.TotalsFormula is { } totals ? rewrite(totals) : null
            }).ToImmutableArray();
            return columns.SequenceEqual(table.Columns) ? table : table with { Columns = columns };
        }).ToImmutableArray();
        var revised = updated == sheet.Cells && rules.SequenceEqual(sheet.ConditionalFormats) && validations.SequenceEqual(sheet.Validations) &&
            tables.SequenceEqual(sheet.Tables) ? sheet : sheet with
        {
            Cells = updated, ConditionalFormats = rules, Validations = validations, Tables = tables
        };
        return WorkbookCharts.RewriteSources(revised, rewrite);
    }

    internal static ImmutableArray<WorkbookDefinedName> RewriteNameFormulas(ImmutableArray<WorkbookDefinedName> names, Worksheet sheet, string? replacement)
        => names.Where(name => replacement is not null || name.WorksheetId != sheet.Id)
            .Select(name =>
            {
                var formula = Rename(name.Formula, sheet.Name, replacement);
                return formula == name.Formula ? name : name with { Formula = formula };
            }).ToImmutableArray();

    internal static bool UsesRelativeAddresses(string formula)
    {
        var tokens = Scan(formula);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (TryWholeAxisRange(tokens, i, out var first, out var last) &&
                (!first.Token.Text.StartsWith('$') || !last.Token.Text.StartsWith('$'))) return true;
            if (IsAddress(tokens, i, out _) &&
                (!tokens[i].Text.StartsWith('$') || tokens[i].Text.IndexOf('$', 1) < 0))
                return true;
        }
        return false;
    }

    internal static bool HasSheetQualifier(string? formula) => formula is not null && formula.Contains('!') &&
        Scan(formula).Any(token => token.Text == "!");

    internal static string Rename(string formula, string from, string? to)
    {
        if (to is not null)
            return RenameSheetQualifiers(formula, name => string.Equals(name, from, StringComparison.OrdinalIgnoreCase) ? to : null);
        if (!formula.Contains('!')) return formula;
        var tokens = Scan(formula);
        var result = new StringBuilder(formula.Length);
        int position = 0;
        for (int index = 0; index + 1 < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind is not (ReferenceTokenKind.Word or ReferenceTokenKind.Sheet) || tokens[index + 1].Text != "!"
                || index > 0 && (tokens[index - 1].Kind == ReferenceTokenKind.Bracket || tokens[index - 1].Text == "]"))
                continue;
            string decoded = token.Kind == ReferenceTokenKind.Sheet
                ? token.Text[1..^1].Replace("''", "'", StringComparison.Ordinal) : token.Text;
            if (!string.Equals(decoded, from, StringComparison.OrdinalIgnoreCase))
                continue;
            result.Append(formula.AsSpan(position, token.Start - position));
            result.Append("#REF!");
            index++;
            if (TryWholeAxisRange(tokens, index + 1, out _, out _)) index += 3;
            else if (index + 1 < tokens.Count && tokens[index + 1].Kind == ReferenceTokenKind.Word)
            {
                index++;
                if (index + 2 < tokens.Count && tokens[index + 1].Text == ":" && IsAddress(tokens, index + 2, out _))
                    index += 2;
                while (index + 1 < tokens.Count && tokens[index + 1].Text == "(")
                {
                    int callDepth = 1;
                    int end = index + 2;
                    while (end < tokens.Count && callDepth > 0)
                    {
                        if (tokens[end].Text == "(") callDepth++;
                        else if (tokens[end].Text == ")") callDepth--;
                        end++;
                    }
                    if (callDepth != 0) break;
                    index = end - 1;
                }
            }
            position = tokens[index].End;
        }
        if (position == 0)
            return formula;
        result.Append(formula.AsSpan(position));
        return result.ToString();
    }

    private enum ReferenceTokenKind { Word, Sheet, String, Bracket, Other }
    private readonly record struct ReferenceToken(int Start, int End, string Text, ReferenceTokenKind Kind);

    private static List<ReferenceToken> Scan(string formula)
    {
        var result = new List<ReferenceToken>();
        int cursor = 0;
        while (cursor < formula.Length)
        {
            int start = cursor;
            char first = formula[cursor++];
            if (char.IsWhiteSpace(first))
                continue;
            var kind = ReferenceTokenKind.Other;
            if (first == '[' && StructuredTableSelection.TryReadBracket(formula, start, out int endBracket))
            {
                kind = ReferenceTokenKind.Bracket;
                cursor = endBracket;
            }
            else if (first is '"' or '\'')
            {
                while (cursor < formula.Length)
                {
                    if (formula[cursor++] != first)
                        continue;
                    if (cursor == formula.Length || formula[cursor] != first)
                    {
                        kind = first == '"' ? ReferenceTokenKind.String : ReferenceTokenKind.Sheet;
                        break;
                    }
                    cursor++;
                }
            }
            else if (first == '#')
            {
                while (cursor < formula.Length && (char.IsAsciiLetterOrDigit(formula[cursor]) || formula[cursor] is '!' or '/' or '?' or '_'))
                    cursor++;
            }
            else if (char.IsDigit(first))
            {
                while (cursor < formula.Length && (char.IsAsciiDigit(formula[cursor]) || formula[cursor] == '.'))
                    cursor++;
                if (cursor < formula.Length && formula[cursor] is 'e' or 'E')
                {
                    cursor++;
                    if (cursor < formula.Length && formula[cursor] is '+' or '-')
                        cursor++;
                    while (cursor < formula.Length && char.IsAsciiDigit(formula[cursor])) cursor++;
                }
            }
            else if (char.IsLetter(first) || first is '_' or '$' or '\\')
            {
                kind = ReferenceTokenKind.Word;
                while (cursor < formula.Length && (char.IsLetterOrDigit(formula[cursor]) || formula[cursor] is '_' or '.' or '$' or '\\'))
                    cursor++;
            }
            result.Add(new ReferenceToken(start, cursor, formula[start..cursor], kind));
        }
        return result;
    }
}
