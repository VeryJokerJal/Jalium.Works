using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Jalium.Works.Mail;

public enum MailProtection { None, Signed, SignedAndEncrypted }
public enum MailSmimeKind { None, Signed, Encrypted, Unknown }
public enum MailEncryptionState { None, Locked, Decrypted, Failed, Unsupported }
public enum MailSignatureState { None, Verified, UntrustedCertificate, SenderMismatch, Invalid, Unsupported }

/// <summary>Signing key and, for encryption, one trusted public certificate per distinct To/Cc address.
/// Callers own all certificates and must keep them alive until the operation completes.</summary>
public sealed class MailSmimeProtection
{
    public MailProtection Mode { get; }
    internal X509Certificate2 SigningCertificate { get; }
    internal ImmutableArray<X509Certificate2> Recipients { get; }
    internal X509ChainPolicy? Trust { get; }

    public MailSmimeProtection(MailProtection mode, X509Certificate2 signingCertificate,
        IEnumerable<X509Certificate2>? recipientCertificates = null, X509ChainPolicy? trust = null)
    {
        ArgumentNullException.ThrowIfNull(signingCertificate);
        if (mode is not (MailProtection.Signed or MailProtection.SignedAndEncrypted)) throw new ArgumentOutOfRangeException(nameof(mode));
        Mode = mode;
        SigningCertificate = signingCertificate;
        Recipients = recipientCertificates?.Take(65).ToImmutableArray() ?? [];
        if (Recipients.Length > 64 || Recipients.Any(cert => cert is null) ||
            (mode == MailProtection.SignedAndEncrypted) != !Recipients.IsEmpty)
            throw new ArgumentException("加密时请为每个收件地址选择一张公钥证书，最多 64 张。", nameof(recipientCertificates));
        Trust = trust?.Clone();
    }
}

/// <summary>Caller-owned, transient view of protected MIME content. Never stored in the workspace or search cache.
/// Dispose when leaving the message. Do not retain copies of the displayed text or attachments.</summary>
public sealed class MailSmimeView : IDisposable
{
    private MailMessage? _content;
    private byte[]? _entity;

    internal MailSmimeView(MailEncryptionState encryption, MailSignatureState signature, string detail,
        string? fingerprint = null, MailMessage? content = null, byte[]? entity = null)
    {
        Encryption = encryption;
        Signature = signature;
        Detail = detail;
        SignerFingerprint = fingerprint;
        _content = content;
        _entity = entity;
    }

    public MailEncryptionState Encryption { get; }
    public MailSignatureState Signature { get; }
    public string? SignerFingerprint { get; }
    public string Detail { get; }
    public string? Body => _content?.Body;
    public ImmutableArray<MailAttachment> Attachments => _content?.Attachments ?? [];
    public ImmutableArray<string> Notices => _content?.Notices ?? [];
    public bool HasContent => _content is not null;

    public async Task CopyAttachmentAsync(int index, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (_entity is null) throw new InvalidOperationException("需先打开受保护的邮件内容。");
        using var input = new MemoryStream(_entity, writable: false);
        await MailMime.CopyAttachmentAsync(input, index, destination, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _content = null;
        var bytes = Interlocked.Exchange(ref _entity, null);
        if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
    }
}
