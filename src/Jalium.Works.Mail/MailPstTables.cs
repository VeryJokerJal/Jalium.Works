namespace Jalium.Works.Mail;

internal sealed partial class MailPst
{
    private sealed partial class Heap
    {
        /// <summary>Resolve the row index before inspecting cells. Deleted rows must not be imported.</summary>
        internal List<(uint Id, PropertyBag Values)> Rows(int maximum)
        {
            var info = Allocation(_root);
            if (info.Length < 22 || info[0] != 0x7c || info.Length < 22 + info[1] * 8) throw Broken("表头");
            int count = info[1], bitmap = U16(info, 6), stride = U16(info, 8);
            if (stride < 4 || stride > MaximumBlock || bitmap + (count + 7) / 8 > stride) throw Broken("表行尺寸");
            uint index = U32(info, 10), matrix = U32(info, 14);
            if (matrix == 0) return [];

            var rows = new Dictionary<uint, uint>();
            var positions = new HashSet<uint>();
            VisitTree(index, 4, 4, maximum, entry =>
            {
                uint position = U32(entry, 4);
                if (!rows.TryAdd(U32(entry, 0), position) || !positions.Add(position)) throw Broken("重复表行引用");
            });
            var pages = Value(matrix, 4 * 1024 * 1024);
            int perPage = MaximumBlock / stride;
            var result = new List<(uint, PropertyBag)>();
            foreach (var (id, position) in rows.OrderBy(row => row.Value))
            {
                long page = position / perPage;
                int at = (int)(position % perPage) * stride;
                if (page >= pages.Count || at + stride > pages[(int)page].Length) throw Broken("表行位置");
                var values = new PropertyBag(this);
                var row = pages[(int)page].AsSpan(at, stride);
                if (U32(row, 0) != id) throw Broken("表行标识");
                for (int i = 0; i < count; i++)
                {
                    var column = info.Slice(22 + i * 8, 8);
                    uint tag = U32(column, 0);
                    int offset = U16(column, 4), width = column[6], bit = column[7];
                    if (offset + width > bitmap || bit >= count) throw Broken("列范围");
                    if ((row[bitmap + bit / 8] & (0x80 >> (bit % 8))) == 0) continue;
                    if ((tag >> 16) is not (0x0c15 or 0x3001 or 0x3003 or 0x39fe)) continue;
                    if ((ushort)tag is not (0x0003 or 0x001e or 0x001f)) continue;
                    if (width != 4) throw Broken("收件人列宽");
                    values.Add(tag, U32(row, offset));
                }
                result.Add((id, values));
            }
            return result;
        }
    }
}
