using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Jalium.Works.Mail;

/// <summary>The only network origin for built-in delegated Graph operations. Never follows redirects.</summary>
internal sealed class MicrosoftGraphConnection
{
    internal const string Origin = "https://graph.microsoft.com/v1.0/";
    private const int MaximumBytes = 2 * 1024 * 1024;
    private static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(12)
    }) { MaxResponseContentBufferSize = MaximumBytes, Timeout = TimeSpan.FromSeconds(35) };
    private readonly HttpClient _client;
    private readonly string _token;

    internal MicrosoftGraphConnection(string accessToken, HttpClient? client = null)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 32768 ||
            accessToken.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or '+' or '/' or '~' or '=')))
            throw new ArgumentException("请输入 Microsoft Graph 访问令牌，无需 Bearer 前缀。", nameof(accessToken));
        _token = accessToken;
        _client = client ?? Shared;
    }

    internal Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } uri || !uri.AbsoluteUri.StartsWith(Origin, StringComparison.Ordinal) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0) throw new InvalidOperationException("服务地址无效。");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, token);
    }

    internal async Task<CalendarMeetingAccount> AccountAsync(CancellationToken token)
    {
        var result = await GetAsync("me?$select=id,mail,userPrincipalName", token).ConfigureAwait(false);
        string? upn = Text(result, "userPrincipalName"), mail = Text(result, "mail"), id = Text(result, "id");
        if (!CalendarOnlineValidation.Identifier(id) || !CalendarOnlineValidation.Identifier(mail ?? upn, 320))
            throw InvalidResponse();
        return new(id, (mail ?? upn)!, upn);
    }

    internal async Task<JsonElement> GetAsync(string path, CancellationToken token, string? preference = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Origin + path);
        if (preference is not null) request.Headers.Add("Prefer", preference);
        try
        {
            using var response = await SendAsync(request, token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidOperationException(Failure(response.StatusCode));
            return await ReadAsync(response, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("连接 Microsoft Graph 超时。");
        }
        catch (HttpRequestException) { throw new IOException("无法读取 Microsoft Graph 数据，请检查连接或响应大小。"); }
    }

    internal static string Failure(HttpStatusCode code) => code switch
    {
        HttpStatusCode.Unauthorized => "令牌无效或已过期，请重新连接。",
        HttpStatusCode.Forbidden => "服务拒绝了本次访问。请核对账号、委托权限和所有者的授权。",
        HttpStatusCode.NotFound => "未找到共享资源。请核对所有者的登录名和访问范围。",
        HttpStatusCode.TooManyRequests => "请求过于频繁，请稍后重试。",
        _ => $"服务未确认操作（HTTP {(int)code}）。"
    };

    internal static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            var data = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            if (data.Length > MaximumBytes) throw InvalidResponse();
            using var json = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 48 });
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            return json.RootElement.Clone();
        }
        catch (JsonException) { throw InvalidResponse(); }
    }

    internal static string? Text(JsonElement source, string field) => source.ValueKind == JsonValueKind.Object &&
        source.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static InvalidDataException InvalidResponse() => new("无法验证 Microsoft Graph 返回的数据。");
}
