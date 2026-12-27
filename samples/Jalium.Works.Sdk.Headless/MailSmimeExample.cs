using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Jalium.Works.Mail;

internal static class MailSmimeExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var directory = Directory.CreateTempSubdirectory("works-smime-example-");
        try
        {
            var now = DateTimeOffset.UtcNow;
            using var root = CreateAuthority();
            // Only this ephemeral demonstration CA is trusted. No certificate is installed in a system store.
            var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
            policy.CustomTrustStore.Add(root);
            var sender = Account("author@example.test");
            var reader = Account("reader@example.test");
            using var sign = Issue(root, sender.Address);
            using var decrypt = Issue(root, reader.Address);
            using var publicKey = X509CertificateLoader.LoadCertificate(decrypt.RawData);
            var options = new MailSmimeProtection(MailProtection.SignedAndEncrypted, sign, [publicKey], policy);
            var message = new MailDraft(Guid.NewGuid(), 1, now, sender.Address, reader.Address, Subject: "Review", Body: "仅供收件人阅读");
            using var eml = new MemoryStream();
            using var attachment = new MemoryStream([1, 3, 5, 7]);
            await MailSdk.WriteProtectedEmlAsync(message, sender, options, eml, [new("proof.bin", attachment)], token);
            var box = await MailSdk.OpenWorkspaceAsync(directory.FullName, token);
            await box.AddAccountAsync(reader, token);
            eml.Position = 0;
            var item = await box.ImportEmlAsync(eml, cancellationToken: token);
            using var locked = await box.OpenSmimeAsync(item.Item.Id, cancellationToken: token);
            if (locked.Encryption != MailEncryptionState.Locked || locked.HasContent || item.Message.Body.Length != 0)
                throw new InvalidDataException("Protected content was exposed before unlocking.");
            using var view = await box.OpenSmimeAsync(item.Item.Id, reader.Id, decrypt, policy, token);
            if (view.Signature != MailSignatureState.Verified || view.Encryption != MailEncryptionState.Decrypted ||
                view.Body?.Trim() != message.Body || view.Attachments.Length != 1)
                throw new InvalidDataException("S/MIME round trip failed. " + view.Detail);
            using var saved = new MemoryStream();
            await view.CopyAttachmentAsync(0, saved, token);
            if (!saved.ToArray().SequenceEqual(new byte[] { 1, 3, 5, 7 })) throw new InvalidDataException("Attachment mismatch.");
            Console.WriteLine("WORKS_MAIL_SMIME_OK");
        }
        finally { directory.Delete(true); }
    }

    internal static X509Certificate2 CreateAuthority()
    {
        using var rootKey = RSA.Create(2048);
        var authority = new CertificateRequest("CN=Works Test Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        authority.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        authority.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        return authority.CreateSelfSigned(now.AddDays(-1), now.AddDays(3));
    }

    internal static MailAccount Account(string address) =>
        new(Guid.NewGuid(), "Studio", address, address, new("imap.example.test", 993), new("smtp.example.test", 465));

    internal static X509Certificate2 Issue(X509Certificate2 authority, string address)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=Works test mailbox", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddEmailAddress(address);
        req.CertificateExtensions.Add(names.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.4") }, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        var now = DateTimeOffset.UtcNow;
        using var cert = req.Create(authority, now.AddHours(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(16));
        return cert.CopyWithPrivateKey(key);
    }
}
