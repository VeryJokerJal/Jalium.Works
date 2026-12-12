namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial record Function
    {
        private bool IsInferenceFunction => Name is
            "T.DIST" or "T.DIST.2T" or "T.DIST.RT" or "T.INV" or "T.INV.2T" or "T.TEST" or "TDIST" or "TINV" or "TTEST" or
            "F.DIST" or "F.DIST.RT" or "F.INV" or "F.INV.RT" or "F.TEST" or "FDIST" or "FINV" or "FTEST";

        private FormulaValue Inference(Evaluation context)
        {
            try
            {
                if (Name is "T.TEST" or "TTEST" or "F.TEST" or "FTEST") return TestSamples(context);
                int count = Name switch
                {
                    "T.DIST" or "TDIST" => 3,
                    "F.DIST" => 4,
                    "F.INV" or "F.INV.RT" or "F.DIST.RT" or "FINV" or "FDIST" => 3,
                    _ => 2
                };
                if (Arguments.Count != count) return FormulaValue.Error("#VALUE!");
                Span<double> args = stackalloc double[4];
                for (int i = 0; i < count; i++)
                    if (ArrayNumber(context, i, 0, out args[i]) is { Kind: FormulaValueKind.Error } error) return error;
                bool inverse = Name.Contains("INV", StringComparison.Ordinal);
                if (!context.ChargeArray(inverse ? 4096 : 96)) return FormulaValue.Error("#LIMIT!");
                double x = args[0], degrees = Math.Truncate(args[1]);
                if (degrees < 1) return FormulaValue.Error("#NUM!");
                if (Name[0] == 'F')
                {
                    double denominator = Math.Truncate(args[2]);
                    if (x < 0 || denominator < 1 || inverse && x > 1) return FormulaValue.Error("#NUM!");
                    if (inverse) return FormulaValue.Numeric(StatisticalInference.FCritical(x, degrees, denominator, Name != "F.INV"));
                    if (Name == "F.DIST" && args[3] == 0)
                        return FormulaValue.Numeric(StatisticalInference.FDensity(x, degrees, denominator));
                    return FormulaValue.Numeric(StatisticalInference.FProbability(x, degrees, denominator, Name != "F.DIST"));
                }
                if (inverse)
                {
                    if (x is <= 0 or > 1) return FormulaValue.Error("#NUM!");
                    if (Name != "T.INV") return FormulaValue.Numeric(StatisticalInference.StudentCritical(x, degrees));
                    if (x == 1) return FormulaValue.Error("#NUM!");
                    double critical = StatisticalInference.StudentCritical(2 * Math.Min(x, 1 - x), degrees);
                    return FormulaValue.Numeric(x < .5 ? -critical : critical);
                }
                if (Name == "T.DIST" && args[2] == 0)
                    return FormulaValue.Numeric(StatisticalInference.StudentDensity(x, degrees));
                if (Name == "TDIST" && Math.Truncate(args[2]) is not (1 or 2) || x < 0 && Name is "TDIST" or "T.DIST.2T")
                    return FormulaValue.Error("#NUM!");
                double p = StatisticalInference.StudentTwoTail(x, degrees);
                if (Name == "T.DIST.2T" || Name == "TDIST" && Math.Truncate(args[2]) == 2) return FormulaValue.Numeric(p);
                return FormulaValue.Numeric((Name == "T.DIST") == (x < 0) ? p * .5 : 1 - p * .5);
            }
            catch (DivideByZeroException) { return FormulaValue.Error("#DIV/0!"); }
            catch (ArithmeticException) { return FormulaValue.Error("#NUM!"); }
        }

        private FormulaValue TestSamples(Evaluation context)
        {
            bool student = Name[0] == 'T';
            if (Arguments.Count != (student ? 4 : 2)) return FormulaValue.Error("#VALUE!");
            double tails = 2, type = 0;
            if (student)
            {
                if (ArrayNumber(context, 2, 0, out tails) is { Kind: FormulaValueKind.Error } tailError) return tailError;
                if (ArrayNumber(context, 3, 0, out type) is { Kind: FormulaValueKind.Error } typeError) return typeError;
                tails = Math.Truncate(tails);
                type = Math.Truncate(type);
                if (tails is not (1 or 2) || type is not (1 or 2 or 3)) return FormulaValue.Error("#NUM!");
            }
            if (!context.ChargeArray(192)) return FormulaValue.Error("#LIMIT!");
            var first = StatisticsInput.From(context, Arguments[0]);
            var second = StatisticsInput.From(context, Arguments[1]);
            if (first.Error.Kind == FormulaValueKind.Error) return first.Error;
            if (second.Error.Kind == FormulaValueKind.Error) return second.Error;
            if (type == 1 && first.Count != second.Count) return FormulaValue.Error("#N/A");
            var a = new List<double>();
            var b = new List<double>();
            using var left = first.Values!.GetEnumerator();
            using var right = second.Values!.GetEnumerator();
            while (true)
            {
                bool hasA = left.MoveNext(), hasB = right.MoveNext();
                if (!hasA && !hasB) break;
                var x = hasA ? left.Current : FormulaValue.Blank;
                var y = hasB ? right.Current : FormulaValue.Blank;
                if (x.Kind == FormulaValueKind.Error) return x;
                if (y.Kind == FormulaValueKind.Error) return y;
                if (type == 1 && (x.Kind != FormulaValueKind.Number || y.Kind != FormulaValueKind.Number)) continue;
                if (x.Kind == FormulaValueKind.Number) a.Add(x.Number);
                if (y.Kind == FormulaValueKind.Number) b.Add(y.Number);
            }
            if (a.Count < 2 || b.Count < 2) return FormulaValue.Error("#DIV/0!");
            if (!student) return FormulaValue.Numeric(StatisticalInference.CompareVariances(
                StatisticalInference.Sample.From([.. a]), StatisticalInference.Sample.From([.. b])));
            var result = StatisticalInference.CompareMeans([.. a], [.. b], (int)type, 0);
            return FormulaValue.Numeric(tails == 1 ? result.TwoTail * .5 : result.TwoTail);
        }
    }
}
