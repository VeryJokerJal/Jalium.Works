using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record OrganizationSettings(string Issuer, string Audience, string ClientId,
    Uri AuthorizeEndpoint, Uri TokenEndpoint, Uri IntrospectionEndpoint, string Scope, bool RequireMfa = true);

/// <summary>One configured organization issuer. No request supplies a provider address, a role, or a Works account ID.</summary>
internal sealed class OrganizationIdentity
{
    private readonly OrganizationSettings _settings;
    private readonly AuthenticationHeaderValue _authorization;
    private readonly string[] _scopes;
    private readonly Dictionary<string, ServicePrincipal> _accounts;
    private readonly SemaphoreSlim _exchanges = new(8, 8);
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 32 * 1024 };

    private OrganizationIdentity(OrganizationSettings settings, string secret, ServiceConfiguration.KeyEntry[] entries)
    {
        _settings = settings;
        var basic = WebUtility.UrlEncode(settings.ClientId) + ":" + WebUtility.UrlEncode(secret);
        _authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(basic)));
        _scopes = settings.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Login = new(settings.AuthorizeEndpoint, settings.Issuer, settings.ClientId, settings.Scope, settings.RequireMfa);
        _accounts = entries.Where(row => row.ExternalSubject is not null).ToDictionary(row => row.ExternalSubject!,
            row => new ServicePrincipal(row.TenantId, row.SubjectId), StringComparer.Ordinal);
    }

    internal OrganizationLogin Login { get; }

    internal static OrganizationIdentity? Load(string? path, ServiceConfiguration.KeyEntry[] entries)
    {
        if (path is null && !entries.Any(e => e.ExternalSubject is not null)) return null;
        string? secret = Environment.GetEnvironmentVariable("JALIUM_WORKS_IDENTITY_SECRET");
        Environment.SetEnvironmentVariable("JALIUM_WORKS_IDENTITY_SECRET", null);
        if (string.IsNullOrWhiteSpace(path) || new FileInfo(path).Length > 32 * 1024) throw BadConfiguration();
        OrganizationSettings? settings;
        try { settings = JsonSerializer.Deserialize(File.ReadAllText(path), ServiceJson.Default.OrganizationSettings); }
        catch (JsonException) { throw BadConfiguration(); }

        if (settings is null || !Uri.TryCreate(settings.Issuer, UriKind.Absolute, out var issuer) ||
            !Endpoint(issuer) || !Endpoint(settings.AuthorizeEndpoint) || !Endpoint(settings.TokenEndpoint) ||
            !Endpoint(settings.IntrospectionEndpoint) || !Valid(settings.ClientId, 256) ||
            !Valid(secret, 2048) || !Valid(settings.Scope, 512) || !Valid(settings.Audience, 256) ||
            !entries.Any(e => e.ExternalSubject is not null) ||
            new[] { settings.AuthorizeEndpoint, settings.TokenEndpoint, settings.IntrospectionEndpoint }
                .Any(u => u.Scheme != issuer.Scheme))
            throw BadConfiguration();
        return new(settings, secret!, entries);

        static bool Valid(string? value, int max) => !string.IsNullOrWhiteSpace(value) &&
            value.Length <= max && !value.Any(char.IsControl);
        static bool Endpoint(Uri? uri) => uri is { IsAbsoluteUri: true } && uri.UserInfo.Length == 0 &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1");
        static InvalidOperationException BadConfiguration() => new("请检查组织登录配置及账户映射。");
    }

    internal async Task<(ServicePrincipal Owner, DateTimeOffset ExpiresAt, bool Mfa)> ExchangeAsync(
        OrganizationCode request, CancellationToken token)
    {
        if (request.Port is < 1024 or > 65535 || request.Code is not { Length: > 0 and <= 4096 } ||
            request.Code.Any(char.IsControl) || request.Verifier is not { Length: >= 43 and <= 128 } ||
            request.Verifier.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or '~')))
            throw DocumentArchive.Invalid("无法验证组织登录回调。");
        if (!await _exchanges.WaitAsync(0, token)) throw Unavailable();
        try
        {
            using var response = await PostAsync(_settings.TokenEndpoint, new()
            {
                ["grant_type"] = "authorization_code", ["code"] = request.Code,
                ["redirect_uri"] = OrganizationCode.Redirect(request.Port), ["code_verifier"] = request.Verifier
            }, token);
            var bearer = String(response.RootElement, "access_token");
            if (bearer is not { Length: > 0 and <= 16384 } ||
                !string.Equals(String(response.RootElement, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase))
                throw Denied();
            using var inspection = await PostAsync(_settings.IntrospectionEndpoint,
                new() { ["token"] = bearer, ["token_type_hint"] = "access_token" }, token);
            var claims = inspection.RootElement;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!claims.TryGetProperty("active", out var active) || active.ValueKind != JsonValueKind.True ||
                String(claims, "iss") != _settings.Issuer || String(claims, "client_id") != _settings.ClientId ||
                !Contains(claims, "aud", _settings.Audience) || !HasRequiredScopes(claims) ||
                !claims.TryGetProperty("exp", out var expiry) || !expiry.TryGetInt64(out long exp) || exp <= now || exp > 253402300799L ||
                claims.TryGetProperty("nbf", out var start) && (!start.TryGetInt64(out long nbf) || nbf > now) ||
                String(claims, "sub") is not { } subject || !_accounts.TryGetValue(subject, out var owner))
                throw Denied();
            bool mfa = Contains(claims, "amr", "mfa");
            if (_settings.RequireMfa && !mfa)
                throw ConversionQueue.Failure(403, "MFA_REQUIRED", "组织要求多因素认证。", "请在组织登录页完成多因素认证。");
            return (owner, DateTimeOffset.FromUnixTimeSeconds(exp), mfa);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException) { throw Unavailable(); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw Denied(); }
        finally { _exchanges.Release(); }
    }

    private async Task<JsonDocument> PostAsync(Uri destination, Dictionary<string, string> fields, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, destination) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Authorization = _authorization;
        using var response = await Client.SendAsync(request, token);
        if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests) throw Unavailable();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
            throw Denied();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token),
            new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
    }

    private static string? String(JsonElement value, string key) =>
        value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private bool HasRequiredScopes(JsonElement claims)
    {
        if (String(claims, "scope") is not { } scope) return false;
        var granted = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        return _scopes.All(granted.Contains);
    }

    private static bool Contains(JsonElement claims, string key, string expected) =>
        claims.TryGetProperty(key, out var field) && (field.ValueKind == JsonValueKind.Array
            ? field.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.String && e.GetString() == expected)
            : field.ValueKind == JsonValueKind.String && field.GetString() == expected);

    private static JobFailure Denied() => ConversionQueue.Failure(401, "SSO_DENIED", "无法验证组织登录。", "请确认组织账户和应用权限。");
    private static JobFailure Unavailable() => ConversionQueue.Failure(503, "SSO_UNAVAILABLE",
        "组织登录暂时不可用。", "请稍后重新登录。", true);
}
