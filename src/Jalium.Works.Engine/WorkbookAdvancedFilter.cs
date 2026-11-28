using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

internal sealed record WorksheetAdvancedFilterPlan(ImmutableArray<int> MatchingRows, ImmutableArray<int> FilteredRows,
    WorksheetRangeAddress? Output, int OccupiedCells, ImmutableDictionary<CellAddress, Cell?> Writes);

public sealed partial class WorkbookCalculation
{
    internal WorksheetAdvancedFilterPlan PlanAdvancedFilter(ApplyWorksheetAdvancedFilter command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var evaluation = new WorkbookCalculation(SourceWorkbook, _evaluationTime);
        evaluation.EnsureSpillPlan();
        evaluation._remaining = WorksheetFilters.MaximumCriteriaApplications * 4;
        return evaluation.EvaluateAdvancedFilter(command, token);
    }

    private WorksheetAdvancedFilterPlan EvaluateAdvancedFilter(ApplyWorksheetAdvancedFilter command, CancellationToken token)
    {
        var range = command.Source;
        if (!WorksheetAdvancedFilters.Valid(range, command.SheetId, command.Criteria, command.CopyTo))
            throw new InvalidDataException("数据与条件区域必须含标题和数据，提取位置须选择单元格或一行标题。");
        if (command.Criteria is { Range.Count: > WorksheetFilters.MaximumCriteriaApplications })
            throw new InvalidDataException("高级筛选条件区域超出计算预算。");

        var source = Sheet(command.SheetId);
        if (source.Merges.Any(merge => merge.Range.Intersects(new CellRange(range.Start, new(range.Top, range.Right)))))
            throw new InvalidDataException("数据区域的标题行包含合并单元格。");
        var columns = Enumerable.Range(range.Left, range.Right - range.Left + 1).ToArray();
        var fields = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (int column in columns)
        {
            string name = Header(source, new(range.Top, column));
            if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("数据区域的首行必须为每列提供标题。");
            fields.TryAdd(name, column);
        }

        var groups = new List<AdvancedCriterion[]>();
        var criteria = command.Criteria is { } tests ? Sheet(tests.SheetId) : source;
        if (command.Criteria is { Range: var ruleRange })
        {
            int[] mapped = Enumerable.Range(ruleRange.Left, ruleRange.Right - ruleRange.Left + 1)
                .Select(column => fields.GetValueOrDefault(Header(criteria, new(ruleRange.Top, column)), -1)).ToArray();
            for (int row = ruleRange.Top + 1; row <= ruleRange.Bottom; row++)
            {
                token.ThrowIfCancellationRequested();
                var group = new List<AdvancedCriterion>();
                for (int index = 0; index < mapped.Length; index++)
                {
                    Spend();
                    var address = new CellAddress(row, ruleRange.Left + index);
                    if (mapped[index] < 0)
                    {
                        var cell = criteria.Cells.GetValueOrDefault(address);
                        if (cell is { IsFormula: true }) group.Add(new(-1, null, address, cell.Input));
                        else if (!IsBlank(FilterCell(criteria, address).Value)) group.Add(new(-1, null, address, null));
                    }
                    else
                    {
                        var value = FilterCell(criteria, address).Value;
                        if (!IsBlank(value)) group.Add(new(mapped[index], AdvancedCondition(value), address, null));
                    }
                    CheckBudget();
                }
                groups.Add([.. group]);
            }
        }

        Worksheet? destination = null;
        bool createHeaders = false;
        if (command.CopyTo is { } extract)
        {
            destination = Sheet(extract.SheetId);
            bool emptyStart = extract.Range.Count == 1 && IsBlank(Read(destination, extract.Range.Start).Value);
            createHeaders = emptyStart;
            if (!emptyStart)
            {
                columns = Enumerable.Range(extract.Range.Left, extract.Range.Right - extract.Range.Left + 1)
                    .Select(column =>
                    {
                        var address = new CellAddress(extract.Range.Top, column);
                        return fields.TryGetValue(Header(destination, address), out int mapped) ? mapped :
                            throw new InvalidDataException($"提取标题 {address} 与数据区域的列标题不匹配。");
                    }).ToArray();
            }
        }

        var matched = ImmutableArray.CreateBuilder<int>();
        var filtered = ImmutableArray.CreateBuilder<int>();
        var comparedRows = command.UniqueOnly ? new HashSet<string[]>(new AdvancedRowComparer()) : null;
        var comparison = new Evaluation(this, source);
        bool matchesAll = groups.Count == 0 || groups.Any(group => group.Length == 0);
        for (int row = range.Top + 1; row <= range.Bottom; row++)
        {
            token.ThrowIfCancellationRequested();
            Spend();
            if ((matchesAll || groups.Any(group => group.All(test => Matches(test, row)))) &&
                (comparedRows is null || comparedRows.Add(columns.Select(column => Display(source, new(row, column))).ToArray())))
                matched.Add(row);
            else if (destination is null)
                filtered.Add(row);
        }

        if (command.CopyTo is not { } target || destination is null)
            return new(matched.ToImmutable(), filtered.ToImmutable(), null, 0, ImmutableDictionary<CellAddress, Cell?>.Empty);

        var top = target.Range.Start;
        var bottom = new CellAddress(top.Row + matched.Count, top.Column + columns.Length - 1);
        var output = new CellRange(top, bottom);
        ValidateOutput(output);
        var previous = source.AdvancedFilter;
        CellRange? oldOutput = previous?.ExtractHeaders is { } headers && headers.SheetId == target.SheetId &&
            headers.Range.Start == top ? previous.LastExtract : null;
        if (oldOutput is { } prior) ValidateOutput(prior);

        int occupied = 0;
        var writes = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        if (createHeaders)
            for (int index = 0; index < columns.Length; index++)
                Write(new(top.Row, top.Column + index), CopyValue(source, new(range.Top, columns[index])));
        for (int row = 0; row < matched.Count; row++)
        {
            token.ThrowIfCancellationRequested();
            for (int column = 0; column < columns.Length; column++)
                Write(new(top.Row + row + 1, top.Column + column), CopyValue(source, new(matched[row], columns[column])));
        }
        if (oldOutput is { } tail)
            foreach (var (address, _) in destination.Cells)
            {
                token.ThrowIfCancellationRequested();
                if (tail.Contains(address) && !output.Contains(address))
                    Write(address, null);
            }
        return new(matched.ToImmutable(), [], new(target.SheetId, output), occupied, writes.ToImmutable());

        Worksheet Sheet(Guid id) => _sheets.TryGetValue(id, out var sheet) ? sheet :
            throw new ArgumentException("高级筛选引用的工作表不存在。", nameof(command));

        string Header(Worksheet sheet, CellAddress address)
        {
            var (value, style) = Read(sheet, address);
            return value.Kind == FormulaValueKind.Error ? "" : value.Display(style, CultureInfo.InvariantCulture, DateSystem);
        }

        bool Matches(AdvancedCriterion rule, int row)
        {
            Spend();
            if (rule.Condition is { } condition)
            {
                var value = Read(source, new(row, rule.Column)).Value;
                bool? hit = condition.Matches(comparison, value);
                if (hit is null) ThrowBudget();
                return hit.GetValueOrDefault();
            }
            if (rule.Formula is not { } formula) return false;
            int offset = row - range.Top - 1;
            var relocated = WorkbookReferences.Relocate(formula, offset, 0);
            try
            {
                var address = new CellAddress(rule.Address.Row + offset, rule.Address.Column);
                if (!address.IsValid) return false;
                var value = new FormulaParser(relocated[1..]).Parse().Evaluate(new Evaluation(this, criteria, address));
                CheckBudget(value);
                return value.Kind is FormulaValueKind.Boolean or FormulaValueKind.Number && value.Number != 0;
            }
            catch (FormulaSyntaxException)
            {
                return false;
            }
        }

        (FormulaValue Value, CellStyle? Style) Read(Worksheet sheet, CellAddress address)
        {
            Spend();
            var result = FilterCell(sheet, address);
            CheckBudget(result.Value);
            return result;
        }

        string Display(Worksheet sheet, CellAddress address)
        {
            var (value, style) = Read(sheet, address);
            return value.Display(style, CultureInfo.InvariantCulture, DateSystem);
        }

        Cell? CopyValue(Worksheet sheet, CellAddress address)
        {
            var (value, style) = Read(sheet, address);
            style = style is null ? null : style with { Locked = null, HiddenFormula = false };
            return value.Kind switch
            {
                FormulaValueKind.Blank => style is null ? null : new Cell("", Style: style),
                FormulaValueKind.Number => new Cell(value.Number.ToString("R", CultureInfo.InvariantCulture), CellValueKind.Number, style),
                FormulaValueKind.Boolean => new Cell(value.Number != 0 ? "TRUE" : "FALSE", CellValueKind.Boolean, style),
                FormulaValueKind.Error => new Cell(value.Text ?? "#VALUE!", CellValueKind.Error, style),
                _ => new Cell(value.Text ?? "", CellValueKind.Text, style)
            };
        }

        void ValidateOutput(CellRange targetRange)
        {
            if (!WorksheetAdvancedFilters.ValidRange(targetRange) || targetRange.Count > DocumentValidation.MaximumCells)
                throw new InvalidDataException("提取结果超出工作表边界或单元格预算。");
            if (target.SheetId == source.Id && (targetRange.Intersects(range) ||
                    source.AdvancedFilter is { IsActive: true } applied && targetRange.Intersects(applied.Source)) ||
                command.Criteria is { } condition && target.SheetId == condition.SheetId && targetRange.Intersects(condition.Range))
                throw new InvalidDataException("提取结果不能覆盖源数据或条件区域。");
            if (destination.Merges.Any(merge => merge.Range.Intersects(targetRange)))
                throw new InvalidDataException("提取区域包含合并单元格。");
        }

        void Write(CellAddress address, Cell? value)
        {
            var current = destination.Cells.GetValueOrDefault(address);
            if (current == value) return;
            if (current is { Input.Length: > 0 } || current?.Style is not null) occupied++;
            if (destination.Protection is not null) _ = WorksheetProtectionPolicy.CheckCellChange(destination, address, value);
            writes[address] = value;
        }

        void Spend() { if (--_remaining < 0) ThrowBudget(); }
        void CheckBudget(FormulaValue value = default) { if (_remaining < 0 || value is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" }) ThrowBudget(); }
        static void ThrowBudget() => throw new InvalidDataException("高级筛选超出计算预算。");
    }

    private Condition AdvancedCondition(FormulaValue value)
    {
        var condition = Condition.Parse(value);
        if (value.Kind != FormulaValueKind.Text || condition.Operand is not { Kind: FormulaValueKind.Text, Text: { } text }) return condition;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
            WorkbookCalendar.TryGetSerial(date, default, DateSystem, out var serial))
            return new Condition(condition.Operator, FormulaValue.Numeric(serial), null);
        return value.Text is { Length: > 0 } original && original[0] is not ('<' or '>' or '=')
            ? Condition.Parse(FormulaValue.String(original + "*")) : condition;
    }

    private static bool IsBlank(FormulaValue value) => value.Kind == FormulaValueKind.Blank || value is { Kind: FormulaValueKind.Text, Text.Length: 0 };

    private sealed record AdvancedCriterion(int Column, Condition? Condition, CellAddress Address, string? Formula);

    private sealed class AdvancedRowComparer : IEqualityComparer<string[]>
    {
        public bool Equals(string[]? left, string[]? right) => ReferenceEquals(left, right) ||
            left is not null && right is not null && left.SequenceEqual(right, StringComparer.OrdinalIgnoreCase);

        public int GetHashCode(string[] row)
        {
            var hash = new HashCode();
            foreach (string field in row) hash.Add(field, StringComparer.OrdinalIgnoreCase);
            return hash.ToHashCode();
        }
    }
}
