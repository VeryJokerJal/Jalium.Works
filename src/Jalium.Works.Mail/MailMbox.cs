namespace Jalium.Works.Mail;

/// <summary>Streams mboxrd From_ envelopes. The next envelope remains a recovery boundary after an oversized record.</summary>
internal static class MailMbox
{
    internal readonly record struct Record(long Offset, byte[]? Message, string? Error);

    internal static IEnumerable<Record> Read(Stream source, CancellationToken token)
    {
        using var item = new MemoryStream();
        using var line = new MemoryStream();
        long consumed = 0, start = -1;
        int trailingBlank = 0;
        bool tooLong = false, oversized = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            long position = consumed;
            line.SetLength(0);
            bool overlong = false;
            int value;
            while ((value = source.ReadByte()) >= 0)
            {
                if ((++consumed & 0xffff) == 0) token.ThrowIfCancellationRequested();
                if (line.Length < 1024 * 1024) line.WriteByte((byte)value);
                else overlong = true;
                if (value == '\n') break;
            }
            if (line.Length == 0) break;
            var buffer = line.GetBuffer();
            int size = checked((int)line.Length);
            if (!overlong && IsEnvelope(buffer, size))
            {
                if (start >= 0) yield return Finish();
                else if (position != 0) yield return new(0, null, "首个 MBOX 分隔行前存在无法识别的数据。");
                item.SetLength(0);
                start = position;
                oversized = tooLong = false;
                trailingBlank = 0;
                continue;
            }
            if (start < 0 || oversized || tooLong) continue;
            if (overlong) { tooLong = true; continue; }
            int skip = Unescape(buffer, size);
            if (item.Length + size - skip > MailMime.MaximumMessageBytes + 2) { oversized = true; continue; }
            trailingBlank = size == 1 && buffer[0] == '\n' || size == 2 && buffer[0] == '\r' && buffer[1] == '\n' ? size : 0;
            item.Write(buffer, skip, size - skip);
        }
        if (start < 0) throw new InvalidDataException("未找到 MBOX 的 From 分隔行。");
        yield return Finish();

        Record Finish()
        {
            if (tooLong) return new(start, null, "MBOX 中的单行超过 1 MB。");
            long length = item.Length - trailingBlank;
            if (oversized || length > MailMime.MaximumMessageBytes) return new(start, null, "MBOX 中的单封邮件超过 32 MB。");
            if (length == 0) return new(start, null, "MBOX 包含空邮件。");
            return new(start, item.GetBuffer().AsSpan(0, (int)length).ToArray(), null);
        }
    }

    private static bool IsEnvelope(byte[] buffer, int size)
    {
        var line = buffer.AsSpan(0, size);
        if (!line.StartsWith("From "u8) || size > 4096) return false;
        int senderLength = line[5..].IndexOf((byte)' ');
        return senderLength > 0 && line[(6 + senderLength)..].Contains((byte)':');
    }

    private static int Unescape(byte[] buffer, int size)
    {
        int i = 0;
        while (i < size && buffer[i] == '>') i++;
        return i > 0 && buffer.AsSpan(i, size - i).StartsWith("From "u8) ? 1 : 0;
    }
}
