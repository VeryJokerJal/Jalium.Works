using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Mail;

public sealed partial class MailWorkspaceSession
{
    /// <summary>Fetches a bounded page of new Inbox messages and reconciles server deletions for this account.</summary>
    public async Task<MailInboxRefresh> RefreshInboxAsync(Guid accountId, string credential, CancellationToken cancellationToken = default)
    {
        ValidateCredential(credential);
        await using var connection = await AcquireSyncAsync(accountId, cancellationToken).ConfigureAwait(false);
        MailAccount account;
        MailInboxCursor? cursor;
        ImmutableArray<RemoteMailReference> known;
        await using (var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
            account = FindAccount(state, accountId);
            cursor = state.InboxCursors.FirstOrDefault(item => item.AccountId == accountId);
            known = state.Messages.Select(entry => entry.Remote).OfType<RemoteMailReference>()
                .Where(reference => reference.AccountId == accountId).ToImmutableArray();
        }
        var page = await _transport.ReadInboxAsync(account, credential, cursor, known, cancellationToken).ConfigureAwait(false);
        var received = new List<BufferedMail>();
        int skipped = page.Skipped;
        foreach (var mail in page.Messages)
        {
            var reference = new RemoteMailReference(accountId, page.Validity, mail.Uid);
            string id = MailMime.Identity(Encoding.ASCII.GetBytes(FormattableString.Invariant($"{accountId:N}:{page.Validity}:{mail.Uid}")));
            try
            {
                var message = await MailMime.InspectAsync(id, mail.Bytes, cancellationToken).ConfigureAwait(false);
                var item = new MailItem(id, MailFolder.Inbox, mail.IsRead, mail.IsFlagged, [], DateTimeOffset.UtcNow) { AccountId = accountId };
                received.Add(new(new(item, mail.Bytes.Length, MailMime.Identity(mail.Bytes), reference), mail.Bytes, message));
            }
            catch (InvalidDataException) { skipped++; }
        }

        await using var mailbox = await AcquireAsync(cancellationToken).ConfigureAwait(false);
        var current = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var messages = current.Messages.ToBuilder();
        var removed = page.Removed.ToHashSet();
        int removedCount = 0;
        for (int index = 0; index < messages.Count; index++)
        {
            var entry = messages[index];
            if (entry.Remote is not { } reference || reference.AccountId != accountId || reference.Validity != page.Validity ||
                !removed.Contains(reference.Uid)) continue;
            var item = entry.Item.Folder == MailFolder.Inbox ? entry.Item with { Folder = MailFolder.Trash } : entry.Item;
            messages[index] = entry with { Item = item, Remote = null };
            removedCount++;
        }

        var additions = new List<BufferedMail>();
        foreach (var mail in received)
        {
            var entry = mail.Entry;
            if (messages.Any(value => value.Remote == entry.Remote)) continue;

            // IMAP invalidates every UID on an epoch change. Reassociate exact cached content once.
            var prior = messages.FirstOrDefault(value => value.Remote is { } reference && reference.AccountId == accountId &&
                reference.Validity != page.Validity && value.Digest == entry.Digest);
            if (prior is not null)
            {
                messages[messages.IndexOf(prior)] = prior with { Remote = entry.Remote };
                continue;
            }
            if (messages.Any(value => value.Item.Id == entry.Item.Id)) continue;
            messages.Add(ProcessNewMessage(current, entry, mail.Message));
            additions.Add(mail);
        }
        if (messages.Count > MaximumMessages || messages.Sum(entry => (long)entry.Size) > MaximumStoredBytes)
            throw new InvalidDataException("收件箱缓存已满。请清理本地邮件后继续同步。");

        var next = new MailInboxCursor(accountId, page.Validity, page.LastUid);
        await ApplyInboxPageAsync(current, messages.ToImmutable(), next, additions, cancellationToken).ConfigureAwait(false);
        return new(additions.Count, removedCount, skipped, page.HasMore);
    }

    private async Task ApplyInboxPageAsync(MailStoreState state, ImmutableArray<MailStoreEntry> messages, MailInboxCursor cursor,
        List<BufferedMail> additions, CancellationToken token)
    {
        var previous = state.InboxCursors.FirstOrDefault(item => item.AccountId == cursor.AccountId);
        if (previous == cursor && messages.SequenceEqual(state.Messages)) return;
        var written = new List<string>(additions.Count);
        try
        {
            foreach (var mail in additions)
            {
                string path = MessagePath(mail.Entry.Item.Id);
                await MailLocalFiles.WriteAtomicAsync(path, (stream, ct) => stream.WriteAsync(mail.Bytes.AsMemory(), ct).AsTask(),
                    token).ConfigureAwait(false);
                written.Add(path);
            }
            await WriteAsync(state with
            {
                Revision = Next(state.Revision), Messages = messages,
                InboxCursors = previous is null ? state.InboxCursors.Add(cursor) : state.InboxCursors.Replace(previous, cursor)
            }, token).ConfigureAwait(false);
        }
        catch
        {
            foreach (string path in written) File.Delete(path);
            throw;
        }
        foreach (var mail in additions) Remember(mail.Entry.Item.Id, mail.Message);
    }

    private sealed record BufferedMail(MailStoreEntry Entry, byte[] Bytes, MailMessage Message);
}
