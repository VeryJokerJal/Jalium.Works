using System.Collections.Immutable;
using System.Text;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspace
{
    private sealed partial class RuleTools
    {
        public string[] AccountNames => ["所有本地收件箱", .. _accounts.Select(a => a.Address)];
        public string[] DayChoices { get; } = [.. Enumerable.Range(1, 30).Select(i => $"{i} 天")];
        public string Name { get => _draft?.Name ?? ""; set => Edit(r => r with { Name = value }); }
        public string Sender { get => _draft?.Condition.Sender ?? ""; set => Condition(c => c with { Sender = value }); }
        public string Recipient { get => _draft?.Condition.Recipient ?? ""; set => Condition(c => c with { Recipient = value }); }
        public string Subject { get => _draft?.Condition.SubjectContains ?? ""; set => Condition(c => c with { SubjectContains = value }); }
        public string Body { get => _draft?.Condition.BodyContains ?? ""; set => Condition(c => c with { BodyContains = value }); }
        public string Category { get => _draft?.Actions.Category ?? ""; set => Actions(a => a with { Category = value }); }
        public string Folder { get => _draft?.Actions.ServerMailbox ?? ""; set => Actions(a => a with { ServerMailbox = value }); }
        public string Reply { get => _draft?.Actions.Vacation ?? ""; set => Actions(a => a with { Vacation = value }); }
        public bool Enabled { get => _draft?.Enabled ?? true; set => Edit(r => r with { Enabled = value }); }
        public bool Stop { get => _draft?.StopProcessing ?? true; set => Edit(r => r with { StopProcessing = value }); }
        public int AccountIndex
        {
            get => _draft?.AccountId is { } id ? Array.FindIndex(_accounts.ToArray(), account => account.Id == id) + 1 : 0;
            set
            {
                if (!_server && value >= 0 && value <= _accounts.Length)
                    Edit(r => r with { AccountId = value == 0 ? null : _accounts[value - 1].Id });
            }
        }
        public int AttachmentIndex
        {
            get => Choice(_draft?.Condition.HasAttachment);
            set { if (value >= 0) Condition(c => c with { HasAttachment = FlagValue(value) }); }
        }
        public int ReadIndex
        {
            get => Choice(_draft?.Actions.MarkRead);
            set { if (value >= 0) Actions(a => a with { MarkRead = FlagValue(value) }); }
        }
        public int FlagIndex
        {
            get => Choice(_draft?.Actions.Flag);
            set { if (value >= 0) Actions(a => a with { Flag = FlagValue(value) }); }
        }
        public int MoveIndex
        {
            get => _draft?.Actions.MoveTo is { } destination ? (int)destination + 1 : 0;
            set
            {
                if (value is < 0 or > 4) return;
                Actions(a => a with { MoveTo = value == 0 ? null : (MailFolder)(value - 1), ServerMailbox = value == 0 ? "" : a.ServerMailbox });
                if (_server && value > 0) { Stop = true; Notify(nameof(Stop)); }
                Notify(nameof(Folder));
            }
        }
        public int DayIndex
        {
            get => (_draft?.Actions.RepeatDays ?? 7) - 1;
            set { if (value is >= 0 and < 30) Actions(a => a with { RepeatDays = value + 1 }); }
        }

        private static int Choice(bool? value) => value switch { true => 1, false => 2, _ => 0 };
        private static bool? FlagValue(int value) => value switch { 1 => true, 2 => false, _ => null };
        private void Condition(Func<MailRuleCondition, MailRuleCondition> change) => Edit(rule => rule with { Condition = change(rule.Condition) });
        private void Actions(Func<MailRuleActions, MailRuleActions> change) => Edit(rule => rule with { Actions = change(rule.Actions) });
        private void Edit(Func<MailRule, MailRule> change)
        {
            if (_refreshing || !CanEdit || !_open) return;
            var next = change(_draft!);
            if (next == _draft) return;
            _draft = next;
            Preview = "";
            _notice = "";
            Notify(nameof(NoticeVisibility));
            Notify(nameof(DeliveryState));
            foreach (var cmd in new[] { Save, MoveUp, MoveDown, Apply, Publish, Export }) cmd.Requery();
        }

        private void Load(MailRule? selected, bool detail, bool create = false)
        {
            _refreshing = true;
            try
            {
                _draft = selected;
                _original = create ? null : selected;
                _details = detail;
                Preview = "";
                Rows.Clear();
                foreach (var item in Visible)
                {
                    var effect = item.Actions;
                    string action = effect.MoveTo is { } move ? MailRules.FolderName(move) : effect.Vacation.Length > 0 ? "自动回复" :
                        effect.Category.Length > 0 ? effect.Category : effect.Flag is { } flag ? (flag ? "加星" : "取消星标") :
                        effect.MarkRead == true ? "标为已读" : "标为未读";
                    Rows.Add(new((Rows.Count + 1).ToString("00"), item.Name, MailRules.Describe(item.Condition) + " → " + action,
                        item.Id == selected?.Id, item.Enabled, Command(() => ChooseAsync(item))));
                }
                foreach (string property in new[] { nameof(Name), nameof(Sender), nameof(Recipient), nameof(Subject), nameof(Body),
                    nameof(Category), nameof(Folder), nameof(Reply), nameof(Enabled), nameof(Stop), nameof(AccountNames), nameof(AccountIndex),
                    nameof(AttachmentIndex), nameof(ReadIndex), nameof(FlagIndex), nameof(MoveIndex), nameof(DayIndex) }) Notify(property);
                RefreshState();
                if (_owner.GetTemplateChild("PART_RuleScroll") is ScrollViewer scroll) scroll.ScrollToVerticalOffset(0);
            }
            finally { _refreshing = false; }
        }

        private async Task<bool> MayLeaveAsync() => !Dirty || await _owner.ConfirmDeliveryActionAsync(
            "放弃这次编辑", "尚未保存的规则内容将丢失。", "放弃编辑");

        private async Task GoBackAsync()
        {
            if (!await MayLeaveAsync()) return;
            if (_narrow && _details)
            {
                Load(_original ?? Visible.FirstOrDefault(), false);
                _owner.FocusRulePart("NewRule");
                return;
            }
            if (_return is not null) await _return();
            _open = false;
            _draft = _original = null;
            _sample = null;
            _return = null;
            Rows.Clear();
            Preview = "";
        }

        private async Task SwitchAsync(bool server)
        {
            if (server == _server || !await MayLeaveAsync()) return;
            _server = server;
            Load(Visible.FirstOrDefault(), false);
            if (!_server) Preview = _history;
        }

        private async Task ChooseAsync(MailRule rule)
        {
            if (!await MayLeaveAsync()) return;
            Load(rule, true);
            _owner.FocusRulePart("RuleName");
        }

        private async Task CreateAsync(bool vacation)
        {
            if (!await MayLeaveAsync()) return;
            if (vacation && Visible.FirstOrDefault(r => r.Actions.Vacation.Length > 0) is { } existing)
            {
                Load(existing, true);
                _owner.FocusRulePart("RuleReply");
                return;
            }
            var draft = new MailRule(Guid.NewGuid(), vacation ? "外出自动回复" : "", Scope, new(),
                vacation ? new() : new(MarkRead: true), _server ? _account?.Id : null);
            Load(draft, true, create: true);
            _owner.FocusRulePart(vacation ? "RuleReply" : "RuleName");
        }

        private Task DiscardAsync()
        {
            Load(_original ?? Visible.FirstOrDefault(), !_narrow);
            _owner.FocusRulePart(_narrow ? "NewRule" : "RuleName");
            return Task.CompletedTask;
        }

        private ImmutableArray<MailRule> WithDraft()
        {
            if (_draft is not { } rule || !Dirty) return _book.Rules;
            var match = rule.Condition;
            rule = rule with
            {
                Name = rule.Name.Trim(),
                Condition = match with { Sender = match.Sender.Trim(), Recipient = match.Recipient.Trim(),
                    SubjectContains = match.SubjectContains.Trim(), BodyContains = match.BodyContains.Trim() },
                Actions = rule.Actions with { Category = rule.Actions.Category.Trim(), ServerMailbox = rule.Actions.ServerMailbox.Trim() }
            };
            var next = Index < 0 ? _book.Rules.Add(rule) : _book.Rules.SetItem(Index, rule);
            MailRules.Validate(next, _accounts);
            return next;
        }

        private async Task SaveAsync()
        {
            var next = WithDraft();
            var value = next.Single(r => r.Id == _draft?.Id);
            if (value.Enabled && value.Condition == new MailRuleCondition() && (!_server || value.Actions.MoveTo.HasValue) &&
                !await _owner.ConfirmDeliveryActionAsync("对所有新邮件执行", "这条规则没有筛选条件，所选范围内的所有新邮件都会受影响。", "仍然保存")) return;
            _book = await Session.SaveRulesAsync(next, _book.Revision, Token);
            Load(value, true);
            _notice = _server ? "草案已保存，发布后才会在服务器上生效。" : "已保存。下次收到新邮件时按顺序执行。";
        }

        private async Task DeleteAsync()
        {
            if (_original is not { } current || !await _owner.ConfirmDeliveryActionAsync("删除规则",
                _server ? $"从草案移除「{current.Name}」。发布前服务器继续使用原规则。" :
                    $"删除「{current.Name}」不会还原已经整理的邮件。", "删除")) return;
            _book = await Session.SaveRulesAsync(_book.Rules.Remove(current), _book.Revision, Token);
            Load(Visible.FirstOrDefault(), false);
            _notice = _server ? "已从草案移除，请发布变更。" : "已删除规则。";
        }

        private int Adjacent(int offset)
        {
            if (Index < 0) return -1;
            for (int i = Index + offset; i >= 0 && i < _book.Rules.Length; i += offset)
                if (_book.Rules[i].Scope == Scope && (!_server || _book.Rules[i].AccountId == _account?.Id)) return i;
            return -1;
        }

        private async Task MoveAsync(int offset)
        {
            int i = Index, j = Adjacent(offset);
            if (i < 0 || j < 0 || Dirty) return;
            var rules = _book.Rules.SetItem(i, _book.Rules[j]).SetItem(j, _book.Rules[i]);
            _book = await Session.SaveRulesAsync(rules, _book.Revision, Token);
            Load(_original, true);
            _notice = _server ? "已更改草案顺序，请发布变更。" : "已更新执行顺序。";
        }

        private async Task ReloadAsync()
        {
            if (!await MayLeaveAsync()) return;
            _book = await Session.GetRulesAsync(Token);
            _accounts = (await Session.GetDeliverySnapshotAsync(Token)).Accounts;
            _account = _accounts.FirstOrDefault(item => item.Id == _account?.Id) ?? _accounts.FirstOrDefault();
            Load(Visible.FirstOrDefault(item => item.Id == _draft?.Id) ?? Visible.FirstOrDefault(), false);
            _notice = "已加载保存的规则。";
        }

        private Task TestAsync()
        {
            if (_sample is null) return Task.CompletedTask;
            var result = MailRules.Preview(WithDraft(), _sample, Scope, _server ? _account : null);
            ShowResult((_server ? "服务器模拟 · 未发送邮件" : "本机模拟 · 未修改邮件") + "\n" + Explain(result));
            return Task.CompletedTask;
        }

        private void ShowResult(string details)
        {
            Preview = details;
            _ = _owner.Dispatcher.BeginInvoke(() =>
            {
                if (!_owner._disposed && _open && Preview == details &&
                    _owner.GetTemplateChild("PART_RulePreview") is TextBlock label)
                {
                    _owner.UpdateLayout();
                    label.BringIntoView();
                }
            });
        }

        private static string Explain(MailRulePreview preview)
        {
            var rows = preview.Decisions.Where(item => item.Outcome != MailRuleOutcome.DifferentAccount)
                .Select(item => $"{item.Name}　{item.Explanation}");
            string details = string.Join("\n", rows);
            return details.Length == 0 ? "没有适用于此邮箱的规则。" : details;
        }

        private async Task ApplyAsync()
        {
            if (_sample is null) return;
            var revision = (await Session.SnapshotAsync(Token)).Revision;
            var preview = await Session.PreviewRulesAsync(_sample.Item.Id, cancellationToken: Token);
            if (!preview.Decisions.Any(item => item.Outcome == MailRuleOutcome.Matched))
            { ShowResult(Explain(preview)); return; }
            if (!await _owner.ConfirmDeliveryActionAsync("对当前邮件运行本机规则", Explain(preview), "应用到本封")) return;
            var result = await Session.ApplyClientRulesAsync(_sample.Item.Id, _book.Revision, revision, Token);
            _sample = _sample with { Item = result.After };
            _history = "已应用到本封\n" + Explain(result);
            ShowResult(_history);
        }

        private async Task<MailServerRulePlan> PlanAsync()
        {
            var plan = await Session.PrepareServerRulesAsync(_account!.Id, Token);
            if (plan.Revision != _book.Revision) throw new MailRevisionException(_book.Revision, plan.Revision);
            return plan;
        }

        private async Task ExportAsync()
        {
            var plan = await PlanAsync();
            if (await _owner.SaveFileAsync("导出 Sieve 规则", "inbox.sieve", "Sieve 规则|*.sieve",
                stream => stream.WriteAsync(Encoding.UTF8.GetBytes(plan.Script), Token).AsTask()))
                _notice = "已导出脚本，需在邮箱服务中启用。";
        }

        private async Task PublishAsync()
        {
            if (_account is not { } account) return;
            var plan = await PlanAsync();
            string description = plan.Deactivate ? "停用上次确认的 Works 脚本。" :
                $"发布 {plan.EnabledRules} 条规则。此前的 Works 版本将被替换。" +
                (Visible.Any(r => r.Enabled && r.Actions.Vacation.Length != 0) ? "服务器将按条件向来信者自动回复。" : "");
            if (!await _owner.ConfirmDeliveryActionAsync("确认服务器规则", $"{account.Address}\n{account.Incoming.Host} · ManageSieve 4190\n{description}",
                plan.Deactivate ? "停用规则" : "发布并启用")) return;
            if (await _owner.RequestCredentialAsync(account) is not { } credential) return;
            var result = await Session.PublishServerRulesAsync(plan, credential, Token);
            _book = await Session.GetRulesAsync(Token);
            _notice = result.ActiveScript is null ? "已确认服务器规则停用。" : "服务器已确认启用，关闭应用后规则继续执行。";
        }
    }
}
