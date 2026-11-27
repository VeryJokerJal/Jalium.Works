using System.Text;
using Jalium.Works.Mail;

namespace Jalium.Works.Tests;

public sealed class MailWorkspaceTests
{
    private const string Multipart = """
        From: =?iso-8859-1?Q?Ren=E9_Lef=E8vre?= <rene@example.test>
        To: Archive <archive@example.test>
        Subject: =?iso-8859-1?Q?R=E9sum=E9_de_revue?=
        Date: Tue, 06 Oct 2026 09:30:00 +0200
        Message-Id: <review-2026@example.test>
        X-Provenance: first line
         folded continuation
        MIME-Version: 1.0
        Content-Type: multipart/mixed; boundary="review"

        --review
        Content-Type: multipart/related; boundary="related"

        --related
        Content-Type: multipart/alternative; boundary="body"

        --body
        Content-Type: text/plain; charset=windows-1252
        Content-Transfer-Encoding: quoted-printable

        R=E9sum=E9 caf=E9
        --body
        Content-Type: text/html; charset=utf-8

        <p>Plain text takes precedence.</p>
        --body--
        --related
        Content-Type: image/png
        Content-Id: <brand@example.test>
        Content-Transfer-Encoding: base64

        CgsMDQ==
        --related--
        --review
        Content-Type: application/octet-stream
        Content-Disposition: attachment; filename*=UTF-8''review%20data.bin
        Content-Transfer-Encoding: base64

        AAECAwT/
        --review--
        """;

    [Fact]
    public async Task OriginalMimeBytesDecodedFieldsAndAttachmentsSurviveReopen()
    {
        using var sandbox = new MailSandbox();
        var session = await MailSdk.OpenWorkspaceAsync(sandbox.Path);
        byte[] original = Eml(Multipart);
        var imported = await session.ImportEmlAsync(new MemoryStream(original));
        var another = await MailSdk.OpenWorkspaceAsync(sandbox.Path);
        var repeated = await another.ImportEmlAsync(new MemoryStream(original));
        Assert.Equal(imported.Item.Id, repeated.Item.Id);
        Assert.Equal(1, (await another.SnapshotAsync()).Revision);
        Assert.Equal("Résumé de revue", repeated.Message.Subject);
        Assert.Equal("René Lefèvre", Assert.Single(repeated.Message.From).Name);
        Assert.Equal("Résumé café", repeated.Message.Body.Trim());
        Assert.False(repeated.Message.FromHtml);
        Assert.Contains(repeated.Message.Headers, header => header.Name == "X-Provenance" && header.Value.Contains("folded continuation", StringComparison.Ordinal));
        var inline = Assert.Single(repeated.Message.Attachments, value => value.IsInline);
        Assert.Equal("brand@example.test", inline.ContentId);
        var attachment = Assert.Single(repeated.Message.Attachments, value => !value.IsInline);
        Assert.Equal("review data.bin", attachment.Name);
        using var decoded = new MemoryStream();
        await another.ExportAttachmentAsync(imported.Item.Id, attachment.Index, decoded);
        Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 255 }, decoded.ToArray());
        using var restored = new MemoryStream();
        await another.ExportEmlAsync(imported.Item.Id, restored);
        Assert.Equal(original, restored.ToArray());
    }

    [Fact]
    public async Task HtmlPreviewRetainsVisibleTextWithoutActiveOrRemoteResources()
    {
        using var sandbox = new MailSandbox();
        var session = await MailSdk.OpenWorkspaceAsync(sandbox.Path);
        const string html = """
            From: Sandbox <preview@example.test>
            Subject: Preview with remote content
            Content-Type: text/html; charset=utf-8

            <html><head><base href="https://example.invalid/"><style>.x{background:url(https://example.invalid/css)}</style></head>
            <body onload="launch()"><p>Off-site image &amp; accessible label</p><img src="https://example.invalid/pixel" alt="remote"/>
            <p><a href="https://example.invalid/link">Read the note</a></p>
            <script>alert('private script marker')</script><iframe src="https://example.invalid/frame">suppressed frame</iframe>
            <section hidden><div>hidden nested</div>hidden remainder</section><p>Final sentence</p></body></html>
            """;
        var result = await session.ImportEmlAsync(new MemoryStream(Eml(html)));
        Assert.True(result.Message.FromHtml);
        Assert.Contains("Off-site image & accessible label", result.Message.Body);
        Assert.Contains("Read the note", result.Message.Body);
        Assert.Contains("Final sentence", result.Message.Body);
        Assert.DoesNotContain("example.invalid", result.Message.Body);
        Assert.DoesNotContain("private script marker", result.Message.Body);
        Assert.DoesNotContain("suppressed frame", result.Message.Body);
        Assert.DoesNotContain("hidden remainder", result.Message.Body);
    }

    [Fact]
    public async Task RoutingThreadingAndStructuredSearchFollowTheDurableMailbox()
    {
        using var sandbox = new MailSandbox();
        var session = await MailSdk.OpenWorkspaceAsync(sandbox.Path);
        var first = await session.ImportEmlAsync(new MemoryStream(Eml(Multipart)));
        var answer = await session.ImportEmlAsync(new MemoryStream(Eml("""
            From: Reviewer <reviewer@example.test>
            Subject: Re: Review completed
            Date: Wed, 07 Oct 2026 11:00:00 +0200
            Message-Id: <response-1@example.test>
            In-Reply-To: <review-2026@example.test>
            References: <review-2026@example.test>

            Completed offline.
            """)));
        Assert.Equal(new[] { first.Item.Id, answer.Item.Id }, (await session.GetThreadAsync(answer.Item.Id)).Select(item => item.Item.Id));
        var result = Assert.Single(await session.SearchAsync(new(Text: "café", Sender: "rene@example.test", Subject: "résumé",
            From: new(2026, 10, 6, 0, 0, 0, TimeSpan.Zero), Through: new(2026, 10, 7, 0, 0, 0, TimeSpan.Zero), Attachment: "data.bin")));
        Assert.Equal(first.Item.Id, result.Item.Id);
        var revision = (await session.SnapshotAsync()).Revision;
        await session.UpdateMessagesAsync([first.Item.Id, answer.Item.Id], MailFolder.Archive, isRead: true, isFlagged: true,
            categories: ["项目"], expectedRevision: revision);
        Assert.Empty(await session.SearchAsync(new(Folder: MailFolder.Inbox)));
        Assert.All(await session.SearchAsync(new(Folder: MailFolder.Archive)), item =>
        {
            Assert.True(item.Item.IsRead && item.Item.IsFlagged);
            Assert.Equal("项目", Assert.Single(item.Item.Categories));
        });
        await Assert.ThrowsAsync<MailRevisionException>(() => session.UpdateMessagesAsync([answer.Item.Id], MailFolder.Junk, expectedRevision: revision));
        await session.UpdateMessagesAsync([answer.Item.Id], MailFolder.Trash);
        await session.DeleteTrashedAsync(answer.Item.Id);
        var reopened = await MailSdk.OpenWorkspaceAsync(sandbox.Path);
        Assert.Empty(await reopened.SearchAsync(new(Text: "Completed offline")));
        Assert.Single(await reopened.GetThreadAsync(first.Item.Id));
    }

    [Fact]
    public async Task DraftRevisionSurvivesReopenAndRejectsConflictingEdit()
    {
        using var sandbox = new MailSandbox();
        var original = await MailSdk.OpenWorkspaceAsync(sandbox.Path);
        var draft = await original.CreateDraftAsync();
        var other = await MailSdk.OpenWorkspaceAsync(sandbox.Path);
        var local = draft with { From = "Author <author@example.test>", To = "review@example.test", Subject = "本地草稿", Body = "可恢复正文\n第二行" };
        var saved = await original.SaveDraftAsync(local);
        Assert.Equal(2, saved.Revision);
        await Assert.ThrowsAsync<MailRevisionException>(() => other.SaveDraftAsync(draft with { Body = "stale data" }));
        var persisted = Assert.Single((await other.SnapshotAsync()).Drafts);
        Assert.Equal(saved, persisted);
        Assert.Equal(saved, await other.SaveDraftAsync(persisted));
        using var exported = new MemoryStream();
        await other.ExportDraftAsync(saved.Id, exported);
        exported.Position = 0;
        var decoded = await other.ImportEmlAsync(exported);
        Assert.Equal(local.Subject, decoded.Message.Subject);
        Assert.Equal(local.Body, decoded.Message.Body.TrimEnd());
        Assert.Equal("review@example.test", Assert.Single(decoded.Message.To).Address);
    }

    private static byte[] Eml(string lines) => Encoding.UTF8.GetBytes(lines.ReplaceLineEndings("\r\n") + "\r\n");

    private sealed class MailSandbox : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "works-mail-test-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
