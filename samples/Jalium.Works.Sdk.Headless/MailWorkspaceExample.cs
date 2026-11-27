using System.Text;
using Jalium.Works.Mail;

internal static class MailWorkspaceExample
{
    internal const string Verified = "Reopened offline mail with byte-identical EML, inert content, and the latest draft revision.";

    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        string sourcePath = Path.Combine(directory, "review.eml");
        byte[] original = Encoding.UTF8.GetBytes(("""
            From: =?iso-8859-1?Q?Ren=E9?= <rene@example.test>
            To: Local Review <review@example.test>
            Subject: Offline design review
            Date: Tue, 06 Oct 2026 09:30:00 +0200
            Message-ID: <design-review@example.test>
            X-Review-Context: first line
             folded header value
            MIME-Version: 1.0
            Content-Type: multipart/related; boundary="offline"

            --offline
            Content-Type: text/html; charset=windows-1252
            Content-Transfer-Encoding: quoted-printable

            <html><head><title>Hidden title</title></head><body>
            <h2>Design review</h2><p>Prototype r=E9sum=E9 is ready for approval.</p>
            <img src=3D"https://example.invalid/tracking" alt=3D"tracker" />
            <script>secret_remote_script()</script><p>Review the attachment when convenient.</p>
            </body></html>
            --offline
            Content-Type: application/octet-stream
            Content-Disposition: attachment; filename*=UTF-8''review%20notes.bin
            Content-Transfer-Encoding: base64

            AQIDBAU=
            --offline--
            """).ReplaceLineEndings("\r\n") + "\r\n");
        await File.WriteAllBytesAsync(sourcePath, original, token);
        string storage = Path.Combine(directory, "mail-data");
        var mailbox = await MailSdk.OpenWorkspaceAsync(storage, token);
        MailConversationItem mail;
        await using (var source = File.OpenRead(sourcePath)) mail = await mailbox.ImportEmlAsync(source, cancellationToken: token);
        var loaded = await mailbox.GetMessageAsync(mail.Item.Id, token);
        if (!loaded.Message.FromHtml || loaded.Message.From.Single().Name != "René" ||
            !loaded.Message.Body.Contains("Prototype résumé", StringComparison.Ordinal) ||
            loaded.Message.Body.Contains("secret_remote_script", StringComparison.Ordinal) || loaded.Message.Body.Contains("example.invalid", StringComparison.Ordinal))
            throw new InvalidDataException("The safe HTML preview did not retain only the expected visible text.");
        var attachment = loaded.Message.Attachments.Single();
        if (attachment.Name != "review notes.bin") throw new InvalidDataException("The original MIME filename did not decode.");
        using (var decoded = new MemoryStream())
        {
            await mailbox.ExportAttachmentAsync(mail.Item.Id, attachment.Index, decoded, token);
            if (!decoded.ToArray().AsSpan().SequenceEqual(new byte[] { 1, 2, 3, 4, 5 })) throw new InvalidDataException("The MIME attachment bytes changed.");
            await File.WriteAllBytesAsync(Path.Combine(directory, "review notes.bin"), decoded.ToArray(), token);
        }
        await mailbox.UpdateMessagesAsync([mail.Item.Id], MailFolder.Archive, isRead: true, isFlagged: true, categories: ["Review"], cancellationToken: token);
        MailDraft draft = await mailbox.CreateDraftAsync(token);
        var saved = await mailbox.SaveDraftAsync(draft with { From = "renee@example.test", To = "review@example.test",
            Subject = "Review received", Body = "The offline approval is recorded.\n第二行草稿。" }, cancellationToken: token);

        var reopened = await MailSdk.OpenWorkspaceAsync(storage, token);
        var item = (await reopened.SearchAsync(new(Sender: "rene@example.test", Attachment: "review notes.bin", Folder: MailFolder.Archive), token)).Single();
        if (!item.Item.IsRead || !item.Item.IsFlagged || !(await reopened.SnapshotAsync(token)).Drafts.Any(value => value == saved) || saved.Revision != 2)
            throw new InvalidDataException("The latest local mail state or draft did not survive reopen.");
        using (var copied = new MemoryStream())
        {
            await reopened.ExportEmlAsync(item.Item.Id, copied, token);
            if (!copied.ToArray().AsSpan().SequenceEqual(original)) throw new InvalidDataException("The original EML did not roundtrip byte-identically.");
            await File.WriteAllBytesAsync(Path.Combine(directory, "review-copy.eml"), copied.ToArray(), token);
        }
        await using (var output = File.Create(Path.Combine(directory, "local-draft.eml")))
            await reopened.ExportDraftAsync(saved.Id, output, token);
        Console.WriteLine(Verified);
        return 0;
    }
}
