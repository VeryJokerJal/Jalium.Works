namespace Jalium.Works.Pdf;

internal readonly record struct PdfSignedRange(int GapStart, int GapEnd, int RevisionEnd)
{
    internal const int MaximumContentsBytes = 1024 * 1024;

    internal static bool TryRead(ReadOnlySpan<byte> pdf, int offset, int number, int generation, out PdfSignedRange range)
    {
        range = default;
        if (offset < 0 || offset >= pdf.Length) return false;
        var scanner = new Scanner(pdf.Slice(offset, Math.Min(pdf.Length - offset, MaximumContentsBytes * 2 + 65536)));
        if (!scanner.ReadHeader(number, generation) || !scanner.Take("<<"u8)) return false;
        int gapStart = -1, gapEnd = -1;
        bool foundRange = false, foundType = false, foundSubFilter = false;
        while (!scanner.Take(">>"u8))
        {
            if (!scanner.ReadName(out var key)) return false;
            if (NameEquals(key, "Contents"u8))
            {
                if (gapStart >= 0 || !scanner.ReadHexString(out int start, out int end)) return false;
                gapStart = offset + start;
                gapEnd = offset + end;
            }
            else if (NameEquals(key, "ByteRange"u8))
            {
                if (foundRange || !scanner.Take("["u8) || !scanner.ReadInteger(out int first) || first != 0 ||
                    !scanner.ReadInteger(out int length) || !scanner.ReadInteger(out int second) ||
                    !scanner.ReadInteger(out int secondLength) || !scanner.Take("]"u8) ||
                    secondLength == 0 || (long)second + secondLength > pdf.Length)
                    return false;
                foundRange = true;
                range = new PdfSignedRange(length, second, second + secondLength);
            }
            else if (NameEquals(key, "Type"u8))
            {
                if (foundType || !scanner.ReadName(out _)) return false;
                foundType = true;
            }
            else if (NameEquals(key, "SubFilter"u8))
            {
                if (foundSubFilter || !scanner.ReadName(out _)) return false;
                foundSubFilter = true;
            }
            else if (!scanner.SkipValue(0, allowReference: false))
            {
                return false;
            }
        }
        return scanner.Keyword("endobj"u8) && foundRange && gapStart == range.GapStart && gapEnd == range.GapEnd &&
            range.GapEnd - range.GapStart is >= 4 and <= MaximumContentsBytes * 2 + 2 &&
            offset + scanner.Position <= range.RevisionEnd;
    }

    internal bool HasRevisionBoundary(ReadOnlySpan<byte> pdf)
    {
        if (!pdf.StartsWith("%PDF-"u8)) return false;
        var revision = TrimWhite(pdf[..RevisionEnd]);
        if (!revision.EndsWith("%%EOF"u8)) return false;
        var beforeEof = TrimWhite(revision[..^5]);
        if (beforeEof.Length == revision.Length - 5) return false;
        int numberOffset = beforeEof.Length;
        while (numberOffset > 0 && IsDigit(beforeEof[numberOffset - 1])) numberOffset--;
        var number = new Scanner(beforeEof[numberOffset..]);
        if (numberOffset == 0 || !IsWhite(beforeEof[numberOffset - 1]) || !number.ReadInteger(out int xref) ||
            xref <= 0 || xref >= GapStart && xref < GapEnd)
            return false;
        var beforeNumber = TrimWhite(beforeEof[..numberOffset]);
        if (!beforeNumber.EndsWith("startxref"u8) || beforeNumber.Length <= 9 || !IsWhite(beforeNumber[^10]) ||
            xref >= beforeNumber.Length - 9)
            return false;
        var xrefScanner = new Scanner(pdf.Slice(xref, Math.Min(beforeNumber.Length - 9 - xref, 65536)));
        if (xrefScanner.Keyword("xref"u8)) return true;
        if (!xrefScanner.ReadInteger(out _) || !xrefScanner.ReadInteger(out _) || !xrefScanner.Keyword("obj"u8) ||
            !xrefScanner.Take("<<"u8))
            return false;
        while (xrefScanner.ReadName(out var key))
        {
            if (NameEquals(key, "Type"u8))
                return xrefScanner.ReadName(out var type) && NameEquals(type, "XRef"u8);
            if (!xrefScanner.SkipValue(0, allowReference: true)) return false;
        }
        return false;
    }

    internal byte[] DecodeContents(ReadOnlySpan<byte> pdf)
    {
        var hex = pdf[(GapStart + 1)..(GapEnd - 1)];
        var result = new byte[(hex.Length + 1) / 2];
        int nibbleCount = 0;
        foreach (byte digit in hex)
        {
            if (IsWhite(digit)) continue;
            int value = Hex(digit);
            if ((nibbleCount & 1) == 0) result[nibbleCount / 2] = (byte)(value << 4);
            else result[nibbleCount / 2] |= (byte)value;
            nibbleCount++;
        }
        return result;
    }

    internal byte[] GetSignedBytes(ReadOnlySpan<byte> pdf)
    {
        var result = new byte[RevisionEnd - (GapEnd - GapStart)];
        pdf[..GapStart].CopyTo(result);
        pdf[GapEnd..RevisionEnd].CopyTo(result.AsSpan(GapStart));
        return result;
    }

    private static ReadOnlySpan<byte> TrimWhite(ReadOnlySpan<byte> value)
    {
        while (!value.IsEmpty && IsWhite(value[^1])) value = value[..^1];
        return value;
    }

    private static bool NameEquals(ReadOnlySpan<byte> encoded, ReadOnlySpan<byte> expected)
    {
        int index = 0;
        foreach (byte value in expected)
        {
            if (index >= encoded.Length) return false;
            byte current = encoded[index++];
            if (current == '#')
            {
                if (index + 1 >= encoded.Length || Hex(encoded[index]) < 0 || Hex(encoded[index + 1]) < 0) return false;
                current = (byte)((Hex(encoded[index]) << 4) | Hex(encoded[index + 1]));
                index += 2;
            }
            if (current != value) return false;
        }
        return index == encoded.Length;
    }

    private static bool IsDigit(byte value) => value is >= (byte)'0' and <= (byte)'9';
    private static bool IsWhite(byte value) => value is 0 or 9 or 10 or 12 or 13 or 32;
    private static bool Delimiter(byte value) => IsWhite(value) || "()<>[]{}/%"u8.Contains(value);
    private static int Hex(byte value) => value switch
    {
        >= (byte)'0' and <= (byte)'9' => value - '0',
        >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
        _ => -1
    };

    private ref struct Scanner(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        internal int Position { get; private set; }

        internal bool ReadHeader(int number, int generation) =>
            ReadInteger(out int actualNumber) && actualNumber == number &&
            ReadInteger(out int actualGeneration) && actualGeneration == generation && Keyword("obj"u8);

        internal bool ReadInteger(out int result)
        {
            SkipSpace();
            int start = Position;
            result = 0;
            while (Position < _data.Length && IsDigit(_data[Position]))
            {
                int digit = _data[Position++] - '0';
                if (result > (int.MaxValue - digit) / 10) return false;
                result = result * 10 + digit;
            }
            return Position > start && AtDelimiter;
        }

        internal bool Keyword(ReadOnlySpan<byte> token)
        {
            if (!Take(token)) return false;
            if (AtDelimiter) return true;
            Position -= token.Length;
            return false;
        }

        internal bool Take(ReadOnlySpan<byte> token)
        {
            SkipSpace();
            if (!_data[Position..].StartsWith(token)) return false;
            Position += token.Length;
            return true;
        }

        internal bool ReadName(out ReadOnlySpan<byte> name)
        {
            name = default;
            if (!Take("/"u8)) return false;
            int start = Position;
            while (!AtDelimiter) Position++;
            name = _data[start..Position];
            return !name.IsEmpty;
        }

        internal bool ReadHexString(out int start, out int end)
        {
            SkipSpace();
            start = Position;
            end = 0;
            if (Position == _data.Length || _data[Position++] != '<') return false;
            while (Position < _data.Length)
            {
                byte value = _data[Position++];
                if (value == '>')
                {
                    end = Position;
                    return true;
                }
                if (!IsWhite(value) && Hex(value) < 0) return false;
            }
            return false;
        }

        internal bool SkipValue(int depth, bool allowReference)
        {
            if (depth > 32) return false;
            SkipSpace();
            if (Position == _data.Length) return false;
            if (Take("<<"u8))
            {
                while (!Take(">>"u8))
                    if (!ReadName(out _) || !SkipValue(depth + 1, allowReference: true)) return false;
                return true;
            }
            if (Take("["u8))
            {
                while (!Take("]"u8))
                    if (!SkipValue(depth + 1, allowReference: true)) return false;
                return true;
            }
            if (_data[Position] == '<') return ReadHexString(out _, out _);
            if (_data[Position] == '/') return ReadName(out _);
            if (_data[Position] == '(') return SkipLiteralString();

            int start = Position;
            while (!AtDelimiter) Position++;
            if (Position == start) return false;
            if (IsDigit(_data[start]) && allowReference)
            {
                int afterNumber = Position;
                if (!ReadInteger(out _) || !Keyword("R"u8)) Position = afterNumber;
            }
            return true;
        }

        private bool SkipLiteralString()
        {
            Position++;
            int nesting = 1;
            while (Position < _data.Length)
            {
                byte value = _data[Position++];
                switch (value)
                {
                    case (byte)'\\' when Position < _data.Length:
                        Position++;
                        break;
                    case (byte)'(':
                        nesting++;
                        break;
                    case (byte)')' when --nesting == 0:
                        return true;
                }
            }
            return false;
        }

        private bool AtDelimiter => Position == _data.Length || Delimiter(_data[Position]);

        private void SkipSpace()
        {
            while (Position < _data.Length)
            {
                if (IsWhite(_data[Position])) Position++;
                else if (_data[Position] == '%')
                {
                    while (Position < _data.Length && _data[Position] is not (10 or 13)) Position++;
                }
                else break;
            }
        }
    }
}
