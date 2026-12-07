using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

/// <summary>A formula-backed member of a source field. Items are evaluated in definition order at intersections.</summary>
public sealed record WorkbookPivotCalculatedItem(int Field, string Name, string Formula);

internal readonly record struct PivotAggregateInput(int Field, WorkbookPivotAggregate Aggregate);

internal sealed record PivotItemValues(Dictionary<PivotAggregateInput, int> Indices, FormulaValue[] Values)
{
    internal FormulaValue Get(int field, WorkbookPivotAggregate aggregate) => Values[Indices[new(field, aggregate)]];
}

public static partial class WorkbookPivots
{
    /// <summary>Adds, edits or removes an item on a source field in a pivot draft.</summary>
    public static WorkbookPivotDefinition ConfigureCalculatedItem(WorkbookPivotDefinition definition, WorkbookPivotCache cache,
        int field, string name, string? formula)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(name);
        name = name.Trim();
        if (!ValidCalculatedName(name) || definition.CalculatedItems.IsDefault || (uint)field >= (uint)cache.Fields.Length)
            throw new WorksheetPivotException("请选择源字段并输入有效的计算项名称。");

        var existing = definition.CalculatedItems;
        int index = -1;
        for (int slot = 0; slot < existing.Length; slot++)
            if (existing[slot].Field == field && string.Equals(existing[slot].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                index = slot;
                name = existing[slot].Name;
                break;
            }

        var dates = PrepareDates(definition.DateGroups, cache);
        if (formula is null)
        {
            if (index < 0) return definition;
            var member = FormulaValue.String(name);
            if (PrepareCalculatedItems(definition, cache, dates.Values).Any(item => item.Definition.Field == field &&
                !Members.Equals(item.Value, member) && item.References.Any(reference => reference.Position is null &&
                    !reference.Missing && Members.Equals(reference.Member, member))))
                throw new WorksheetPivotException("其他计算项仍引用此项目。请先修改引用公式。");
            var next = definition with
            {
                CalculatedItems = existing.RemoveAt(index),
                CollapsedMembers = [.. definition.CollapsedMembers.Where(item => item.Field != field || !Members.Equals(item.Value, member))]
            };
            if (definition.AxisOptions is not { } options) return next;
            var changed = options with
            {
                HiddenMembers = [.. options.HiddenMembers.Where(item => item.Field != field || !Members.Equals(item.Value, member))],
                Sorts = [.. options.Sorts.Select(sort =>
                {
                    var axis = definition.RowFields.Contains(sort.Field) ? definition.ColumnFields : definition.RowFields;
                    int position = axis.IndexOf(field);
                    return position >= 0 && position < sort.OppositeAxisPath.Length && Members.Equals(sort.OppositeAxisPath[position], member)
                        ? sort with { OppositeAxisPath = [] } : sort;
                })]
            };
            return next with { AxisOptions = changed.IsEmpty ? null : changed };
        }

        formula = formula.Trim();
        if (!formula.StartsWith('=')) formula = "=" + formula;
        var added = new WorkbookPivotCalculatedItem(field, name, formula);
        int edited = index >= 0 ? index : existing.Length;
        var draft = definition with { CalculatedItems = index >= 0 ? existing.SetItem(index, added) : existing.Add(added) };
        var compiled = PrepareCalculatedItems(draft, cache, dates.Values, edited);
        return draft with { CalculatedItems = draft.CalculatedItems.SetItem(edited, added with { Formula = compiled[edited].Canonical }) };
    }

    private readonly record struct PivotItemReference(FormulaValue Member, int? Position = null, bool Relative = false, bool Missing = false);
    private sealed record PivotItemFormula(WorkbookPivotCalculatedItem Definition, FormulaValue Value, int Order, string Canonical,
        ImmutableArray<PivotItemReference> References, Func<Func<int, FormulaValue>, FormulaValue> Evaluate);

    private static ImmutableArray<PivotItemFormula> PrepareCalculatedItems(WorkbookPivotDefinition definition,
        WorkbookPivotCache raw, WorkbookPivotCache layout, int strict = -1)
    {
        var items = definition.CalculatedItems;
        if (items.IsDefault || items.Length > MaximumOutputCells)
            throw new WorksheetPivotException("计算项超出透视表的项目预算。");
        if (items.IsEmpty) return [];
        if (definition.Measures.Any(measure => measure.Aggregate == WorkbookPivotAggregate.Average))
            throw new WorksheetPivotException("包含计算项的透视表支持求和与计数。请先更改平均值字段的汇总方式。");
        if (items.Any(item => item is null || (uint)item.Field >= (uint)raw.Fields.Length || layout.GroupedMembers.ContainsKey(item.Field) ||
            !ValidCalculatedName(item.Name) || item.Formula is null))
            throw new WorksheetPivotException("计算项需要一个有效的未分组源字段、唯一名称和公式。");
        if (definition.Filters.Any(filter => items.Any(item => item.Field == filter.Field)))
            throw new WorksheetPivotException("包含计算项的字段可以放入行区或列区。");
        if (items.Sum(item => (long)item.Formula.Length + item.Name.Length) > MaximumWorkbookCacheCells)
            throw new WorksheetPivotException("计算项公式超出透视表的计算预算。");

        var domains = new Dictionary<int, Dictionary<string, FormulaValue>>();
        foreach (int field in items.Select(item => item.Field).Distinct())
        {
            var domain = new Dictionary<string, FormulaValue>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in MembersFor(raw, field, includeMissing: true)) domain.TryAdd(ItemOperandName(value), value);
            domains.Add(field, domain);
        }

        foreach (var item in items)
            if (!domains[item.Field].TryAdd(item.Name, FormulaValue.String(item.Name)))
                throw new WorksheetPivotException($"计算项“{item.Name}”与同一字段中的项目重名。");

        var plans = ImmutableArray.CreateBuilder<PivotItemFormula>(items.Length);
        for (int index = 0; index < items.Length; index++)
        {
            var item = items[index];
            string fieldName = raw.Fields[item.Field];
            var replacements = new List<(int Start, int Length, string Text)>();
            var references = ImmutableArray.CreateBuilder<PivotItemReference>();
            var evaluate = WorkbookCalculation.CompilePivotFormula(item.Formula, operand =>
            {
                string member = operand.Member?.Trim() ?? operand.Name;
                string referenceText;
                PivotItemReference reference;
                if (operand.Member is not null && !string.Equals(operand.Name, fieldName, StringComparison.OrdinalIgnoreCase))
                    throw new WorksheetPivotException("计算项公式可以引用同一字段中的项目。");

                if (operand.Member is not null &&
                    int.TryParse(member, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int position))
                {
                    reference = new(FormulaValue.Blank, position, member.StartsWith('+') || member.StartsWith('-'));
                    referenceText = member;
                }
                else
                {
                    if (operand.Member is not null && member.StartsWith('\''))
                    {
                        if (member.Length < 2 || !member.EndsWith('\'')) throw new WorksheetPivotException("计算项引用的引号未闭合。");
                        member = member[1..^1].Replace("''", "'", StringComparison.Ordinal);
                    }
                    bool found = domains[item.Field].TryGetValue(member, out var value);
                    if (!found && index == strict) throw new WorksheetPivotException($"找不到计算项公式引用的项目“{member}”。");
                    reference = new(value, Missing: !found);
                    referenceText = QuoteItemOperand(found ? ItemOperandName(value) : member);
                }
                replacements.Add((operand.Start, operand.Length, $"{QuoteItemOperand(fieldName)}[{referenceText}]"));
                references.Add(reference);
                return references.Count - 1;
            }, itemReferences: true);
            var formula = new StringBuilder(item.Formula);
            for (int change = replacements.Count - 1; change >= 0; change--)
            {
                var replacement = replacements[change];
                formula.Remove(replacement.Start, replacement.Length);
                formula.Insert(replacement.Start, replacement.Text);
            }
            plans.Add(new(item, FormulaValue.String(item.Name), index, formula.ToString(), references.ToImmutable(), evaluate));
        }
        var result = plans.MoveToImmutable();
        ValidateItemDependencies(result);
        return result;
    }

    internal static string ItemOperandName(FormulaValue value) => value.Kind == FormulaValueKind.Blank
        ? "(blank)" : value.Display(culture: CultureInfo.InvariantCulture);

    private static string QuoteItemOperand(string name) => name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') &&
        name.All(character => char.IsLetterOrDigit(character) || character is '_' or '.') && !bool.TryParse(name, out _)
        ? name : "'" + name.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static void ValidateItemDependencies(ImmutableArray<PivotItemFormula> items)
    {
        var fields = items.GroupBy(item => item.Definition.Field)
            .ToDictionary(field => field.Key, field => field.ToDictionary(item => item.Value, Members));
        var incoming = new int[items.Length];
        var users = new List<int>?[items.Length];
        foreach (var item in items)
        {
            var members = fields[item.Definition.Field];
            foreach (var reference in item.References.Where(item => item.Position is null && !item.Missing)
                .Select(item => item.Member).Distinct(Members))
            {
                if (!members.TryGetValue(reference, out var source)) continue;
                (users[source.Order] ??= []).Add(item.Order);
                incoming[item.Order]++;
            }
        }
        var ready = new Queue<int>(Enumerable.Range(0, items.Length).Where(index => incoming[index] == 0));
        int visited = 0;
        while (ready.TryDequeue(out int next))
        {
            visited++;
            if (users[next] is not { } dependent) continue;
            foreach (int index in dependent)
                if (--incoming[index] == 0) ready.Enqueue(index);
        }
        if (visited != items.Length) throw new WorksheetPivotException("计算项公式存在循环引用。");
    }
}
