namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed record ComputedRange(Expression First, Expression Last) : Expression
    {
        internal override bool MayReturnArray => true;
        internal AreaResult Resolve(Evaluation context)
        {
            var first = Function.ResolveArea(First, context);
            if (first.Area is not { } from) return first;
            var last = Function.ResolveArea(Last, context);
            if (last.Area is not { } to) return last;

            var source = context.Resolve(from);
            var target = context.Resolve(to);
            if (source.Area is not { } start || target.Area is not { } finish ||
                !StringComparer.OrdinalIgnoreCase.Equals(start.Sheet, finish.Sheet))
                return AreaResult.Failure("#REF!");

            var topLeft = new CellAddress(Math.Min(start.Range.Top, finish.Range.Top), Math.Min(start.Range.Left, finish.Range.Left));
            var bottomRight = new CellAddress(Math.Max(start.Range.Bottom, finish.Range.Bottom), Math.Max(start.Range.Right, finish.Range.Right));
            return AreaResult.Reference(new(new(topLeft, bottomRight), start.Sheet));
        }

        protected override FormulaValue EvaluateCore(Evaluation context)
        {
            var result = Resolve(context);
            return result.Area is { } area ? context.ScalarReference(area) : result.Error;
        }
    }

    private static bool TryR1C1Area(string text, CellAddress origin, out CellArea area)
    {
        area = default;
        ReadOnlySpan<char> input = text.AsSpan().Trim();
        int bang = input.LastIndexOf('!');
        string? sheet = null;
        if (bang >= 0)
        {
            var qualifier = input[..bang];
            if (qualifier.IsEmpty) return false;
            if (qualifier[0] == '\'')
            {
                if (qualifier.Length <= 2 || qualifier[^1] != '\'') return false;
                sheet = qualifier[1..^1].ToString().Replace("''", "'", StringComparison.Ordinal);
            }
            else sheet = qualifier.ToString();
            input = input[(bang + 1)..];
        }

        if (!WorkbookReferences.TryReadR1C1Range(input, origin, out var range)) return false;
        area = new(range, sheet);
        return true;
    }
}
