using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentPresentation
{
    private sealed class EnhancedGeometry(XElement geometry, double left, double top, double width, double height)
    {
        private readonly Dictionary<string, string> _equations = new(StringComparer.Ordinal);
        private readonly Dictionary<string, double> _values = new(StringComparer.Ordinal);
        private readonly string[] _modifiers = Words(Value(geometry, Draw + "modifiers"));

        internal static SlideObjectKind? Identify(XElement geometry)
        {
            if (True(Value(geometry, Draw + "extrusion")) || True(Value(geometry, Draw + "text-path")) ||
                Value(geometry, Draw + "enhanced-path") is not { Length: > 0 and <= 2_048 } path) return null;
            var view = Words(Value(geometry, Svg + "viewBox")).Select(part => Number(part, double.NaN)).ToArray();
            if (view.Length != 4 || !view.All(double.IsFinite) || view[2] <= 0 || view[3] <= 0) return null;
            var outline = new EnhancedGeometry(geometry, view[0], view[1], view[2], view[3]);
            foreach (var equation in geometry.Elements(Draw + "equation"))
            {
                if (outline._equations.Count == 256 || Value(equation, Draw + "name") is not { Length: > 0 and <= 64 } name ||
                    Value(equation, Draw + "formula") is not { Length: > 0 and <= 512 } formula ||
                    !outline._equations.TryAdd(name, formula)) return null;
            }
            return outline.Identify(Words(path));
        }

        private SlideObjectKind? Identify(string[] path)
        {
            if (path.Length > 72 || path.Length == 0) return null;
            var tokens = path.AsSpan();
            if (tokens[^1] == "N") tokens = tokens[..^1];
            if (tokens is ["M", var x1, var y1, "L", var x2, var y2, var x3, var y3, var x4, var y4, "Z"] &&
                NearX(x1, left) && NearY(y1, top) && NearX(x2, left + width) && NearY(y2, top) &&
                NearX(x3, left + width) && NearY(y3, top + height) && NearX(x4, left) && NearY(y4, top + height))
                return SlideObjectKind.Rectangle;
            if (!tokens.IsEmpty && tokens[^1] == "Z") tokens = tokens[..^1];
            if (tokens is ["U", var x, var y, var rx, var ry, var start, var end] &&
                NearX(x, left + width / 2) && NearY(y, top + height / 2) && NearX(rx, width / 2) && NearY(ry, height / 2) &&
                Math.Abs(Math.Abs(Evaluate(end) - Evaluate(start)) - 360) < .001)
                return SlideObjectKind.Ellipse;
            if (tokens.Length < 12 || tokens[0] != "M" || (tokens.Length - 3) % 9 != 0) return null;

            double lastX = Evaluate(tokens[1]), lastY = Evaluate(tokens[2]), angle = 0;
            for (int index = 3; index < tokens.Length; index += 9)
            {
                if (tokens[index] is not ("A" or "W")) return null;
                var arc = tokens.Slice(index + 1, 8);
                double firstX = Evaluate(arc[4]), firstY = Evaluate(arc[5]), endX = Evaluate(arc[6]), endY = Evaluate(arc[7]);
                if (!Near(firstX, lastX, width) || !Near(firstY, lastY, height)) return null;
                if (NearX(arc[0], left) && NearY(arc[1], top) && NearX(arc[2], left + width) && NearY(arc[3], top + height))
                {
                    double a = Angle(firstX, firstY), b = Angle(endX, endY);
                    angle += SlideObjectTree.NormalizeAngle(tokens[index] == "W" ? b - a : a - b);
                }
                else
                {
                    // The unused half of a conditional clockwise/counterclockwise pair collapses to a point.
                    if (!NearX(arc[0], lastX) || !NearY(arc[1], lastY) || !NearX(arc[2], lastX) || !NearY(arc[3], lastY)) return null;
                    continue;
                }
                lastX = endX;
                lastY = endY;
            }
            // PowerPoint approximates a full revolution with a closed arc slightly below 360 degrees.
            return angle is >= 359 and <= 360.001 ? SlideObjectKind.Ellipse : null;

            double Angle(double x, double y) => Math.Atan2((y - top) / height - .5, (x - left) / width - .5) * 180 / Math.PI;
        }

        private static bool Near(double actual, double expected, double scale) => Math.Abs(actual - expected) <= scale * .00001;
        private bool NearX(string value, double expected) => Near(Evaluate(value), expected, width);
        private bool NearY(string value, double expected) => Near(Evaluate(value), expected, height);

        private double Evaluate(string source) => new GeometryExpression(source, Atom).Evaluate();

        private double Atom(string name)
        {
            if (name.StartsWith('$'))
            {
                int index = Integer(name[1..], -1);
                return (uint)index < _modifiers.Length ? Number(_modifiers[index], double.NaN) : double.NaN;
            }
            if (!name.StartsWith('?')) return name switch
            {
                "left" => left, "right" => left + width, "top" => top, "bottom" => top + height,
                "width" => width, "height" => height, "pi" => Math.PI, _ => double.NaN
            };
            string key = name[1..];
            if (_values.TryGetValue(key, out double cached)) return cached;
            if (!_equations.TryGetValue(key, out string? expression)) return double.NaN;
            _values.Add(key, double.NaN);
            double result = Evaluate(expression);
            _values[key] = result;
            return result;
        }
    }

    private sealed class GeometryExpression(string source, Func<string, double> atom)
    {
        private int _index;

        internal double Evaluate()
        {
            double value = Sum(0);
            Skip();
            return _index == source.Length && double.IsFinite(value) ? value : double.NaN;
        }

        private double Sum(int depth)
        {
            double value = Product(depth);
            while (true)
            {
                if (Take('+')) value += Product(depth);
                else if (Take('-')) value -= Product(depth);
                else return value;
            }
        }

        private double Product(int depth)
        {
            double value = Operand(depth);
            while (true)
            {
                if (Take('*')) value *= Operand(depth);
                else if (Take('/')) value /= Operand(depth);
                else return value;
            }
        }

        private double Operand(int depth)
        {
            if (depth >= 24) return double.NaN;
            if (Take('-')) return -Operand(depth + 1);
            if (Take('+')) return Operand(depth + 1);
            if (Take('('))
            {
                double value = Sum(depth + 1);
                return Take(')') ? value : double.NaN;
            }
            Skip();
            int start = _index;
            if (_index < source.Length && (char.IsAsciiDigit(source[_index]) || source[_index] == '.'))
            {
                while (_index < source.Length && (char.IsAsciiDigit(source[_index]) || source[_index] == '.')) _index++;
                return Number(source[start.._index], double.NaN);
            }
            if (_index < source.Length && source[_index] is '?' or '$') _index++;
            while (_index < source.Length && (char.IsAsciiLetterOrDigit(source[_index]) || source[_index] == '_')) _index++;
            if (_index == start) return double.NaN;
            string name = source[start.._index];
            if (!Take('(')) return atom(name);
            double first = Sum(depth + 1);
            double? second = Take(',') ? Sum(depth + 1) : null, third = Take(',') ? Sum(depth + 1) : null;
            if (!Take(')')) return double.NaN;
            return (name, second, third) switch
            {
                ("abs", null, null) => Math.Abs(first), ("sqrt", null, null) => Math.Sqrt(first),
                ("sin", null, null) => Math.Sin(first), ("cos", null, null) => Math.Cos(first),
                ("tan", null, null) => Math.Tan(first), ("atan", null, null) => Math.Atan(first),
                ("atan2", { } other, null) => Math.Atan2(first, other), ("min", { } other, null) => Math.Min(first, other),
                ("max", { } other, null) => Math.Max(first, other),
                ("if", { } yes, { } no) when double.IsFinite(first) => first > 0 ? yes : no,
                _ => double.NaN
            };
        }

        private bool Take(char character)
        {
            Skip();
            if (_index == source.Length || source[_index] != character) return false;
            _index++;
            return true;
        }

        private void Skip()
        {
            while (_index < source.Length && char.IsWhiteSpace(source[_index])) _index++;
        }
    }
}
