using Jalium.Works.Mail.Storage;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Mail;

/// <summary>Read-only MS-OXMSG message, recipient and by-value attachment storages. No Outlook activation.</summary>
internal sealed class MailMessageStorage : MailMapiProperties
{
    private const string Properties = "__properties_version1.0";
    private const string Recipients = "__recip_version1.0_#";
    private const string Attachments = "__attach_version1.0_#";
    private readonly CompoundFileReader _storage;
    private readonly string _path;
    private readonly Dictionary<uint, ulong> _values = [];

    private MailMessageStorage(CompoundFileReader storage, string path, byte[] properties)
    {
        _storage = storage;
        _path = path;
        int header = path.Length == 0 ? 32 : 8;
        if (properties.Length < header || (properties.Length - header) % 16 != 0)
            throw new InvalidDataException("MSG 属性流长度无效。");
        for (int offset = header; offset < properties.Length; offset += 16)
        {
            uint tag = ReadUInt32LittleEndian(properties.AsSpan(offset));
            if (!_values.TryAdd(tag, ReadUInt64LittleEndian(properties.AsSpan(offset + 8))))
                throw new InvalidDataException("MSG 含有重复属性。");
        }
    }

    internal static MailMapiMessage Read(byte[] data, CancellationToken token)
    {
        var storage = new CompoundFileReader(data, token, includeChildren: true);
        var header = PropertyStream("");
        var root = new MailMessageStorage(storage, "", header);
        var names = storage.Storages.Where(path => !path.Contains('/')).ToArray();
        var recipients = Children(Recipients, ReadUInt32LittleEndian(header.AsSpan(16)), 256);
        var attachments = Children(Attachments, ReadUInt32LittleEndian(header.AsSpan(20)), 128);
        return new(root, recipients, attachments, MailMime.Identity(data));

        byte[] PropertyStream(string path) => storage.Stream(path + Properties, 256 * 1024)
            ?? throw new InvalidDataException("MSG 缺少属性流。");

        MailMapiProperties[] Children(string prefix, uint count, int limit)
        {
            if (count > limit) throw new NotSupportedException("MSG 的收件人或附件数量超出导入范围。");
            var candidates = names.Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
            if (candidates.Length != count) throw new InvalidDataException("MSG 收件人或附件目录与声明数量不符。");
            var children = new MailMapiProperties[candidates.Length];
            for (int i = 0; i < children.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                string name = candidates[i];
                if (name.Length != prefix.Length + 8 || !name[prefix.Length..].All(char.IsAsciiHexDigit))
                    throw new InvalidDataException("MSG 子目录名称无效。");
                string path = name + "/";
                children[i] = new MailMessageStorage(storage, path, PropertyStream(path));
            }
            return children;
        }
    }

    internal override bool Has(uint tag) => _values.ContainsKey(tag);

    internal override byte[]? ReadValue(uint tag, int maximumBytes)
    {
        if (!_values.TryGetValue(tag, out ulong raw)) return null;
        int type = (ushort)tag;
        if (type is 0x0003 or 0x0040)
        {
            var value = new byte[type == 0x0003 ? 4 : 8];
            if (type == 0x0003) WriteUInt32LittleEndian(value, (uint)raw);
            else WriteUInt64LittleEndian(value, raw);
            return value;
        }
        var bytes = _storage.Stream(_path + $"__substg1.0_{tag:X8}", maximumBytes)
            ?? throw new InvalidDataException("MSG 的属性值流缺失。");
        int terminator = type switch { 0x001F => 2, 0x001E => 1, _ => 0 };
        if ((uint)raw != bytes.Length + terminator || terminator > 0 && (bytes.Length == 0 || bytes.Length % terminator != 0))
            throw new InvalidDataException("MSG 的属性值长度与声明不符。");
        return bytes;
    }
}
