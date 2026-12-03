using System.Collections.Immutable;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace Jalium.Works.Mail;

internal sealed class MailServerTransport(RemoteCertificateValidationCallback? certificate = null)
{
    private const int PageSize = 32;
    private const int UidWindow = 4096;
    private const int PageBytes = 64 * 1024 * 1024;

    internal async Task<MailSubmissionResult> SubmitAsync(MailAccount account, string credential, byte[] bytes, CancellationToken token)
    {
        bool submitting = false;
        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var message = await MailMime.ParseAsync(input, token).ConfigureAwait(false);
            var sender = new MailboxAddress(account.DisplayName, account.Address);
            var recipients = MailMime.EnvelopeRecipients(message);
            using var smtp = new SmtpClient { Timeout = 600_000 };
            Configure(smtp);
            using (var connect = WithTimeout(token, TimeSpan.FromSeconds(35)))
            {
                await smtp.ConnectAsync(account.Outgoing.Host, account.Outgoing.Port, Security(account.Outgoing), connect.Token).ConfigureAwait(false);
                await AuthenticateAsync(smtp, account, credential, connect.Token).ConfigureAwait(false);
            }

            var format = MailMime.TransportFormat();
            format.HiddenHeaders.Add(HeaderId.Bcc);
            format.HiddenHeaders.Add(HeaderId.ResentBcc);
            using var submission = WithTimeout(token, TimeSpan.FromMinutes(10));
            submitting = true;
            await smtp.SendAsync(format, message, sender, recipients, submission.Token).ConfigureAwait(false);
            return new(MailOutboxStatus.Sent, "SMTP 服务器已确认接收。");
        }
        catch (SmtpCommandException error) when ((int)error.StatusCode is >= 400 and < 600)
        {
            int code = (int)error.StatusCode;
            return new(code < 500 ? MailOutboxStatus.RetryScheduled : MailOutboxStatus.Rejected, $"SMTP 服务器返回 {code}。");
        }
        catch (Exception error) when (error is MailKit.Security.AuthenticationException or SslHandshakeException or NotSupportedException)
        {
            return new(MailOutboxStatus.Rejected, "SMTP 认证或 TLS 校验未通过。");
        }
        catch (Exception error) when (IsConnectionError(error))
        {
            return submitting ? new(MailOutboxStatus.DeliveryUnknown, "发送连接在收到回执前中断。请先核查服务器回执。")
                : new(MailOutboxStatus.RetryScheduled, "未能与 SMTP 服务器建立可用连接。");
        }
    }

    internal Task<MailInboxPage> ReadInboxAsync(MailAccount account, string credential, MailInboxCursor? cursor,
        ImmutableArray<RemoteMailReference> known, CancellationToken token) =>
        UseInboxConnectionAsync(account, credential, token, async (client, ct) =>
        {
            var folder = client.Inbox;
            await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
            uint validity = folder.UidValidity;
            if (validity == 0) throw new InvalidDataException("IMAP 服务器未提供有效的收件箱标识。");
            uint last = cursor is { } saved && saved.Validity == validity ? saved.LastUid : 0;
            var removed = await FindRemovedAsync(folder, validity, known, ct).ConfigureAwait(false);
            if (folder.Count == 0 || last == uint.MaxValue)
                return new MailInboxPage(validity, last, [], removed, 0, false);

            int count = folder.Count;
            if (last == 0)
            {
                var first = await folder.FetchAsync(0, 0, MessageSummaryItems.UniqueId, ct).ConfigureAwait(false);
                if (first.FirstOrDefault()?.UniqueId.Id is > 0 and var minimum) last = minimum - 1;
            }
            uint highest;
            if (folder.UidNext is { Id: > 0 } next)
                highest = next.Id - 1;
            else
            {
                var ending = await folder.FetchAsync(count - 1, count - 1, MessageSummaryItems.UniqueId, ct).ConfigureAwait(false);
                highest = ending.FirstOrDefault()?.UniqueId.Id ?? last;
            }
            if (last >= highest)
                return new MailInboxPage(validity, last, [], removed, 0, false);

            uint upper = (uint)Math.Min(highest, (ulong)last + UidWindow);
            var range = new UniqueIdRange(new UniqueId(last + 1), new UniqueId(upper));
            var sorted = (await folder.SearchAsync(SearchQuery.Uids(range).And(SearchQuery.NotDeleted), ct).ConfigureAwait(false))
                .Where(uid => uid.Id > last && uid.Id <= upper).Distinct().OrderBy(uid => uid.Id).Take(PageSize + 1).ToArray();
            var selected = sorted.Take(PageSize).ToArray();
            var messages = ImmutableArray.CreateBuilder<ReceivedMail>();
            int skipped = 0, bytesRead = 0, processed = 0;
            if (selected.Length != 0)
            {
                var summaries = await folder.FetchAsync(selected, MessageSummaryItems.UniqueId | MessageSummaryItems.Size |
                    MessageSummaryItems.Flags, ct).ConfigureAwait(false);
                foreach (var uid in selected)
                {
                    var summary = summaries.FirstOrDefault(item => item.UniqueId == uid);
                    if (summary?.Size is > 0 and <= MailMime.MaximumMessageBytes &&
                        bytesRead + summary.Size.Value > PageBytes) break;

                    last = uid.Id;
                    processed++;
                    if (summary?.Size is not (> 0 and <= MailMime.MaximumMessageBytes) || summary.Flags?.HasFlag(MessageFlags.Deleted) == true)
                    {
                        skipped++;
                        continue;
                    }
                    try
                    {
                        using var stream = await folder.GetStreamAsync(uid, 0, MailMime.MaximumMessageBytes + 1, ct).ConfigureAwait(false);
                        if (stream.Length != summary.Size.Value)
                        {
                            skipped++;
                            continue;
                        }
                        byte[] data = await MailMime.ReadEmlAsync(stream, ct).ConfigureAwait(false);
                        var flags = summary.Flags.GetValueOrDefault();
                        messages.Add(new(uid.Id, flags.HasFlag(MessageFlags.Seen), flags.HasFlag(MessageFlags.Flagged), data));
                        bytesRead += data.Length;
                    }
                    catch (MessageNotFoundException) { skipped++; }
                }
            }
            if (folder.UidValidity != validity) throw new IOException("收件箱标识已变化，请重新同步。");
            if (processed == sorted.Length) last = upper;
            return new MailInboxPage(validity, last, messages.ToImmutable(), removed, skipped, last < highest);
        });

    internal Task<bool?> FindSentAsync(MailAccount account, string credential, string messageId, CancellationToken token) =>
        UseInboxConnectionAsync<bool?>(account, credential, token, async (client, ct) =>
        {
            var folder = client.GetFolder(SpecialFolder.Sent);
            if (folder is null) return null;
            await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
            var found = await folder.SearchAsync(SearchQuery.HeaderContains("Message-ID", $"<{messageId}>"), ct).ConfigureAwait(false);
            if (found.Count == 0) return false;
            var results = await folder.FetchAsync(found.Take(32).ToArray(), MessageSummaryItems.Envelope, ct).ConfigureAwait(false);
            return results.Any(result => string.Equals(result.Envelope?.MessageId, messageId, StringComparison.Ordinal));
        });

    private static async Task<ImmutableArray<uint>> FindRemovedAsync(IMailFolder folder, uint validity,
        ImmutableArray<RemoteMailReference> known, CancellationToken token)
    {
        var cached = known.Where(reference => reference.Validity == validity).Select(reference => new UniqueId(reference.Uid)).Distinct().ToArray();
        if (cached.Length == 0) return [];
        var current = (await folder.SearchAsync(SearchQuery.Uids(cached).And(SearchQuery.NotDeleted), token).ConfigureAwait(false))
            .Select(uid => uid.Id).ToHashSet();
        return cached.Select(uid => uid.Id).Where(uid => !current.Contains(uid)).ToImmutableArray();
    }

    private async Task<T> UseInboxConnectionAsync<T>(MailAccount account, string credential, CancellationToken token,
        Func<ImapClient, CancellationToken, Task<T>> action)
    {
        using var client = new ImapClient { Timeout = 90_000 };
        Configure(client);
        using var operation = WithTimeout(token, TimeSpan.FromMinutes(2));
        try
        {
            await client.ConnectAsync(account.Incoming.Host, account.Incoming.Port, Security(account.Incoming), operation.Token).ConfigureAwait(false);
            await AuthenticateAsync(client, account, credential, operation.Token).ConfigureAwait(false);
            return await action(client, operation.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is MailKit.Security.AuthenticationException or SslHandshakeException or NotSupportedException)
        {
            throw new InvalidOperationException("IMAP 认证或 TLS 校验未通过。");
        }
        catch (Exception error) when (IsConnectionError(error) && !token.IsCancellationRequested)
        {
            throw new IOException("无法完成 IMAP 同步。已缓存的邮件已保留。");
        }
    }

    private void Configure(MailService client)
    {
        client.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        client.ServerCertificateValidationCallback = certificate ?? ((_, _, _, errors) => errors == SslPolicyErrors.None);
    }

    private static bool IsConnectionError(Exception error) => error is IOException or SocketException or ProtocolException or CommandException or OperationCanceledException;

    private static Task AuthenticateAsync(MailService client, MailAccount account, string credential, CancellationToken token) =>
        account.Authentication == MailAuthentication.OAuth2
            ? client.AuthenticateAsync(new SaslMechanismOAuth2(account.UserName, credential), token)
            : client.AuthenticateAsync(account.UserName, credential, token);

    private static SecureSocketOptions Security(MailServer server) =>
        server.Security == MailTransportSecurity.StartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.SslOnConnect;

    private static CancellationTokenSource WithTimeout(CancellationToken parent, TimeSpan timeout)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(parent);
        source.CancelAfter(timeout);
        return source;
    }
}
