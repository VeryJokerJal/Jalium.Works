using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using MimeKit;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspaceSession
{
    /// <summary>Inspects the original MIME bytes without populating a decrypted cache. Pass an account and its
    /// matching recipient certificate to decrypt. The caller must dispose the view and retains ownership of the key.</summary>
    public async Task<MailSmimeView> OpenSmimeAsync(string id, Guid? accountId = null, X509Certificate2? certificate = null,
        X509ChainPolicy? trust = null, CancellationToken cancellationToken = default)
    {
        if (certificate is not null && accountId is null)
            throw new UnauthorizedAccessException("解密需要指定证书所属的本地邮箱账户。");
        MailAccount? account = null;
        byte[] bytes;
        await using (var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
            var entry = Find(state, id);
            if (accountId is { } selected)
            {
                if (entry.Item.AccountId is { } owner && owner != selected)
                    throw new UnauthorizedAccessException("此邮件属于另一个邮箱账户。");
                account = FindAccount(state, selected);
            }
            await using var file = OpenMessage(entry);
            bytes = await MailMime.ReadEmlAsync(file, cancellationToken).ConfigureAwait(false);
            if (MailMime.Identity(bytes) != (entry.Digest ?? id)) throw new InvalidDataException("本地 EML 内容已发生变化。");
        }
        var policy = trust?.Clone();
        var result = await Task.Run(() => MailSmime.OpenAsync(bytes, account, certificate, policy, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Encryption == MailEncryptionState.Decrypted)
            {
                await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
                var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
                var current = Find(state, id);
                if (account is null || current.Item.AccountId is { } owner && owner != account.Id ||
                    FindAccount(state, account.Id) != account || (current.Digest ?? id) != MailMime.Identity(bytes))
                    throw new UnauthorizedAccessException("邮件或账户已变化，请重新打开。");
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }
}

internal static partial class MailSmime
{
    internal static MailSmimeKind Kind(MimeEntity? entity)
    {
        if (entity is null) return MailSmimeKind.None;
        var type = entity.ContentType;
        if (type.IsMimeType("multipart", "signed"))
            return IsSignature(type.Parameters["protocol"]) || entity is Multipart { Count: 2 } parts &&
                IsSignature(parts[1].ContentType.MimeType) ? MailSmimeKind.Signed : MailSmimeKind.None;
        if (!type.IsMimeType("application", "pkcs7-mime") && !type.IsMimeType("application", "x-pkcs7-mime"))
            return MailSmimeKind.None;
        return type.Parameters["smime-type"]?.ToLowerInvariant() switch
        {
            "signed-data" => MailSmimeKind.Signed,
            "enveloped-data" => MailSmimeKind.Encrypted,
            _ => MailSmimeKind.Unknown
        };
    }

    private static bool IsSignature(string? type) =>
        type?.ToLowerInvariant() is "application/pkcs7-signature" or "application/x-pkcs7-signature";

    internal static async Task<MailSmimeView> OpenAsync(byte[] raw, MailAccount? account, X509Certificate2? certificate,
        X509ChainPolicy? policy, CancellationToken token)
    {
        using var source = new MemoryStream(raw, writable: false);
        using var outer = await MailMime.ParseAsync(source, token).ConfigureAwait(false);
        string? sender = outer.Headers.Count(header => header.Id == HeaderId.From) == 1 &&
            outer.From.Count == 1 && outer.From[0] is MailboxAddress mailbox ? mailbox.Address : null;
        var kind = Kind(outer.Body);
        if (kind == MailSmimeKind.None) return new(MailEncryptionState.None, MailSignatureState.None, "邮件没有受支持的 S/MIME 保护。");
        byte[]? clear = null;
        try
        {
            if (kind == MailSmimeKind.Signed)
                return await VerifyAsync(outer.Body!, raw, sender, MailEncryptionState.None, policy, token).ConfigureAwait(false);
            byte[] encoded = Decode(outer.Body, token);
            var type = ContentInfo.GetContentType(encoded).Value;
            if (kind == MailSmimeKind.Unknown && type == "1.2.840.113549.1.7.2")
                return await VerifyAsync(outer.Body!, raw, sender, MailEncryptionState.None, policy, token).ConfigureAwait(false);
            if (type != "1.2.840.113549.1.7.3")
                return new(MailEncryptionState.Unsupported, MailSignatureState.None, "暂不支持此 S/MIME 封装。");
            if (certificate is null || account is null)
                return new(MailEncryptionState.Locked, MailSignatureState.None, "请选择接收此邮件的账户及匹配的个人证书。");
            var envelope = new EnvelopedCms();
            envelope.Decode(encoded);
            if (envelope.ContentEncryptionAlgorithm.Oid?.Value is not (Aes128 or Aes192 or Aes256) ||
                envelope.RecipientInfos.Count is 0 or > 256)
                return new(MailEncryptionState.Unsupported, MailSignatureState.None, "暂不支持此加密算法或收件人数量。");
            if (!certificate.HasPrivateKey || !MailSmimeCertificates.Matches(certificate, account.Address) ||
                !MailSmimeCertificates.Permitted(certificate, signing: false, historical: true)) return Failed();
            var recipient = envelope.RecipientInfos.OfType<KeyTransRecipientInfo>()
                .FirstOrDefault(info => info.RecipientIdentifier.MatchesCertificate(certificate));
            if (recipient is null) return Failed();
            using var key = certificate.GetRSAPrivateKey();
            if (key is null) return Failed();
            // Pass the selected private key explicitly. Never search other accounts' system certificate stores.
            envelope.Decrypt(recipient, key);
            clear = envelope.ContentInfo.Content;
            if (envelope.ContentInfo.ContentType.Value != CmsData || clear.Length is 0 or > MailMime.MaximumMessageBytes) return Failed();
            token.ThrowIfCancellationRequested();
            using var input = new MemoryStream(clear, writable: false);
            using var nested = await MailMime.ParseAsync(input, token).ConfigureAwait(false);
            if (Kind(nested.Body) is MailSmimeKind.Signed or MailSmimeKind.Unknown)
                return await VerifyAsync(nested.Body!, clear, sender, MailEncryptionState.Decrypted, policy, token).ConfigureAwait(false);
            if (Kind(nested.Body) != MailSmimeKind.None) return Failed();
            var content = await MailMime.InspectAsync("", clear, token).ConfigureAwait(false);
            var view = new MailSmimeView(MailEncryptionState.Decrypted, MailSignatureState.None,
                "已解密，邮件没有签名，无法确认来源或完整性。", content: content, entity: clear);
            clear = null;
            return view;
        }
        catch (Exception error) when (FormatError(error))
        {
            return kind == MailSmimeKind.Signed ? Invalid(MailEncryptionState.None) : Failed();
        }
        finally { if (clear is not null) CryptographicOperations.ZeroMemory(clear); }
    }

    private static MailSmimeView Failed() => new(MailEncryptionState.Failed, MailSignatureState.None,
        "无法解密。请确认接收账户、个人证书及邮件完整性。");

    private static MailSmimeView Invalid(MailEncryptionState state) => new(state, MailSignatureState.Invalid,
        "签名或受保护内容无效。未显示正文及附件。");

    private static bool FormatError(Exception error) => error is CryptographicException or AsnContentException or
        FormatException or InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException or
        OverflowException or IOException or ParseException;

    private static byte[] Decode(MimeEntity? entity, CancellationToken token)
    {
        if (entity is not MimePart { Content: { } data }) throw new InvalidDataException();
        using var output = new MemoryStream();
        data.DecodeTo(output, token);
        if (output.Length is 0 or > MailMime.MaximumMessageBytes) throw new InvalidDataException();
        return output.ToArray();
    }
}
