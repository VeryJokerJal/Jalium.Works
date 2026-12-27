using System.Collections.Immutable;

namespace Jalium.Works.Mail;

/// <summary>Local limits for this session. Exchange and Microsoft Graph authorize each request independently.</summary>
[Flags]
public enum MailDelegationAccess
{
    None = 0, ReadInbox = 1, SendMail = 2, ReadCalendar = 4, CreateAppointment = 8
}

public sealed record DelegatedMail(string Id, string Subject, MailAddress? From, MailAddress? Sender,
    DateTimeOffset? ReceivedAt, bool IsRead, bool HasAttachments, string? Body = null, bool PreviewTruncated = false);

public sealed record DelegatedAppointment(string Id, string Subject, DateTimeOffset Start, DateTimeOffset End,
    bool AllDay, bool Private, bool Cancelled);

/// <summary>A page bound to the original mailbox and access scope. Dispose the session to disable further reads.</summary>
public sealed class DelegationPage<T>
{
    private readonly Func<CancellationToken, Task<DelegationPage<T>>>? _next;
    internal DelegationPage(ImmutableArray<T> items, Func<CancellationToken, Task<DelegationPage<T>>>? next)
    {
        Items = items;
        _next = next;
    }

    public ImmutableArray<T> Items { get; }
    public bool HasMore => _next is not null;
    public Task<DelegationPage<T>> NextAsync(CancellationToken cancellationToken = default) =>
        (_next ?? throw new InvalidOperationException("已经是最后一页。"))(cancellationToken);
}

public enum DelegationStatus { Accepted, Created, Rejected, Unknown }

/// <summary>Accepted means submitted for processing. It does not confirm delivery or which identity recipients see.</summary>
public sealed record DelegationReceipt(DelegationStatus Status, string Detail, string? EventId = null);

/// <summary>Immutable preview of one request. Submission is single-use, including after a lost response.</summary>
public sealed class DelegationRequest
{
    private readonly MicrosoftGraphDelegation _session;
    private int _used;

    internal DelegationRequest(MicrosoftGraphDelegation session, string subject, ImmutableArray<string> recipients, string body,
        DateTimeOffset? start = null, DateTimeOffset? end = null)
    {
        _session = session;
        Subject = subject;
        Recipients = recipients;
        Body = body;
        Start = start;
        End = end;
    }

    public string Actor => _session.Actor;
    public string Owner => _session.Owner;
    public string Subject { get; }
    public ImmutableArray<string> Recipients { get; }
    public string Body { get; }
    public DateTimeOffset? Start { get; }
    public DateTimeOffset? End { get; }
    public bool IsAppointment => Start.HasValue;
    public Guid RequestId { get; } = Guid.NewGuid();

    /// <summary>Call after reviewing the identities, content and recipients. Never retries a POST.</summary>
    public Task<DelegationReceipt> SubmitAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _used, 1) != 0)
            throw new InvalidOperationException("已提交过此请求。请先在服务端核对结果。");
        return _session.SubmitAsync(this, cancellationToken);
    }
}
