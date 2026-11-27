using System.Globalization;
using System.Text;

namespace Jalium.Works.Output;

internal readonly record struct NativePdfReference(int Object, int Generation);
internal readonly record struct NativePdfValueRange(int Start, int End);
internal readonly record struct NativePdfReferenceOccurrence(NativePdfValueRange Value, NativePdfReference Reference);

internal sealed class NativePdfReadBudget(CancellationToken token, int maximumSteps = 1_000_000)
{
    private int _steps;

    internal void Read()
    {
        if ((++_steps & 2047) == 0) token.ThrowIfCancellationRequested();
        if (_steps > maximumSteps) throw NativePdfStructure.Invalid();
    }
}

/// <summary>Reads bounded PDF objects without interpreting streams or executing document content.</summary>
internal ref struct NativePdfStructureCursor
{
    private const int MaximumDepth = 32;
    internal const int MaximumTokenBytes = 1024 * 1024;
    private readonly ReadOnlySpan<byte> bytes;
    private readonly int end;
    private readonly NativePdfReadBudget budget;
    private int _position;

    internal NativePdfStructureCursor(ReadOnlySpan<byte> bytes, int start, int end, NativePdfReadBudget budget)
    {
        this.bytes = bytes;
        this.end = end;
        this.budget = budget;
        _position = start;
    }

    internal bool AtEnd { get { SkipTrivia(); return _position == end; } }
    internal bool AtDictionary { get { SkipTrivia(); return StartsWith("<<"u8); } }
    internal byte Next { get { SkipTrivia(); return _position < end ? bytes[_position] : (byte)0; } }

    internal bool AtReference
    {
        get
        {
            var lookahead = this;
            return lookahead.TryReadUnsignedToken() && lookahead.TryReadUnsignedToken() && lookahead.TryKeyword("R"u8);
        }
    }

    internal bool TryKeyword(scoped ReadOnlySpan<byte> keyword)
    {
        SkipTrivia();
        if (!StartsWith(keyword) || _position + keyword.Length < bytes.Length && !IsBoundary(bytes[_position + keyword.Length]))
            return false;
        _position += keyword.Length;
        budget.Read();
        return true;
    }

    internal void ExpectKeyword(scoped ReadOnlySpan<byte> keyword)
    {
        if (!TryKeyword(keyword)) throw NativePdfStructure.Invalid();
    }

    internal string ReadOperator()
    {
        SkipTrivia();
        int from = _position;
        while (_position < end && !IsBoundary(bytes[_position]))
        {
            if (++_position - from > 32) throw NativePdfStructure.Invalid();
        }
        if (_position == from) throw NativePdfStructure.Invalid();
        budget.Read();
        return Encoding.ASCII.GetString(bytes[from.._position]);
    }

    internal int ReadHexString(scoped Span<byte> destination)
    {
        RequireDelimiter((byte)'<');
        int from = _position, count = 0, high = -1;
        while (_position < end && _position - from <= MaximumTokenBytes)
        {
            byte current = bytes[_position++];
            if (IsWhitespace(current)) continue;
            if (current == '>')
            {
                if (high >= 0) throw NativePdfStructure.Invalid();
                return count;
            }
            int nibble = Hex(current);
            if (high < 0) high = nibble;
            else
            {
                if (count == destination.Length) throw NativePdfStructure.Invalid();
                destination[count++] = (byte)(high * 16 + nibble);
                high = -1;
            }
        }
        throw NativePdfStructure.Invalid();
    }

    internal int ReadUnsigned() => UnsignedDigits(ReadNumberToken());

    internal (int Address, int Generation, bool InUse) ReadXrefLine()
    {
        SkipTrivia();
        if (end - _position < 20) throw NativePdfStructure.Invalid();
        var line = bytes.Slice(_position, 20);
        if (line[10] != ' ' || line[16] != ' ' || line[17] is not ((byte)'n' or (byte)'f') ||
            !(line[18] == ' ' && line[19] is (byte)'\n' or (byte)'\r' || line[18..].SequenceEqual("\r\n"u8)))
            throw NativePdfStructure.Invalid();
        int address = UnsignedDigits(line[..10]), generation = UnsignedDigits(line.Slice(11, 5));
        _position += 20;
        budget.Read();
        return (address, generation, line[17] == 'n');
    }

    private static int UnsignedDigits(ReadOnlySpan<byte> value)
    {
        int result = 0;
        foreach (byte digit in value)
        {
            if (digit is < (byte)'0' or > (byte)'9' || result > (int.MaxValue - (digit - '0')) / 10)
                throw NativePdfStructure.Invalid();
            result = result * 10 + digit - '0';
        }
        return result;
    }

    internal int ReadInteger()
    {
        var value = ReadNumberToken();
        if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int result))
            throw NativePdfStructure.Invalid();
        return result;
    }

    internal double ReadReal()
    {
        var value = ReadNumberToken();
        if (!double.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out double result) || !double.IsFinite(result) || Math.Abs(result) > 10_000_000)
            throw NativePdfStructure.Invalid();
        return result;
    }

    internal NativePdfReference ReadReference()
    {
        int number = ReadUnsigned(), generation = ReadUnsigned();
        ExpectKeyword("R"u8);
        if (number == 0 || generation >= 65_535) throw NativePdfStructure.Invalid();
        return new(number, generation);
    }

    internal int Position => _position;

    internal Dictionary<string, NativePdfValueRange> ReadDictionary(List<NativePdfReferenceOccurrence>? references = null,
        Action<NativePdfValueRange>? onString = null)
    {
        var fields = new Dictionary<string, NativePdfValueRange>(StringComparer.Ordinal);
        SkipDictionary(0, fields, references, onString);
        return fields;
    }

    internal string ReadName()
    {
        RequireDelimiter((byte)'/');
        Span<byte> decoded = stackalloc byte[256];
        int length = 0;
        while (_position < end && !IsBoundary(bytes[_position]))
        {
            if (length == decoded.Length) throw NativePdfStructure.Invalid();
            byte item = bytes[_position++];
            if (item == '#')
            {
                if (_position + 2 > end) throw NativePdfStructure.Invalid();
                item = (byte)((Hex(bytes[_position]) << 4) | Hex(bytes[_position + 1]));
                _position += 2;
            }
            if (item == 0) throw NativePdfStructure.Invalid();
            decoded[length++] = item;
        }
        return Encoding.Latin1.GetString(decoded[..length]);
    }

    internal void OpenArray() => RequireDelimiter((byte)'[');
    internal bool TryCloseArray() => TryDelimiter((byte)']');

    internal void SkipValue(int depth = 0, List<NativePdfReferenceOccurrence>? references = null,
        Action<NativePdfValueRange>? onString = null)
    {
        if (depth > MaximumDepth) throw NativePdfStructure.Invalid();
        SkipTrivia();
        if (_position == end) throw NativePdfStructure.Invalid();
        int start = _position;
        switch (bytes[_position])
        {
            case (byte)'<':
                if (StartsWith("<<"u8)) SkipDictionary(depth, references: references, onString: onString);
                else
                {
                    SkipHexString();
                    onString?.Invoke(new(start, _position));
                }
                break;
            case (byte)'[':
                OpenArray();
                while (!TryCloseArray()) SkipValue(depth + 1, references, onString);
                break;
            case (byte)'(':
                SkipLiteralString();
                onString?.Invoke(new(start, _position));
                break;
            case (byte)'/':
                _ = ReadName();
                break;
            case (byte)'t':
                ExpectKeyword("true"u8);
                break;
            case (byte)'f':
                ExpectKeyword("false"u8);
                break;
            case (byte)'n':
                ExpectKeyword("null"u8);
                break;
            default:
                var number = ReadNumberToken();
                if (number.IndexOf((byte)'.') >= 0 || number[0] is (byte)'-' or (byte)'+') break;
                // An unsigned scalar may be the first component of an indirect reference.
                var lookahead = this;
                if (lookahead.TryReadUnsignedToken() && lookahead.TryKeyword("R"u8))
                {
                    if (references is not null)
                    {
                        var value = new NativePdfValueRange(start, lookahead._position);
                        var reference = new NativePdfStructureCursor(bytes, start, value.End, budget);
                        references.Add(new(value, reference.ReadReference()));
                    }
                    this = lookahead;
                }
                break;
        }
    }

    internal void SkipStream(int length) => _ = ReadStreamRange(length);

    internal NativePdfValueRange ReadStreamRange(int length)
    {
        if (_position >= end) throw NativePdfStructure.Invalid();
        if (bytes[_position] == '\r')
        {
            _position++;
            if (_position < end && bytes[_position] == '\n') _position++;
        }
        else if (bytes[_position] == '\n') _position++;
        else throw NativePdfStructure.Invalid();
        if (length < 0 || length > end - _position) throw NativePdfStructure.Invalid();
        var payload = new NativePdfValueRange(_position, _position + length);
        _position = payload.End;
        if (_position < end && bytes[_position] == '\r') _position++;
        if (_position < end && bytes[_position] == '\n') _position++;
        if (!StartsWith("endstream"u8)) throw NativePdfStructure.Invalid();
        ExpectKeyword("endstream"u8);
        return payload;
    }

    internal void SkipTrivia()
    {
        int from = _position;
        while (_position < end)
        {
            if (IsWhitespace(bytes[_position])) _position++;
            else if (bytes[_position] == '%')
            {
                while (_position < end && bytes[_position] is not ((byte)'\r' or (byte)'\n'))
                {
                    if (++_position - from > MaximumTokenBytes) throw NativePdfStructure.Invalid();
                }
                if (_position == end) throw NativePdfStructure.Invalid();
            }
            else break;
            if (_position - from > MaximumTokenBytes) throw NativePdfStructure.Invalid();
        }
    }

    internal static bool IsWhitespace(byte value) => value is 0 or 9 or 10 or 12 or 13 or 32;
    private static bool IsBoundary(byte value) => IsWhitespace(value) || value is
        (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    private void SkipDictionary(int depth, Dictionary<string, NativePdfValueRange>? fields = null,
        List<NativePdfReferenceOccurrence>? references = null, Action<NativePdfValueRange>? onString = null)
    {
        SkipTrivia();
        if (!StartsWith("<<"u8)) throw NativePdfStructure.Invalid();
        _position += 2;
        budget.Read();
        int count = 0;
        while (true)
        {
            SkipTrivia();
            if (StartsWith(">>"u8))
            {
                _position += 2;
                return;
            }
            if (++count > 4096) throw NativePdfStructure.Invalid();
            string key = ReadName();
            SkipTrivia();
            int from = _position;
            SkipValue(depth + 1, references, onString);
            if (fields is not null && !fields.TryAdd(key, new(from, _position))) throw NativePdfStructure.Invalid();
        }
    }

    private void SkipLiteralString()
    {
        int from = _position++;
        int nesting = 1;
        while (_position < end && _position - from <= MaximumTokenBytes)
        {
            byte next = bytes[_position++];
            if (next == '\\')
            {
                if (_position == end) break;
                _position++;
            }
            else if (next == '(' && ++nesting > MaximumDepth) break;
            else if (next == ')' && --nesting == 0)
            {
                budget.Read();
                return;
            }
        }
        throw NativePdfStructure.Invalid();
    }

    private void SkipHexString()
    {
        int from = _position++;
        while (_position < end && _position - from <= MaximumTokenBytes)
        {
            byte value = bytes[_position++];
            if (value == '>')
            {
                budget.Read();
                return;
            }
            if (!IsWhitespace(value)) _ = Hex(value);
        }
        throw NativePdfStructure.Invalid();
    }

    private static int Hex(byte value) => value switch
    {
        >= (byte)'0' and <= (byte)'9' => value - '0',
        >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
        _ => throw NativePdfStructure.Invalid()
    };

    private bool TryReadUnsignedToken()
    {
        SkipTrivia();
        int from = _position;
        while (_position < end && bytes[_position] is >= (byte)'0' and <= (byte)'9' && _position - from < 10)
            _position++;
        return _position > from && (_position == end || IsBoundary(bytes[_position]));
    }

    private ReadOnlySpan<byte> ReadNumberToken()
    {
        SkipTrivia();
        int from = _position;
        if (_position < end && bytes[_position] is (byte)'+' or (byte)'-') _position++;
        bool dot = false, digit = false;
        while (_position < end && !IsBoundary(bytes[_position]))
        {
            byte value = bytes[_position++];
            if (value is >= (byte)'0' and <= (byte)'9') digit = true;
            else if (value == '.' && !dot) dot = true;
            else throw NativePdfStructure.Invalid();
            if (_position - from > 32) throw NativePdfStructure.Invalid();
        }
        if (!digit || _position < bytes.Length && !IsBoundary(bytes[_position])) throw NativePdfStructure.Invalid();
        budget.Read();
        return bytes[from.._position];
    }

    private bool TryDelimiter(byte value)
    {
        SkipTrivia();
        if (_position >= end || bytes[_position] != value) return false;
        _position++;
        budget.Read();
        return true;
    }

    private void RequireDelimiter(byte value)
    {
        if (!TryDelimiter(value)) throw NativePdfStructure.Invalid();
    }

    private bool StartsWith(scoped ReadOnlySpan<byte> value) => bytes[_position..end].StartsWith(value);
}
