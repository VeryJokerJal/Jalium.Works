namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial record Function
    {
        private FormulaValue DateCalculation(Evaluation context)
        {
            if (Name is "TODAY" or "NOW")
            {
                if (Arguments.Count != 0) return FormulaValue.Error("#VALUE!");
                var day = DateOnly.FromDateTime(context.Time);
                var time = Name == "NOW" ? TimeOnly.FromDateTime(context.Time) : default;
                return WorkbookCalendar.TryGetSerial(day, time, context.DateSystem, out double now)
                    ? FormulaValue.Numeric(now) : FormulaValue.Error("#NUM!");
            }
            if (Name is "DATE" or "TIME")
            {
                if (Arguments.Count != 3) return FormulaValue.Error("#VALUE!");
                Span<double> numbers = stackalloc double[3];
                for (int index = 0; index < Arguments.Count; index++)
                {
                    var value = Arguments[index].Evaluate(context);
                    if (value.Kind == FormulaValueKind.Error) return value;
                    if (!value.TryNumber(out numbers[index])) return FormulaValue.Error("#VALUE!");
                }
                bool valid = Name == "DATE"
                    ? WorkbookCalendar.TryDate(numbers[0], numbers[1], numbers[2], context.DateSystem, out double serial)
                    : WorkbookCalendar.TryTime(numbers[0], numbers[1], numbers[2], out serial);
                return valid ? FormulaValue.Numeric(serial) : FormulaValue.Error("#NUM!");
            }
            if (Arguments.Count != 1) return FormulaValue.Error("#VALUE!");
            var argument = Arguments[0].Evaluate(context);
            if (argument.Kind == FormulaValueKind.Error) return argument;
            if (!argument.TryNumber(out double number)) return FormulaValue.Error("#VALUE!");
            if (Name is "YEAR" or "MONTH" or "DAY")
            {
                if (!WorkbookCalendar.TryDateParts(number, context.DateSystem, out var date))
                    return FormulaValue.Error("#NUM!");
                return FormulaValue.Numeric(Name switch { "YEAR" => date.Year, "MONTH" => date.Month, _ => date.Day });
            }
            if (!double.IsFinite(number) || number < 0) return FormulaValue.Error("#NUM!");
            int seconds = WorkbookCalendar.RoundedSeconds(number);
            return FormulaValue.Numeric(Name switch { "HOUR" => seconds / 3600 % 24, "MINUTE" => seconds / 60 % 60, _ => seconds % 60 });
        }
    }
}
