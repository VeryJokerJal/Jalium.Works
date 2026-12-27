using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Jalium.Works.Mail;

/// <summary>Delegated Microsoft Graph v1.0 adapter for standalone Teams meetings on the global cloud.
/// Supply a short-lived work/school token with User.Read and OnlineMeetings.ReadWrite for each operation.</summary>
public sealed class MicrosoftGraphMeetingProvider : ICalendarOnlineMeetingProvider
{
    public const string Id = "microsoft-graph-teams";
    private const string BaseUrl = "https://graph.microsoft.com/v1.0/me";
    private const int MaximumResponseBytes = 512 * 1024;
    private static readonly HttpClient SharedClient = NewClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(12)
    });
    private readonly HttpClient _client;
    private readonly string _token;

    public MicrosoftGraphMeetingProvider(string accessToken) : this(accessToken, SharedClient) { }

    internal MicrosoftGraphMeetingProvider(string accessToken, HttpClient client)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 32768 ||
            accessToken.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or '+' or '/' or '~' or '=')))
            throw new ArgumentException("请输入 Microsoft Graph 访问令牌，无需 Bearer 前缀。", nameof(accessToken));
        _token = accessToken;
        _client = client;
    }

    private static HttpClient NewClient(HttpMessageHandler handler) => new(handler)
    {
        MaxResponseContentBufferSize = MaximumResponseBytes, Timeout = TimeSpan.FromSeconds(35)
    };

    public string ProviderId => Id;

    public async Task<CalendarMeetingAccount> GetAccountAsync(CancellationToken cancellationToken)
    {
        var data = await SendAsync(HttpMethod.Get, "?$select=id,mail,userPrincipalName", cancellationToken).ConfigureAwait(false)
            ?? throw InvalidResponse();
        string? upn = Text(data, "userPrincipalName");
        string? email = Text(data, "mail");
        return new(Text(data, "id") ?? throw InvalidResponse(), email ?? upn ?? throw InvalidResponse(), upn);
    }

    public async Task<CalendarMeetingEndpoint> CreateOrGetAsync(CalendarOnlineMeetingRequest request, CancellationToken cancellationToken)
    {
        var data = await SendAsync(HttpMethod.Post, "/onlineMeetings/createOrGet", cancellationToken, request).ConfigureAwait(false)
            ?? throw InvalidResponse();
        string id = CheckIdentity(data, request.ExternalId);
        // A lost response followed by a local reschedule can retrieve the original, older meeting.
        if (!Matches(data, request))
            return await PatchAsync(id, request, cancellationToken).ConfigureAwait(false);
        return ReadEndpoint(data, id);
    }

    public async Task<CalendarMeetingEndpoint> UpdateAsync(string remoteId, CalendarOnlineMeetingRequest request,
        CancellationToken cancellationToken)
    {
        var data = await SendAsync(HttpMethod.Get, PathFor(remoteId), cancellationToken).ConfigureAwait(false)
            ?? throw InvalidResponse();
        CheckIdentity(data, request.ExternalId, remoteId);
        return Matches(data, request) ? ReadEndpoint(data, remoteId) :
            await PatchAsync(remoteId, request, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string remoteId, Guid externalId, CancellationToken cancellationToken)
    {
        string path = PathFor(remoteId);
        var data = await SendAsync(HttpMethod.Get, path, cancellationToken, allowMissing: true).ConfigureAwait(false);
        if (data is null) return;
        CheckIdentity(data.Value, externalId, remoteId);
        await SendAsync(HttpMethod.Delete, path, cancellationToken, allowMissing: true).ConfigureAwait(false);
    }

    private async Task<CalendarMeetingEndpoint> PatchAsync(string remoteId, CalendarOnlineMeetingRequest request, CancellationToken token)
    {
        var updated = await SendAsync(HttpMethod.Patch, PathFor(remoteId), token, request).ConfigureAwait(false)
            ?? throw InvalidResponse();
        if (Text(updated, "id") != remoteId || !Matches(updated, request)) throw InvalidResponse();
        if (Text(updated, "externalId") is not null) CheckIdentity(updated, request.ExternalId, remoteId);
        return ReadEndpoint(updated, remoteId);
    }

    private static string PathFor(string id)
    {
        if (!CalendarOnlineValidation.Identifier(id) || id is "." or ".." || id.Contains('\\'))
            throw new ArgumentException("线上会议标识无效。", nameof(id));
        return "/onlineMeetings/" + Uri.EscapeDataString(id);
    }

    private static string CheckIdentity(JsonElement data, Guid expected, string? remoteId = null)
    {
        string? id = Text(data, "id");
        if (expected == Guid.Empty || !Guid.TryParse(Text(data, "externalId"), out var externalId) ||
            externalId != expected || !CalendarOnlineValidation.Identifier(id) || remoteId is not null && remoteId != id)
            throw new InvalidDataException("服务中的会议与本地关联不符，已停止操作。");
        return id!;
    }

    private static CalendarMeetingEndpoint ReadEndpoint(JsonElement data, string id)
    {
        var url = Text(data, "joinWebUrl");
        return CalendarOnlineValidation.SafeLink(url, true) ? new(id, url!) : throw InvalidResponse();
    }

    private static string? Text(JsonElement data, string field) =>
        data.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Matches(JsonElement data, CalendarOnlineMeetingRequest request) =>
        Text(data, "subject") == request.Subject && Instant(data, "startDateTime") == request.Start && Instant(data, "endDateTime") == request.End;

    private static DateTimeOffset? Instant(JsonElement data, string name) =>
        data.TryGetProperty(name, out var time) && time.ValueKind == JsonValueKind.String &&
        time.TryGetDateTimeOffset(out var instant) ? instant : null;

    private static InvalidDataException InvalidResponse() => new("无法确认 Teams 会议数据。请使用原组织者重试。");

    private async Task<JsonElement?> SendAsync(HttpMethod method, string path, CancellationToken token,
        CalendarOnlineMeetingRequest? body = null, bool allowMissing = false)
    {
        using var message = new HttpRequestMessage(method, BaseUrl + path);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        if (body is not null)
        {
            if (body.ExternalId == Guid.Empty || string.IsNullOrWhiteSpace(body.Subject) || body.End <= body.Start)
                throw new ArgumentException("请检查会议标识、主题及起止时间。", nameof(body));
            using var bytes = new MemoryStream();
            using (var writer = new Utf8JsonWriter(bytes))
            {
                writer.WriteStartObject();
                if (method == HttpMethod.Post) writer.WriteString("externalId", body.ExternalId);
                writer.WriteString("subject", body.Subject);
                writer.WriteString("startDateTime", body.Start.UtcDateTime);
                writer.WriteString("endDateTime", body.End.UtcDateTime);
                writer.WriteEndObject();
            }
            message.Content = new ByteArrayContent(bytes.ToArray());
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        try
        {
            using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
            var status = response.StatusCode;
            if (allowMissing && status == HttpStatusCode.NotFound) return null;
            if (method == HttpMethod.Delete && status == HttpStatusCode.NoContent) return null;
            if (method == HttpMethod.Delete || status != HttpStatusCode.OK && !(method == HttpMethod.Post && status == HttpStatusCode.Created))
                throw new InvalidOperationException(status switch
                {
                    HttpStatusCode.Unauthorized => "访问令牌无效或已过期，请换用新的组织账号令牌。",
                    HttpStatusCode.Forbidden => "请检查组织账号的 Teams 许可及 Graph 委托权限。",
                    HttpStatusCode.TooManyRequests => "会议服务请求过于频繁，请稍后重试。",
                    HttpStatusCode.NotFound => "Teams 中未找到原会议。请先核实，再移除本地关联。",
                    _ => $"Teams 未确认本次操作（HTTP {(int)status}）。请检查服务后重试。"
                });
            var payload = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            if (payload.Length > MaximumResponseBytes) throw InvalidResponse();
            using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 48 });
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            return json.RootElement.Clone();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("连接 Teams 超时，请使用原账号重试。");
        }
        catch (HttpRequestException) { throw new IOException("无法连接 Microsoft Graph，请检查网络后重试。"); }
        catch (JsonException) { throw InvalidResponse(); }
    }
}
