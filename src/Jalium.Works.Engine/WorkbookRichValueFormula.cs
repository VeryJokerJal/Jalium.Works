namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial class Evaluation
    {
        internal WorksheetRichValue? RichValue(CellArea area) => Sheet(area.Sheet)?.Cells
            .GetValueOrDefault(new CellAddress(area.Range.Top, area.Range.Left))?.RichValue;
    }

    private sealed partial record Function
    {
        private FormulaValue FieldValue(Evaluation context)
        {
            if (Arguments.Count != 2) return FormulaValue.Error("#VALUE!");
            var target = ResolveReferences(Arguments[0], context);
            if (target.Area is not { Rows: 1, Columns: 1 } area)
                return target.Value.Kind == FormulaValueKind.Error ? target.Value : FormulaValue.Error("#VALUE!");
            // Enter the normal dependency graph even if the current snapshot is missing or the cell is blank.
            var result = area.At(context, 0, 0);
            if (result.Kind == FormulaValueKind.Error) return result;
            var key = Arguments[1].Evaluate(context);
            if (key.Kind == FormulaValueKind.Error) return key;
            if (key.Kind != FormulaValueKind.Text || string.IsNullOrWhiteSpace(key.Text)) return FormulaValue.Error("#VALUE!");
            return context.RichValue(area)?.FindField(key.Text)?.Value ?? FormulaValue.Error("#FIELD!");
        }
    }
}
