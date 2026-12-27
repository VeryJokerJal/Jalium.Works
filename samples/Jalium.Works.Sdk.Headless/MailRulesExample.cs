using System.Text;
using Jalium.Works.Mail;

internal static class MailRulesExample
{
    // No network operations or credentials. The server stage is a reviewable plan only.
    internal static async Task RunAsync(CancellationToken token)
    {
        var directory = Directory.CreateTempSubdirectory("works-mail-rules-");
        try
        {
            var session = await MailSdk.OpenWorkspaceAsync(directory.FullName, token);
            var account = await session.AddAccountAsync(new MailAccount(Guid.NewGuid(), "Local", "local@example.test",
                "local", new("imap.example.test", 993), new("smtp.example.test", 465)), token);
            var categorize = new MailRule(Guid.NewGuid(), "Budget", MailRuleScope.Client, new(SubjectContains: "budget"),
                new(Flag: true, Category: "Review"), StopProcessing: false);
            var file = new MailRule(Guid.NewGuid(), "Archive", MailRuleScope.Client, new(Sender: "team@example.test"),
                new(MailFolder.Archive));
            var away = new MailRule(Guid.NewGuid(), "Away", MailRuleScope.Server, new(),
                new(Vacation: "Out of office.\nPlease contact the team.", RepeatDays: 5), account.Id);
            var book = await session.SaveRulesAsync([categorize, file, away], 0, token);
            using var email = new MemoryStream(Encoding.UTF8.GetBytes(
                "From: team@example.test\r\nTo: local@example.test\r\nSubject: Annual budget\r\n\r\nDraft for review.\r\n"));
            var entry = await session.ImportEmlAsync(email, cancellationToken: token);
            var reopened = await MailSdk.OpenWorkspaceAsync(directory.FullName, token);
            var history = await reopened.GetRuleReceiptAsync(entry.Item.Id, token);
            var preview = await reopened.PreviewRulesAsync(entry.Item.Id, MailRuleScope.Server, account.Id, token);
            var plan = await reopened.PrepareServerRulesAsync(account.Id, token);
            if (entry.Item.Folder != MailFolder.Archive || !entry.Item.IsFlagged || entry.Item.Categories.Single() != "Review" ||
                history?.RuleRevision != book.Revision || !history.Matches.Select(m => m.RuleId).SequenceEqual([categorize.Id, file.Id]) ||
                !preview.VacationEligible || plan.EnabledRules != 1 || !plan.Script.Contains("vacation :days 5", StringComparison.Ordinal) ||
                !(await reopened.GetDeliverySnapshotAsync(token)).Outbox.IsEmpty || !(await reopened.GetRulesAsync(token)).Deployments.IsEmpty)
                throw new InvalidDataException("Mail rules did not retain their order or isolate the server plan.");
            Console.WriteLine("WORKS_MAIL_RULES_OK");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
