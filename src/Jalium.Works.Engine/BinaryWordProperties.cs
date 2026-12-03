using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static partial class BinaryWord
{
    private readonly record struct Property(ushort Code, ReadOnlyMemory<byte> Data)
    {
        internal byte Byte => Data.Span[0];
        internal int Signed => Data.Length switch
        {
            1 => unchecked((sbyte)Byte), 2 => I16(Data.Span, 0), 4 => I32(Data.Span, 0), _ => 0
        };
        internal int Word => U16(Data.Span, 0);
    }

    private readonly record struct FilePropertyRun(int First, int Limit, int Style, ImmutableArray<Property> Properties);

    private sealed partial class Reader
    {
        private const int FormattingPageSize = 512;
        private readonly Dictionary<int, ImmutableArray<Property>> _externalParagraphProperties = [];

        private ImmutableArray<Property> ReadProperties(ReadOnlyMemory<byte> bytes)
        {
            if (bytes.IsEmpty) return [];
            var properties = ImmutableArray.CreateBuilder<Property>();
            for (int offset = 0; offset < bytes.Length;)
            {
                ushort code = U16(bytes.Span, offset);
                offset += 2;
                int length = (code >> 13) switch
                {
                    0 or 1 => 1, 2 or 4 or 5 => 2, 3 => 4, 7 => 3, _ => ReadVariableLength(code, bytes, ref offset)
                };
                if (++_propertyCount > 2_000_000) throw Invalid("格式属性数量");
                properties.Add(new(code, Slice(bytes, offset, length, "格式属性")));
                offset += length;
            }
            return properties.ToImmutable();
        }

        private static int ReadVariableLength(ushort code, ReadOnlyMemory<byte> bytes, ref int offset)
        {
            if (code is 0xd606 or 0xd608)
            {
                int length = U16(bytes.Span, offset) - 1;
                offset += 2;
                return length;
            }
            if ((uint)offset >= bytes.Length) throw Invalid("格式属性长度");
            int count = bytes.Span[offset++];
            if (code != 0xc615 || count != 255) return count;
            var operand = bytes.Span[offset..];
            if (operand.IsEmpty) throw Invalid("制表位");
            int additions = 1 + operand[0] * 4;
            if (additions >= operand.Length) throw Invalid("制表位");
            return additions + 1 + operand[additions] * 3;
        }

        private FilePropertyRun[] ReadFormatting(FibEntry entry, bool paragraph)
        {
            var directory = Contents(entry);
            if (directory.IsEmpty) return [];
            if (directory.Length < 4 || (directory.Length - 4) % 8 != 0) throw Invalid("格式页目录");
            int count = (directory.Length - 4) / 8;
            if (count > _word.Length / FormattingPageSize) throw Invalid("格式页数量");
            var result = new List<FilePropertyRun>();
            for (int pageIndex = 0; pageIndex < count; pageIndex++)
            {
                _token.ThrowIfCancellationRequested();
                int first = I32(directory.Span, pageIndex * 4);
                int limit = I32(directory.Span, (pageIndex + 1) * 4);
                if (first < 0 || limit <= first) throw Invalid("格式页范围");
                int number = (int)(U32(directory.Span, (count + 1 + pageIndex) * 4) & 0x003f_ffff);
                if (number >= _word.Length / FormattingPageSize) throw Invalid("格式页地址");
                var page = _word.Slice(number * FormattingPageSize, FormattingPageSize);
                int runs = page.Span[^1];
                int directoryBytes = (runs + 1) * 4;
                int descriptorLength = paragraph ? 13 : 1;
                int dataStart = directoryBytes + runs * descriptorLength;
                if (dataStart >= page.Length) throw Invalid("格式页索引");
                int previous = I32(page.Span, 0);
                for (int index = 0; index < runs; index++)
                {
                    int start = previous;
                    previous = I32(page.Span, (index + 1) * 4);
                    if (start < 0 || previous < start) throw Invalid("格式区间");
                    int begin = Math.Max(start, first);
                    int end = Math.Min(previous, limit);
                    if (begin >= end) continue;
                    int offset = page.Span[directoryBytes + index * descriptorLength] * 2;
                    if (offset == 0) continue;
                    if (offset < dataStart || offset >= page.Length - 1) throw Invalid("格式属性位置");
                    int size = page.Span[offset++];
                    if (paragraph)
                    {
                        size = size == 0 ? offset < page.Length - 1 ? 2 * page.Span[offset++] : 0 : size * 2 - 1;
                        if (size < 2) throw Invalid("段落属性长度");
                    }
                    var record = Slice(page[..^1], offset, size, "格式属性区间");
                    int style = paragraph ? U16(record.Span, 0) : 0;
                    var properties = ReadProperties(paragraph ? record[2..] : record);
                    if (paragraph) properties = ExpandParagraphProperties(properties, 0);
                    result.Add(new(begin, end, style, properties));
                    if (result.Count > 500_000) throw Invalid("格式区间数量");
                }
            }
            return result.ToArray();
        }

        private ImmutableArray<Property> ExpandParagraphProperties(ImmutableArray<Property> properties, int depth)
        {
            if (!properties.Any(property => property.Code is 0x6646 or 0x646b)) return properties;
            if (depth > 3) throw Invalid("间接段落属性层级");
            var expanded = ImmutableArray.CreateBuilder<Property>();
            foreach (var property in properties)
            {
                if (property.Code is not (0x6646 or 0x646b))
                {
                    expanded.Add(property);
                    continue;
                }
                int offset = property.Signed;
                if (!_externalParagraphProperties.TryGetValue(offset, out var nested))
                {
                    int length = U16(_data.Span, offset);
                    nested = ExpandParagraphProperties(ReadProperties(Slice(_data, offset + 2, length, "间接段落属性")), depth + 1);
                    _externalParagraphProperties.Add(offset, nested);
                }
                if (expanded.Count + nested.Length > 4096) throw Invalid("间接段落属性数量");
                expanded.AddRange(nested);
            }
            return expanded.ToImmutable();
        }

        private static FilePropertyRun At(FilePropertyRun[] ranges, int offset)
        {
            int low = 0, high = ranges.Length - 1;
            while (low <= high)
            {
                int middle = low + (high - low) / 2;
                var run = ranges[middle];
                if (offset < run.First) high = middle - 1;
                else if (offset >= run.Limit) low = middle + 1;
                else return run;
            }
            return new(0, low < ranges.Length ? ranges[low].First : int.MaxValue, 0, []);
        }

        private FilePropertyRun ParagraphAt(int cp)
        {
            var piece = PieceAt(cp);
            var range = At(_paragraphFormatting, piece.Position(cp));
            var properties = piece.Properties.IsEmpty ? range.Properties :
                range.Properties.AddRange(piece.Properties.Where(property => Group(property.Code) is 1 or 5));
            int style = Find(properties, 0x4600) is { Code: not 0 } applied ? applied.Word : range.Style;
            return range with { Style = style, Properties = properties };
        }

        private static int Group(ushort code) => (code >> 10) & 7;

        private static Property Find(ImmutableArray<Property> properties, ushort code)
        {
            for (int index = properties.Length - 1; index >= 0; index--)
                if (properties[index].Code == code) return properties[index];
            return default;
        }

        private static bool Flag(ImmutableArray<Property> properties, ushort code) =>
            Find(properties, code) is { Code: not 0, Byte: not 0 };
    }
}
