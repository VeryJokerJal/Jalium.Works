using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Mail;

internal sealed partial class MailPst
{
    internal MailMapiMessage ReadMessage(uint nodeId)
    {
        _messageBudget = 64 * 1024 * 1024;
        var heap = new Heap(this, _messages[nodeId], 0xbc);
        var message = heap.Properties();
        var recipients = new List<MailMapiProperties>();
        var attachments = new Dictionary<uint, Node>();
        Node? table = null;
        bool hasRecipients = false;
        foreach (var (id, node) in heap.Children)
        {
            switch (id & 31)
            {
                case 0x12:
                    if (hasRecipients) throw Broken("重复的收件人表");
                    hasRecipients = true;
                    foreach (var (_, row) in new Heap(this, node, 0x7c).Rows(256)) recipients.Add(row);
                    break;
                case 0x11:
                    if (table is not null) throw Broken("重复的附件表");
                    table = node;
                    break;
                case 5:
                    if (attachments.Count >= 128) throw new NotSupportedException("PST 邮件附件超过 128 个。");
                    attachments.Add(id, node);
                    break;
            }
        }
        var order = table is { } list ? new Heap(this, list, 0x7c).Rows(128).Select(r => r.Id).ToArray()
            : attachments.Keys.Order().ToArray();
        if (order.Length != attachments.Count || order.Any(id => !attachments.ContainsKey(id)) ||
            order.Length == 0 && message.Inline(0x0e1b000b) is > 0)
            throw Broken("附件目录");
        var items = order.Select(id => new Heap(this, attachments[id], 0xbc).Properties()).ToArray();
        return new(message, recipients, items, heap.Identity(nodeId));
    }

    private sealed class PropertyBag(Heap heap) : MailMapiProperties
    {
        private readonly Dictionary<uint, uint> _values = [];

        internal void Add(uint tag, uint value)
        {
            if (!_values.TryAdd(tag, value)) throw Broken("重复属性");
        }

        internal uint? Inline(uint tag) => _values.TryGetValue(tag, out var value) ? value : null;
        internal override bool Has(uint tag) => _values.ContainsKey(tag);

        internal override byte[]? ReadValue(uint tag, int maximumBytes)
        {
            if (!_values.TryGetValue(tag, out uint value)) return null;
            if ((ushort)tag == 3)
            {
                var result = new byte[4];
                WriteUInt32LittleEndian(result, value);
                return result;
            }
            var blocks = heap.Value(value, maximumBytes);
            if (blocks.Count == 1) return blocks[0];
            byte[] bytes = new byte[blocks.Sum(page => page.Length)];
            int offset = 0;
            foreach (var block in blocks) { block.CopyTo(bytes, offset); offset += block.Length; }
            return bytes;
        }
    }

    private sealed partial class Heap
    {
        private readonly MailPst _owner;
        private readonly List<byte[]> _pages;
        private readonly uint _root;
        internal Dictionary<uint, Node> Children { get; }

        internal Heap(MailPst owner, Node node, byte type)
        {
            _owner = owner;
            _pages = owner.DataBlocks(node.Data, 4 * 1024 * 1024);
            var first = _pages[0];
            if (first.Length < 12 || first[2] != 0xec || first[3] != type) throw Broken("属性或表堆头");
            _root = U32(first, 4);
            Children = owner.Subnodes(node.Subnodes);
        }

        internal string Identity(uint nid)
        {
            var source = new byte[4 + _pages[0].Length];
            WriteUInt32LittleEndian(source, nid);
            _pages[0].CopyTo(source, 4);
            return MailMime.Identity(source);
        }

        internal PropertyBag Properties()
        {
            var result = new PropertyBag(this);
            VisitTree(_root, 2, 6, 8192, entry =>
            {
                uint tag = ((uint)U16(entry, 0) << 16) | U16(entry, 2);
                result.Add(tag, U32(entry, 4));
            });
            return result;
        }

        internal List<byte[]> Value(uint id, int maximum)
        {
            if (id == 0) return [];
            if ((id & 31) == 0)
            {
                var value = Allocation(id);
                if (value.Length > maximum) throw Broken("属性容量");
                return [value.ToArray()];
            }
            if (!Children.TryGetValue(id, out var child)) throw Broken("属性子节点引用");
            return _owner.DataBlocks(child.Data, maximum);
        }

        private ReadOnlySpan<byte> Allocation(uint hid)
        {
            int block = (int)(hid >> 16);
            int index = (int)(hid >> 5) & 0x7ff;
            if ((hid & 31) != 0 || block >= _pages.Count || index == 0) throw Broken("堆引用");
            var data = _pages[block].AsSpan();
            int map = U16(data, 0), count = U16(data, map);
            if (index > count || map + 4 + 2 * (count + 1) > data.Length) throw Broken("堆分配表");
            int start = U16(data, map + 2 + index * 2), end = U16(data, map + 4 + index * 2);
            if (start < (block == 0 ? 12 : 2) || end < start || end > map) throw Broken("堆数据范围");
            return data[start..end];
        }

        private void VisitTree(uint header, int keySize, int valueSize, int maximum, Action<ReadOnlySpan<byte>> read)
        {
            var tree = Allocation(header);
            if (tree.Length < 8 || tree[0] != 0xb5 || tree[1] != keySize || tree[2] != valueSize || tree[3] > 8)
                throw Broken("堆索引头");
            var visited = new HashSet<uint>();
            int count = 0;
            if (U32(tree, 4) != 0) Visit(U32(tree, 4), tree[3]);

            void Visit(uint hid, int level)
            {
                _owner._token.ThrowIfCancellationRequested();
                if (!visited.Add(hid) || visited.Count > 4096) throw Broken("堆索引循环或数量");
                var data = Allocation(hid);
                int width = keySize + (level == 0 ? valueSize : 4);
                if (data.Length % width != 0) throw Broken("堆索引项长度");
                for (int offset = 0; offset < data.Length; offset += width)
                {
                    if (level != 0) Visit(U32(data, offset + keySize), level - 1);
                    else
                    {
                        if (++count > maximum) throw new NotSupportedException("PST 属性或表行数量超过导入范围。");
                        read(data.Slice(offset, width));
                    }
                }
            }
        }
    }
}
