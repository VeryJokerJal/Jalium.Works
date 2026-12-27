using System.Collections.Immutable;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspaceSession
{
    public async Task<MailRuleBook> GetRulesAsync(CancellationToken cancellationToken = default)
    {
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        return RuleBook(await ReadAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Replaces the ordered local rule book. No server change occurs until explicitly published.</summary>
    public async Task<MailRuleBook> SaveRulesAsync(ImmutableArray<MailRule> rules, long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        await using var rulesLock = await AcquireRuleBookAsync(cancellationToken).ConfigureAwait(false);
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        CheckRevision(expectedRevision, state.RuleRevision);
        MailRules.Validate(rules, state.Accounts);
        if (state.Rules.SequenceEqual(rules)) return RuleBook(state);
        var updated = state with { Revision = Next(state.Revision), RuleRevision = Next(state.RuleRevision), Rules = rules };
        await WriteAsync(updated, cancellationToken).ConfigureAwait(false);
        return RuleBook(updated);
    }

    /// <summary>Simulates either stage without changing a message. Server results are predictions, not delivery receipts.</summary>
    public async Task<MailRulePreview> PreviewRulesAsync(string messageId, MailRuleScope scope = MailRuleScope.Client,
        Guid? serverAccountId = null, CancellationToken cancellationToken = default)
    {
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var entry = Find(state, messageId);
        var account = scope == MailRuleScope.Server
            ? FindAccount(state, serverAccountId ?? entry.Item.AccountId ?? Guid.Empty) : null;
        var message = await ParseStoredAsync(entry, cancellationToken).ConfigureAwait(false);
        return MailRules.Preview(state.Rules, new(entry.Item, message), scope, account);
    }

    public async Task<MailRuleReceipt?> GetRuleReceiptAsync(string messageId, CancellationToken cancellationToken = default)
    {
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        return Find(state, messageId).RuleReceipt;
    }

    /// <summary>Explicitly applies the client stage to a stored message, never a server vacation or a transport action.</summary>
    public async Task<MailRulePreview> ApplyClientRulesAsync(string messageId, long expectedRuleRevision,
        long? expectedMailboxRevision = null, CancellationToken cancellationToken = default)
    {
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        CheckRevision(expectedRuleRevision, state.RuleRevision);
        CheckRevision(expectedMailboxRevision, state.Revision);
        var entry = Find(state, messageId);
        var message = await ParseStoredAsync(entry, cancellationToken).ConfigureAwait(false);
        var preview = MailRules.Preview(state.Rules, new(entry.Item, message), MailRuleScope.Client, null);
        var updated = WithClientResult(entry, preview, state.RuleRevision);
        if (updated != entry)
            await WriteAsync(state with { Revision = Next(state.Revision), Messages = state.Messages.Replace(entry, updated) },
                cancellationToken).ConfigureAwait(false);
        return preview;
    }

    public async Task<MailServerRulePlan> PrepareServerRulesAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        return MailSieve.Compile(FindAccount(state, accountId), state.Rules, state.RuleRevision);
    }

    private static MailRuleBook RuleBook(MailStoreState state) => new(state.RuleRevision, state.Rules, state.Deployments);

    private static MailStoreEntry ProcessNewMessage(MailStoreState state, MailStoreEntry entry, MailMessage message)
    {
        if (entry.Item.Folder != MailFolder.Inbox || !state.Rules.Any(rule => rule.Enabled && rule.Scope == MailRuleScope.Client))
            return entry;
        var preview = MailRules.Preview(state.Rules, new(entry.Item, message), MailRuleScope.Client, null);
        return WithClientResult(entry, preview, state.RuleRevision);
    }

    private static MailStoreEntry WithClientResult(MailStoreEntry entry, MailRulePreview preview, long revision)
    {
        var matches = preview.Decisions.Where(item => item.Outcome == MailRuleOutcome.Matched).ToImmutableArray();
        if (matches.IsEmpty || entry.Item == preview.After && entry.RuleReceipt is { } receipt &&
            receipt.RuleRevision == revision && receipt.Matches.SequenceEqual(matches)) return entry;
        return entry with { Item = preview.After, RuleReceipt = new(revision, DateTimeOffset.UtcNow, matches) };
    }

    private static void ValidateRuleState(MailStoreState state)
    {
        if (state.RuleRevision < 0 || state.RuleRevision > state.Revision || state.Deployments.IsDefault ||
            state.Deployments.Length > MaximumAccounts) throw new InvalidDataException("邮箱规则版本无效。");
        MailRules.Validate(state.Rules, state.Accounts);
        var deployed = new HashSet<Guid>();
        foreach (var plan in state.Deployments)
        {
            if (plan is null || !deployed.Add(plan.AccountId) || !state.Accounts.Any(a => a.Id == plan.AccountId) ||
                !IsId(plan.Digest) || plan.ActiveScript is { } name && !MailSievePublisher.Owns(plan.AccountId, name))
                throw new InvalidDataException("服务器规则发布记录无效。");
        }
        foreach (var entry in state.Messages)
        {
            if (entry.RuleReceipt is not { } log) continue;
            if (log.RuleRevision < 0 || log.RuleRevision > state.RuleRevision || log.Matches.IsDefaultOrEmpty ||
                log.Matches.Length > MailRules.MaximumRules || log.Matches.Any(m => m is null || m.RuleId == Guid.Empty ||
                    m.Outcome != MailRuleOutcome.Matched || m.Name is not { Length: > 0 and <= 80 } ||
                    m.Explanation is not { Length: > 0 and <= 512 }))
                throw new InvalidDataException("历史邮件规则命中记录无效。");
        }
    }
}
