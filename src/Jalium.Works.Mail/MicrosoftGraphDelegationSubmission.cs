using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using static Jalium.Works.Mail.MicrosoftGraphConnection;

namespace Jalium.Works.Mail;

public sealed partial class MicrosoftGraphDelegation
{
    /// <summary>Prepares a plain-text message with the shared mailbox as From. Exchange determines Sender.</summary>
    public DelegationRequest PrepareMail(IEnumerable<string> recipients, string subject, string body)
    {
        Require(MailDelegationAccess.SendMail);
        ArgumentNullException.ThrowIfNull(recipients);
        var values = recipients.Take(51).Select(Address).ToImmutableArray();
        if (values.Length is 0 or > 50 || values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Length)
            throw new ArgumentException("请输入 1 至 50 个不同的收件地址。", nameof(recipients));
        if (string.IsNullOrWhiteSpace(body) || body.Length > MailMime.MaximumBodyCharacters ||
            MailMime.SafeText(body, MailMime.MaximumBodyCharacters) != body.ReplaceLineEndings("\n"))
            throw new ArgumentException("请输入不超过 300,000 个字符的纯文本正文，移除不可见控制字符。", nameof(body));
        return new(this, Subject(subject), values, body);
    }

    /// <summary>Prepares one appointment on the owner's default calendar, without attendees or invitations.</summary>
    public DelegationRequest PrepareAppointment(string subject, DateTimeOffset start, DateTimeOffset end)
    {
        Require(MailDelegationAccess.CreateAppointment);
        if (start == default || end <= start || end - start > TimeSpan.FromDays(31))
            throw new ArgumentException("结束时间必须晚于开始时间，日程最长 31 天。", nameof(end));
        return new(this, Subject(subject), [], "", start, end);
    }

    private static string Subject(string subject)
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 255 || subject != MailMime.SafeText(subject, 255, true))
            throw new ArgumentException("请输入不超过 255 个字符的单行主题。", nameof(subject));
        return subject.Trim();
    }

    internal async Task<DelegationReceipt> SubmitAsync(DelegationRequest operation, CancellationToken token)
    {
        bool calendar = operation.IsAppointment;
        var graph = Require(calendar ? MailDelegationAccess.CreateAppointment : MailDelegationAccess.SendMail);
        string path = calendar ? _path + "calendar/events" : "me/sendMail";
        using var request = new HttpRequestMessage(HttpMethod.Post, Origin + path);
        request.Content = new ByteArrayContent(Json(operation));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (calendar) request.Headers.Add("Prefer", "outlook.timezone=\"UTC\"");
        token.ThrowIfCancellationRequested();
        try
        {
            using var response = await graph.SendAsync(request, token).ConfigureAwait(false);
            var status = response.StatusCode;
            if (!calendar && status == HttpStatusCode.Accepted)
                return new(DelegationStatus.Accepted, "服务已受理代发请求。投递结果和收件人所见身份由邮件服务器确定。");
            if (calendar && status == HttpStatusCode.Created)
            {
                var item = await ReadAsync(response, token).ConfigureAwait(false);
                if (Text(item, "transactionId") is { } key && (!Guid.TryParse(key, out var actual) || actual != operation.RequestId))
                    return Unconfirmed();
                return new(DelegationStatus.Created, "已在所有者的默认日历中创建日程，未发送邀请。", Id(item));
            }
            if ((int)status is >= 400 and < 500 && status != HttpStatusCode.RequestTimeout)
                return new(DelegationStatus.Rejected, Failure(status));
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
        {
            // The remote service may have acted before the response was lost. Never resubmit implicitly.
        }
        return Unconfirmed();

        DelegationReceipt Unconfirmed() => new(DelegationStatus.Unknown, calendar
            ? "创建结果未知。请先核对所有者的日历，避免重复创建。"
            : "代发结果未知。请先核对已发送邮件或咨询管理员，避免重复投递。");
    }

    private static byte[] Json(DelegationRequest operation)
    {
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            if (operation.IsAppointment)
            {
                writer.WriteString("subject", operation.Subject);
                writer.WriteString("transactionId", operation.RequestId);
                WriteTime("start", operation.Start!.Value);
                WriteTime("end", operation.End!.Value);
            }
            else
            {
                writer.WriteStartObject("message");
                writer.WriteString("subject", operation.Subject);
                writer.WriteStartObject("from");
                WriteAddress(operation.Owner);
                writer.WriteEndObject();
                writer.WriteStartArray("toRecipients");
                foreach (var recipient in operation.Recipients)
                {
                    writer.WriteStartObject();
                    WriteAddress(recipient);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteStartObject("body");
                writer.WriteString("contentType", "Text");
                writer.WriteString("content", operation.Body);
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteBoolean("saveToSentItems", true);
            }
            writer.WriteEndObject();

            void WriteAddress(string address)
            {
                writer.WriteStartObject("emailAddress");
                writer.WriteString("address", address);
                writer.WriteEndObject();
            }

            void WriteTime(string field, DateTimeOffset instant)
            {
                writer.WriteStartObject(field);
                writer.WriteString("dateTime", instant.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture));
                writer.WriteString("timeZone", "UTC");
                writer.WriteEndObject();
            }
        }
        return output.ToArray();
    }
}
