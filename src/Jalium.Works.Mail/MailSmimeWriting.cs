using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using MimeKit;

namespace Jalium.Works.Mail;

public static partial class MailSdk
{
    /// <summary>Writes a protected EML file without queueing or sending. Headers including Subject remain visible.</summary>
    public static async Task WriteProtectedEmlAsync(MailDraft draft, MailAccount account, MailSmimeProtection protection,
        Stream destination, System.Collections.Immutable.ImmutableArray<MailAttachmentSource> attachments = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(protection);
        ArgumentNullException.ThrowIfNull(destination);
        MailWorkspaceSession.ValidateAccount(account);
        MailWorkspaceSession.ValidateDraft(draft);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(draft.Bcc)) throw new InvalidDataException("导出受保护的 EML 前请移除密送地址。");
        var id = $"{Guid.NewGuid():N}@{account.Address[(account.Address.LastIndexOf('@') + 1)..]}";
        var bytes = await MailMime.BuildOutboxAsync(draft, account, id, DateTimeOffset.UtcNow, attachments, cancellationToken, protection)
            .ConfigureAwait(false);
        await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }
}

internal static partial class MailSmime
{
    private const string Sha256 = "2.16.840.1.101.3.4.2.1", Sha384 = "2.16.840.1.101.3.4.2.2", Sha512 = "2.16.840.1.101.3.4.2.3";
    private const string Aes256 = "2.16.840.1.101.3.4.1.42", Aes192 = "2.16.840.1.101.3.4.1.22", Aes128 = "2.16.840.1.101.3.4.1.2";
    private const string CmsData = "1.2.840.113549.1.7.1";

    internal static void Protect(MimeMessage message, MailAccount account, MailSmimeProtection protection, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var certificate = protection.SigningCertificate;
            if (!certificate.HasPrivateKey || !MailSmimeCertificates.Matches(certificate, account.Address) ||
                !MailSmimeCertificates.Permitted(certificate, signing: true))
                throw new InvalidDataException("签名证书需与发件账户匹配，包含可用的私钥，且在有效期内并允许邮件签名。");
            var recipients = protection.Mode == MailProtection.SignedAndEncrypted ? Recipients(message, protection) : null;
            using var original = message.Body ?? throw new InvalidDataException("缺少邮件正文。");
            var bytes = Canonical(original, token);
            try
            {
                var signed = new SignedCms(new ContentInfo(bytes), detached: false);
                var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, certificate)
                {
                    DigestAlgorithm = new Oid(Sha256),
                    IncludeOption = X509IncludeOption.EndCertOnly
                };
                signer.SignedAttributes.Add(new Pkcs9SigningTime(DateTime.UtcNow));
                signed.ComputeSignature(signer, silent: true);
                token.ThrowIfCancellationRequested();
                var encoded = signed.Encode();
                if (recipients is null)
                {
                    message.Body = Container(encoded, "signed-data");
                    return;
                }
                using var inner = Container(encoded, "signed-data");
                byte[] entity = Canonical(inner, token);
                try
                {
                    var envelope = new EnvelopedCms(new ContentInfo(entity), new AlgorithmIdentifier(new Oid(Aes256)));
                    envelope.Encrypt(recipients);
                    message.Body = Container(envelope.Encode(), "enveloped-data");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(entity);
                    CryptographicOperations.ZeroMemory(encoded);
                }
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception error) when (error is CryptographicException or AsnContentException or NotSupportedException)
        {
            throw new InvalidDataException("无法完成 S/MIME 签名或加密。请检查证书、密钥和平台支持，未加入发件箱。");
        }
    }

    private static CmsRecipientCollection Recipients(MimeMessage message, MailSmimeProtection protection)
    {
        if (message.Bcc.Count != 0) throw new InvalidDataException("为避免在加密信封中暴露密送关系，含密送地址时不能使用此加密模式。");
        var addresses = MailMime.EnvelopeRecipients(message);
        if (addresses.Length != protection.Recipients.Length)
            throw new InvalidDataException("需为每个不同的收件人和抄送地址各选择一张证书。");
        var recipients = new CmsRecipientCollection();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var address in addresses)
        {
            var matches = protection.Recipients.Where(c => MailSmimeCertificates.Matches(c, address.Address)).Take(2).ToArray();
            if (matches.Length != 1 || !unique.Add(matches[0].GetCertHashString(HashAlgorithmName.SHA256)))
                throw new InvalidDataException("收件证书与地址不能一一对应。");
            var cert = matches[0];
            if (!MailSmimeCertificates.Permitted(cert, signing: false) || !MailSmimeCertificates.Trusted(cert, protection.Trust))
                throw new InvalidDataException("收件人证书未通过有效期、加密用途或离线信任链校验。");
            recipients.Add(new CmsRecipient(SubjectIdentifierType.IssuerAndSerialNumber, cert, RSAEncryptionPadding.OaepSHA256));
        }
        return recipients;
    }

    private static MimePart Container(byte[] bytes, string type)
    {
        var part = new MimePart("application", "pkcs7-mime")
        {
            Content = new MimeContent(new MemoryStream(bytes, writable: false)),
            ContentTransferEncoding = ContentEncoding.Base64,
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
            FileName = "smime.p7m"
        };
        part.ContentType.Parameters["smime-type"] = type;
        return part;
    }

    private static byte[] Canonical(MimeEntity entity, CancellationToken token)
    {
        using var output = new MemoryStream();
        try
        {
            entity.Prepare(EncodingConstraint.SevenBit);
            entity.WriteTo(MailMime.TransportFormat(), output, token);
            if (output.Length > MailMime.MaximumMessageBytes) throw new InvalidDataException("S/MIME 内容超过 32 MB。");
            return output.ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(output.GetBuffer().AsSpan(0, (int)output.Length)); }
    }
}
