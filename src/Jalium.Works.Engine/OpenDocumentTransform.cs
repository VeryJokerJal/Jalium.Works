using System.Globalization;

namespace Jalium.Works.Engine;

internal readonly record struct OpenDocumentTransform(double A, double B, double C, double D, double X, double Y)
{
    internal static readonly OpenDocumentTransform Identity = new(1, 0, 0, 1, 0, 0);

    internal (double X, double Y) At(double x, double y) => (A * x + C * y + X, B * x + D * y + Y);

    private OpenDocumentTransform Then(OpenDocumentTransform other) => new(
        other.A * A + other.C * B, other.B * A + other.D * B,
        other.A * C + other.C * D, other.B * C + other.D * D,
        other.A * X + other.C * Y + other.X, other.B * X + other.D * Y + other.Y);

    internal static OpenDocumentTransform? Read(string? source, Func<string?, double, double> length)
    {
        if (source is null) return Identity;
        if (source.Length > 4096) return null;
        var result = Identity;
        var rest = source.AsSpan().Trim();
        while (!rest.IsEmpty)
        {
            int open = rest.IndexOf('('), close = rest.IndexOf(')');
            if (open <= 0 || close <= open) return null;
            var name = rest[..open].Trim();
            var args = rest[(open + 1)..close].ToString().Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries);
            var next = name switch
            {
                "translate" when args.Length is 1 or 2 => new OpenDocumentTransform(1, 0, 0, 1,
                    length(args[0], double.NaN), args.Length == 1 ? 0 : length(args[1], double.NaN)),
                "scale" when args.Length is 1 or 2 => new OpenDocumentTransform(Real(args[0]), 0, 0, Real(args[^1]), 0, 0),
                "rotate" when args.Length == 1 => Rotation(args[0]),
                "matrix" when args.Length == 6 => new OpenDocumentTransform(Real(args[0]), Real(args[1]),
                    Real(args[2]), Real(args[3]), length(args[4], double.NaN), length(args[5], double.NaN)),
                _ => new OpenDocumentTransform(double.NaN, 0, 0, 1, 0, 0)
            };
            result = result.Then(next);
            rest = rest[(close + 1)..].Trim().TrimStart(',').Trim();
        }
        return double.IsFinite(result.A) && double.IsFinite(result.B) && double.IsFinite(result.C) &&
            double.IsFinite(result.D) && double.IsFinite(result.X) && double.IsFinite(result.Y) ? result : null;
    }

    private static double Real(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number)
            ? number : double.NaN;

    private static OpenDocumentTransform Rotation(string value)
    {
        // Native OpenDocument packages use counterclockwise radians unless they specify degrees.
        double radians = value.EndsWith("deg", StringComparison.Ordinal) ? Real(value[..^3]) * Math.PI / 180 :
            Real(value.EndsWith("rad", StringComparison.Ordinal) ? value[..^3] : value);
        var (sin, cos) = Math.SinCos(-radians);
        return new(cos, sin, -sin, cos, 0, 0);
    }
}
