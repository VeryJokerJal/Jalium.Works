using MimeKit;

namespace Jalium.Works.Mail;

/// <summary>Normalizes portable mail fields only. The original container remains untouched.</summary>
internal sealed record MailMapiMessage(MailMapiProperties Properties, IReadOnlyList<MailMapiProperties> Recipients,
    IReadOnlyList<MailMapiProperties> Attachments, string SourceKey)
{
    private const int BodyLimit = 8 * 1024 * 1024;
    internal (byte[] Data, string Notice) Convert(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int codePage = Properties.Number(0x3FFD) ?? Properties.Number(0x3FDE) ?? 1252;
        string? kind = Properties.Text(0x001A, codePage);
        if (kind is not null && (!kind.Equals("IPM.Note", StringComparison.OrdinalIgnoreCase) &&
            !kind.StartsWith("IPM.Note.", StringComparison.OrdinalIgnoreCase) ||
            kind.Contains("SMIME", StringComparison.OrdinalIgnoreCase) || kind.Contains("Secure", StringComparison.OrdinalIgnoreCase)))
            throw new NotSupportedException("仅迁移普通邮件，不转换签名、加密或其他 Outlook 对象。");
        string? subject = Properties.Text(0x0037, codePage, 32768);
        string? plain = Properties.Text(0x1000, codePage, BodyLimit);
        string? html = Properties.Text(0x1013, codePage, BodyLimit);
        if (html is null && Properties.ReadValue(0x10130102, BodyLimit) is { Length: > 0 } bytes)
        {
            int charset = bytes.AsSpan().StartsWith("\uFEFF"u8) ? 65001 :
                bytes.AsSpan().StartsWith<byte>([0xff, 0xfe]) ? 1200 : Properties.Number(0x3FDE) ?? codePage;
            html = MailMapiProperties.Decode(bytes, charset);
        }
        if (string.IsNullOrEmpty(plain) && string.IsNullOrEmpty(html) && Properties.Has(0x10090102))
            throw new NotSupportedException("邮件仅有压缩 RTF 正文，请用原应用导出为 EML。");
        if (subject is null && plain is null && html is null && Attachments.Count == 0)
            throw new InvalidDataException("未找到可迁移的邮件内容。");
        if (Recipients.Count > 256 || Attachments.Count > 128) throw new NotSupportedException("收件人或附件数量超出导入范围。");

        var notes = new List<string>();
        using var message = new MimeMessage();
        if (subject is { Length: > 8192 }) notes.Add("主题仅保留前 8,192 个字符");
        message.Subject = MailMime.SafeText(subject, 8192, true);
        var date = Properties.Timestamp(0x0039) ?? Properties.Timestamp(0x0E06);
        if (date.HasValue) message.Date = date.Value;
        else message.Headers.RemoveAll(HeaderId.Date);
        string id = MailMime.SafeText(Properties.Text(0x1035, codePage), 1024, true).Trim('<', '>', ' ');
        if (!MailMime.IsDeliverableAddress(id) || id.Any(c => char.IsWhiteSpace(c) || c is '<' or '>'))
            id = SourceKey + "@archive.jalium.invalid";
        try { message.MessageId = id; }
        catch (ArgumentException) { message.MessageId = SourceKey + "@archive.jalium.invalid"; }

        string? sender = Properties.Text(0x5D01, codePage) ?? Properties.Text(0x0C1F, codePage) ??
            Properties.Text(0x5D02, codePage) ?? Properties.Text(0x0065, codePage);
        if (!Add(message.From, Properties.Text(0x0C1A, codePage) ?? Properties.Text(0x0042, codePage), sender))
            notes.Add("无可用发件地址");
        int skipped = 0;
        foreach (var recipient in Recipients)
        {
            token.ThrowIfCancellationRequested();
            var list = recipient.Number(0x0C15) switch { 1 => message.To, 2 => message.Cc, 3 => message.Bcc, _ => null };
            var email = recipient.Text(0x39FE, codePage) ?? recipient.Text(0x3003, codePage);
            if (list is null || !Add(list, recipient.Text(0x3001, codePage), email)) skipped++;
        }
        if (skipped != 0) notes.Add($"{skipped} 个地址无法转换");
        if (Properties.Has(0x10090102)) notes.Add("以文本或 HTML 替代 RTF");

        var body = Body(plain, html);
        if (Attachments.Count == 0) message.Body = body;
        else
        {
            var mixed = new Multipart("mixed") { Boundary = "=_Works_M_" + SourceKey[..40] };
            message.Body = mixed;
            mixed.Add(body);
            long total = 0;
            for (int i = 0; i < Attachments.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var part = Attachments[i];
                if (part.Number(0x3705) != 1 || part.Has(0x3701000D))
                    throw new NotSupportedException("仅支持按值存储的附件，不展开嵌入对象、链接或外部文件。");
                byte[] data = part.ReadValue(0x37010102, MailMime.MaximumMessageBytes)
                    ?? throw new InvalidDataException("附件正文缺失。");
                total += data.Length;
                if (total > 24 * 1024 * 1024) throw new InvalidDataException("邮件附件合计超过 24 MB。");
                string name = part.Text(0x3707, codePage) ?? part.Text(0x3704, codePage) ?? part.Text(0x3001, codePage) ?? "";
                var type = part.Text(0x370E, codePage, 512);
                var contentType = !string.IsNullOrEmpty(type) && !type.Any(char.IsControl) && ContentType.TryParse(type, out var parsed)
                    && !parsed.MediaType.Equals("multipart", StringComparison.OrdinalIgnoreCase) && !parsed.MediaType.Equals("message", StringComparison.OrdinalIgnoreCase)
                    ? new ContentType(parsed.MediaType, parsed.MediaSubtype) : new ContentType("application", "octet-stream");
                mixed.Add(new MimePart(contentType)
                {
                    Content = new MimeContent(new MemoryStream(data, false)),
                    ContentTransferEncoding = ContentEncoding.Base64,
                    ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                    FileName = MailMime.SafeAttachmentName(name, i)
                });
            }
        }

        using var output = new LimitedOutput();
        message.WriteTo(MailMime.TransportFormat(), output, token);
        return (output.ToArray(), string.Join("，", notes));
    }

    private static bool Add(InternetAddressList list, string? name, string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 512 || email.Any(char.IsControl) ||
            !MailMime.IsDeliverableAddress(email) || !MailboxAddress.TryParse(email, out var parsed) ||
            !string.Equals(parsed.Address, email.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        list.Add(new MailboxAddress(MailMime.SafeText(name, 512, true), parsed.Address));
        return true;
    }

    private MimeEntity Body(string? plain, string? html)
    {
        static TextPart Part(string subtype, string value) => new(subtype) { Text = value, ContentTransferEncoding = ContentEncoding.Base64 };
        if (string.IsNullOrEmpty(html)) return Part("plain", plain ?? "");
        if (string.IsNullOrEmpty(plain)) return Part("html", html);
        var alternative = new Multipart("alternative") { Boundary = "=_Works_A_" + SourceKey[..40] };
        alternative.Add(Part("plain", plain));
        alternative.Add(Part("html", html));
        return alternative;
    }

    private sealed class LimitedOutput : MemoryStream
    {
        private void Check(int count)
        {
            if (Position + count > MailMime.MaximumMessageBytes)
                throw new InvalidDataException("转换后的邮件超出 32 MB。");
        }

        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
    }
}
