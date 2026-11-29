using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal sealed record CffSubset(byte[] Bytes, int NameOffset, int DictionaryNameOffset)
{
    internal void ApplyTag(string tag)
    {
        Encoding.ASCII.GetBytes(tag, Bytes.AsSpan(NameOffset, 6));
        Encoding.ASCII.GetBytes(tag, Bytes.AsSpan(DictionaryNameOffset, 6));
    }
}

/// <summary>Compiles selected OpenType CFF outlines into a CID-keyed CFF1 subset.</summary>
internal static class CffSubsetWriter
{
    private const int FirstCustomSid = 391;
    private const double FixedScale = 65_536;

    internal static bool TryBuild(ManagedOpenTypeFace face, NativePdfFont font,
        IReadOnlyList<(ushort Id, string Unicode)> characters, int availableBytes,
        [NotNullWhen(true)] out CffSubset? subset, CancellationToken token)
    {
        subset = null;
        if (characters.Count is < 1 or >= ushort.MaxValue || availableBytes < 256) return false;
        var programs = new byte[characters.Count + 1][];
        programs[0] = [14]; // .notdef
        int used = 1;
        try
        {
            for (int index = 0; index < characters.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                ushort glyph = characters[index].Id;
                if (!face.TryReadCffGlyph(glyph, out var outline)) return false;
                byte[] program = BuildCharString(outline.Path, font.Width(glyph));
                if (program.Length > availableBytes - used) return false;
                used += program.Length;
                programs[index + 1] = program;
            }
            var result = BuildFont(font.Name, font.Bounds, programs);
            if (result.Bytes.Length > availableBytes) return false;
            subset = result;
            return true;
        }
        catch (OverflowException) { return false; }
    }

    private static CffSubset BuildFont(string postScriptName,
        (double Left, double Bottom, double Right, double Top) bounds, byte[][] programs)
    {
        byte[] name = Encoding.ASCII.GetBytes("AAAAAA+" + postScriptName);
        byte[] names = Index([name]);
        byte[] strings = Index(["Adobe"u8.ToArray(), "Identity"u8.ToArray(), name]);
        byte[] charStrings = Index(programs);
        byte[] charset = [2, 0, 1, 0, 0]; // A continuous range beginning at CID 1.
        BinaryPrimitives.WriteUInt16BigEndian(charset.AsSpan(3), (ushort)(programs.Length - 2));
        byte[] select = [3, 0, 1, 0, 0, 0, 0, 0]; // One font dictionary for all glyphs.
        BinaryPrimitives.WriteUInt16BigEndian(select.AsSpan(6), (ushort)programs.Length);
        byte[] privateDictionary = [139, 20]; // defaultWidthX 0
        int topLength = Index([TopDictionary(0, 0, 0, 0)]).Length;
        int charsetOffset = 4 + names.Length + topLength + strings.Length + 2;
        int selectOffset = charsetOffset + charset.Length;
        int charStringsOffset = selectOffset + select.Length;
        int fontDictionaryOffset = charStringsOffset + charStrings.Length;
        int dictionaryLength = Index([FontDictionary(0)]).Length;
        byte[] dictionaries = Index([FontDictionary(fontDictionaryOffset + dictionaryLength)]);
        byte[] top = Index([TopDictionary(charsetOffset, charStringsOffset, fontDictionaryOffset, selectOffset)]);

        using var output = new MemoryStream(fontDictionaryOffset + dictionaryLength + privateDictionary.Length);
        output.Write([1, 0, 4, 4]);
        output.Write(names);
        output.Write(top);
        int nameDataOffset = checked((int)output.Position) + IndexDataStart(strings) + 5 + 8;
        output.Write(strings);
        output.Write([0, 0]); // Empty Global Subrs INDEX.
        output.Write(charset);
        output.Write(select);
        output.Write(charStrings);
        output.Write(dictionaries);
        output.Write(privateDictionary);
        return new(output.ToArray(), 4 + IndexDataStart(names), nameDataOffset);

        byte[] TopDictionary(int charsetPosition, int charStringsPosition, int dictionariesPosition, int selectPosition)
        {
            using var dictionary = new MemoryStream();
            DictNumber(dictionary, FirstCustomSid);
            DictNumber(dictionary, FirstCustomSid + 1);
            DictNumber(dictionary, 0);
            dictionary.Write([12, 30]); // ROS
            DictNumber(dictionary, checked((int)Math.Floor(bounds.Left)));
            DictNumber(dictionary, checked((int)Math.Floor(bounds.Bottom)));
            DictNumber(dictionary, checked((int)Math.Ceiling(bounds.Right)));
            DictNumber(dictionary, checked((int)Math.Ceiling(bounds.Top)));
            dictionary.WriteByte(5); // FontBBox
            DictNumber(dictionary, 2);
            dictionary.Write([12, 6]); // CharstringType
            DictNumber(dictionary, programs.Length);
            dictionary.Write([12, 34]); // CIDCount
            DictNumber(dictionary, charsetPosition);
            dictionary.WriteByte(15);
            DictNumber(dictionary, charStringsPosition);
            dictionary.WriteByte(17);
            DictNumber(dictionary, dictionariesPosition);
            dictionary.Write([12, 36]); // FDArray
            DictNumber(dictionary, selectPosition);
            dictionary.Write([12, 37]); // FDSelect
            return dictionary.ToArray();
        }

        byte[] FontDictionary(int privateOffset)
        {
            using var dictionary = new MemoryStream();
            DictNumber(dictionary, FirstCustomSid + 2);
            dictionary.Write([12, 38]); // FontName
            DictNumber(dictionary, privateDictionary.Length);
            DictNumber(dictionary, privateOffset);
            dictionary.WriteByte(18); // Private
            return dictionary.ToArray();
        }
    }

    private static int IndexDataStart(byte[] index) =>
        3 + (BinaryPrimitives.ReadUInt16BigEndian(index) + 1) * index[2];

    private static byte[] Index(byte[][] objects)
    {
        int length = objects.Sum(item => item.Length);
        int limit = checked(length + 1);
        int offsetSize = limit <= byte.MaxValue ? 1 : limit <= ushort.MaxValue ? 2 : limit <= 0xff_ffff ? 3 : 4;
        int body = 3 + (objects.Length + 1) * offsetSize;
        var buffer = new byte[checked(body + length)];
        BinaryPrimitives.WriteUInt16BigEndian(buffer, checked((ushort)objects.Length));
        buffer[2] = (byte)offsetSize;
        int dataOffset = 1;
        Span<byte> number = stackalloc byte[4];
        for (int item = 0; item <= objects.Length; item++)
        {
            BinaryPrimitives.WriteInt32BigEndian(number, dataOffset);
            number[(4 - offsetSize)..].CopyTo(buffer.AsSpan(3 + offsetSize * item));
            if (item == objects.Length) break;
            objects[item].CopyTo(buffer.AsSpan(body + dataOffset - 1));
            dataOffset += objects[item].Length;
        }
        return buffer;
    }

    private static byte[] BuildCharString(FixedPathSegment[] path, double width)
    {
        using var output = new MemoryStream();
        Number(output, ToFixed(width));
        int x = 0, y = 0;
        foreach (var segment in path)
        {
            // Type 2 closes contours implicitly while retaining the last explicit point.
            switch (segment.Verb)
            {
                case FixedPathVerb.Move:
                    Point(segment.End);
                    output.WriteByte(21);
                    break;
                case FixedPathVerb.Line:
                    Point(segment.End);
                    output.WriteByte(5);
                    break;
                case FixedPathVerb.Cubic:
                    Point(segment.Control1);
                    Point(segment.Control2);
                    Point(segment.End);
                    output.WriteByte(8);
                    break;
            }
        }
        output.WriteByte(14);
        return output.ToArray();

        void Point(Vector2 point)
        {
            int nextX = ToFixed(point.X * 1000d), nextY = ToFixed(point.Y * 1000d);
            Number(output, checked(nextX - x));
            Number(output, checked(nextY - y));
            (x, y) = (nextX, nextY);
        }
    }

    private static int ToFixed(double value) => checked((int)Math.Round(value * FixedScale));

    private static void DictNumber(Stream output, int value)
    {
        // Fixed-width offsets keep the Top DICT length stable between sizing and serialization.
        Span<byte> data = stackalloc byte[5];
        data[0] = 29;
        BinaryPrimitives.WriteInt32BigEndian(data[1..], value);
        output.Write(data);
    }

    private static void Number(Stream output, int fixedValue)
    {
        if ((fixedValue & 0xffff) != 0)
        {
            Span<byte> data = stackalloc byte[5];
            data[0] = 255;
            BinaryPrimitives.WriteInt32BigEndian(data[1..], fixedValue);
            output.Write(data);
            return;
        }
        int value = fixedValue >> 16;
        if (value is >= -107 and <= 107)
            output.WriteByte((byte)(value + 139));
        else if (value is >= -1131 and <= 1131)
        {
            int magnitude = Math.Abs(value) - 108;
            output.WriteByte((byte)((value > 0 ? 247 : 251) + (magnitude >> 8)));
            output.WriteByte((byte)magnitude);
        }
        else
        {
            Span<byte> data = stackalloc byte[3];
            data[0] = 28;
            BinaryPrimitives.WriteInt16BigEndian(data[1..], (short)value);
            output.Write(data);
        }
    }
}
