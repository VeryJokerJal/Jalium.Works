using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal sealed partial class CffFont
{
    private sealed class CharString(Index local, Index global, NativePdfTextMatrix matrix, NativePdfReadBudget budget,
        List<FixedPathSegment>? outline = null)
    {
        // Adobe Technical Note #5177, Appendix B.
        private const int MaximumStack = 48, MaximumStems = 96, MaximumCallDepth = 10;
        private readonly double[] _stack = new double[MaximumStack];
        private double[]? _transient;
        private uint _stored;
        private int _count, _stems;
        private bool _widthSeen, _contour;
        private double _x, _y;
        private double _left = double.PositiveInfinity, _bottom = double.PositiveInfinity;
        private double _right = double.NegativeInfinity, _top = double.NegativeInfinity;

        internal NativePdfBox? ReadBounds(ReadOnlySpan<byte> bytes)
        {
            if (!Run(bytes, 0)) throw NativePdfStructure.Invalid();
            CloseOutline();
            return _left < _right && _bottom < _top ? new(_left, _bottom, _right, _top) : null;
        }

        private bool Run(ReadOnlySpan<byte> bytes, int depth)
        {
            if (depth > MaximumCallDepth) throw NativePdfStructure.Invalid();
            var reader = new Reader(bytes);
            while (!reader.AtEnd)
            {
                budget.Read();
                int operation = reader.Byte();
                if (operation >= 32 || operation == 28)
                {
                    Push(reader.Number(operation));
                    continue;
                }
                switch (operation)
                {
                    case 1: case 3: case 18: case 23: // stem hints
                        Stems();
                        break;
                    case 19: case 20: // hintmask, cntrmask
                        Stems();
                        reader.Take((_stems + 7) / 8);
                        break;
                    case 4: case 21: case 22: // vmoveto, rmoveto, hmoveto
                        Move(operation);
                        break;
                    case 10: case 29: // callsubr, callgsubr
                        int subroutine = PopInteger();
                        var index = operation == 10 ? local : global;
                        int bias = index.Count < 1240 ? 107 : index.Count < 33900 ? 1131 : 32768;
                        long entry = (long)subroutine + bias;
                        if (entry < 0 || entry >= index.Count) throw NativePdfStructure.Invalid();
                        if (Run(index.Item((int)entry), depth + 1))
                            return reader.AtEnd ? true : throw NativePdfStructure.Invalid();
                        break;
                    case 11: // return
                        return depth > 0 && reader.AtEnd ? false : throw NativePdfStructure.Invalid();
                    case 12:
                        int escaped = reader.Byte();
                        if (escaped is >= 34 and <= 37) Flex(escaped);
                        else StackOperator(escaped);
                        break;
                    case 14: // endchar
                        // An optional advance precedes the first operator. PDF supplies the advance separately.
                        if (_count != InitialWidth(_count == 1) || !reader.AtEnd) throw NativePdfStructure.Invalid();
                        return true;
                    case 5: case 6: case 7: case 8: case 24: case 25: case 26: case 27: case 30: case 31:
                        Draw(operation);
                        break;
                    default:
                        throw NativePdfStructure.Invalid();
                }
            }
            throw NativePdfStructure.Invalid();
        }

        private void Stems()
        {
            int arguments = _count - InitialWidth((_count & 1) != 0);
            if ((arguments & 1) != 0 || arguments / 2 > MaximumStems - _stems)
                throw NativePdfStructure.Invalid();
            _stems += arguments / 2;
            _count = 0;
        }

        private void Move(int operation)
        {
            int arity = operation == 21 ? 2 : 1;
            int first = InitialWidth(_count == arity + 1);
            if (_count - first != arity) throw NativePdfStructure.Invalid();
            CloseOutline();
            _x += operation == 4 ? 0 : _stack[first];
            _y += operation == 22 ? 0 : _stack[_count - 1];
            if (outline is not null) AddSegment(new(FixedPathVerb.Move, Point(matrix.Point(_x, _y))));
            _contour = true;
            _count = 0;
        }

        private int InitialWidth(bool present)
        {
            int skipped = !_widthSeen && present ? 1 : 0;
            _widthSeen = true;
            return skipped;
        }

        private void Draw(int operation)
        {
            if (!_contour) throw NativePdfStructure.Invalid();
            var values = _stack.AsSpan(0, _count);
            switch (operation)
            {
                case 5 when values.Length >= 2 && values.Length % 2 == 0: // rlineto
                    DrawLines(values);
                    break;
                case 6 or 7 when !values.IsEmpty: // hlineto, vlineto
                    bool horizontal = operation == 6;
                    foreach (double value in values)
                    {
                        Line(horizontal ? value : 0, horizontal ? 0 : value);
                        horizontal = !horizontal;
                    }
                    break;
                case 8 when values.Length >= 6 && values.Length % 6 == 0: // rrcurveto
                    DrawCurves(values);
                    break;
                case 24 when values.Length >= 8 && (values.Length - 2) % 6 == 0: // rcurveline
                    DrawCurves(values[..^2]);
                    DrawLines(values[^2..]);
                    break;
                case 25 when values.Length >= 8 && (values.Length - 6) % 2 == 0: // rlinecurve
                    DrawLines(values[..^6]);
                    DrawCurves(values[^6..]);
                    break;
                case 26: case 27: // vvcurveto, hhcurveto
                    ParallelCurves(values, horizontal: operation == 27);
                    break;
                case 30: case 31: // vhcurveto, hvcurveto
                    AlternatingCurves(values, horizontal: operation == 31);
                    break;
                default:
                    throw NativePdfStructure.Invalid();
            }
            _count = 0;
        }

        private void DrawLines(ReadOnlySpan<double> values)
        {
            for (int i = 0; i < values.Length; i += 2) Line(values[i], values[i + 1]);
        }

        private void DrawCurves(ReadOnlySpan<double> values)
        {
            for (int i = 0; i < values.Length; i += 6)
                Curve(values[i], values[i + 1], values[i + 2], values[i + 3], values[i + 4], values[i + 5]);
        }

        private void ParallelCurves(ReadOnlySpan<double> values, bool horizontal)
        {
            int optional = values.Length % 4;
            if (values.Length < 4 || optional > 1) throw NativePdfStructure.Invalid();
            double first = optional == 0 ? 0 : values[0];
            for (int i = optional; i < values.Length; i += 4)
            {
                if (horizontal) Curve(values[i], first, values[i + 1], values[i + 2], values[i + 3], 0);
                else Curve(first, values[i], values[i + 1], values[i + 2], 0, values[i + 3]);
                first = 0;
            }
        }

        private void AlternatingCurves(ReadOnlySpan<double> values, bool horizontal)
        {
            int optional = values.Length % 4, end = values.Length - optional;
            if (end < 4 || optional > 1) throw NativePdfStructure.Invalid();
            for (int i = 0; i < end; i += 4)
            {
                double last = optional == 1 && i + 4 == end ? values[^1] : 0;
                if (horizontal) Curve(values[i], 0, values[i + 1], values[i + 2], last, values[i + 3]);
                else Curve(0, values[i], values[i + 1], values[i + 2], values[i + 3], last);
                horizontal = !horizontal;
            }
        }

        private void Flex(int operation)
        {
            if (!_contour) throw NativePdfStructure.Invalid();
            var v = _stack.AsSpan(0, _count);
            switch (operation)
            {
                case 34 when v.Length == 7: // hflex
                    Curve(v[0], 0, v[1], v[2], v[3], 0);
                    Curve(v[4], 0, v[5], -v[2], v[6], 0);
                    break;
                case 35 when v.Length == 13: // flex
                    DrawCurves(v[..12]);
                    break;
                case 36 when v.Length == 9: // hflex1
                    Curve(v[0], v[1], v[2], v[3], v[4], 0);
                    Curve(v[5], 0, v[6], v[7], v[8], -v[1] - v[3] - v[7]);
                    break;
                case 37 when v.Length == 11: // flex1
                    double dx = v[0] + v[2] + v[4] + v[6] + v[8], dy = v[1] + v[3] + v[5] + v[7] + v[9];
                    bool horizontal = Math.Abs(dx) > Math.Abs(dy);
                    DrawCurves(v[..6]);
                    Curve(v[6], v[7], v[8], v[9], horizontal ? v[10] : -dx, horizontal ? -dy : v[10]);
                    break;
                default:
                    throw NativePdfStructure.Invalid();
            }
            _count = 0;
        }

        private void StackOperator(int operation)
        {
            switch (operation)
            {
                case 0 when _count == 0: // dotsection
                    return;
                case 3: case 4: case 10: case 11: case 12: case 15: case 24:
                    double right = Pop(), left = Pop();
                    Push(operation switch
                    {
                        3 => left != 0 && right != 0 ? 1 : 0,
                        4 => left != 0 || right != 0 ? 1 : 0,
                        10 => left + right,
                        11 => left - right,
                        12 => left / right,
                        15 => left == right ? 1 : 0,
                        _ => left * right
                    });
                    return;
                case 5: Push(Pop() == 0 ? 1 : 0); return;
                case 9: Push(Math.Abs(Pop())); return;
                case 14: Push(-Pop()); return;
                case 18: _ = Pop(); return;
                case 20: // put
                    int destination = PopInteger();
                    if ((uint)destination >= 32) throw NativePdfStructure.Invalid();
                    (_transient ??= new double[32])[destination] = Pop();
                    _stored |= 1u << destination;
                    return;
                case 21: // get
                    int source = PopInteger();
                    if ((uint)source >= 32 || (_stored & (1u << source)) == 0) throw NativePdfStructure.Invalid();
                    Push(_transient![source]);
                    return;
                case 22: // ifelse
                    double compareRight = Pop(), compareLeft = Pop(), ifGreater = Pop(), ifLessOrEqual = Pop();
                    Push(compareLeft <= compareRight ? ifLessOrEqual : ifGreater);
                    return;
                case 26: Push(Math.Sqrt(Pop())); return;
                case 27: Push(Peek(0)); return;
                case 28: // exch
                    double first = Pop(), second = Pop();
                    Push(first);
                    Push(second);
                    return;
                case 29: // index
                    int fromTop = Math.Max(0, PopInteger());
                    Push(Peek(fromTop));
                    return;
                case 30: // roll
                    int shift = PopInteger(), count = PopInteger();
                    if ((uint)count > (uint)_count) throw NativePdfStructure.Invalid();
                    if (count == 0 || (shift %= count) == 0) return;
                    if (shift < 0) shift += count;
                    var range = _stack.AsSpan(_count - count, count);
                    range.Reverse();
                    range[..shift].Reverse();
                    range[shift..].Reverse();
                    return;
                default:
                    throw NativePdfStructure.Invalid();
            }
        }

        private void Push(double operand)
        {
            if (_count == _stack.Length || !double.IsFinite(operand)) throw NativePdfStructure.Invalid();
            _stack[_count++] = operand;
        }

        private double Pop() => _count > 0 ? _stack[--_count] : throw NativePdfStructure.Invalid();

        private double Peek(int index) =>
            (uint)index < (uint)_count ? _stack[_count - 1 - index] : throw NativePdfStructure.Invalid();

        private int PopInteger()
        {
            double value = Pop();
            return value is >= int.MinValue and <= int.MaxValue && value == Math.Truncate(value)
                ? (int)value : throw NativePdfStructure.Invalid();
        }

        private void Line(double dx, double dy)
        {
            Include(matrix.Point(_x, _y));
            var end = matrix.Point(_x += dx, _y += dy);
            Include(end);
            if (outline is not null) AddSegment(new(FixedPathVerb.Line, Point(end)));
        }

        private void Curve(double dx1, double dy1, double dx2, double dy2, double dx3, double dy3)
        {
            var start = matrix.Point(_x, _y);
            var first = matrix.Point(_x += dx1, _y += dy1);
            var second = matrix.Point(_x += dx2, _y += dy2);
            var end = matrix.Point(_x += dx3, _y += dy3);
            Include(start);
            Include(end);
            IncludeExtrema(start.X, first.X, second.X, end.X, ref _left, ref _right);
            IncludeExtrema(start.Y, first.Y, second.Y, end.Y, ref _bottom, ref _top);
            if (outline is not null) AddSegment(new(FixedPathVerb.Cubic, Point(end), Point(first), Point(second)));
        }

        private void CloseOutline()
        {
            // Each Type 2 subpath is implicitly closed.
            if (outline is not null && _contour) AddSegment(new(FixedPathVerb.Close, default));
        }

        private void AddSegment(FixedPathSegment segment)
        {
            if (outline!.Count >= 16_384) throw NativePdfStructure.Invalid();
            outline.Add(segment);
        }

        private static Vector2 Point(NativePdfTextPoint value) => new((float)value.X, (float)value.Y);

        private void Include(NativePdfTextPoint point)
        {
            _left = Math.Min(_left, point.X);
            _bottom = Math.Min(_bottom, point.Y);
            _right = Math.Max(_right, point.X);
            _top = Math.Max(_top, point.Y);
        }

        private static void IncludeExtrema(double start, double first, double second, double end, ref double min, ref double max)
        {
            // Solve the cubic's derivative in this axis. Control points alone overstate the ink bounds.
            double d0 = first - start, d1 = second - first, d2 = end - second;
            double a = d0 - 2 * d1 + d2, b = 2 * (d1 - d0);
            if (Math.Abs(a) < 1e-12)
            {
                if (Math.Abs(b) >= 1e-12) IncludeAt(-d0 / b, start, first, second, end, ref min, ref max);
                return;
            }
            double discriminant = b * b - 4 * a * d0;
            if (discriminant < 0) return;
            double q = -.5 * (b + Math.CopySign(Math.Sqrt(discriminant), b));
            IncludeAt(q / a, start, first, second, end, ref min, ref max);
            if (q != 0) IncludeAt(d0 / q, start, first, second, end, ref min, ref max);
        }

        private static void IncludeAt(double t, double start, double first, double second, double end, ref double min, ref double max)
        {
            if (t is <= 0 or >= 1) return;
            double u = 1 - t;
            double coordinate = u * u * u * start + 3 * t * u * u * first + 3 * t * t * u * second + t * t * t * end;
            min = Math.Min(min, coordinate);
            max = Math.Max(max, coordinate);
        }
    }
}
