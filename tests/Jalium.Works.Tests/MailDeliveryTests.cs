using System.Text;
using Jalium.Works.Mail;
using MimeKit;

namespace Jalium.Works.Tests;

public sealed class MailDeliveryTests
{
    [Fact]
    public async Task ConcurrentDispatchPreservesTheFrozenRevisionAndOmitsBccFromTheWireHeaders()
    {
        using var directory = new MailDirectory();
        await using var server = new MailLoopbackServer();
        var account = server.NewAccount();
        var workspace = server.Open(directory.Path);
        await workspace.AddAccountAsync(account);
        var draft = await CreateDraftAsync(workspace);
        var other = server.Open(directory.Path);
        using var attachment = new MemoryStream([2, 3, 5, 7, 11]);
        var queued = await workspace.QueueDraftAsync(account.Id, draft.Id, draft.Revision,
            attachments: [new("预算.bin", attachment)]);
        Assert.Equal(queued, await other.QueueDraftAsync(account.Id, draft.Id, draft.Revision));
        Assert.Single(Directory.GetFiles(Path.Combine(directory.Path, "outbox"), "*.eml"));

        var results = await Task.WhenAll(workspace.SubmitNextAsync(account.Id, MailLoopbackServer.Credential),
            other.SubmitNextAsync(account.Id, MailLoopbackServer.Credential));
        var accepted = Assert.Single(results.OfType<MailOutboxItem>());
        Assert.True(accepted.Status == MailOutboxStatus.Sent, $"{accepted.Status}: {accepted.StatusDetail} [{string.Join(", ", server.Commands)}]");
        Assert.NotNull(accepted.AcceptedAt);
        Assert.Equal(1, accepted.Attempts);
        Assert.Equal("SMTP 服务器已确认接收。", accepted.StatusDetail);
        var delivery = Assert.Single(server.Submissions);
        Assert.Equal(account.Address, delivery.Sender);
        Assert.Equal(new[] { "to@example.test", "bcc@example.test" }, delivery.Recipients);
        Assert.DoesNotContain("bcc@example.test", delivery.Eml);
        using var wire = new MemoryStream(Encoding.UTF8.GetBytes(delivery.Eml));
        using var mail = await MimeMessage.LoadAsync(wire);
        Assert.Equal(queued.MessageId, mail.MessageId);
        Assert.Equal("季度计划", mail.Subject);
        var part = Assert.IsType<MimePart>(Assert.Single(mail.Attachments));
        Assert.Equal("预算.bin", part.FileName);
        using var recovered = new MemoryStream();
        await Assert.IsAssignableFrom<IMimeContent>(part.Content).DecodeToAsync(recovered);
        Assert.Equal(new byte[] { 2, 3, 5, 7, 11 }, recovered.ToArray());
        Assert.DoesNotContain(MailLoopbackServer.Credential, File.ReadAllText(Path.Combine(directory.Path, "mailbox.json")));

        await other.RemoveOutboxItemAsync(accepted.Id);
        var reopened = server.Open(directory.Path);
        Assert.Empty((await reopened.GetDeliverySnapshotAsync()).Outbox);
        Assert.Equal(accepted, await reopened.QueueDraftAsync(account.Id, draft.Id, draft.Revision));
        Assert.Null(await reopened.SubmitNextAsync(account.Id, MailLoopbackServer.Credential));
        Assert.Single(server.Submissions);
    }

    [Fact]
    public async Task InterruptedReceiptIsNeverRetriedUntilItsDispositionCanBeEstablished()
    {
        using var directory = new MailDirectory();
        await using var server = new MailLoopbackServer();
        var account = server.NewAccount();
        var workspace = server.Open(directory.Path);
        await workspace.AddAccountAsync(account);
        var draft = await CreateDraftAsync(workspace);
        var queued = await workspace.QueueDraftAsync(account.Id, draft.Id, draft.Revision);
        server.RespondToNextSubmission(MailLoopbackServer.SmtpResult.RejectTemporarily);
        server.RespondToNextSubmission(MailLoopbackServer.SmtpResult.DropAfterData);

        var temporary = Assert.IsType<MailOutboxItem>(await workspace.SubmitNextAsync(account.Id, MailLoopbackServer.Credential));
        Assert.True(temporary.Status == MailOutboxStatus.RetryScheduled, $"{temporary.Status}: {temporary.StatusDetail} [{string.Join(", ", server.Commands)}]");
        Assert.True(temporary.DueAt > DateTimeOffset.UtcNow);
        Assert.Null(await workspace.SubmitNextAsync(account.Id, MailLoopbackServer.Credential));
        await workspace.RetryOutboxAsync(queued.Id);
        var ambiguous = Assert.IsType<MailOutboxItem>(await workspace.SubmitNextAsync(account.Id, MailLoopbackServer.Credential));
        Assert.Equal(MailOutboxStatus.DeliveryUnknown, ambiguous.Status);
        Assert.Null(ambiguous.AcceptedAt);

        var reopened = server.Open(directory.Path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.RetryOutboxAsync(queued.Id));
        Assert.Null(await reopened.SubmitNextAsync(account.Id, MailLoopbackServer.Credential));
        var missing = await reopened.CheckSubmissionAsync(queued.Id, MailLoopbackServer.Credential);
        Assert.Equal(MailOutboxStatus.DeliveryUnknown, missing.Status);
        Assert.Equal(2, server.Submissions.Length);
        Assert.All(server.Submissions, submission => Assert.Equal($"<{queued.MessageId}>", submission.MessageId));

        server.PublishSentReceipt(server.Submissions[1]);
        var verified = await reopened.CheckSubmissionAsync(queued.Id, MailLoopbackServer.Credential);
        Assert.True(verified.Status == MailOutboxStatus.Sent, string.Join(", ", server.Commands));
        Assert.NotNull(verified.AcceptedAt);
        Assert.Equal(2, server.Submissions.Length);
    }

    [Fact]
    public async Task DelayedOutboxSurvivesRestartAndUntrustedTlsPreventsSubmission()
    {
        using var directory = new MailDirectory();
        await using var server = new MailLoopbackServer();
        var account = server.NewAccount();
        var workspace = server.Open(directory.Path);
        await workspace.AddAccountAsync(account);
        var draft = await CreateDraftAsync(workspace);
        using var source = new MemoryStream([1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => workspace.QueueDraftAsync(account.Id, draft.Id, draft.Revision,
            attachments: [new("../name.bin", source)]));
        var future = DateTimeOffset.UtcNow.AddHours(2);
        var queued = await workspace.QueueDraftAsync(account.Id, draft.Id, draft.Revision, future);
        var reopened = await MailSdk.OpenWorkspaceAsync(directory.Path);
        Assert.Equal(future, Assert.Single((await reopened.GetDeliverySnapshotAsync()).Outbox).DueAt);
        Assert.Null(await reopened.SubmitNextAsync(account.Id, MailLoopbackServer.Credential));
        await reopened.CancelOutboxAsync(queued.Id);
        var immediate = await reopened.QueueDraftAsync(account.Id, draft.Id, draft.Revision);
        Assert.NotEqual(queued.Id, immediate.Id);
        var failed = Assert.IsType<MailOutboxItem>(await reopened.SubmitNextAsync(account.Id, MailLoopbackServer.Credential));
        Assert.Equal(MailOutboxStatus.Rejected, failed.Status);
        Assert.Empty(server.Submissions);
    }

    [Fact]
    public async Task InboxReconcilesDeletionPaginatesAndRestartsAcrossUidValidityChanges()
    {
        using var directory = new MailDirectory();
        await using var server = new MailLoopbackServer();
        var account = server.NewAccount();
        var workspace = server.Open(directory.Path);
        await workspace.AddAccountAsync(account);
        var messages = Enumerable.Range(1, 33).Select(i => new MailLoopbackServer.InboxMessage((uint)i, Message(i), i == 1)).ToArray();
        server.LoadInbox(301, 34, messages);

        var first = await workspace.RefreshInboxAsync(account.Id, MailLoopbackServer.Credential);
        Assert.Equal(32, first.Downloaded);
        Assert.True(first.HasMore);
        var initial = await workspace.SearchAsync();
        var retained = Assert.Single(initial, message => message.Message.Subject == "Message 1");
        Assert.True(retained.Item.IsRead);
        Assert.Equal(account.Id, retained.Item.AccountId);
        await workspace.UpdateMessagesAsync([retained.Item.Id], folder: MailFolder.Archive, isFlagged: true);

        server.LoadInbox(301, 35, messages.Where(item => item.Uid != 3).Append(new(34, Message(34))));
        var reopened = server.Open(directory.Path);
        var resumed = await reopened.RefreshInboxAsync(account.Id, MailLoopbackServer.Credential);
        Assert.Equal(new MailInboxRefresh(2, 1, 0, false), resumed);
        Assert.Equal("Message 3", Assert.Single(await reopened.SearchAsync(new(Folder: MailFolder.Trash))).Message.Subject);
        Assert.Equal(new MailInboxRefresh(0, 0, 0, false),
            await reopened.RefreshInboxAsync(account.Id, MailLoopbackServer.Credential));

        server.LoadInbox(302, 103, [new(101, Message(1)), new(102, Message(35))]);
        var changed = await reopened.RefreshInboxAsync(account.Id, MailLoopbackServer.Credential);
        Assert.Equal(new MailInboxRefresh(1, 0, 0, false), changed);
        var archived = Assert.Single(await reopened.SearchAsync(new(Folder: MailFolder.Archive)));
        Assert.Equal(retained.Item.Id, archived.Item.Id);
        Assert.True(archived.Item.IsFlagged);
        Assert.Equal(new MailInboxRefresh(0, 0, 0, false),
            await reopened.RefreshInboxAsync(account.Id, MailLoopbackServer.Credential));

        var secondAccount = server.NewAccount("another@example.test");
        await reopened.AddAccountAsync(secondAccount);
        Assert.Equal(2, (await reopened.RefreshInboxAsync(secondAccount.Id, MailLoopbackServer.Credential)).Downloaded);
        var others = await reopened.SearchAsync(new(Subject: "Message 1"));
        Assert.Equal(2, others.Select(item => item.Item.AccountId).Distinct().Count());
        Assert.Single(await reopened.SearchAsync(new(Subject: "Message 1") { AccountId = secondAccount.Id }));
        Assert.Single(await reopened.GetThreadAsync(retained.Item.Id));
    }

    private static async Task<MailDraft> CreateDraftAsync(MailWorkspaceSession workspace)
    {
        var draft = await workspace.CreateDraftAsync();
        return await workspace.SaveDraftAsync(draft with
        {
            Subject = "季度计划", To = "to@example.test", Bcc = "bcc@example.test", Body = "已附上预算说明。"
        });
    }

    private static byte[] Message(int number) => Encoding.UTF8.GetBytes(
        $"From: source@example.test\r\nTo: local@example.test\r\nSubject: Message {number}\r\n" +
        $"Date: Tue, 01 Dec 2026 09:15:00 +0000\r\nMessage-ID: <{number}@example.test>\r\n\r\nMailbox fixture {number}.\r\n");

    private sealed class MailDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "works-mail-delivery-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
