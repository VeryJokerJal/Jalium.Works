using System.Text;

namespace Jalium.Works.Pdf;

// Keep original byte offsets so a replacement can leave surrounding operators untouched.
internal sealed class PdfContentTokens(byte[] bytes, CancellationToken cancellationToken)
{
    private const int MaximumOperands = 16_384;
    private int _offset;
    private int _visited;

    internal enum Kind { Word, Name, Literal, Hex, Composite }

    internal readonly record struct Token(Kind Kind, int Start, int End);

    internal string Word(Token token) => Encoding.Latin1.GetString(bytes, token.Start, token.End - token.Start);

    internal string Name(Token token)
    {
        var value = new StringBuilder(token.End - token.Start);
        for (int index = token.Start; index < token.End; index++)
        {
            byte next = bytes[index];
            if (next == '#' && index + 2 < token.End && Digit(bytes[index + 1]) is >= 0 and var high &&
                Digit(bytes[index + 2]) is >= 0 and var low)
            {
                next = (byte)(high * 16 + low);
                index += 2;
            }
            value.Append((char)next);
        }
        return value.ToString();
    }

    internal IEnumerable<(string Operator, Token[] Operands)> Read()
    {
        var operands = new List<Token>();
        while (ReadToken(0) is { } token)
        {
            if (token.Kind != Kind.Word || IsOperand(Word(token)))
            {
                if (operands.Count >= MaximumOperands) throw Invalid();
                operands.Add(token);
                continue;
            }
            string operation = Word(token);
            if (operation == "BI") throw new NotSupportedException("此页包含内嵌图像，局部编辑不可用。");
            yield return (operation, operands.ToArray());
            operands.Clear();
        }
        if (operands.Count != 0) throw Invalid();
    }

    internal Token? SinglePositionedString(Token array)
    {
        if (array.Kind != Kind.Composite || bytes[array.Start] != '[') return null;
        int resume = _offset;
        try
        {
            _offset = array.Start + 1;
            Token? result = null;
            while (true)
            {
                SkipTrivia();
                if (_offset >= array.End - 1) return result;
                if (ReadToken(1) is not { } part || part.End >= array.End) return null;
                if (part.Kind == Kind.Word && IsNumber(Word(part))) continue;
                if (result is not null || part.Kind is not (Kind.Literal or Kind.Hex)) return null;
                result = part;
            }
        }
        finally { _offset = resume; }
    }

    internal byte[]? Decode(Token token)
    {
        if (token.Kind is not (Kind.Literal or Kind.Hex) || token.End - token.Start > 12_288) return null;
        var result = new List<byte>();
        if (token.Kind == Kind.Hex)
        {
            int high = -1;
            for (int index = token.Start + 1; index < token.End - 1; index++)
            {
                byte next = bytes[index];
                if (Space(next)) continue;
                int value = Digit(next);
                if (value < 0) return null;
                if (high < 0) high = value;
                else { result.Add((byte)(high * 16 + value)); high = -1; }
            }
            if (high >= 0) result.Add((byte)(high * 16));
            return result.ToArray();
        }
        for (int index = token.Start + 1; index < token.End - 1; index++)
        {
            byte next = bytes[index];
            if (next == '\\')
            {
                next = bytes[++index];
                if (next is (byte)'\r' or (byte)'\n')
                {
                    if (next == '\r' && bytes[index + 1] == '\n') index++;
                    continue;
                }
                if (next is >= (byte)'0' and <= (byte)'7')
                {
                    int number = next - '0';
                    for (int digits = 1; digits < 3 && bytes[index + 1] is >= (byte)'0' and <= (byte)'7'; digits++)
                        number = number * 8 + bytes[++index] - '0';
                    next = (byte)number;
                }
                else next = next switch
                {
                    (byte)'n' => (byte)'\n', (byte)'r' => (byte)'\r', (byte)'t' => (byte)'\t',
                    (byte)'b' => (byte)'\b', (byte)'f' => (byte)'\f', _ => next
                };
            }
            else if (next == '\r')
            {
                if (bytes[index + 1] == '\n') index++;
                next = (byte)'\n';
            }
            result.Add(next);
        }
        return result.ToArray();
    }

    private Token? ReadToken(int depth)
    {
        if ((++_visited & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
        if (_visited > 400_000 || depth > 24) throw Invalid();
        SkipTrivia();
        if (_offset == bytes.Length) return null;
        int start = _offset++;
        byte first = bytes[start];
        if (first == '(')
        {
            int nesting = 1;
            while (_offset < bytes.Length)
            {
                byte next = bytes[_offset++];
                if (next == '\\') { if (_offset == bytes.Length) throw Invalid(); _offset++; }
                else if (next == '(') nesting++;
                else if (next == ')' && --nesting == 0) return new(Kind.Literal, start, _offset);
            }
            throw Invalid();
        }
        bool dictionary = first == '<' && _offset < bytes.Length && bytes[_offset] == '<';
        if (first == '[' || dictionary)
        {
            if (dictionary) _offset++;
            while (true)
            {
                SkipTrivia();
                if (_offset >= bytes.Length) throw Invalid();
                if (!dictionary && bytes[_offset] == ']') { _offset++; break; }
                if (dictionary && _offset + 1 < bytes.Length && bytes[_offset] == '>' && bytes[_offset + 1] == '>')
                { _offset += 2; break; }
                ReadToken(depth + 1);
            }
            return new(Kind.Composite, start, _offset);
        }
        if (first == '<')
        {
            while (_offset < bytes.Length)
                if (bytes[_offset++] == '>') return new(Kind.Hex, start, _offset);
            throw Invalid();
        }
        bool name = first == '/';
        if (!name && Delimiter(first)) throw Invalid();
        while (_offset < bytes.Length && !Space(bytes[_offset]) && !Delimiter(bytes[_offset])) _offset++;
        if (_offset - start > 2048) throw Invalid();
        return new(name ? Kind.Name : Kind.Word, start, _offset);
    }

    private void SkipTrivia()
    {
        while (_offset < bytes.Length)
        {
            if (Space(bytes[_offset])) _offset++;
            else if (bytes[_offset] == '%')
            {
                while (_offset < bytes.Length && bytes[_offset] is not ((byte)'\r' or (byte)'\n')) _offset++;
            }
            else return;
        }
    }

    private static bool IsOperand(string word) => word is "true" or "false" or "null" || IsNumber(word);
    private static bool IsNumber(string word) => word[0] is '+' or '-' or '.' or >= '0' and <= '9';
    private static bool Space(byte value) => value is 0 or 9 or 10 or 12 or 13 or 32;
    private static bool Delimiter(byte value) => value is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or
        (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';
    private static int Digit(byte value) => value switch
    {
        >= (byte)'0' and <= (byte)'9' => value - '0',
        >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
        _ => -1
    };

    private static InvalidDataException Invalid() => new("PDF 页面内容流无效或超过编辑预算。");
}
