using System.Collections.Immutable;

namespace Jalium.Works.Mail;

public enum MailTransportSecurity { Tls, StartTls }
public enum MailAuthentication { Password, OAuth2 }
public enum MailOutboxStatus { Queued, Sending, RetryScheduled, Sent, Rejected, DeliveryUnknown, Cancelled, Unconfirmed }

public sealed record MailServer(string Host, int Port, MailTransportSecurity Security = MailTransportSecurity.Tls);

/// <summary>Connection settings for a mailbox. Credentials are supplied separately.</summary>
public sealed record MailAccount(Guid Id, string DisplayName, string Address, string UserName, MailServer Incoming,
    MailServer Outgoing, MailAuthentication Authentication = MailAuthentication.Password);

/// <summary>An attachment supplied by the caller for the immutable queued message.</summary>
public sealed record MailAttachmentSource(string FileName, Stream Content);

public sealed record MailOutboxItem(Guid Id, Guid AccountId, Guid DraftId, long DraftRevision, string Subject,
    string MessageId, DateTimeOffset QueuedAt, DateTimeOffset DueAt, MailOutboxStatus Status, int Attempts,
    DateTimeOffset? AcceptedAt = null, string? StatusDetail = null)
{
    public MailProtection Protection { get; init; }
}

public sealed record MailDeliverySnapshot(long Revision, ImmutableArray<MailAccount> Accounts, ImmutableArray<MailOutboxItem> Outbox);

public sealed record MailInboxRefresh(int Downloaded, int RemovedOnServer, int Skipped, bool HasMore);

internal sealed record MailOutboxEntry(MailOutboxItem Item, int Size, string Digest);
internal sealed record MailInboxCursor(Guid AccountId, uint Validity, uint LastUid);
internal sealed record RemoteMailReference(Guid AccountId, uint Validity, uint Uid);
internal sealed record ReceivedMail(uint Uid, bool IsRead, bool IsFlagged, byte[] Bytes);
internal sealed record MailInboxPage(uint Validity, uint LastUid, ImmutableArray<ReceivedMail> Messages,
    ImmutableArray<uint> Removed, int Skipped, bool HasMore);
internal sealed record MailSubmissionResult(MailOutboxStatus Status, string? Detail = null);
