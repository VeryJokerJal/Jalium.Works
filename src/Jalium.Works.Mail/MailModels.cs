using System.Collections.Immutable;

namespace Jalium.Works.Mail;

public enum MailFolder { Inbox, Archive, Junk, Trash }

public sealed record MailAddress(string Name, string Address);
public sealed record MailHeader(string Name, string Value);

/// <summary>A local MIME part reference. Index is stable for the original EML.</summary>
public sealed record MailAttachment(int Index, string Name, string MediaType, string? ContentId, bool IsInline);

public sealed record MailMessage(string Id, string Subject, ImmutableArray<MailAddress> From, ImmutableArray<MailAddress> To,
    ImmutableArray<MailAddress> Cc, DateTimeOffset? Date, string? MessageId, string? InReplyTo, ImmutableArray<string> References,
    ImmutableArray<MailHeader> Headers, string Body, bool FromHtml, ImmutableArray<MailAttachment> Attachments,
    ImmutableArray<string> Notices)
{
    /// <summary>Outer MIME wrapper only. This flag never implies a verified signature or an accessible key.</summary>
    public MailSmimeKind Smime { get; init; }
}

public sealed record MailItem(string Id, MailFolder Folder, bool IsRead, bool IsFlagged, ImmutableArray<string> Categories,
    DateTimeOffset ImportedAt)
{
    public Guid? AccountId { get; init; }
}

public sealed record MailConversationItem(MailItem Item, MailMessage Message);

public sealed record MailSearchQuery(string? Text = null, string? Sender = null, string? Subject = null,
    DateTimeOffset? From = null, DateTimeOffset? Through = null, string? Attachment = null, MailFolder? Folder = null)
{
    public Guid? AccountId { get; init; }
}

/// <summary>An independently revisioned local plain-text draft.</summary>
public sealed record MailDraft(Guid Id, long Revision, DateTimeOffset ModifiedAt, string From = "", string To = "", string Cc = "",
    string Bcc = "", string Subject = "", string Body = "");

public sealed record MailWorkspaceSnapshot(long Revision, ImmutableArray<MailItem> Messages, ImmutableArray<MailDraft> Drafts);

public sealed class MailRevisionException(long expected, long actual) : InvalidOperationException($"版本已变化。预期 {expected}，当前 {actual}。")
{
    public long Expected { get; } = expected;
    public long Actual { get; } = actual;
}
