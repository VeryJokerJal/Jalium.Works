using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>A value field whose formula uses summed source fields and other calculated fields.</summary>
public sealed record WorkbookPivotCalculatedField(string Name, string Formula);

public static partial class WorkbookPivots
{
    /// <summary>Adds, updates or removes a calculated field. New fields can be placed in Values immediately.</summary>
    public static WorkbookPivotDefinition ConfigureCalculatedField(WorkbookPivotDefinition definition, WorkbookPivotCache cache,
        string name, string? formula, bool addToValues = true)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(name);
        name = name.Trim();
        if (!ValidCalculatedName(name) || definition.CalculatedFields.IsDefault)
            throw new WorksheetPivotException("请输入有效的计算字段名称。");

        var dates = PrepareDates(definition.DateGroups, cache);
        int first = dates.Values.Fields.Length;
        var existing = definition.CalculatedFields;
        int slot = -1;
        for (int index = 0; index < existing.Length; index++)
            if (string.Equals(existing[index].Name, name, StringComparison.OrdinalIgnoreCase)) { slot = index; break; }
        var measures = definition.Measures;
        if (formula is null)
        {
            if (slot < 0) return definition;
            int removed = first + slot;
            existing = existing.RemoveAt(slot);
            measures = [.. measures.Where(value => value.Field != removed)
                .Select(value => value.Field > removed ? value with { Field = value.Field - 1 } : value)];
        }
        else
        {
            formula = formula.Trim();
            if (!formula.StartsWith('=')) formula = "=" + formula;
            var field = new WorkbookPivotCalculatedField(slot < 0 ? name : existing[slot].Name, formula);
            if (slot < 0)
            {
                slot = existing.Length;
                existing = existing.Add(field);
            }
            else
                existing = existing.SetItem(slot, field);
            if (addToValues && measures.All(value => value.Field != first + slot))
            {
                if (measures.Length >= MaximumMeasures) throw new WorksheetPivotException("值区域最多可放置 16 个字段。");
                measures = measures.Add(new(first + slot, WorkbookPivotAggregate.Sum));
            }
        }
        var updated = definition with { CalculatedFields = existing, Measures = measures };
        var fields = IncludeCalculatedFields(updated, dates.Values);
        _ = PrepareCalculatedFields(updated, cache, fields);
        return updated with { AxisOptions = RetainAxisOptions(definition, updated, fields) };
    }

    private static bool ValidCalculatedName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 255 && !name.Any(char.IsControl);

    private static WorkbookPivotCache IncludeCalculatedFields(WorkbookPivotDefinition definition, WorkbookPivotCache cache)
    {
        var calculations = definition.CalculatedFields;
        if (calculations.IsDefault || calculations.Length + cache.Fields.Length > MaximumLayoutFields)
            throw new WorksheetPivotException("计算字段超出透视表的字段预算。");
        if (calculations.IsEmpty) return definition.CalculatedItems.IsEmpty ? cache : cache with { CalculatedItems = definition.CalculatedItems };
        var names = cache.Fields.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var field in calculations)
            if (field is null || !ValidCalculatedName(field.Name) || !names.Add(field.Name) || field.Formula is null)
                throw new WorksheetPivotException("计算字段名称必须唯一，且不能与现有字段同名。");
        var fields = cache.Fields.AddRange(calculations.Select(field => field.Name));
        if ((long)fields.Length * cache.Records.Length > MaximumWorkbookCacheCells)
            throw new WorksheetPivotException("计算字段超出透视表的布局预算。");
        // Values are evaluated at a report coordinate. The field layout exposes blank slots for derived measures.
        var blanks = ImmutableArray.CreateRange(new FormulaValue[calculations.Length]);
        return cache with
        {
            Fields = fields, FirstCalculatedField = cache.Fields.Length, CalculatedItems = definition.CalculatedItems,
            Records = [.. cache.Records.Select(row => row with { Values = row.Values.AddRange(blanks) })]
        };
    }

    private sealed record PivotFieldFormula(Func<Func<int, FormulaValue>, FormulaValue> Evaluate, int[] References);
    private sealed record PivotFieldInputs(int[] Source, int[] Calculated);

    private static PivotCalculatedFields PrepareCalculatedFields(WorkbookPivotDefinition definition, WorkbookPivotCache raw,
        WorkbookPivotCache layout)
    {
        var fields = definition.CalculatedFields;
        if (fields.IsEmpty) return new(raw, layout, [], []);
        var names = raw.Fields.Concat(fields.Select(field => field.Name)).Select((name, index) => (name, index))
            .ToDictionary(field => field.name, field => field.index, StringComparer.OrdinalIgnoreCase);
        var formulas = new PivotFieldFormula[fields.Length];
        for (int index = 0; index < formulas.Length; index++)
        {
            var field = fields[index];
            var references = new HashSet<int>();
            var evaluate = WorkbookCalculation.CompilePivotFormula(field.Formula, reference =>
            {
                if (!names.TryGetValue(reference, out int member))
                    throw new WorksheetPivotException($"计算字段“{field.Name}”引用了未知字段“{reference}”。");
                references.Add(member);
                return member;
            });
            formulas[index] = new(evaluate, [.. references]);
        }

        var inputs = new PivotFieldInputs[fields.Length];
        var pending = new HashSet<int>();
        for (int index = 0; index < formulas.Length; index++) ResolveInputs(index);
        return new(raw, layout, formulas, inputs);

        PivotFieldInputs ResolveInputs(int index)
        {
            if (inputs[index] is { } ready) return ready;
            if (!pending.Add(index)) throw new WorksheetPivotException($"计算字段“{fields[index].Name}”存在循环引用。");
            var columns = new SortedSet<int>();
            var seen = new HashSet<int>();
            var calculated = new List<int>();
            foreach (int dependency in formulas[index].References)
            {
                if (dependency < raw.Fields.Length)
                {
                    columns.Add(dependency);
                    continue;
                }
                int member = dependency - raw.Fields.Length;
                var prior = ResolveInputs(member);
                columns.UnionWith(prior.Source);
                foreach (int field in prior.Calculated)
                    if (seen.Add(field)) calculated.Add(field);
                if (seen.Add(member)) calculated.Add(member);
            }
            pending.Remove(index);
            return inputs[index] = new([.. columns], [.. calculated]);
        }
    }

    private sealed class PivotCalculatedFields(WorkbookPivotCache source, WorkbookPivotCache layout, PivotFieldFormula[] formulas, PivotFieldInputs[] inputs)
    {
        internal MeasurePlan Measure(WorkbookPivotMeasure measure) => new(this, measure);

        internal ImmutableArray<PivotAggregateInput> ItemInputs(ImmutableArray<WorkbookPivotMeasure> measures)
        {
            var values = new HashSet<PivotAggregateInput>();
            foreach (var measure in measures)
            {
                int position = measure.Field - First;
                if (position < 0) values.Add(new(measure.Field, measure.Aggregate));
                else foreach (int field in Inputs[position].Source) values.Add(new(field, WorkbookPivotAggregate.Sum));
            }
            return [.. values];
        }

        internal ImmutableArray<FormulaValue> RawValues(WorkbookPivotSourceRecord record) =>
            Source.Records[record.Row - Source.Records[0].Row].Values;

        internal sealed class MeasurePlan(PivotCalculatedFields owner, WorkbookPivotMeasure measure)
        {
            internal bool IsCalculated => measure.Field >= owner.First;

            internal void Add(ref MeasureSummary summary, WorkbookPivotSourceRecord record)
            {
                int index = measure.Field - owner.First;
                if (index < 0)
                {
                    if (record.ItemValues is not { } item) summary.Direct.Add(record.Values[measure.Field]);
                    else
                    {
                        var value = item.Get(measure.Field, measure.Aggregate);
                        if (measure.Aggregate == WorkbookPivotAggregate.Count)
                        {
                            if (summary.ItemCount.Kind != FormulaValueKind.Error)
                                summary.ItemCount = value.Kind == FormulaValueKind.Error ? value :
                                    FormulaValue.Numeric(summary.ItemCount.Number + value.Number);
                        }
                        else summary.Direct.Add(value);
                    }
                }
                else
                {
                    var operands = owner.Inputs[index].Source;
                    if (operands.Length == 0) return;
                    var sums = summary.Inputs ??= new Summary[operands.Length];
                    if (record.ItemValues is { } item)
                    {
                        for (int operand = 0; operand < operands.Length; operand++)
                            sums[operand].Add(item.Get(operands[operand], WorkbookPivotAggregate.Sum));
                    }
                    else
                    {
                        var raw = owner.RawValues(record);
                        for (int operand = 0; operand < operands.Length; operand++) sums[operand].Add(raw[operands[operand]]);
                    }
                }
            }

            internal FormulaValue Result(MeasureSummary summary)
            {
                int index = measure.Field - owner.First;
                if (index < 0)
                {
                    var total = summary.Direct.Result(measure.Aggregate);
                    return summary.ItemCount.Kind switch
                    {
                        FormulaValueKind.Blank => total,
                        FormulaValueKind.Error => summary.ItemCount,
                        _ => FormulaValue.Numeric(total.Number + summary.ItemCount.Number)
                    };
                }
                if (summary.AcrossError is { } error) return error;
                var inputs = owner.Inputs[index];
                var results = inputs.Calculated.Length == 0 ? [] : new FormulaValue[owner.Formulas.Length];
                foreach (int field in inputs.Calculated)
                    results[field] = PivotNumericResult(owner.Formulas[field].Evaluate(Read));
                return PivotNumericResult(owner.Formulas[index].Evaluate(Read));

                FormulaValue Read(int field)
                {
                    int calculated = field - owner.Source.Fields.Length;
                    if (calculated >= 0) return results[calculated];
                    var value = summary.Inputs is { } sums
                        ? sums[Array.BinarySearch(inputs.Source, field)].Result(WorkbookPivotAggregate.Sum) : FormulaValue.Blank;
                    return value.Kind == FormulaValueKind.Blank ? FormulaValue.Numeric(0) : value;
                }
            }
        }

        private int First => layout.FirstCalculatedField;
        private WorkbookPivotCache Source => source;
        private PivotFieldFormula[] Formulas => formulas;
        private PivotFieldInputs[] Inputs => inputs;
    }

    private static FormulaValue PivotNumericResult(FormulaValue result) => result.Kind switch
    {
        FormulaValueKind.Boolean => FormulaValue.Numeric(result.Number),
        FormulaValueKind.Text => FormulaValue.Error("#VALUE!"),
        _ => result
    };

    private struct MeasureSummary
    {
        internal Summary Direct;
        internal FormulaValue ItemCount;
        internal Summary[]? Inputs;
        internal FormulaValue? AcrossError;
    }
}
