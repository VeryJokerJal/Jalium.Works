using System.Buffers;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using MimeKit;

namespace Jalium.Works.Mail;

internal static class MailMime
{
    internal const int MaximumMessageBytes = 32 * 1024 * 1024;
    internal const int MaximumBodyCharacters = 300_000;
    private const int MaximumHeaders = 512;
    private const int MaximumParts = 1_024;

    internal static string Identity(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data));

    internal static async Task<byte[]> ReadEmlAsync(Stream source, CancellationToken token)
    {
        var bytes = await ReadLimitedAsync(source, MaximumMessageBytes, "EML 文件超过 32 MB。", token).ConfigureAwait(false);
        return bytes.Length == 0 ? throw new InvalidDataException("EML 文件为空。") : bytes;
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream source, int maximum, string limitMessage, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var bytes = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                int length = await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (length == 0) break;
                if (bytes.Length + length > maximum) throw new InvalidDataException(limitMessage);
                bytes.Write(buffer, 0, length);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        return bytes.ToArray();
    }

    internal static async Task<MailMessage> InspectAsync(string id, byte[] data, CancellationToken token)
    {
        using var source = new MemoryStream(data, writable: false);
        using var native = await ParseAsync(source, token).ConfigureAwait(false);
        var wrapper = MailSmime.Kind(native.Body);
        var attachments = FindAttachments(native).Select((part, index) => new MailAttachment(index,
            AttachmentName(part, index), part.ContentType.MimeType, part.ContentId, !part.IsAttachment)).ToImmutableArray();
        var notices = ImmutableArray.CreateBuilder<string>();
        string? body = wrapper == MailSmimeKind.None ? native.TextBody : null;
        if (wrapper != MailSmimeKind.None)
            notices.Add(wrapper == MailSmimeKind.Signed ? "签名尚未验证，请先检查 S/MIME 签名。" : "受保护的 S/MIME 内容未打开。");
        bool html = false;
        if (wrapper == MailSmimeKind.None && string.IsNullOrWhiteSpace(body) && native.HtmlBody is { Length: > 0 } formatted)
        {
            html = true;
            try
            {
                body = MailHtmlPreview.Convert(formatted);
            }
            catch (Exception error) when (error is FormatException or InvalidDataException or InvalidOperationException)
            { notices.Add("HTML 正文超出安全预览范围，原始内容保留在 EML 中。"); }
        }
        if ((body?.Length ?? 0) > MaximumBodyCharacters)
            notices.Add("正文预览已截断，完整内容保留在 EML 中。");
        if (native.Headers.Count > MaximumHeaders) notices.Add("邮件头预览已截断，完整内容保留在 EML 中。");
        return new(id, SafeText(native.Subject, 4096, singleLine: true), Addresses(native.From), Addresses(native.To), Addresses(native.Cc),
            native.Date == default ? null : native.Date, native.MessageId, native.InReplyTo, native.References.Take(128).ToImmutableArray(),
            native.Headers.Take(MaximumHeaders).Select(header => new MailHeader(header.Field, SafeText(header.Value, 8192, singleLine: true))).ToImmutableArray(),
            SafeText(body, MaximumBodyCharacters), html, attachments, notices.ToImmutable()) { Smime = wrapper };
    }

    internal static async Task CopyAttachmentAsync(Stream source, int index, Stream destination, CancellationToken token)
    {
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        using var native = await ParseAsync(source, token).ConfigureAwait(false);
        var entities = FindAttachments(native);
        if ((uint)index >= (uint)entities.Count) throw new ArgumentOutOfRangeException(nameof(index));
        if (entities[index] is MimePart { Content: { } content })
            await content.DecodeToAsync(destination, token).ConfigureAwait(false);
        else if (entities[index] is MessagePart { Message: { } nested })
            await nested.WriteToAsync(destination, token).ConfigureAwait(false);
        else throw new InvalidDataException("附件缺少可读取的内容。");
    }

    internal static async Task WriteDraftAsync(MailDraft draft, Stream destination, CancellationToken token)
    {
        using var message = CreateDraft(draft);
        Add(message.From, draft.From, "发件人");
        message.Headers.Add("X-Unsent", "1");
        await message.WriteToAsync(TransportFormat(), destination, token).ConfigureAwait(false);
    }

    internal static async Task<byte[]> BuildOutboxAsync(MailDraft draft, MailAccount account, string id, DateTimeOffset now,
        ImmutableArray<MailAttachmentSource> attachments, CancellationToken token, MailSmimeProtection? protection = null)
    {
        if (!attachments.IsDefault && attachments.Length > 20) throw new InvalidDataException("一封邮件最多可附加 20 个文件。");
        if (!string.IsNullOrWhiteSpace(draft.From) &&
            (!MailboxAddress.TryParse(draft.From, out var from) || !string.Equals(from.Address, account.Address, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("草稿的发件地址需与所选邮箱账户一致。");
        using var message = CreateDraft(draft);
        message.From.Add(new MailboxAddress(account.DisplayName, account.Address));
        message.MessageId = id;
        message.Date = now;
        _ = EnvelopeRecipients(message);

        if (!attachments.IsDefaultOrEmpty)
        {
            var body = new Multipart("mixed") { message.Body! };
            message.Body = body;
            int remaining = 20 * 1024 * 1024;
            foreach (var attachment in attachments)
            {
                ArgumentNullException.ThrowIfNull(attachment);
                var name = attachment.FileName;
                if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name.Any(char.IsControl) ||
                    name.Contains('/') || name.Contains('\\') || name is "." or "..")
                    throw new InvalidDataException("附件需要有效的文件名。");
                var bytes = await ReadLimitedAsync(attachment.Content, remaining, "附件总大小超过 20 MB。", token).ConfigureAwait(false);
                remaining -= bytes.Length;
                body.Add(new MimePart(ContentType.Parse(MimeTypes.GetMimeType(name)))
                {
                    ContentDisposition = new ContentDisposition(ContentDisposition.Attachment), FileName = name,
                    ContentTransferEncoding = ContentEncoding.Base64,
                    Content = new MimeContent(new MemoryStream(bytes, writable: false))
                });
            }
        }
        if (protection is not null)
            await Task.Run(() => MailSmime.Protect(message, account, protection, token), token).ConfigureAwait(false);
        using var stream = new MemoryStream();
        await message.WriteToAsync(TransportFormat(), stream, token).ConfigureAwait(false);
        if (stream.Length > MaximumMessageBytes) throw new InvalidDataException("编码后的邮件超过 32 MB。");
        return stream.ToArray();
    }

    internal static MailboxAddress[] EnvelopeRecipients(MimeMessage message)
    {
        var recipients = message.To.Mailboxes.Concat(message.Cc.Mailboxes).Concat(message.Bcc.Mailboxes)
            .DistinctBy(address => address.Address, StringComparer.OrdinalIgnoreCase).Take(257).ToArray();
        if (recipients.Length is 0 or > 256 || recipients.Any(address => !IsDeliverableAddress(address.Address)))
            throw new InvalidDataException("请输入 1 至 256 个有效的收件邮箱地址。");
        return recipients;
    }

    internal static bool IsDeliverableAddress(string address)
    {
        int separator = address.LastIndexOf('@');
        return separator > 0 && separator < address.Length - 1;
    }

    internal static FormatOptions TransportFormat()
    {
        var options = FormatOptions.Default.Clone();
        options.NewLineFormat = NewLineFormat.Dos;
        return options;
    }

    private static MimeMessage CreateDraft(MailDraft draft)
    {
        var message = new MimeMessage { Subject = draft.Subject, Date = draft.ModifiedAt,
            Body = new TextPart("plain") { Text = draft.Body, ContentTransferEncoding = ContentEncoding.QuotedPrintable } };
        try
        {
            Add(message.To, draft.To, "收件人");
            Add(message.Cc, draft.Cc, "抄送");
            Add(message.Bcc, draft.Bcc, "密送");
            return message;
        }
        catch
        {
            message.Dispose();
            throw;
        }
    }

    private static void Add(InternetAddressList target, string input, string field)
    {
        if (string.IsNullOrWhiteSpace(input)) return;
        if (!InternetAddressList.TryParse(input, out var parsed)) throw new InvalidDataException($"{field}的邮箱地址格式无效。");
        target.AddRange(parsed);
    }

    internal static string SafeText(string? value, int maximum, bool singleLine = false)
    {
        if (string.IsNullOrEmpty(value)) return "";
        value = value.ReplaceLineEndings("\n");
        int length = Math.Min(value.Length, maximum);
        if (length < value.Length && char.IsHighSurrogate(value[length - 1])) length--;
        var result = new StringBuilder(length);
        foreach (char character in value.AsSpan(0, length))
        {
            if (character is '\n' or '\t') result.Append(singleLine ? ' ' : character);
            else if (!char.IsControl(character) && character is not (>= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))
                result.Append(character);
        }
        return result.ToString();
    }

    internal static async Task<MimeMessage> ParseAsync(Stream input, CancellationToken token)
    {
        var options = ParserOptions.Default.Clone();
        options.MaxMimeDepth = 24;
        options.MaxAddressGroupDepth = 12;
        try { return await MimeMessage.LoadAsync(options, input, persistent: true, token).ConfigureAwait(false); }
        catch (FormatException error) { throw new InvalidDataException("无法读取 EML 结构。", error); }
    }

    private static ImmutableArray<MailAddress> Addresses(InternetAddressList addresses) => addresses.Mailboxes.Take(256)
        .Select(value => new MailAddress(SafeText(value.Name, 1024, singleLine: true), SafeText(value.Address, 1024, singleLine: true))).ToImmutableArray();

    private static List<MimeEntity> FindAttachments(MimeMessage message)
    {
        // The ordinary attachment API must expose exactly the list returned by InspectAsync.
        // S/MIME parts are available through the transient view or the original EML export.
        if (MailSmime.Kind(message.Body) != MailSmimeKind.None) return [];
        var result = new List<MimeEntity>();
        var pending = new Stack<MimeEntity>();
        if (message.Body is { } body) pending.Push(body);
        int count = 0;
        while (pending.TryPop(out var part))
        {
            if (++count > MaximumParts) throw new InvalidDataException("EML 中的 MIME 部件超过 1024 个。");
            if (part is Multipart children)
            {
                for (var index = children.Count - 1; index >= 0; index--) pending.Push(children[index]);
            }
            else if (part is MessagePart || part is MimePart typed && (typed.IsAttachment || typed.FileName is not null ||
                typed.ContentId is not null && typed is not TextPart)) result.Add(part);
        }
        return result;
    }

    private static string AttachmentName(MimeEntity part, int index)
    {
        string value = part is MimePart leaf ? leaf.FileName ?? "" : part.ContentDisposition?.FileName ?? $"邮件附件-{index + 1}.eml";
        return SafeAttachmentName(value, index);
    }

    internal static string SafeAttachmentName(string value, int index)
    {
        value = value.Replace('\\', '/');
        value = SafeText(value[(value.LastIndexOf('/') + 1)..], 180, singleLine: true);
        value = string.Concat(value.Select(character => "<>:\"|?*".Contains(character) ? '_' : character)).Trim(' ', '.');
        return value.Length == 0 ? $"附件-{index + 1}" : value;
    }
}
