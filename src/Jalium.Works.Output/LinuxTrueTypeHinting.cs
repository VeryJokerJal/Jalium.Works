using System.Diagnostics.CodeAnalysis;

namespace Jalium.Works.Output;

/// <summary>Runs bounded, axis-aligned TrueType instructions for a static grayscale face at one pixel size.</summary>
internal sealed class LinuxTrueTypeHinting
{
    internal const int MinimumEm = 9, MaximumEm = 24;
    private const int MaximumProgramBytes = 8192, MaximumCvtEntries = 2048, MaximumPoints = 2048;
    private readonly ManagedOpenTypeFace.GridFitMetrics _metrics;
    private readonly int _ppem, _scale;
    private readonly GraphicsState _prepared;
    private readonly int[] _cvt;
    private readonly Dictionary<int, byte[]> _functions;

    private LinuxTrueTypeHinting(ManagedOpenTypeFace.GridFitMetrics metrics, int ppem, int scale, Interpreter interpreter)
    {
        _metrics = metrics;
        _ppem = ppem;
        _scale = scale;
        _prepared = interpreter.State;
        _cvt = interpreter.ControlValues;
        _functions = interpreter.Functions;
    }

    internal static bool TryCreate(ManagedOpenTypeFace.GridFitMetrics metrics, float em,
        [NotNullWhen(true)] out LinuxTrueTypeHinting? hinting)
    {
        hinting = null;
        if (!SupportsSize(em)) return false;
        int ppem = ManagedOpenTypeFace.GridFitMetrics.PixelsPerEm(em), scale = metrics.ScaleForPpem(ppem);
        var face = metrics.Face;
        var fontProgram = face.GetTable(0x6670676D).Span;
        var preparation = face.GetTable(0x70726570).Span;
        var values = face.GetTable(0x63767420).Span;
        if (fontProgram.Length > MaximumProgramBytes || preparation.Length > MaximumProgramBytes ||
            values.Length > MaximumCvtEntries * 2 || (values.Length & 1) != 0) return false;
        var cvt = new int[values.Length / 2];
        for (int i = 0; i < cvt.Length; i++)
            cvt[i] = Scale(System.Buffers.Binary.BinaryPrimitives.ReadInt16BigEndian(values[(i * 2)..]), scale);
        try
        {
            var vm = new Interpreter(ppem, scale, new(), cvt, new());
            vm.Execute(fontProgram, allowDefinitions: true);
            vm.StartPreparation();
            vm.Execute(preparation);
            hinting = new(metrics, ppem, scale, vm);
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or ArithmeticException) { return false; }
    }

    internal static bool SupportsSize(float em) => em is >= MinimumEm and <= MaximumEm;

    // Returns a glyph outline in device pixels relative to its baseline. A caller can build a grayscale mask from it.
    internal bool TryOutline(ushort glyph, [NotNullWhen(true)] out OpenTypeOutline? hinted)
    {
        hinted = null;
        var face = _metrics.Face;
        if (!_metrics.HasNaturalOutlineOrigin(glyph) ||
            !face.TryReadSimpleHintProgram(glyph, MaximumPoints, out var program, out var outline) || program.Length > MaximumProgramBytes)
            return false;
        var contours = outline.Contours;
        int count = contours.Sum(contour => contour.Length);
        if (count == 0)
        {
            if (!program.IsEmpty) return false;
            hinted = outline;
            return true;
        }
        var points = new Point[count + 2]; // Horizontal phantom points follow the real outline.
        var ends = new int[contours.Length];
        int index = 0;
        foreach (var (contour, i) in contours.Select((value, i) => (value, i)))
        {
            foreach (var item in contour) points[index++] = new((int)item.X, (int)item.Y, _scale);
            ends[i] = index;
        }
        points[count + 1] = new(face.GetAdvance(glyph), 0, _scale);
        points[count + 1].X = RoundGrid(points[count + 1].X);
        try
        {
            var vm = new Interpreter(_ppem, _scale, _prepared.ForGlyph(), _cvt, _functions, points, ends);
            vm.Execute(program);
            var result = new OpenTypePoint[contours.Length][];
            index = 0;
            for (int c = 0; c < contours.Length; c++)
            {
                var source = contours[c];
                var target = result[c] = new OpenTypePoint[source.Length];
                for (int p = 0; p < source.Length; p++, index++)
                    target[p] = new(points[index].X / 64f, points[index].Y / 64f, source[p].OnCurve);
            }
            hinted = new(result);
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or ArithmeticException) { return false; }
    }

    private static int Scale(int value, int scale) => Product(value, scale, 65536);
    private static int RoundGrid(int value) => value >= 0 ? (value + 32) & ~63 : -((-value + 32) & ~63);
    private static int Product(int left, int right, int divisor)
    {
        long product = (long)left * right;
        long magnitude = Math.Abs(product), denominator = Math.Abs((long)divisor);
        long value = (magnitude + denominator / 2) / denominator;
        return checked((int)((product < 0) != (divisor < 0) ? -value : value));
    }

    private struct Point(int x, int y, int scale)
    {
        internal readonly int DesignX = x, DesignY = y;
        internal readonly int OriginalX = Scale(x, scale), OriginalY = Scale(y, scale);
        internal int X = Scale(x, scale), Y = Scale(y, scale);
        internal bool TouchedX, TouchedY;
    }

    private enum Round { Grid, HalfGrid, DoubleGrid, Down, Up, Off }

    private record struct GraphicsState
    {
        public GraphicsState() { }
        internal bool ProjectY, MoveY;
        internal bool AutoFlip = true;
        internal int Rp0, Rp1, Rp2;
        internal int Loop = 1, Minimum = 64, CutIn = 68, SingleWidthCutIn, SingleWidth;
        internal int DeltaBase = 9, DeltaShift = 3;
        internal Round Rounding;
        internal readonly GraphicsState ForGlyph() => this with { ProjectY = false, MoveY = false, Loop = 1, Rounding = Round.Grid };
    }

    private sealed class Interpreter(int ppem, int scale, GraphicsState state, int[] cvt, Dictionary<int, byte[]> functions,
        Point[]? points = null, int[]? contours = null)
    {
        private const int StackCapacity = 2048, StepBudget = 20_000, MaximumCallDepth = 12;
        private readonly int[] _stack = new int[StackCapacity];
        private int _top, _steps;
        private bool _interpolatedX, _interpolatedY, _postIupProjection;
        internal GraphicsState State = state;
        internal int[] ControlValues => cvt;
        internal Dictionary<int, byte[]> Functions => functions;

        internal void StartPreparation()
        {
            State = new();
            _top = 0;
        }

        internal void Execute(ReadOnlySpan<byte> program, int depth = 0, bool allowDefinitions = false)
        {
            if (depth >= MaximumCallDepth) throw Unsupported();
            for (int ip = 0; ip < program.Length;)
            {
                Charge();
                int at = ip;
                byte opcode = program[ip++];
                int operand = PushLength(opcode, program, ref ip, out bool words);
                if (operand >= 0)
                {
                    Charge(operand);
                    for (int i = 0; i < operand; i++)
                    {
                        int value = program[ip++];
                        Push(words ? unchecked((short)((value << 8) | program[ip++])) : value);
                    }
                    continue;
                }
                if (opcode >= 0xC0)
                {
                    RelativeMove(opcode);
                    continue;
                }
                switch (opcode)
                {
                    case >= 0x00 and <= 0x03: // SVTCA and SPVTCA
                        State.ProjectY = (opcode & 1) == 0;
                        if (opcode < 0x02) State.MoveY = State.ProjectY;
                        _postIupProjection = false;
                        break;
                    case 0x04: case 0x05: State.MoveY = opcode == 4; break; // SFVTCA
                    case 0x06: case 0x07: SelectPostIupProjection(); break; // SPVTL
                    case 0x0E: State.MoveY = ProjectsAlongY(); break; // SFVTPV
                    case 0x10: State.Rp0 = Pop(); break;
                    case 0x11: State.Rp1 = Pop(); break;
                    case 0x12: State.Rp2 = Pop(); break;
                    case >= 0x13 and <= 0x16: if (Pop() != 1) throw Unsupported(); break; // Glyph zone only.
                    case 0x17: State.Loop = Pop(); break;
                    case 0x18: State.Rounding = Round.Grid; break;
                    case 0x19: State.Rounding = Round.HalfGrid; break;
                    case 0x1A: State.Minimum = Pop(); break;
                    case 0x1B: ip = SkipBranch(program, ip, allowElse: false); break;
                    case 0x1C: ip = Jump(program, at, Pop()); break;
                    case 0x1D: State.CutIn = Pop(); break;
                    case 0x1E: State.SingleWidthCutIn = Pop(); break;
                    case 0x1F: State.SingleWidth = Scale(Pop(), scale); break;
                    case 0x20: Push(Peek(1)); break;
                    case 0x21: _ = Pop(); break;
                    case 0x22: _top = 0; break;
                    case 0x23: { int right = Pop(), left = Pop(); Push(right); Push(left); break; }
                    case 0x24: Push(_top); break;
                    case 0x25: Push(Peek(Pop())); break;
                    case 0x26: MoveStackItem(Pop()); break;
                    case 0x2A: Call(Pop(), Pop(), depth); break;
                    case 0x2B: Call(Pop(), 1, depth); break;
                    case 0x2C:
                        if (!allowDefinitions || functions.Count == 32) throw Unsupported();
                        int id = Pop(), end = FunctionEnd(program, ip);
                        if (id is < 0 or > 255 || !functions.TryAdd(id, program[ip..end].ToArray())) throw Unsupported();
                        ip = end + 1;
                        break;
                    case 0x2E: case 0x2F: MoveAbsolute(Pop(), (opcode & 1) != 0); break;
                    case 0x30: case 0x31: InterpolateContour(opcode == 0x30); break;
                    case 0x32: case 0x33: Shift(opcode == 0x32 ? State.Rp2 : State.Rp1); break;
                    case 0x38: ShiftPixels(Pop()); break;
                    case 0x39: InterpolatePoints(); break;
                    case 0x3A: case 0x3B: MoveStackDistance((opcode & 1) != 0); break;
                    case 0x3C: Align(); break;
                    case 0x3D: State.Rounding = Round.DoubleGrid; break;
                    case 0x3E: case 0x3F: MoveControlAbsolute((opcode & 1) != 0); break;
                    case 0x44: case 0x70: WriteControlValue(opcode == 0x70); break;
                    case 0x45: Push(Control(Pop())); break;
                    case 0x46: case 0x47: Push(Coordinate(Pop(), opcode == 0x47)); break;
                    case 0x48: { int target = Pop(), point = Pop(); Move(point, target - Coordinate(point)); break; }
                    case 0x49: case 0x4A:
                    {
                        int second = Pop(), first = Pop();
                        Push(opcode == 0x49 ? Coordinate(first) - Coordinate(second) :
                            Scale(DesignCoordinate(first) - DesignCoordinate(second), scale));
                        break;
                    }
                    case 0x4B: case 0x4C: Push(ppem); break;
                    case 0x4D: State.AutoFlip = true; break;
                    case 0x4E: State.AutoFlip = false; break;
                    case >= 0x50 and <= 0x55: Compare(opcode); break;
                    case 0x56: case 0x57: Push(((ApplyRound(Pop()) >> 6) & 1) == ((opcode & 1) ^ 1) ? 1 : 0); break;
                    case 0x58: if (Pop() == 0) ip = SkipBranch(program, ip, allowElse: true); break;
                    case 0x59: break;
                    case 0x5A: { int second = Pop(); Push(Pop() != 0 && second != 0 ? 1 : 0); break; }
                    case 0x5B: { int second = Pop(); Push(Pop() != 0 || second != 0 ? 1 : 0); break; }
                    case 0x5C: Push(Pop() == 0 ? 1 : 0); break;
                    case 0x5D: case 0x71: case 0x72: Delta(opcode); break;
                    case 0x5E: State.DeltaBase = Pop(); break;
                    case 0x5F: State.DeltaShift = Pop(); break;
                    case >= 0x60 and <= 0x63: Arithmetic(opcode); break;
                    case 0x64: Push(Math.Abs(Pop())); break;
                    case 0x65: Push(checked(-Pop())); break;
                    case 0x66: Push(Pop() & ~63); break;
                    case 0x67: Push(checked(Pop() + 63) & ~63); break;
                    case >= 0x68 and <= 0x6B: Push(ApplyRound(Pop())); break;
                    case >= 0x6C and <= 0x6F: _ = Peek(1); break; // Zero grayscale compensation.
                    case 0x78: case 0x79:
                        int condition = Pop(), offset = Pop();
                        if ((condition != 0) == (opcode == 0x78)) ip = Jump(program, at, offset);
                        break;
                    case 0x7A: State.Rounding = Round.Off; break;
                    case 0x7C: State.Rounding = Round.Up; break;
                    case 0x7D: State.Rounding = Round.Down; break;
                    case 0x85: case 0x8D: _ = Pop(); break; // Dropout controls do not change the grayscale outline.
                    case 0x8A: { int third = Pop(), second = Pop(), first = Pop(); Push(second); Push(third); Push(first); break; }
                    case 0x8B: { int second = Pop(); Push(Math.Max(Pop(), second)); break; }
                    case 0x8C: { int second = Pop(); Push(Math.Min(Pop(), second)); break; }
                    default: throw Unsupported();
                }
            }
        }

        private void Call(int id, int count, int depth)
        {
            if (count is < 0 or > 1024 || !functions.TryGetValue(id, out var body)) throw Unsupported();
            for (int i = 0; i < count; i++) Execute(body, depth + 1);
        }

        private ref Point At(int point)
        {
            if (points is null || (uint)point >= points.Length) throw Unsupported();
            return ref points[point];
        }

        private void SelectPostIupProjection()
        {
            // The grayscale compatibility profile freezes outline coordinates after both IUP instructions.
            // Accept line projections for blocked moves, while declining operations that measure the vector.
            if (!_interpolatedX || !_interpolatedY) throw Unsupported();
            _ = At(Pop());
            _ = At(Pop());
            _postIupProjection = true;
        }

        private bool ProjectsAlongY() => _postIupProjection ? throw Unsupported() : State.ProjectY;

        private int Coordinate(int index, bool original = false)
        {
            ref var point = ref At(index);
            if (ProjectsAlongY()) return original ? point.OriginalY : point.Y;
            return original ? point.OriginalX : point.X;
        }

        private int DesignCoordinate(int index) => ProjectsAlongY() ? At(index).DesignY : At(index).DesignX;

        private void Move(int index, int distance)
        {
            if (ProjectsAlongY() != State.MoveY) throw Unsupported();
            MoveAlongFreedom(index, distance);
        }

        private void MoveAlongFreedom(int index, int distance)
        {
            ref var point = ref At(index);
            if (!State.MoveY)
            {
                // Keep the coordinates until IUP, which reinterpolates between the touched references.
                point.TouchedX = true;
                return;
            }
            if (!(_interpolatedX && _interpolatedY))
            {
                int next = checked(point.Y + distance);
                if (next is < -131_072 or > 131_072) throw Unsupported();
                point.Y = next;
            }
            point.TouchedY = true;
        }

        private void MoveAbsolute(int point, bool round)
        {
            int current = Coordinate(point);
            Move(point, round ? ApplyRound(current) - current : 0);
            State.Rp0 = State.Rp1 = point;
        }

        private void MoveControlAbsolute(bool round)
        {
            int target = Control(Pop()), point = Pop(), current = Coordinate(point);
            if (round)
            {
                if (Math.Abs((long)target - current) > State.CutIn) target = current;
                target = ApplyRound(target);
            }
            Move(point, target - current);
            State.Rp0 = State.Rp1 = point;
        }

        private void RelativeMove(byte opcode)
        {
            bool indirect = opcode >= 0xE0;
            int cvtIndex = indirect ? Pop() : -1, point = Pop(), reference = State.Rp0;
            if (_postIupProjection)
            {
                _ = At(point);
                _ = At(reference);
                if (indirect) _ = Control(cvtIndex);
                SetRelativePoints(point, (opcode & 16) != 0);
                return;
            }
            int original = indirect
                ? Coordinate(point, original: true) - Coordinate(reference, original: true)
                : Scale(DesignCoordinate(point) - DesignCoordinate(reference), scale);
            int target = indirect ? Control(cvtIndex) : original;
            if (State.SingleWidthCutIn > 0 && Math.Abs((long)target - State.SingleWidth) < State.SingleWidthCutIn)
                target = target < 0 ? -State.SingleWidth : State.SingleWidth;
            if (indirect && State.AutoFlip && (target ^ original) < 0) target = checked(-target);
            if ((opcode & 4) != 0)
            {
                if (indirect && Math.Abs((long)target - original) > State.CutIn) target = original;
                target = ApplyRound(target);
            }
            if ((opcode & 8) != 0) target = original >= 0 ? Math.Max(target, State.Minimum) : Math.Min(target, -State.Minimum);
            Move(point, target - (Coordinate(point) - Coordinate(reference)));
            SetRelativePoints(point, (opcode & 16) != 0);
        }

        private void MoveStackDistance(bool setReference)
        {
            int distance = Pop(), point = Pop();
            Move(point, distance - (Coordinate(point) - Coordinate(State.Rp0)));
            SetRelativePoints(point, setReference);
        }

        private void SetRelativePoints(int point, bool setReference)
        {
            State.Rp1 = State.Rp0;
            State.Rp2 = point;
            if (setReference) State.Rp0 = point;
        }

        private void Shift(int reference) => MoveLoop(Coordinate(reference) - Coordinate(reference, original: true));

        private void MoveLoop(int distance)
        {
            for (int count = TakeLoop(); count > 0; count--) Move(Pop(), distance);
        }

        private void ShiftPixels(int distance)
        {
            for (int count = TakeLoop(); count > 0; count--)
            {
                int point = Pop();
                if (At(point).TouchedY && !(_interpolatedX && _interpolatedY)) MoveAlongFreedom(point, distance);
            }
        }

        private void Align()
        {
            int reference = Coordinate(State.Rp0);
            for (int count = TakeLoop(); count > 0; count--)
            {
                int point = Pop();
                Move(point, reference - Coordinate(point));
            }
        }

        private void InterpolatePoints()
        {
            int starting = DesignCoordinate(State.Rp1), near = Coordinate(State.Rp1);
            int designRange = DesignCoordinate(State.Rp2) - starting, newRange = Coordinate(State.Rp2) - near;
            for (int count = TakeLoop(); count > 0; count--)
            {
                int point = Pop(), distance = DesignCoordinate(point) - starting;
                int target = distance == 0 ? 0 : designRange == 0 ? distance : Product(distance, newRange, designRange);
                Move(point, near + target - Coordinate(point));
            }
        }

        private void InterpolateContour(bool y)
        {
            if (_interpolatedX && _interpolatedY) return;
            if (y) _interpolatedY = true;
            else _interpolatedX = true;
            if (contours is null || points is null) throw Unsupported();
            Charge(points.Length);
            int start = 0;
            foreach (int end in contours)
            {
                int first = -1, previous = -1;
                for (int i = start; i < end; i++)
                {
                    if (!(y ? points[i].TouchedY : points[i].TouchedX)) continue;
                    if (first < 0) first = i;
                    else InterpolateSegment(previous + 1, i, previous, i, y);
                    previous = i;
                }
                if (first >= 0)
                {
                    InterpolateSegment(start, first, previous, first, y);
                    InterpolateSegment(previous + 1, end, previous, first, y);
                }
                start = end;
            }
        }

        private void InterpolateSegment(int start, int end, int first, int second, bool y)
        {
            var low = Axis(At(first), y);
            var high = Axis(At(second), y);
            if (low.Design > high.Design) (low, high) = (high, low);
            for (int i = start; i < end; i++)
            {
                ref var point = ref At(i);
                var axis = Axis(point, y);
                int target = axis.Original <= low.Original ? axis.Original + low.Current - low.Original :
                    axis.Original >= high.Original ? axis.Original + high.Current - high.Original :
                    low.Design == high.Design || low.Current == high.Current ? low.Current :
                    low.Current + Scale(axis.Design - low.Design, Product(high.Current - low.Current, 65536, high.Design - low.Design));
                if (y) point.Y = target;
                else point.X = target;
            }
        }

        private static (int Design, int Original, int Current) Axis(Point point, bool y) =>
            y ? (point.DesignY, point.OriginalY, point.Y) : (point.DesignX, point.OriginalX, point.X);

        private void Delta(byte opcode)
        {
            int count = Pop(), band = opcode == 0x5D ? 0 : opcode == 0x71 ? 16 : 32;
            if (count < 0 || count > _top / 2 || State.DeltaShift is < 0 or > 6) throw Unsupported();
            Charge(count);
            for (int i = 0; i < count; i++)
            {
                int point = Pop(), argument = Pop();
                if (((argument >> 4) & 15) + band + State.DeltaBase != ppem ||
                    !At(point).TouchedY || _interpolatedX && _interpolatedY) continue;
                int step = (argument & 15) - 8;
                if (step >= 0) step++;
                Move(point, step << (6 - State.DeltaShift));
            }
        }

        private int Control(int index) => index == -1 ? 0 : (uint)index < cvt.Length ? cvt[index] : throw Unsupported();

        private void WriteControlValue(bool design)
        {
            int value = Pop(), index = Pop();
            if (points is not null || (uint)index >= cvt.Length) throw Unsupported();
            cvt[index] = design ? Scale(value, scale) : value;
        }

        private int TakeLoop()
        {
            int count = State.Loop;
            State.Loop = 1;
            if (count <= 0 || count > _top) throw Unsupported();
            Charge(count);
            return count;
        }

        private int ApplyRound(int value)
        {
            if (State.Rounding == Round.Grid) return RoundGrid(value);
            int sign = value < 0 ? -1 : 1, magnitude = Math.Abs(value);
            return sign * (State.Rounding switch
            {
                Round.Off => magnitude,
                Round.HalfGrid => (magnitude & ~63) + 32,
                Round.DoubleGrid => (magnitude + 16) & ~31,
                Round.Down => magnitude & ~63,
                Round.Up => (magnitude + 63) & ~63,
                _ => throw Unsupported()
            });
        }

        private void Compare(int opcode)
        {
            int second = Pop(), first = Pop();
            bool result = opcode switch
            {
                0x50 => first < second, 0x51 => first <= second, 0x52 => first > second,
                0x53 => first >= second, 0x54 => first == second, _ => first != second
            };
            Push(result ? 1 : 0);
        }

        private void Arithmetic(int opcode)
        {
            int second = Pop(), first = Pop();
            Push(opcode switch
            {
                0x60 => checked(first + second), 0x61 => checked(first - second),
                0x62 => checked((int)((long)first * 64 / second)), _ => Product(first, second, 64)
            });
        }

        private void Push(int value)
        {
            if (_top == _stack.Length || value is < -1_048_576 or > 1_048_576) throw Unsupported();
            _stack[_top++] = value;
        }

        private int Pop() => _top > 0 ? _stack[--_top] : throw Unsupported();
        private int Peek(int depth) => depth > 0 && depth <= _top ? _stack[_top - depth] : throw Unsupported();

        private void MoveStackItem(int depth)
        {
            int value = Peek(depth), at = _top - depth;
            _stack.AsSpan(at + 1, depth - 1).CopyTo(_stack.AsSpan(at));
            _stack[_top - 1] = value;
        }

        private static int Jump(ReadOnlySpan<byte> program, int start, int delta)
        {
            int target = checked(start + delta);
            if ((uint)target >= program.Length) throw Unsupported();
            return target;
        }

        private int SkipBranch(ReadOnlySpan<byte> program, int position, bool allowElse)
        {
            int depth = 0;
            while (position < program.Length)
            {
                Charge();
                byte opcode = program[position++];
                if (opcode == 0x58) depth++;
                else if (opcode == 0x59 && depth-- == 0 || opcode == 0x1B && depth == 0 && allowElse) return position;
                SkipOperands(opcode, program, ref position);
            }
            throw Unsupported();
        }

        private int FunctionEnd(ReadOnlySpan<byte> program, int position)
        {
            while (position < program.Length)
            {
                Charge();
                byte opcode = program[position++];
                if (opcode == 0x2D) return position - 1;
                if (opcode is 0x2C or 0x89) throw Unsupported();
                SkipOperands(opcode, program, ref position);
            }
            throw Unsupported();
        }

        private static void SkipOperands(byte opcode, ReadOnlySpan<byte> program, ref int position)
        {
            int count = PushLength(opcode, program, ref position, out bool words);
            if (count >= 0) position += words ? count * 2 : count;
        }

        private static int PushLength(byte opcode, ReadOnlySpan<byte> program, ref int position, out bool words)
        {
            words = opcode == 0x41 || opcode is >= 0xB8 and <= 0xBF;
            int count = opcode switch
            {
                0x40 or 0x41 => position < program.Length ? program[position++] : throw Unsupported(),
                >= 0xB0 and <= 0xB7 => opcode - 0xAF,
                >= 0xB8 and <= 0xBF => opcode - 0xB7,
                _ => -1
            };
            if (count >= 0 && count * (words ? 2 : 1) > program.Length - position) throw Unsupported();
            return count;
        }

        private void Charge(int work = 1)
        {
            if (work > StepBudget - _steps) throw Unsupported();
            _steps += work;
        }

        private static InvalidDataException Unsupported() => new("The TrueType hint program is outside the supported grayscale profile.");
    }
}
