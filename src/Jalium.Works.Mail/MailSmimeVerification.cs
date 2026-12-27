using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MimeKit;

namespace Jalium.Works.Mail;

internal static partial class MailSmime
{
    private static async Task<MailSmimeView> VerifyAsync(MimeEntity body, byte[] original, string? sender,
        MailEncryptionState encryption, X509ChainPolicy? policy, CancellationToken token)
    {
        byte[]? content = null;
        byte[]? signature = null;
        try
        {
            SignedCms cms;
            if (body is Multipart parts)
            {
                if (parts.Count != 2 || !IsSignature(parts[1].ContentType.MimeType) ||
                    !IsSignature(parts.ContentType.Parameters["protocol"])) return Invalid(encryption);
                content = SignedEntity(original, parts.Boundary);
                signature = Decode(parts[1], token);
                cms = new SignedCms(new ContentInfo(content), detached: true);
            }
            else
            {
                signature = Decode(body, token);
                cms = new SignedCms();
            }
            token.ThrowIfCancellationRequested();
            cms.Decode(signature);
            if (cms.SignerInfos.Count != 1 || cms.Certificates.Count > 32 || cms.ContentInfo.ContentType.Value != CmsData ||
                cms.SignerInfos[0].DigestAlgorithm.Value is not (Sha256 or Sha384 or Sha512))
                return new(encryption, MailSignatureState.Unsupported, "仅支持一位签名人、SHA-2 摘要及标准邮件内容。");
            var signer = cms.SignerInfos[0];
            if (signer.Certificate is not { } certificate) return Invalid(encryption);
            if (content is not null && !content.AsSpan().SequenceEqual(cms.ContentInfo.Content)) return Invalid(encryption);
            content ??= cms.ContentInfo.Content;
            if (content.Length is 0 or > MailMime.MaximumMessageBytes) return Invalid(encryption);
            cms.CheckSignature(verifySignatureOnly: true);
            var fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            if (!MailSmimeCertificates.Matches(certificate, sender))
                return new(encryption, MailSignatureState.SenderMismatch, "签名完整，但签名证书与发件地址不符。未显示正文及附件。", fingerprint);
            token.ThrowIfCancellationRequested();
            bool trusted = MailSmimeCertificates.Permitted(certificate, signing: true) &&
                MailSmimeCertificates.Trusted(certificate, policy, cms.Certificates);
            var message = await MailMime.InspectAsync("", content, token).ConfigureAwait(false);
            if (message.Smime != MailSmimeKind.None)
                return new(encryption, MailSignatureState.Unsupported, "当前不展开多层嵌套的签名内容。", fingerprint);
            var result = new MailSmimeView(encryption, trusted ? MailSignatureState.Verified : MailSignatureState.UntrustedCertificate,
                trusted ? "签名完整，发件地址和证书信任链验证通过。外层邮件头未受签名保护。"
                        : "签名完整且发件地址匹配，但证书用途、有效期、信任链或吊销状态未通过校验。请独立核实来源。",
                fingerprint, message, content);
            content = null;
            return result;
        }
        catch (Exception error) when (FormatError(error)) { return Invalid(encryption); }
        finally
        {
            if (signature is not null) CryptographicOperations.ZeroMemory(signature);
            if (content is not null) CryptographicOperations.ZeroMemory(content);
        }
    }

    // Detached signatures cover the original part bytes, not the output of a MIME re-serializer.
    private static byte[] SignedEntity(byte[] original, string? boundary)
    {
        if (string.IsNullOrEmpty(boundary) || boundary.Length > 70 || boundary.Any(c => c < 32 || c > 126))
            throw new InvalidDataException();
        var marker = Encoding.ASCII.GetBytes("--" + boundary);
        ReadOnlySpan<byte> source = original;
        int at = source.IndexOf("\r\n\r\n"u8);
        if (at < 0) throw new InvalidDataException();
        at += 4;
        int begin = -1;
        while (at < source.Length)
        {
            int end = source[at..].IndexOf("\r\n"u8);
            if (end < 0) break;
            var line = source.Slice(at, end);
            if (line.StartsWith(marker) && line[marker.Length..].IndexOfAnyExcept((byte)' ', (byte)'\t') < 0)
            {
                if (begin >= 0)
                {
                    if (at - begin <= 2) throw new InvalidDataException();
                    return source[begin..(at - 2)].ToArray();
                }
                begin = at + end + 2;
            }
            at += end + 2;
        }
        throw new InvalidDataException();
    }
}
