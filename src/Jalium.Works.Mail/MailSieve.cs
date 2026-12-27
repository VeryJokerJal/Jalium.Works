using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Mail;

/// <summary>A reviewable RFC 5228 program. An empty program means disable the last confirmed Works script.</summary>
public sealed record MailServerRulePlan(Guid AccountId, long Revision, int EnabledRules,
    ImmutableArray<string> RequiredCapabilities, string Script, string Digest)
{
    public bool Deactivate => EnabledRules == 0;
}

internal static class MailSieve
{
    internal static readonly string[] SuppressedHeaders = ["List-Id", "List-Post", "List-Help", "List-Unsubscribe",
        "List-Subscribe", "List-Owner", "List-Archive", "X-Auto-Response-Suppress", "X-Autoreply", "X-Autorespond"];
    internal static readonly string[] SuppressedPrecedence = ["bulk", "list", "junk"];

    internal static string Mailbox(MailRuleActions action) => action.ServerMailbox.Length != 0 ? action.ServerMailbox :
        action.MoveTo switch
        {
            MailFolder.Inbox => "INBOX", MailFolder.Archive => "Archive", MailFolder.Junk => "Junk",
            MailFolder.Trash => "Trash", _ => throw new InvalidOperationException("未指定服务器文件夹。")
        };

    internal static MailServerRulePlan Compile(MailAccount account, ImmutableArray<MailRule> rules, long revision)
    {
        var enabled = rules.Where(r => r.Scope == MailRuleScope.Server && r.AccountId == account.Id && r.Enabled).ToArray();
        var features = ImmutableArray.CreateBuilder<string>();
        if (enabled.Any(r => r.Actions.MoveTo.HasValue)) features.Add("fileinto");
        if (enabled.Any(r => r.Actions.MarkRead.HasValue || r.Actions.Flag.HasValue)) features.Add("imap4flags");
        if (enabled.Any(r => r.Actions.Vacation.Length != 0)) features.Add("vacation");

        var script = new StringBuilder();
        if (enabled.Length > 0)
        {
            script.Append("# Jalium Works ").Append(account.Id.ToString("N")).Append("\r\n");
            script.Append("require [").AppendJoin(", ", features.Select(Quote)).Append("];\r\n");
        }
        foreach (var rule in enabled)
        {
            var match = rule.Condition;
            var action = rule.Actions;
            var tests = new List<string>();
            if (match.Sender.Length != 0) tests.Add("address :is \"From\" " + Quote(match.Sender));
            if (match.Recipient.Length != 0) tests.Add("address :is [\"To\", \"Cc\"] " + Quote(match.Recipient));
            if (match.SubjectContains.Length != 0) tests.Add("header :contains \"Subject\" " + Quote(match.SubjectContains));
            string condition = tests.Count switch { 0 => "true", 1 => tests[0], _ => "allof (" + string.Join(", ", tests) + ")" };
            script.Append("\r\n# ").Append(rule.Id.ToString("N")).Append("\r\nif ").Append(condition).Append(" {\r\n");
            Flag(action.MarkRead, @"\Seen");
            Flag(action.Flag, @"\Flagged");
            if (action.Vacation.Length > 0)
            {
                // Keep flagging and filing independent from the more restrictive vacation tests.
                // RFC 5230 delegates envelope checks and duplicate suppression to the delivery agent.
                string address = Quote(account.Address);
                script.Append("  if allof (\r\n    address :is [\"To\", \"Cc\"] ").Append(address)
                    .Append(",\r\n    not address :is \"From\" ").Append(address)
                    .Append(",\r\n    not header :is \"Return-Path\" \"<>\"")
                    .Append(",\r\n    anyof (not exists \"Auto-Submitted\", header :is \"Auto-Submitted\" \"no\"),\r\n")
                    .Append("    not header :is \"Precedence\" [").AppendJoin(", ", SuppressedPrecedence.Select(Quote)).Append("],\r\n")
                    .Append("    not anyof (").AppendJoin(", ", SuppressedHeaders.Select(name => "exists " + Quote(name))).Append(")\r\n  ) {\r\n")
                    .Append("    vacation :days ").Append(action.RepeatDays.ToString(CultureInfo.InvariantCulture))
                    .Append(" :addresses [").Append(address).Append("] :handle \"works-").Append(rule.Id.ToString("N"))
                    .Append("\" text:\r\n");
                foreach (string line in action.Vacation.ReplaceLineEndings("\n").Split('\n'))
                {
                    if (line.StartsWith('.')) script.Append('.');
                    script.Append(line).Append("\r\n");
                }
                script.Append(".\r\n    ;\r\n  }\r\n");
            }
            if (action.MoveTo.HasValue) script.Append("  fileinto ").Append(Quote(Mailbox(action))).Append(";\r\n");
            if (rule.StopProcessing) script.Append("  stop;\r\n");
            script.Append("}\r\n");
        }
        string source = script.ToString();
        byte[] bytes = new UTF8Encoding(false, true).GetBytes(source);
        if (bytes.Length > 128 * 1024) throw new InvalidDataException("服务器规则超出 128 KB，请减少条件或缩短自动回复。");
        return new(account.Id, revision, enabled.Length, features.ToImmutable(), source, MailMime.Identity(bytes));

        void Flag(bool? value, string flag)
        {
            if (value.HasValue)
                script.Append(value.Value ? "  addflag " : "  removeflag ").Append(Quote(flag)).Append(";\r\n");
        }
    }

    internal static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
