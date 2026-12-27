using System.Text;
using Jalium.Works.Mail;

namespace Jalium.Works.Tests;

public sealed class MailRuleTests
{
    private static byte[] Eml(string extra = "", string subject = "Budget") => Encoding.UTF8.GetBytes(
        $"From: Li <li@example.test>\r\nTo: local@example.test\r\nCc: team@example.test\r\nSubject: {subject}\r\n" +
        "Message-ID: <plan@example.test>\r\n" + extra + "\r\nAnnual plan\r\n");

    private static readonly MailAccount Account = new(Guid.NewGuid(), "Local", "local@example.test", "local",
        new("imap.example.test", 993), new("smtp.example.test", 465));

    private static MailRule Rule(string name, MailRuleCondition match, MailRuleActions action, bool stop = true) =>
        new(Guid.NewGuid(), name, MailRuleScope.Client, match, action, StopProcessing: stop);
    private static MailRule Away() => new(Guid.NewGuid(), "外出", MailRuleScope.Server, new(), new(Vacation: "外出中"), Account.Id);

    [Fact]
    public async Task NewMailUsesOrderHistoricalReceiptsAndExplicitReapplication()
    {
        using var folder = new Folder();
        var mailbox = await MailSdk.OpenWorkspaceAsync(folder.Path);
        var first = Rule("收件人", new(Recipient: "TEAM@example.test"), new(Flag: true, Category: "预算"), false);
        var second = Rule("指定主题", new(Sender: "LI@example.test", SubjectContains: "Bud", BodyContains: "plan", HasAttachment: false),
            new(MailFolder.Archive, MarkRead: true, Category: "预算"));
        var third = Rule("未命中", new(), new(MailFolder.Junk, Flag: false));
        var disabled = Rule("关闭", new(), new(MailFolder.Trash)) with { Enabled = false };
        var saved = await mailbox.SaveRulesAsync([disabled, first, second, third], 0);
        var received = await mailbox.ImportEmlAsync(new MemoryStream(Eml()));
        var item = received.Item;
        Assert.Equal(MailFolder.Archive, item.Folder);
        Assert.True(item.IsFlagged && item.IsRead);
        Assert.Equal("预算", Assert.Single(item.Categories));
        var before = await mailbox.SnapshotAsync();
        var simulated = await mailbox.PreviewRulesAsync(item.Id);
        Assert.Equal(new[] { MailRuleOutcome.Disabled, MailRuleOutcome.Matched, MailRuleOutcome.Matched, MailRuleOutcome.Stopped },
            simulated.Decisions.Select(d => d.Outcome));
        Assert.Equal(before.Revision, (await mailbox.SnapshotAsync()).Revision);
        var reopened = await MailSdk.OpenWorkspaceAsync(folder.Path);
        var reordering = await reopened.SaveRulesAsync([third, second, first], saved.Revision);
        await Assert.ThrowsAsync<MailRevisionException>(() => mailbox.SaveRulesAsync([], saved.Revision));
        await Assert.ThrowsAsync<MailRevisionException>(() => mailbox.ApplyClientRulesAsync(item.Id, saved.Revision));
        await Assert.ThrowsAsync<MailRevisionException>(() => mailbox.ApplyClientRulesAsync(item.Id, reordering.Revision, before.Revision));
        var same = await reopened.ImportEmlAsync(new MemoryStream(Eml()));
        Assert.Equal(MailFolder.Archive, same.Item.Folder);
        var log = await reopened.GetRuleReceiptAsync(item.Id);
        Assert.Equal(new[] { first.Id, second.Id }, log!.Matches.Select(r => r.RuleId));
        var applied = await reopened.ApplyClientRulesAsync(item.Id, reordering.Revision);
        Assert.Equal(MailFolder.Junk, applied.After.Folder);
        Assert.False(applied.After.IsFlagged);
        Assert.Equal(third.Id, Assert.Single((await reopened.GetRuleReceiptAsync(item.Id))!.Matches).RuleId);
        long appliedAt = (await reopened.SnapshotAsync()).Revision;
        await reopened.ApplyClientRulesAsync(item.Id, reordering.Revision);
        Assert.Equal(appliedAt, (await reopened.SnapshotAsync()).Revision);
        var file = await reopened.ImportEmlAsync(new MemoryStream(Eml(subject: "Other")), MailFolder.Archive);
        Assert.Equal(MailFolder.Archive, file.Item.Folder);
        Assert.Null(await reopened.GetRuleReceiptAsync(file.Item.Id));
    }

    [Fact]
    public async Task ImapRunsOnlyClientRulesOnNewAccountMailAndPreservesManualChangesAfterUidReset()
    {
        using var folder = new Folder();
        await using var server = new MailLoopbackServer();
        var session = server.Open(folder.Path);
        var account = await session.AddAccountAsync(server.NewAccount());
        var client = Rule("账单", new(Sender: "li@example.test"), new(MailFolder.Archive, Flag: true)) with { AccountId = account.Id };
        var remote = Away() with { AccountId = account.Id, Actions = new(MailFolder.Junk, Vacation: "外出中") };
        await session.SaveRulesAsync([remote, client], 0);
        server.LoadInbox(33, 2, [new(1, Eml())]);
        var sync = await session.RefreshInboxAsync(account.Id, MailLoopbackServer.Credential);
        Assert.Equal(1, sync.Downloaded);
        var item = Assert.Single((await session.SnapshotAsync()).Messages);
        Assert.Equal(MailFolder.Archive, item.Folder);
        Assert.True(item.IsFlagged);
        Assert.Equal(client.Id, Assert.Single((await session.GetRuleReceiptAsync(item.Id))!.Matches).RuleId);
        await session.UpdateMessagesAsync([item.Id], folder: MailFolder.Inbox, isFlagged: false);
        server.LoadInbox(99, 8, [new(7, Eml())]);
        await session.RefreshInboxAsync(account.Id, MailLoopbackServer.Credential);
        var retained = Assert.Single((await session.SnapshotAsync()).Messages);
        Assert.Equal(MailFolder.Inbox, retained.Folder);
        Assert.False(retained.IsFlagged);
        Assert.Empty((await session.GetDeliverySnapshotAsync()).Outbox);
        Assert.Empty(server.Submissions);
        await session.RemoveAccountAsync(account.Id);
        Assert.Empty((await session.GetRulesAsync()).Rules);
        Assert.Single((await session.GetRuleReceiptAsync(item.Id))!.Matches);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("Auto-Submitted: auto-generated\r\n", false)]
    [InlineData("Return-Path: <>\r\n", false)]
    [InlineData("List-Id: My list <list.example.test>\r\n", false)]
    [InlineData("Precedence: bulk\r\n", false)]
    [InlineData("X-Auto-Response-Suppress: All\r\n", false)]
    public async Task ServerVacationNeverGeneratesClientMail(string extra, bool eligible)
    {
        using var folder = new Folder();
        var mailbox = await MailSdk.OpenWorkspaceAsync(folder.Path);
        await mailbox.AddAccountAsync(Account);
        await mailbox.SaveRulesAsync([Away()], 0);
        var entry = await mailbox.ImportEmlAsync(new MemoryStream(Eml(extra)));
        Assert.Null(await mailbox.GetRuleReceiptAsync(entry.Item.Id));
        var preview = await mailbox.PreviewRulesAsync(entry.Item.Id, MailRuleScope.Server, Account.Id);
        Assert.Equal(eligible, preview.VacationEligible);
        Assert.Empty((await mailbox.GetDeliverySnapshotAsync()).Outbox);
        Assert.Empty((await mailbox.SnapshotAsync()).Drafts);
    }

    [Fact]
    public async Task ServerPlanEscapesKeywordsAndVacationAndRejectsUnreviewedRevisionsBeforeNetwork()
    {
        using var folder = new Folder();
        var mailbox = await MailSdk.OpenWorkspaceAsync(folder.Path);
        await mailbox.AddAccountAsync(Account);
        var away = Away() with { Condition = new(SubjectContains: "团队\"; stop; \\"),
            Actions = new(MailFolder.Archive, MarkRead: true, Flag: false, Vacation: "第一行\n.\n..保留\r\n请联系同事", ServerMailbox: "项目\"A") };
        await mailbox.SaveRulesAsync([Rule("本机", new(), new(Category: "项目")), away], 0);
        var plan = await mailbox.PrepareServerRulesAsync(Account.Id);
        Assert.Single((await mailbox.GetRulesAsync()).Rules, r => r.Scope == MailRuleScope.Server);
        Assert.Equal(new[] { "fileinto", "imap4flags", "vacation" }, plan.RequiredCapabilities);
        Assert.Contains("团队\\\"; stop; \\\\", plan.Script);
        Assert.Contains("fileinto \"项目\\\"A\";", plan.Script);
        Assert.Contains("addflag \"\\\\Seen\";", plan.Script);
        Assert.Contains("removeflag \"\\\\Flagged\";", plan.Script);
        Assert.Contains("\r\n第一行\r\n..\r\n...保留\r\n请联系同事\r\n.\r\n", plan.Script);
        Assert.Contains("Auto-Submitted", plan.Script);
        Assert.Contains("List-Id", plan.Script);
        await Assert.ThrowsAsync<InvalidDataException>(() => mailbox.PublishServerRulesAsync(plan with { Script = "keep;" }, "unused"));
        await mailbox.SaveRulesAsync([], plan.Revision);
        await Assert.ThrowsAsync<MailRevisionException>(() => mailbox.PublishServerRulesAsync(plan, "unused"));
        Assert.True((await mailbox.PrepareServerRulesAsync(Account.Id)).Deactivate);
        Assert.DoesNotContain("unused", await File.ReadAllTextAsync(Path.Combine(folder.Path, "mailbox.json")));
    }

    [Fact]
    public async Task InvalidRulesAreRejectedWithoutLosingTheExistingBook()
    {
        using var folder = new Folder();
        var mailbox = await MailSdk.OpenWorkspaceAsync(folder.Path);
        await mailbox.AddAccountAsync(Account);
        var first = Away();
        var current = await mailbox.SaveRulesAsync([first], 0);
        foreach (var invalid in new[]
        {
            first with { Condition = new(Sender: "bad") },
            first with { Condition = new(SubjectContains: "a\r\nb") },
            first with { Condition = new(HasAttachment: true) },
            first with { AccountId = Guid.NewGuid() },
            first with { Scope = MailRuleScope.Client },
            first with { Actions = new() },
            first with { Actions = new(MailFolder.Archive), StopProcessing = false },
            first with { Actions = new(Vacation: "test", RepeatDays: 0) }
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => mailbox.SaveRulesAsync([invalid], current.Revision));
        await Assert.ThrowsAsync<InvalidDataException>(() => mailbox.SaveRulesAsync([first, Away()], current.Revision));
        Assert.Equal(first, Assert.Single((await mailbox.GetRulesAsync()).Rules));
    }

    private sealed class Folder : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("works-rule-tests-");
        internal string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
