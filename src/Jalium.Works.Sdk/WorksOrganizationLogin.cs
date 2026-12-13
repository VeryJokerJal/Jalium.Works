using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Jalium.Works.Sdk;

internal static class WorksOrganizationLogin
{
    internal static async Task<OrganizationCode> AuthorizeAsync(OrganizationLogin login, string device,
        Func<Uri, CancellationToken, Task> open, CancellationToken token)
    {
        if (login.AuthorizeEndpoint is not { IsAbsoluteUri: true, UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 } endpoint ||
            !(endpoint.Scheme == Uri.UriSchemeHttps || endpoint.Scheme == Uri.UriSchemeHttp && endpoint.Host == "127.0.0.1") ||
            string.IsNullOrWhiteSpace(login.ClientId) || string.IsNullOrWhiteSpace(login.Scope) ||
            string.IsNullOrWhiteSpace(login.Issuer)) throw Denied();

        // Bind before starting the browser. The issuer must allow a variable IPv4 loopback port.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(4);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        string challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var authorization = new Uri(endpoint.AbsoluteUri + "?response_type=code&client_id=" + Uri.EscapeDataString(login.ClientId) +
            "&scope=" + Uri.EscapeDataString(login.Scope) + "&redirect_uri=" + Uri.EscapeDataString(OrganizationCode.Redirect(port)) +
            "&code_challenge_method=S256&code_challenge=" + challenge + "&state=" + state);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        var ct = timeout.Token;
        await open(authorization, ct).WaitAsync(ct).ConfigureAwait(false);
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            using var stream = client.GetStream();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                string? target = await ReadRequestAsync(stream, port, limit.Token).ConfigureAwait(false);
                if (target is null) continue;
                string? code = ParseCallback(target, state, login.Issuer);
                string text = code is null ? "Sign-in was not completed. Return to Jalium Works." :
                    "Return to Jalium Works to finish signing in. You can close this tab.";
                byte[] message = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\n" +
                    "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nContent-Security-Policy: default-src 'none'\r\n" +
                    $"Connection: close\r\nContent-Length: {text.Length}\r\n\r\n{text}");
                await stream.WriteAsync(message, limit.Token).ConfigureAwait(false);
                if (code is null) throw Denied();
                return new(device, port, code, verifier);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (IOException) { ct.ThrowIfCancellationRequested(); }
        }
    }

    private static async Task<string?> ReadRequestAsync(NetworkStream stream, int port, CancellationToken token)
    {
        var buffer = new byte[12 * 1024];
        int count = 0;
        while (count < buffer.Length)
        {
            int length = await stream.ReadAsync(buffer.AsMemory(count), token).ConfigureAwait(false);
            if (length == 0) return null;
            count += length;
            int end = buffer.AsSpan(0, count).IndexOf("\r\n\r\n"u8);
            if (end < 0) continue;
            string[] lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
            if (lines[0].Split(' ') is not ["GET", var path, "HTTP/1.1" or "HTTP/1.0"] ||
                !path.StartsWith("/works/callback?", StringComparison.Ordinal) ||
                lines.Where(l => l.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray() is not [var host] ||
                host[5..].Trim() != $"127.0.0.1:{port}") return null;
            return path;
        }
        return null;
    }

    internal static string? ParseCallback(string target, string expectedState, string issuer)
    {
        if (!target.StartsWith("/works/callback?", StringComparison.Ordinal) || target.Contains('#')) return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in target[(target.IndexOf('?') + 1)..].Split('&'))
        {
            int separator = pair.IndexOf('=');
            if (separator < 1 || !values.TryAdd(WebUtility.UrlDecode(pair[..separator]),
                    WebUtility.UrlDecode(pair[(separator + 1)..]))) return null;
        }
        return values.GetValueOrDefault("state") == expectedState && !values.ContainsKey("error") &&
            (!values.TryGetValue("iss", out var iss) || iss == issuer) &&
            values.GetValueOrDefault("code") is { Length: > 0 and <= 4096 } code && !code.Any(char.IsControl)
                ? code : null;
    }

    private static WorksSdkException Denied() =>
        WorksSdk.Error("SSO_DENIED", "organization", "未能完成组织登录。", "请确认身份后重新登录。");
}
