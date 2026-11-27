using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

/// <summary>Converts a supported subset of LaTeX-style linear input to and from an editable math tree.</summary>
public static class LinearMath
{
    public const int MaximumLength = 8192;
    private static readonly Dictionary<string, string> Symbols = new(StringComparer.Ordinal)
    {
        ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ", ["epsilon"] = "ε", ["theta"] = "θ",
        ["lambda"] = "λ", ["mu"] = "μ", ["pi"] = "π", ["rho"] = "ρ", ["sigma"] = "σ", ["phi"] = "φ", ["omega"] = "ω",
        ["Gamma"] = "Γ", ["Delta"] = "Δ", ["Theta"] = "Θ", ["Lambda"] = "Λ", ["Pi"] = "Π", ["Sigma"] = "Σ", ["Omega"] = "Ω",
        ["cdot"] = "·", ["times"] = "×", ["div"] = "÷", ["leq"] = "≤", ["geq"] = "≥", ["neq"] = "≠", ["approx"] = "≈",
        ["pm"] = "±", ["infty"] = "∞", ["sum"] = "∑", ["prod"] = "∏", ["int"] = "∫", ["partial"] = "∂", ["to"] = "→"
    };

    public static MathExpression Parse(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Length > MaximumLength) throw new FormatException("线性公式超出输入长度上限。");
        var reader = new Reader(source);
        var expression = reader.Parse();
        TextEquations.Validate(expression);
        return expression;
    }

    /// <summary>Returns editable linear input. Unsupported native nodes appear as a square placeholder.</summary>
    public static string Format(MathExpression expression) => expression switch
    {
        MathAtom atom => atom.Style switch
        {
            MathAtomStyle.Upright => "\\text{" + Escape(atom.Text) + "}",
            MathAtomStyle.Bold => "\\mathbf{" + Escape(atom.Text) + "}",
            MathAtomStyle.BoldItalic => "\\bolditalic{" + Escape(atom.Text) + "}",
            _ => Escape(atom.Text)
        },
        MathGroup group => string.Concat(group.Items.Select(Format)),
        MathFraction frac => "\\frac" + Argument(frac.Numerator) + Argument(frac.Denominator),
        MathRadical rad => "\\sqrt" + (rad.Degree is { } degree ? "[" + Format(degree) + "]" : "") + Argument(rad.Radicand),
        MathScripts script => ScriptBase(script.Base) + (script.Subscript is { } sub ? "_" + Argument(sub) : "") +
            (script.Superscript is { } sup ? "^" + Argument(sup) : ""),
        MathLimits limits => "\\limits" + Argument(limits.Base) + Argument(limits.Lower) + Argument(limits.Upper),
        MathFence { Opening: "[", Closing: "]", Body: MathMatrix matrix } => "\\bmatrix" + MatrixArguments(matrix),
        MathFence { Opening: "(", Closing: ")", Body: MathMatrix matrix } => "\\pmatrix" + MatrixArguments(matrix),
        MathFence fence => "\\fence{" + Escape(fence.Opening) + "}{" + Escape(fence.Closing) + "}" + Argument(fence.Body),
        MathMatrix matrix => "\\matrix" + MatrixArguments(matrix),
        MathPreserved => "□",
        _ => throw new ArgumentException("未知的数学表达式。", nameof(expression))
    };

    public static bool HasPreservedNodes(MathExpression expression) => expression switch
    {
        MathPreserved => true,
        MathGroup group => group.Items.Any(HasPreservedNodes),
        MathFraction fraction => HasPreservedNodes(fraction.Numerator) || HasPreservedNodes(fraction.Denominator),
        MathRadical radical => HasPreservedNodes(radical.Radicand) || radical.Degree is { } degree && HasPreservedNodes(degree),
        MathScripts scripts => HasPreservedNodes(scripts.Base) || scripts.Subscript is { } sub && HasPreservedNodes(sub) ||
            scripts.Superscript is { } sup && HasPreservedNodes(sup),
        MathLimits limits => HasPreservedNodes(limits.Base) || limits.Lower is { } lower && HasPreservedNodes(lower) ||
            limits.Upper is { } upper && HasPreservedNodes(upper),
        MathFence fence => HasPreservedNodes(fence.Body),
        MathMatrix matrix => matrix.Rows.Any(row => row.Cells.Any(HasPreservedNodes)),
        _ => false
    };

    private static string Argument(MathExpression? expression) => "{" + (expression is null ? "" : Format(expression)) + "}";
    private static string MatrixArguments(MathMatrix matrix) => "{" + string.Join(@"\\", matrix.Rows.Select(row => string.Join('&', row.Cells.Select(Format)))) + "}";
    private static string ScriptBase(MathExpression expression) => expression is MathScripts or MathGroup ||
        expression is MathAtom { Style: MathAtomStyle.Mathematical, Text.Length: > 1 } ? Argument(expression) : Format(expression);

    private static string Escape(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (char character in text)
        {
            if (character is '\\' or '{' or '}' or '_' or '^' or '&' or '[' or ']' or ' ')
                result.Append('\\');
            result.Append(character);
        }
        return result.ToString();
    }

    private sealed class Reader(string source)
    {
        private int _at, _depth;

        internal MathExpression Parse()
        {
            var expression = Sequence(terminator: '\0');
            if (Empty(expression)) throw Error("请输入公式内容");
            return expression;
        }

        private MathExpression Sequence(char terminator, bool matrix = false)
        {
            if (++_depth > TextEquations.MaximumDepth) throw Error("公式嵌套层数过多");
            var items = ImmutableArray.CreateBuilder<MathExpression>();
            SkipSpace();
            while (_at < source.Length && source[_at] != terminator && !(matrix && MatrixDelimiter()))
            {
                if (source[_at] == '}' || source[_at] == ']' && terminator == ']' || source[_at] is '_' or '^' or '&')
                    throw Error("这里需要数学项");
                var value = Unit();
                SkipSpace();
                MathExpression? lower = null, upper = null;
                while (_at < source.Length && source[_at] is '_' or '^')
                {
                    char script = source[_at++];
                    SkipSpace();
                    var operand = Unit();
                    if (Empty(operand) || (script == '_' ? lower is not null : upper is not null)) throw Error("上下标不能为空或重复");
                    if (script == '_') lower = operand; else upper = operand;
                    SkipSpace();
                }
                if (lower is not null || upper is not null) value = new MathScripts(value, lower, upper);
                if (value is MathAtom atom && items.Count > 0 && items[^1] is MathAtom previous && previous.Style == atom.Style &&
                    previous.Text.Length + atom.Text.Length <= 1024)
                    items[^1] = previous with { Text = previous.Text + atom.Text };
                else items.Add(value);
                SkipSpace();
            }
            _depth--;
            return items.Count == 1 ? items[0] : new MathGroup(items.ToImmutable());
        }

        private MathExpression Unit()
        {
            if (_at == source.Length) throw Error("公式缺少参数");
            char first = source[_at++];
            if (first == '{') return ReadClosed('}');
            if (first is '}' or '^' or '_' or '&') throw Error("公式缺少参数");
            if (first != '\\')
            {
                if (char.IsHighSurrogate(first) && _at < source.Length && char.IsLowSurrogate(source[_at])) return new MathAtom(source[(_at - 1)..++_at]);
                return new MathAtom(first.ToString());
            }

            if (_at == source.Length) throw Error("不完整的公式命令");
            int start = _at;
            while (_at < source.Length && char.IsAsciiLetter(source[_at])) _at++;
            if (_at == start) return new MathAtom(source[_at++].ToString());
            string command = source[start.._at];
            if (Symbols.TryGetValue(command, out string? symbol)) return new MathAtom(symbol);
            SkipSpace();
            return command switch
            {
                "frac" => new MathFraction(RequiredArgument(), RequiredArgument()),
                "sqrt" => Root(),
                "matrix" => Matrix(),
                "bmatrix" => new MathFence("[", "]", Matrix()),
                "pmatrix" => new MathFence("(", ")", Matrix()),
                "fence" => Fence(),
                "limits" => Limits(),
                "text" => Text(MathAtomStyle.Upright),
                "mathbf" => Text(MathAtomStyle.Bold),
                "bolditalic" => Text(MathAtomStyle.BoldItalic),
                _ => throw Error($"暂不支持数学命令 \\{command}")
            };
        }

        private MathExpression Root()
        {
            var degree = Consume('[') ? ReadClosed(']') : null;
            if (degree is not null && Empty(degree)) throw Error("根指数不能为空");
            return new MathRadical(RequiredArgument(), degree);
        }

        private MathExpression Limits()
        {
            var basis = RequiredArgument();
            var lower = Braced();
            var upper = Braced();
            if (Empty(lower) && Empty(upper)) throw Error("请填写至少一个上下限");
            return new MathLimits(basis, Empty(lower) ? null : lower, Empty(upper) ? null : upper);
        }

        private MathExpression Fence()
        {
            string opening = Delimiter();
            string closing = Delimiter();
            return new MathFence(opening, closing, RequiredArgument());

            string Delimiter()
            {
                SkipSpace();
                string character = ((MathAtom)Text(MathAtomStyle.Upright)).Text;
                if (!TextEquations.CanRenderDelimiter(character)) throw Error("不支持的公式定界符");
                return character;
            }
        }

        private MathExpression Text(MathAtomStyle style)
        {
            if (!Consume('{')) throw Error("请输入用花括号括起的文字");
            var value = new StringBuilder();
            while (_at < source.Length && source[_at] != '}')
            {
                char character = source[_at++];
                if (character == '\\' && _at < source.Length) character = source[_at++];
                else if (character == '{') throw Error("文字中的花括号需要转义");
                value.Append(character);
            }
            if (!Consume('}')) throw Error("缺少右花括号");
            return new MathAtom(value.ToString(), style);
        }

        private MathExpression Matrix()
        {
            if (!Consume('{')) throw Error("矩阵需要花括号");
            var rows = ImmutableArray.CreateBuilder<MathRow>();
            var cells = ImmutableArray.CreateBuilder<MathExpression>();
            while (true)
            {
                var cell = Sequence('}', matrix: true);
                if (Empty(cell)) throw Error("矩阵单元格不能为空");
                cells.Add(cell);
                if (Consume('&')) continue;
                if (rows.Count > 0 && rows[0].Cells.Length != cells.Count) throw Error("矩阵每一行的列数必须一致");
                rows.Add(new(cells.ToImmutable()));
                if (Consume('}')) break;
                if (_at + 1 >= source.Length || source[_at] != '\\' || source[_at + 1] != '\\') throw Error("矩阵缺少右花括号");
                _at += 2;
                cells.Clear();
            }
            return new MathMatrix(rows.ToImmutable());
        }

        private bool MatrixDelimiter() => source[_at] == '&' || source[_at] == '\\' && _at + 1 < source.Length && source[_at + 1] == '\\';

        private MathExpression RequiredArgument()
        {
            var argument = Braced();
            if (Empty(argument)) throw Error("公式参数不能为空");
            return argument;
        }

        private MathExpression Braced()
        {
            SkipSpace();
            if (!Consume('{')) throw Error("缺少用花括号括起的参数");
            return ReadClosed('}');
        }

        private MathExpression ReadClosed(char terminator)
        {
            var value = Sequence(terminator);
            if (!Consume(terminator)) throw Error($"缺少 {terminator}");
            return value;
        }

        private bool Consume(char value)
        {
            if (_at == source.Length || source[_at] != value) return false;
            _at++;
            return true;
        }

        private void SkipSpace() { while (_at < source.Length && char.IsWhiteSpace(source[_at])) _at++; }
        private static bool Empty(MathExpression value) => value is MathGroup { Items.IsEmpty: true } or MathAtom { Text.Length: 0 };
        private FormatException Error(string message) => new($"{message}（位置 {_at + 1}）。");
    }
}
