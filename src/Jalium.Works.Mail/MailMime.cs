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
        ArgumentNullException.ThrowIfNull(source);
        using var bytes = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                int length = await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (length == 0) break;
                if (bytes.Length + length > MaximumMessageBytes) throw new InvalidDataException("EML 文件超过 32 MB。");
                bytes.Write(buffer, 0, length);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        return bytes.Length == 0 ? throw new InvalidDataException("EML 文件为空。") : bytes.ToArray();
    }

    internal static async Task<MailMessage> InspectAsync(string id, byte[] data, CancellationToken token)
    {
        using var source = new MemoryStream(data, writable: false);
        var native = await ParseAsync(source, token).ConfigureAwait(false);
        var attachments = FindAttachments(native).Select((part, index) => new MailAttachment(index,
            AttachmentName(part, index), part.ContentType.MimeType, part.ContentId, !part.IsAttachment)).ToImmutableArray();
        var notices = ImmutableArray.CreateBuilder<string>();
        string? body = native.TextBody;
        bool html = false;
        if (string.IsNullOrWhiteSpace(body) && native.HtmlBody is { Length: > 0 } formatted)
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
            SafeText(body, MaximumBodyCharacters), html, attachments, notices.ToImmutable());
    }

    internal static async Task CopyAttachmentAsync(Stream source, int index, Stream destination, CancellationToken token)
    {
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        var native = await ParseAsync(source, token).ConfigureAwait(false);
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
        var message = new MimeMessage { Subject = draft.Subject, Date = draft.ModifiedAt,
            Body = new TextPart("plain") { Text = draft.Body, ContentTransferEncoding = ContentEncoding.QuotedPrintable } };
        Add(message.From, draft.From, "发件人");
        Add(message.To, draft.To, "收件人");
        Add(message.Cc, draft.Cc, "抄送");
        Add(message.Bcc, draft.Bcc, "密送");
        message.Headers.Add("X-Unsent", "1");
        var options = FormatOptions.Default.Clone();
        options.NewLineFormat = NewLineFormat.Dos;
        await message.WriteToAsync(options, destination, token).ConfigureAwait(false);

        static void Add(InternetAddressList target, string input, string field)
        {
            if (string.IsNullOrWhiteSpace(input)) return;
            if (!InternetAddressList.TryParse(input, out var parsed)) throw new InvalidDataException($"{field}的邮箱地址格式无效。");
            target.AddRange(parsed);
        }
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

    private static async Task<MimeMessage> ParseAsync(Stream input, CancellationToken token)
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
        value = value.Replace('\\', '/');
        value = SafeText(value[(value.LastIndexOf('/') + 1)..], 180, singleLine: true);
        value = string.Concat(value.Select(character => "<>:\"|?*".Contains(character) ? '_' : character)).Trim(' ', '.');
        return value.Length == 0 ? $"附件-{index + 1}" : value;
    }
}
