using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Jalium.Works.Mail;
using static MailSmimeExample;

namespace Jalium.Works.Tests;

public sealed class MailSmimeTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("works-smime-");
    private readonly X509Certificate2 _root = CreateAuthority(), _sign, _key;
    private readonly X509ChainPolicy _policy = new() { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
    private const string Author = "author@example.test", Reader = "reader@example.test";
    private const string Secret = "content-only-34851";
    private readonly MailAccount _author = Account(Author);
    private readonly MailAccount _reader = Account(Reader);
    private MailDraft Draft => new(Guid.NewGuid(), 1, DateTimeOffset.UtcNow, Author, Reader, Subject: "签名测试", Body: Secret);
    private MailSmimeProtection Encrypted => new(MailProtection.SignedAndEncrypted, _sign, [_key], _policy);

    public MailSmimeTests()
    {
        _policy.CustomTrustStore.Add(_root);
        _sign = Issue(_root, Author);
        _key = Issue(_root, Reader);
    }

    public void Dispose()
    {
        _sign.Dispose();
        _key.Dispose();
        _root.Dispose();
        _folder.Delete(true);
    }

    private async Task<byte[]> EmlAsync(MailSmimeProtection protection)
    {
        using var bytes = new MemoryStream();
        using var content = new MemoryStream([1, 4, 9, 16]);
        await MailSdk.WriteProtectedEmlAsync(Draft, _author, protection, bytes, [new("平方.bin", content)]);
        return bytes.ToArray();
    }

    [Fact]
    public async Task EncryptedMailRequiresTheSelectedAccountAndKeyAndNeverIndexesCleartext()
    {
        var box = await MailSdk.OpenWorkspaceAsync(_folder.FullName);
        await box.AddAccountAsync(_reader);
        await box.AddAccountAsync(_author);
        var bytes = await EmlAsync(Encrypted);
        Assert.DoesNotContain(Secret, Encoding.ASCII.GetString(bytes));
        var mail = await box.ImportEmlAsync(new MemoryStream(bytes));
        string id = mail.Item.Id;
        Assert.Equal(MailSmimeKind.Encrypted, mail.Message.Smime);
        Assert.Empty(mail.Message.Attachments);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => box.ExportAttachmentAsync(id, 0, Stream.Null));
        Assert.Equal("", mail.Message.Body);
        using var locked = await box.OpenSmimeAsync(id);
        Assert.Equal(MailEncryptionState.Locked, locked.Encryption);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => box.OpenSmimeAsync(id, certificate: _key));
        using var wrong = await box.OpenSmimeAsync(id, _author.Id, _key);
        Assert.Equal(MailEncryptionState.Failed, wrong.Encryption);
        using var otherKey = Issue(_root, Reader);
        using var other = await box.OpenSmimeAsync(id, _reader.Id, otherKey);
        Assert.False(other.HasContent);
        using var publicCert = X509CertificateLoader.LoadCertificate(_key.RawData);
        using var missing = await box.OpenSmimeAsync(id, _reader.Id, publicCert);
        Assert.Equal(MailEncryptionState.Failed, missing.Encryption);
        Assert.Equal(wrong.Detail, other.Detail);
        using var valid = await box.OpenSmimeAsync(id, _reader.Id, _key, _policy);
        Assert.Equal(MailEncryptionState.Decrypted, valid.Encryption);
        Assert.Equal(MailSignatureState.Verified, valid.Signature);
        Assert.Equal(_sign.GetCertHashString(HashAlgorithmName.SHA256), valid.SignerFingerprint);
        Assert.Equal(Secret, valid.Body!.Trim());
        Assert.Equal("平方.bin", Assert.Single(valid.Attachments).Name);
        using var saved = new MemoryStream();
        await valid.CopyAttachmentAsync(0, saved);
        Assert.Equal(new byte[] { 1, 4, 9, 16 }, saved.ToArray());
        Assert.Empty(await box.SearchAsync(new(Secret)));
        valid.Dispose();
        Assert.Null(valid.Body);
        Assert.Empty(valid.Attachments);
        await Assert.ThrowsAsync<InvalidOperationException>(() => valid.CopyAttachmentAsync(0, Stream.Null));
        var fresh = await MailSdk.OpenWorkspaceAsync(_folder.FullName);
        Assert.Empty(await fresh.SearchAsync(new(Secret)));
        Assert.Empty((await fresh.GetMessageAsync(id)).Message.Body);
        using var original = new MemoryStream();
        await fresh.ExportEmlAsync(id, original);
        Assert.Equal(bytes, original.ToArray());
        Assert.DoesNotContain(Secret, File.ReadAllText(Path.Combine(_folder.FullName, "mailbox.json")));
    }

    [Fact]
    public async Task SignedMailSeparatesIntegrityTrustAndHeaderIdentity()
    {
        var box = await MailSdk.OpenWorkspaceAsync(_folder.FullName);
        var data = await EmlAsync(new(MailProtection.Signed, _sign));
        var item = await box.ImportEmlAsync(new MemoryStream(data));
        Assert.Equal(MailSmimeKind.Signed, item.Message.Smime);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => box.ExportAttachmentAsync(item.Item.Id, 0, Stream.Null));
        using var untrusted = await box.OpenSmimeAsync(item.Item.Id);
        Assert.Equal(MailSignatureState.UntrustedCertificate, untrusted.Signature);
        using var valid = await box.OpenSmimeAsync(item.Item.Id, trust: _policy);
        Assert.Equal(MailSignatureState.Verified, valid.Signature);
        Assert.Equal(Secret, valid.Body!.Trim());
        string raw = Encoding.ASCII.GetString(data);
        var mismatch = Encoding.ASCII.GetBytes(raw.Replace(Author, "other@example.test"));
        var changed = await box.ImportEmlAsync(new MemoryStream(mismatch));
        using var spoof = await box.OpenSmimeAsync(changed.Item.Id, trust: _policy);
        Assert.Equal(MailSignatureState.SenderMismatch, spoof.Signature);
        Assert.False(spoof.HasContent);
        var ambiguous = await box.ImportEmlAsync(new MemoryStream(Encoding.ASCII.GetBytes($"From: {Author}\r\n" + raw)));
        using var duplicate = await box.OpenSmimeAsync(ambiguous.Item.Id, trust: _policy);
        Assert.Equal(MailSignatureState.SenderMismatch, duplicate.Signature);
        Assert.False(duplicate.HasContent);
        var split = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
        var cms = Convert.FromBase64String(raw[split..]);
        cms[^1] ^= 1;
        var altered = await box.ImportEmlAsync(new MemoryStream(Encoding.ASCII.GetBytes(raw[..split] + Convert.ToBase64String(cms) + "\r\n")));
        using var invalid = await box.OpenSmimeAsync(altered.Item.Id, trust: _policy);
        Assert.Equal(MailSignatureState.Invalid, invalid.Signature);
        Assert.False(invalid.HasContent);
    }

    [Fact]
    public async Task DetachedSignatureVerifiesOriginalBytesAndRejectsModifiedContent()
    {
        var box = await MailSdk.OpenWorkspaceAsync(_folder.FullName);
        const string part = "Content-Type: text/plain; charset=utf-8\r\nX-Folded: value\r\n continued\r\n\r\nThis is a signed letter.\r\n";
        var signed = new SignedCms(new ContentInfo(Encoding.ASCII.GetBytes(part)), detached: true);
        signed.ComputeSignature(new CmsSigner(_sign) { IncludeOption = X509IncludeOption.EndCertOnly }, silent: true);
        var raw = $"From: {Author}\r\nTo: {Reader}\r\nSubject: Signed\r\nMIME-Version: 1.0\r\n" +
            "Content-Type: multipart/signed; protocol=\"application/pkcs7-signature\"; micalg=sha-256; boundary=\"mail\"\r\n\r\n" +
            "Preamble\r\n--mail\r\n" + part + "\r\n--mail\r\nContent-Type: application/pkcs7-signature\r\n" +
            "Content-Transfer-Encoding: base64\r\n\r\n" + Convert.ToBase64String(signed.Encode()) + "\r\n--mail--\r\n";
        var item = await box.ImportEmlAsync(new MemoryStream(Encoding.ASCII.GetBytes(raw)));
        using var good = await box.OpenSmimeAsync(item.Item.Id, trust: _policy);
        Assert.Equal(MailSignatureState.Verified, good.Signature);
        Assert.Equal("This is a signed letter.", good.Body!.Trim());
        var edited = await box.ImportEmlAsync(new MemoryStream(Encoding.ASCII.GetBytes(raw.Replace("a signed", "an altered"))));
        using var bad = await box.OpenSmimeAsync(edited.Item.Id, trust: _policy);
        Assert.Equal(MailSignatureState.Invalid, bad.Signature);
        Assert.Null(bad.Body);
    }

    [Fact]
    public async Task CcIsAnIndependentRecipientAndRequiresItsOwnCertificate()
    {
        var copy = Account("copy@example.test");
        using var cc = Issue(_root, copy.Address);
        var draft = Draft with { Cc = copy.Address + ", " + Reader };
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => MailSdk.WriteProtectedEmlAsync(draft, _author, Encrypted, output));
        await Assert.ThrowsAsync<InvalidDataException>(() => MailSdk.WriteProtectedEmlAsync(draft, _author,
            new(MailProtection.SignedAndEncrypted, _sign, [_key, _key], _policy), output));
        Assert.Equal(0, output.Length);

        await MailSdk.WriteProtectedEmlAsync(draft, _author,
            new(MailProtection.SignedAndEncrypted, _sign, [cc, _key], _policy), output);
        output.Position = 0;
        var box = await MailSdk.OpenWorkspaceAsync(_folder.FullName);
        await box.AddAccountAsync(copy);
        await box.AddAccountAsync(_reader);
        var id = (await box.ImportEmlAsync(output)).Item.Id;
        using var reader = await box.OpenSmimeAsync(id, _reader.Id, _key, _policy);
        using var copied = await box.OpenSmimeAsync(id, copy.Id, cc, _policy);
        Assert.Equal(MailSignatureState.Verified, reader.Signature);
        Assert.Equal(MailSignatureState.Verified, copied.Signature);
        Assert.Equal(Secret, copied.Body!.Trim());
        Assert.Equal(reader.Body, copied.Body);
    }

    [Fact]
    public async Task UnsignedEnvelopeNeverReportsAnAuthenticatedSender()
    {
        var entity = Encoding.UTF8.GetBytes("Content-Type: text/plain; charset=utf-8\r\n\r\n" + Secret + "\r\n");
        var envelope = new EnvelopedCms(new ContentInfo(entity), new AlgorithmIdentifier(new Oid("2.16.840.1.101.3.4.1.42")));
        envelope.Encrypt(new CmsRecipient(SubjectIdentifierType.IssuerAndSerialNumber, _key, RSAEncryptionPadding.OaepSHA256));
        string raw = $"From: {Author}\r\nTo: {Reader}\r\nMIME-Version: 1.0\r\nContent-Type: application/pkcs7-mime\r\n" +
            "Content-Transfer-Encoding: base64\r\n\r\n" + Convert.ToBase64String(envelope.Encode()) + "\r\n";
        var box = await MailSdk.OpenWorkspaceAsync(_folder.FullName);
        await box.AddAccountAsync(_reader);
        var item = await box.ImportEmlAsync(new MemoryStream(Encoding.ASCII.GetBytes(raw)));
        Assert.Equal(MailSmimeKind.Unknown, item.Message.Smime);
        using var preview = await box.OpenSmimeAsync(item.Item.Id, _reader.Id, _key, _policy);
        Assert.Equal(MailEncryptionState.Decrypted, preview.Encryption);
        Assert.Equal(MailSignatureState.None, preview.Signature);
        Assert.Null(preview.SignerFingerprint);
        Assert.Equal(Secret, preview.Body!.Trim());
        Assert.Empty(await box.SearchAsync(new(Secret)));
    }

    [Fact]
    public async Task ProtectedExportRejectsInvalidHeadersBccAndCancellationBeforeWriting()
    {
        using var output = new MemoryStream();
        foreach (var invalid in new[] { Draft with { Subject = "Subject\r\nCc: other@example.test" },
            Draft with { Bcc = "hidden@example.test" }, Draft with { Cc = new string('a', 4097) } })
            await Assert.ThrowsAsync<InvalidDataException>(() => MailSdk.WriteProtectedEmlAsync(invalid, _author, Encrypted, output));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MailSdk.WriteProtectedEmlAsync(Draft, _author, Encrypted, output, cancellationToken: new CancellationToken(true)));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task QueueNeverFallsBackToPlaintextWhenCertificatePolicyFails()
    {
        var box = await MailSdk.OpenWorkspaceAsync(_folder.FullName);
        await box.AddAccountAsync(_author);
        var draft = await box.SaveDraftAsync((await box.CreateDraftAsync()) with { To = Reader, Subject = "项目", Body = Secret });
        var wrong = new MailSmimeProtection(MailProtection.SignedAndEncrypted, _sign, [_sign], _policy);
        var untrusted = new MailSmimeProtection(MailProtection.SignedAndEncrypted, _sign, [_key]);
        foreach (var invalid in new[] { wrong, untrusted, new MailSmimeProtection(MailProtection.Signed, _key) })
            await Assert.ThrowsAsync<InvalidDataException>(() => box.QueueProtectedDraftAsync(_author.Id, draft.Id, draft.Revision, invalid));
        var revised = await box.SaveDraftAsync(draft with { Bcc = "other@example.test" });
        await Assert.ThrowsAsync<InvalidDataException>(() => box.QueueProtectedDraftAsync(_author.Id, revised.Id, revised.Revision, Encrypted));
        Assert.Empty((await box.GetDeliverySnapshotAsync()).Outbox);
        Assert.False(Directory.Exists(Path.Combine(_folder.FullName, "outbox")));
    }

    [Fact]
    public async Task ProtectedSmtpAndImapRoundTripHonorsAccountBindingAndQueueIdempotency()
    {
        await using var server = new MailLoopbackServer();
        var sender = server.NewAccount(Author);
        var receiver = server.NewAccount(Reader);
        var unrelated = server.NewAccount("else@example.test");
        var box = server.Open(_folder.FullName);
        foreach (var account in new[] { sender, receiver, unrelated }) await box.AddAccountAsync(account);
        var draft = await box.SaveDraftAsync((await box.CreateDraftAsync()) with { To = Reader, Subject = "计划", Body = Secret });
        var item = await box.QueueProtectedDraftAsync(sender.Id, draft.Id, draft.Revision, Encrypted);
        Assert.Equal(MailProtection.SignedAndEncrypted, item.Protection);
        Assert.Equal(item, await box.QueueProtectedDraftAsync(sender.Id, draft.Id, draft.Revision, Encrypted));
        await Assert.ThrowsAsync<InvalidOperationException>(() => box.QueueDraftAsync(sender.Id, draft.Id, draft.Revision));
        var sent = await box.SubmitNextAsync(sender.Id, MailLoopbackServer.Credential);
        Assert.Equal(MailOutboxStatus.Sent, sent!.Status);
        string eml = Assert.Single(server.Submissions).Eml;
        Assert.DoesNotContain(Secret, eml);
        server.LoadInbox(500, 2, [new(1, Encoding.UTF8.GetBytes(eml))]);
        var refreshed = await box.RefreshInboxAsync(receiver.Id, MailLoopbackServer.Credential);
        Assert.Equal(1, refreshed.Downloaded);
        var received = Assert.Single((await box.SnapshotAsync()).Messages);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => box.OpenSmimeAsync(received.Id, unrelated.Id, _key, _policy));
        using var view = await box.OpenSmimeAsync(received.Id, receiver.Id, _key, _policy);
        Assert.Equal(MailSignatureState.Verified, view.Signature);
        Assert.Equal(Secret, view.Body!.Trim());
        var reopened = server.Open(_folder.FullName);
        Assert.Equal(MailProtection.SignedAndEncrypted, Assert.Single((await reopened.GetDeliverySnapshotAsync()).Outbox).Protection);
        Assert.Empty(await reopened.SearchAsync(new(Secret)));
    }
}
