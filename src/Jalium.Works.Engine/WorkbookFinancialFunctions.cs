namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial record Function
    {
        private static readonly FormulaValue FinanceNumberError = FormulaValue.Error("#NUM!");
        private static readonly FormulaValue FinanceValueError = FormulaValue.Error("#VALUE!");
        private static readonly FormulaValue FinanceDivideError = FormulaValue.Error("#DIV/0!");
        private static readonly FormulaValue FinanceBudgetError = FormulaValue.Error("#LIMIT!");

        private bool IsFinancialFunction => Name is "PV" or "FV" or "PMT" or "NPER" or "IPMT" or "PPMT" or "RATE" or
            "NPV" or "IRR" or "MIRR" or "XNPV" or "XIRR";

        private FormulaValue Financial(Evaluation context) => Name switch
        {
            "NPV" => NetPresentValue(context),
            "IRR" or "MIRR" => PeriodicRates(context),
            "XNPV" or "XIRR" => DatedCashFlows(context),
            _ => Annuity(context)
        };

        private FormulaValue NetPresentValue(Evaluation context)
        {
            if (Arguments.Count is < 2 or > 255) return FinanceValueError;
            var error = ArrayNumber(context, 0, 0, out double rate);
            if (error.Kind == FormulaValueKind.Error) return error;
            if (rate == -1) return FinanceDivideError;

            double reciprocal = 1 / (1 + rate), discount = reciprocal;
            var total = new CompensatedSum();
            foreach (var (value, reference) in Values(context, 1))
            {
                if (value.Kind == FormulaValueKind.Error) return value;
                if (reference && value.Kind != FormulaValueKind.Number) continue;
                if (!value.TryNumber(out double amount) || !double.IsFinite(amount)) return FinanceValueError;
                if (amount != 0) total.Add(amount * discount);
                discount *= reciprocal;
            }
            return FormulaValue.Numeric(total.Value);
        }

        private FormulaValue PeriodicRates(Evaluation context)
        {
            bool modified = Name == "MIRR";
            if (modified ? Arguments.Count != 3 : Arguments.Count is < 1 or > 2) return FinanceValueError;
            var data = Arguments[0].EvaluateArray(context);
            if (ScalarError(data)) return data.First;
            var payments = new List<double>();
            foreach (var value in CashValues(data))
            {
                if (value.Kind == FormulaValueKind.Error) return value;
                if (value.Kind == FormulaValueKind.Number) payments.Add(value.Number);
            }
            var error = ArrayNumber(context, 1, modified ? 0 : .1, out var rate);
            if (error.Kind == FormulaValueKind.Error) return error;
            var values = payments.ToArray();
            if (!modified) return CashRate(context, values, null, rate, 20);
            error = ArrayNumber(context, 2, 0, out var reinvestment);
            if (error.Kind == FormulaValueKind.Error) return error;
            if (values.Length < 2 || !HasBothSigns(values) || rate == -1 || reinvestment == -1) return FinanceDivideError;
            if (rate < -1 || reinvestment < -1) return FinanceNumberError;

            double financed = LogCashTotal(values, LogOnePlus(rate), positive: false);
            double reinvested = LogCashTotal(values, LogOnePlus(reinvestment), positive: true);
            return FormulaValue.Numeric(ExponentialMinusOne((reinvested - financed) / (values.Length - 1) + LogOnePlus(reinvestment)));
        }

        private FormulaValue DatedCashFlows(Evaluation context)
        {
            bool solve = Name == "XIRR";
            if (solve ? Arguments.Count is < 2 or > 3 : Arguments.Count != 3) return FinanceValueError;
            int start = solve ? 0 : 1;
            var error = ArrayNumber(context, solve ? 2 : 0, solve ? .1 : 0, out var rate);
            if (error.Kind == FormulaValueKind.Error) return error;
            var data = Arguments[start].EvaluateArray(context);
            var calendar = Arguments[start + 1].EvaluateArray(context);
            if (ScalarError(data)) return data.First;
            if (ScalarError(calendar)) return calendar.First;
            var amounts = CashValues(data);
            var dates = CashValues(calendar);
            if (amounts.Length == 0 || amounts.Length != dates.Length) return FinanceNumberError;
            var payments = new double[amounts.Length];
            var years = new double[amounts.Length];
            double origin = Math.Truncate(dates[0].Number);
            for (int index = 0; index < dates.Length; index++)
            {
                var amount = amounts[index];
                var date = dates[index];
                if (amount.Kind == FormulaValueKind.Error) return amount;
                if (date.Kind == FormulaValueKind.Error) return date;
                if (amount.Kind == FormulaValueKind.Blank || date.Kind == FormulaValueKind.Blank) return FinanceNumberError;
                if (amount.Kind != FormulaValueKind.Number || date.Kind != FormulaValueKind.Number) return FinanceValueError;
                if (!WorkbookCalendar.IsDateSerial(date.Number, context.DateSystem) || Math.Truncate(date.Number) < origin)
                    return FinanceNumberError;
                payments[index] = amount.Number;
                years[index] = (Math.Truncate(date.Number) - origin) / 365;
            }
            if (solve) return CashRate(context, payments, years, rate, 100);
            if (rate == -1) return years.All(year => year == 0)
                ? FormulaValue.Numeric(payments.Sum()) : FinanceDivideError;
            if (rate < -1) return FinanceNumberError;
            double log = LogOnePlus(rate);
            var total = new CompensatedSum();
            for (int index = 0; index < payments.Length; index++)
                if (payments[index] != 0) total.Add(payments[index] * Math.Exp(-years[index] * log));
            return FormulaValue.Numeric(total.Value);
        }

        private FormulaValue Annuity(Evaluation context)
        {
            int minimum = Name is "IPMT" or "PPMT" ? 4 : 3;
            int maximum = Name == "RATE" ? 6 : minimum + 2;
            if (Arguments.Count < minimum || Arguments.Count > maximum) return FinanceValueError;
            Span<double> inputs = stackalloc double[6];
            for (int index = 0; index < maximum; index++)
            {
                var error = ArrayNumber(context, index, Name == "RATE" && index == 5 ? .1 : 0, out inputs[index]);
                if (error.Kind == FormulaValueKind.Error) return error;
            }
            if (Name == "RATE")
                return SolveAnnuityRate(context, inputs[0], inputs[1], inputs[2], inputs[3], inputs[4] != 0, inputs[5]);

            double rate = inputs[0], term = inputs[1], third = inputs[2], fourth = inputs[3];
            bool beginning = inputs[4] != 0;
            if (Name == "NPER") return NumberOfPayments(rate, term, third, fourth, beginning);
            if (Name is "IPMT" or "PPMT")
            {
                if (term < 1 || term > third || rate <= -1) return FinanceNumberError;
                beginning = inputs[5] != 0;
                double payment = Payment(rate, third, fourth, inputs[4], beginning);
                double interest = rate == 0 || beginning && term == 1 ? 0
                    : FutureValue(rate, term - 1, payment, fourth, beginning) * (beginning ? rate / (1 + rate) : rate);
                return FormulaValue.Numeric(Name == "IPMT" ? interest : payment - interest);
            }
            if (Name == "FV") return FormulaValue.Numeric(FutureValue(rate, term, third, fourth, beginning));
            if (Name == "PMT") return term == 0 ? FinanceNumberError : FormulaValue.Numeric(Payment(rate, term, third, fourth, beginning));

            if (rate == 0) return FormulaValue.Numeric(-(fourth + third * term));
            if (rate > -1 && rate * term >= 0)
            {
                double log = -term * LogOnePlus(rate);
                return FormulaValue.Numeric(-(fourth * Math.Exp(log) - third * PaymentTiming(rate, beginning) * (ExponentialMinusOne(log) / rate)));
            }
            var (growth, accumulated) = ForwardFactors(rate, term);
            return growth == 0 ? FinanceDivideError : FormulaValue.Numeric(-(fourth + third * PaymentTiming(rate, beginning) * accumulated) / growth);
        }

        private static double FutureValue(double rate, double periods, double payment, double present, bool beginning)
        {
            var (growth, accumulated) = ForwardFactors(rate, periods);
            double contributions = payment == 0 ? 0 : (payment * PaymentTiming(rate, beginning)) * accumulated;
            return -((present == 0 ? 0 : present * growth) + contributions);
        }

        private static double Payment(double rate, double periods, double present, double future, bool beginning)
        {
            if (rate == 0) return -(present + future) / periods;
            if (rate > -1 && rate * periods >= 0)
            {
                double log = -periods * LogOnePlus(rate);
                return (present + future * Math.Exp(log)) / (PaymentTiming(rate, beginning) * (ExponentialMinusOne(log) / rate));
            }
            var (growth, accumulated) = ForwardFactors(rate, periods);
            return -(present * growth + future) / (PaymentTiming(rate, beginning) * accumulated);
        }

        private static FormulaValue NumberOfPayments(double rate, double payment, double present, double future, bool beginning)
        {
            if (rate == 0) return payment == 0 ? FinanceDivideError : FormulaValue.Numeric(-(present + future) / payment);
            if (rate <= -1) return FinanceNumberError;
            double annual = payment * PaymentTiming(rate, beginning);
            double denominator = annual + present * rate;
            if (denominator == 0) return FinanceDivideError;
            double first = annual - future * rate;
            double ratio = first / denominator;
            if (ratio <= 0) return FinanceNumberError;
            double difference = (-future - present) * rate / denominator;
            double log = Math.Abs(difference) < .5 ? LogOnePlus(difference) : Math.Log(ratio);
            return FormulaValue.Numeric(log / LogOnePlus(rate));
        }

        private static (double Growth, double Accumulated) ForwardFactors(double rate, double periods)
        {
            if (rate == 0) return (1, periods);
            if (rate <= -1)
            {
                double power = Math.Pow(1 + rate, periods);
                return (power, (power - 1) / rate);
            }
            double log = periods * LogOnePlus(rate);
            return (Math.Exp(log), ExponentialMinusOne(log) / rate);
        }

        private static double PaymentTiming(double rate, bool beginning) => beginning ? 1 + rate : 1;

        private static FormulaValue SolveAnnuityRate(Evaluation context, double periods, double payment, double present,
            double future, bool beginning, double guess)
        {
            double scale = Math.Max(Math.Abs(payment), Math.Max(Math.Abs(present), Math.Abs(future)));
            if (periods <= 0 || scale == 0 || guess <= -1) return FinanceNumberError;
            payment /= scale;
            present /= scale;
            future /= scale;
            return SolveRate(context, guess, 20, 3, log =>
            {
                const double delta = 1e-6;
                var (value, magnitude) = Equation(log);
                double derivative = (Equation(log + delta).Value - Equation(log - delta).Value) / (2 * delta);
                return new RatePoint(value, derivative, magnitude);
            });

            (double Value, double Magnitude) Equation(double log)
            {
                double rate = ExponentialMinusOne(log);
                double growth = Math.Exp(-periods * Math.Abs(log));
                double factor = log == 0 ? periods : -ExponentialMinusOne(-periods * Math.Abs(log)) / Math.Abs(rate);
                double a = log >= 0 ? present : present * growth;
                double b = payment * PaymentTiming(rate, beginning) * factor;
                double c = log >= 0 ? future * growth : future;
                return ((a + c) + b, Math.Abs(a) + Math.Abs(b) + Math.Abs(c));
            }
        }

        private static FormulaValue CashRate(Evaluation context, double[] payments, double[]? years, double guess, int attempts)
        {
            if (guess <= -1) return years is null ? FinanceValueError : FinanceNumberError;
            if (!HasBothSigns(payments)) return FinanceNumberError;

            double scale = payments.Max(value => Math.Abs(value));
            int first = Array.FindIndex(payments, value => value != 0);
            double earliest = years is null ? first : years.Where((_, index) => payments[index] != 0).Min();
            double latest = years is null ? Array.FindLastIndex(payments, value => value != 0) : years.Where((_, index) => payments[index] != 0).Max();
            if (earliest == latest) return FinanceNumberError;
            return SolveRate(context, guess, attempts, payments.Length, log =>
            {
                var value = new CompensatedSum();
                var derivative = new CompensatedSum();
                double magnitude = 0;
                // Rescale by the largest discount factor at this estimate. The same scaling applies to the derivative.
                double anchor = log < 0 ? latest : earliest;
                for (int index = 0; index < payments.Length; index++)
                {
                    if (payments[index] == 0) continue;
                    double period = years is null ? index : years[index];
                    double term = (payments[index] / scale) * Math.Exp((anchor - period) * log);
                    value.Add(term);
                    derivative.Add(-period * term);
                    magnitude += Math.Abs(term);
                }
                return new RatePoint(value.Value, derivative.Value, magnitude);
            });
        }

        private static FormulaValue SolveRate(Evaluation context, double guess, int attempts, int workPerStep,
            Func<double, RatePoint> equation)
        {
            double current = LogOnePlus(guess);
            double previous = double.NaN, previousValue = 0;
            double lower = double.NaN, upper = double.NaN;
            bool lowerPositive = false;
            for (int step = 0; step < attempts; step++)
            {
                if (!context.ChargeArray(workPerStep)) return FinanceBudgetError;
                var point = equation(current);
                if (!double.IsFinite(point.Value) || !double.IsFinite(point.Magnitude) || point.Magnitude == 0) break;
                if (Math.Abs(point.Value) <= 5e-14 * point.Magnitude)
                {
                    double rate = ExponentialMinusOne(current);
                    return rate > -1 ? FormulaValue.Numeric(rate) : FinanceNumberError;
                }
                bool positive = point.Value > 0;
                if (double.IsFinite(lower))
                {
                    if (positive == lowerPositive) lower = current;
                    else upper = current;
                }
                else if (double.IsFinite(previous) && positive != (previousValue > 0))
                {
                    lower = Math.Min(previous, current);
                    upper = Math.Max(previous, current);
                    lowerPositive = lower == current ? positive : previousValue > 0;
                }
                bool newton = point.Derivative != 0 && double.IsFinite(point.Derivative);
                double next = newton
                    ? Math.Clamp(current - Math.Clamp(point.Value / point.Derivative, -2, 2), -36.7368005696771, 709.7)
                    : current;
                if (double.IsFinite(lower) && (next <= lower || next >= upper || next == current))
                    next = lower + (upper - lower) * .5;
                if (next == current) break;
                previous = current;
                previousValue = point.Value;
                current = next;
            }
            return FinanceNumberError;
        }

        private readonly record struct RatePoint(double Value, double Derivative, double Magnitude);

        private static FormulaValue[] CashValues(ArrayResult data) => data.Values ?? [data.First];
        private static bool HasBothSigns(double[] values) => Array.Exists(values, value => value < 0) && Array.Exists(values, value => value > 0);

        private static double LogCashTotal(double[] payments, double log, bool positive)
        {
            double maximum = double.NegativeInfinity;
            for (int index = 0; index < payments.Length; index++)
                if (positive ? payments[index] > 0 : payments[index] < 0)
                    maximum = Math.Max(maximum, Math.Log(Math.Abs(payments[index])) - index * log);
            double scaled = 0;
            for (int index = 0; index < payments.Length; index++)
                if (positive ? payments[index] > 0 : payments[index] < 0)
                    scaled += Math.Exp(Math.Log(Math.Abs(payments[index])) - index * log - maximum);
            return maximum + Math.Log(scaled);
        }

        private static double LogOnePlus(double value)
        {
            double sum = 1 + value;
            return sum == 1 ? value : Math.Log(sum) * (value / (sum - 1));
        }

        private static double ExponentialMinusOne(double value) => Math.Abs(value) < 1e-5
            ? value * (1 + value * (0.5 + value * (1d / 6 + value / 24))) : Math.Exp(value) - 1;

        private struct CompensatedSum
        {
            private double _sum;
            private double _error;
            internal readonly double Value => _sum + _error;

            internal void Add(double amount)
            {
                double next = _sum + amount;
                _error += Math.Abs(_sum) >= Math.Abs(amount) ? (_sum - next) + amount : (amount - next) + _sum;
                _sum = next;
            }
        }
    }
}
