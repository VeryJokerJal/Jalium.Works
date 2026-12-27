using System.Collections.Immutable;
using MimeKit;

namespace Jalium.Works.Mail;

public enum MailRuleScope { Client, Server }
public enum MailRuleOutcome { Disabled, DifferentAccount, NoMatch, Matched, Stopped }

/// <summary>Nonempty conditions are ANDed. Addresses match individual mailboxes, not display names or substrings.</summary>
public sealed record MailRuleCondition(string Sender = "", string SubjectContains = "", string Recipient = "",
    string BodyContains = "", bool? HasAttachment = null);

/// <summary>Vacation is a server-only action. RepeatDays is the minimum interval for the same correspondent.</summary>
public sealed record MailRuleActions(MailFolder? MoveTo = null, bool? MarkRead = null, bool? Flag = null,
    string Category = "", string Vacation = "", int RepeatDays = 7, string ServerMailbox = "");

public sealed record MailRule(Guid Id, string Name, MailRuleScope Scope, MailRuleCondition Condition, MailRuleActions Actions,
    Guid? AccountId = null, bool Enabled = true, bool StopProcessing = true);

public sealed record MailRuleDeployment(Guid AccountId, string? ActiveScript, string Digest, DateTimeOffset ConfirmedAt);

/// <summary>Revision is independent from inbox synchronization and draft autosaves.</summary>
public sealed record MailRuleBook(long Revision, ImmutableArray<MailRule> Rules, ImmutableArray<MailRuleDeployment> Deployments);

public sealed record MailRuleDecision(Guid RuleId, string Name, MailRuleOutcome Outcome, string Explanation);
public sealed record MailRulePreview(MailRuleScope Scope, MailItem Before, MailItem After,
    ImmutableArray<MailRuleDecision> Decisions, bool VacationEligible);

/// <summary>Historical client matches. An edited rule does not rewrite old delivery evidence.</summary>
public sealed record MailRuleReceipt(long RuleRevision, DateTimeOffset AppliedAt, ImmutableArray<MailRuleDecision> Matches);

internal static class MailRules
{
    internal const int MaximumRules = 64;

    internal static void Validate(ImmutableArray<MailRule> rules, ImmutableArray<MailAccount> accounts)
    {
        if (rules.IsDefault || rules.Length > MaximumRules) throw new InvalidDataException("最多可保存 64 条邮件规则。");
        var ids = new HashSet<Guid>();
        var vacations = new HashSet<Guid>();
        foreach (var rule in rules)
        {
            if (rule is null || rule.Id == Guid.Empty || !ids.Add(rule.Id) || !Enum.IsDefined(rule.Scope) ||
                rule.Condition is not { } match || rule.Actions is not { } action ||
                !Field(rule.Name, 80, required: true) || rule.AccountId is { } id && !accounts.Any(a => a.Id == id))
                throw new InvalidDataException("请检查规则名称、标识和关联邮箱。");
            if (!Field(match.SubjectContains, 256) || !Field(match.BodyContains, 512) || !Mailbox(match.Sender) || !Mailbox(match.Recipient))
                throw new InvalidDataException("请输入单个完整的收发件地址，关键词不能含控制字符。");
            if (!Field(action.Category, 40) || !Field(action.ServerMailbox, 180) ||
                action.MoveTo.HasValue && !Enum.IsDefined(action.MoveTo.Value) ||
                action.Vacation is null or { Length: > 2048 } || action.RepeatDays is < 1 or > 30 ||
                action.Vacation.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) ||
                action.Vacation.Length != 0 && string.IsNullOrWhiteSpace(action.Vacation))
                throw new InvalidDataException("请检查文件夹、分类、自动回复内容和重复间隔。");
            if (action.MoveTo is null && action.MarkRead is null && action.Flag is null &&
                action.Category.Length == 0 && action.Vacation.Length == 0)
                throw new InvalidDataException("请至少选择一项规则操作。");
            if (rule.Scope == MailRuleScope.Client)
            {
                if (action.Vacation.Length != 0 || action.ServerMailbox.Length != 0)
                    throw new InvalidDataException("自动回复与服务器文件夹需要服务器规则。");
                continue;
            }
            if (rule.AccountId is not { } account) throw new InvalidDataException("服务器规则需要指定邮箱。");
            if (match.BodyContains.Length != 0 || match.HasAttachment.HasValue || action.Category.Length != 0)
                throw new InvalidDataException("正文、附件筛选和本地分类仅适用于本机规则。");
            if (action.MoveTo is not null && !rule.StopProcessing)
                throw new InvalidDataException("服务器移动邮件后请停止处理，以免一封邮件投递到多个文件夹。");
            if (action.MoveTo is null && action.ServerMailbox.Length != 0)
                throw new InvalidDataException("指定服务器文件夹前请先选择移动操作。");
            if (rule.Enabled && action.Vacation.Length != 0 && !vacations.Add(account))
                throw new InvalidDataException("同一邮箱只能启用一条自动回复规则。");
        }

        static bool Field(string? value, int limit, bool required = false) => value is not null && value.Length <= limit &&
            (!required || value.Length > 0) && value == value.Trim() && !value.Any(char.IsControl);
        static bool Mailbox(string? value) => Field(value, 320) && (value!.Length == 0 ||
            MailMime.IsDeliverableAddress(value) && MailboxAddress.TryParse(value, out var box) && box.Address == value);
    }

    internal static MailRulePreview Preview(ImmutableArray<MailRule> rules, MailConversationItem entry,
        MailRuleScope scope, MailAccount? account)
    {
        if (!Enum.IsDefined(scope)) throw new ArgumentOutOfRangeException(nameof(scope));
        if (scope == MailRuleScope.Server && account is null) throw new InvalidOperationException("请先选择服务器规则对应的邮箱。");
        var item = entry.Item;
        var decisions = ImmutableArray.CreateBuilder<MailRuleDecision>();
        bool stopped = false, vacation = false;
        foreach (var rule in rules)
        {
            if (rule.Scope != scope) continue;
            if (!rule.Enabled) { Record(MailRuleOutcome.Disabled, "规则已停用"); continue; }
            if (rule.AccountId is { } id && (account?.Id ?? item.AccountId) != id)
            { Record(MailRuleOutcome.DifferentAccount, "不属于当前邮箱"); continue; }
            if (stopped) { Record(MailRuleOutcome.Stopped, "前序规则已停止处理"); continue; }
            if (Mismatch(rule.Condition, entry.Message) is { } reason)
            { Record(MailRuleOutcome.NoMatch, reason); continue; }
            var action = rule.Actions;
            var effects = new List<string>();
            if (action.MarkRead is { } read) effects.Add(read ? "标为已读" : "标为未读");
            if (action.Flag is { } flag) effects.Add(flag ? "加星" : "取消星标");
            if (action.MoveTo is { } move) effects.Add("移至" + (scope == MailRuleScope.Server ? MailSieve.Mailbox(action) : FolderName(move)));
            var categories = item.Categories;
            if (action.Category.Length != 0 && !categories.Contains(action.Category, StringComparer.OrdinalIgnoreCase))
            {
                if (categories.Length >= 12) effects.Add("分类已满，跳过新增分类");
                else { categories = categories.Add(action.Category); effects.Add("分类为" + action.Category); }
            }
            if (action.Vacation.Length != 0)
            {
                var blocked = VacationBlock(entry.Message, account!);
                vacation = blocked is null;
                effects.Add(blocked ?? $"自动回复候选，{action.RepeatDays} 天内去重由服务器判定");
            }
            item = item with { IsFlagged = action.Flag ?? item.IsFlagged, IsRead = action.MarkRead ?? item.IsRead,
                Folder = action.MoveTo ?? item.Folder, Categories = categories };
            stopped = rule.StopProcessing;
            if (effects.Count == 0) effects.Add("无需更改");
            if (stopped) effects.Add("停止处理");
            Record(MailRuleOutcome.Matched, Describe(rule.Condition) + " → " + string.Join("、", effects));

            void Record(MailRuleOutcome outcome, string explanation) =>
                decisions.Add(new(rule.Id, rule.Name, outcome, explanation));
        }
        return new(scope, entry.Item, item, decisions.ToImmutable(), vacation);
    }

    private static string? Mismatch(MailRuleCondition condition, MailMessage mail)
    {
        if (condition.Sender.Length != 0 && !HasAddress(mail.From, condition.Sender)) return "发件人不符";
        if (condition.Recipient.Length != 0 && !HasAddress(mail.To, condition.Recipient) &&
            !HasAddress(mail.Cc, condition.Recipient)) return "收件人和抄送人均不符";
        if (condition.SubjectContains.Length != 0 && !mail.Subject.Contains(condition.SubjectContains, StringComparison.OrdinalIgnoreCase))
            return "主题未包含关键词";
        if (condition.BodyContains.Length != 0 && !mail.Body.Contains(condition.BodyContains, StringComparison.OrdinalIgnoreCase))
            return "可见正文未包含关键词";
        if (condition.HasAttachment is { } required && required != mail.Attachments.Any(a => !a.IsInline))
            return required ? "没有附件" : "包含附件";
        return null;
    }

    internal static string Describe(MailRuleCondition condition)
    {
        var parts = new List<string>();
        if (condition.Sender.Length != 0) parts.Add("发件人");
        if (condition.Recipient.Length != 0) parts.Add("收件人");
        if (condition.SubjectContains.Length != 0) parts.Add("主题");
        if (condition.BodyContains.Length != 0) parts.Add("正文");
        if (condition.HasAttachment is { } required) parts.Add(required ? "有附件" : "无附件");
        return parts.Count == 0 ? "所有新邮件" : string.Join("、", parts) + "相符";
    }

    private static bool HasAddress(ImmutableArray<MailAddress> addresses, string address) =>
        addresses.Any(box => string.Equals(box.Address, address, StringComparison.OrdinalIgnoreCase));

    private static string? VacationBlock(MailMessage message, MailAccount account)
    {
        if (!HasAddress(message.To, account.Address) && !HasAddress(message.Cc, account.Address)) return "未直接收件，不自动回复";
        if (HasAddress(message.From, account.Address)) return "本人来信，不自动回复";
        if (message.Headers.Any(h => MailSieve.SuppressedHeaders.Contains(h.Name, StringComparer.OrdinalIgnoreCase) ||
            h.Name.Equals("Return-Path", StringComparison.OrdinalIgnoreCase) && h.Value.Trim() == "<>" ||
            h.Name.Equals("Auto-Submitted", StringComparison.OrdinalIgnoreCase) && !h.Value.Trim().Equals("no", StringComparison.OrdinalIgnoreCase) ||
            h.Name.Equals("Precedence", StringComparison.OrdinalIgnoreCase) && MailSieve.SuppressedPrecedence.Contains(h.Value.Trim(), StringComparer.OrdinalIgnoreCase)))
            return "系统、群发或列表邮件，不自动回复";
        return null;
    }

    internal static string FolderName(MailFolder folder) => folder switch
    {
        MailFolder.Inbox => "收件箱", MailFolder.Archive => "归档", MailFolder.Junk => "垃圾邮件", _ => "回收站"
    };
}
