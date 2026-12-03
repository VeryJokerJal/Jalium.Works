using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Jalium.Works.Sdk;

internal sealed class WorksServiceTransport
{
    private readonly HttpClient _http;
    private readonly string _location;
    private readonly WorksServiceCredentials? _credentials;

    internal WorksServiceTransport(HttpClient client, string location, WorksServiceCredentials? credentials = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client.BaseAddress is not { } address || !WorksServiceCredentials.IsServiceAddress(address))
            throw new ArgumentException("服务客户端需要 HTTPS 或环回 HTTP 地址。", nameof(client));
        credentials?.MatchAddress(address);
        ServiceAddress = address;
        _http = client;
        _location = location;
        _credentials = credentials;
    }

    internal Uri ServiceAddress { get; }

    internal Task<T> ReadAsync<T>(HttpRequestMessage request, JsonTypeInfo<T> resultType, CancellationToken token) where T : class =>
        ExecuteAsync(request, async (response, bearer) =>
        {
            try
            {
                var result = await response.Content.ReadFromJsonAsync(resultType, token).ConfigureAwait(false)
                    ?? throw InvalidResponse();
                if (result is WorksJob { Error: { } error } job && bearer is not null)
                    return (T)(object)(job with { Error = Redact(error, bearer) });
                return result;
            }
            catch (JsonException error) { throw InvalidResponse(error); }
        }, token);

    internal Task DownloadAsync(string path, Stream output, CancellationToken token)
        => DownloadAsync(new HttpRequestMessage(HttpMethod.Get, path), output, token);

    internal async Task DownloadAsync(HttpRequestMessage request, Stream output, CancellationToken token, long? limit = null)
    {
        if (output is null || !output.CanWrite)
        {
            request.Dispose();
            ArgumentNullException.ThrowIfNull(output);
            throw new ArgumentException("输出流需要可写。", nameof(output));
        }
        await ExecuteAsync(request, async (response, _) =>
        {
            if (limit is { } budget)
                await CopyLimitedAsync(response.Content, output, budget, token).ConfigureAwait(false);
            else
                await response.Content.CopyToAsync(output, token).ConfigureAwait(false);
            return true;
        }, token).ConfigureAwait(false);
    }

    private static async Task CopyLimitedAsync(HttpContent content, Stream destination, long remaining, CancellationToken token)
    {
        if (content.Headers.ContentLength > remaining) throw new InvalidDataException("下载的编辑副本超出大小预算。");
        await using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        const int blockSize = 65_536;
        byte[] bytes = ArrayPool<byte>.Shared.Rent(blockSize);
        try
        {
            int read;
            while ((read = await input.ReadAsync(bytes.AsMemory(0, blockSize), token).ConfigureAwait(false)) != 0)
            {
                remaining -= read;
                if (remaining < 0) throw new InvalidDataException("下载的编辑副本超出大小预算。");
                await destination.WriteAsync(bytes.AsMemory(0, read), token).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
    }

    internal Task DeleteAsync(string path, CancellationToken token) =>
        DeleteAsync(new HttpRequestMessage(HttpMethod.Delete, path), token);

    internal Task DeleteAsync(HttpRequestMessage request, CancellationToken token) =>
        ExecuteAsync(request, (_, _) => Task.FromResult(true), token);

    internal Task<T> ReceiveAsync<T>(HttpRequestMessage request, Func<HttpResponseMessage, Task<T>> receive, CancellationToken token) =>
        ExecuteAsync(request, (response, _) => receive(response), token);

    private async Task<T> ExecuteAsync<T>(HttpRequestMessage request, Func<HttpResponseMessage, string?, Task<T>> read, CancellationToken token)
    {
        using (request)
        {
            string? bearer = await PrepareAsync(request, token).ConfigureAwait(false);
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                await RequireSuccessAsync(response, bearer, token).ConfigureAwait(false);
                return await read(response, bearer).ConfigureAwait(false);
            }
            catch (Exception error) when (bearer is not null && error.ToString().Contains(bearer, StringComparison.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                throw WorksSdk.Error("SERVICE_REQUEST_FAILED", _location, "服务请求失败。", "检查服务地址和连接后重试。");
            }
        }
    }

    private async ValueTask<string?> PrepareAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (_credentials is { } credentials)
        {
            credentials.MatchAddress(_http.BaseAddress);
            var endpoint = credentials.ServiceAddress;
            var destination = new Uri(endpoint, request.RequestUri!);
            if (!endpoint.IsBaseOf(destination))
                throw new InvalidOperationException("请求不在当前服务凭据的适用范围内。");
            request.RequestUri = destination;
            string storedBearer = await credentials.ReadAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", storedBearer);
            return storedBearer;
        }

        var supplied = request.Headers.Authorization ?? _http.DefaultRequestHeaders.Authorization;
        return supplied is { Parameter.Length: > 0 } && string.Equals(supplied.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            ? supplied.Parameter : null;
    }

    private async Task RequireSuccessAsync(HttpResponseMessage response, string? bearer, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return;
        WorksDiagnostic? diagnostic = null;
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            try { diagnostic = await response.Content.ReadFromJsonAsync(WorksProtocolJson.Default.WorksDiagnostic, token).ConfigureAwait(false); }
            catch (JsonException) { }
        }
        diagnostic ??= WorksSdk.Diagnostic("SERVICE_" + (int)response.StatusCode, _location, "服务处理请求失败。", "检查服务地址和当前访问权限。",
            retryable: response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500);
        throw new WorksSdkException(bearer is null ? diagnostic : Redact(diagnostic, bearer));
    }

    private static WorksDiagnostic Redact(WorksDiagnostic diagnostic, string bearer)
    {
        string Hidden(string field) => field?.Replace(bearer, "[redacted]", StringComparison.Ordinal) ?? "";
        return diagnostic with
        {
            Code = Hidden(diagnostic.Code),
            Location = Hidden(diagnostic.Location),
            TraceId = Hidden(diagnostic.TraceId),
            Message = Hidden(diagnostic.Message),
            SuggestedAction = Hidden(diagnostic.SuggestedAction)
        };
    }

    private WorksSdkException InvalidResponse(Exception? error = null)
        => WorksSdk.Error("INVALID_RESPONSE", _location, "服务返回的数据不符合预期。", "核对客户端与服务版本。", error: error);
}

internal sealed class BorrowedInputContent(Stream input) : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => input.CopyToAsync(stream);

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        => input.CopyToAsync(stream, token);

    protected override bool TryComputeLength(out long length)
    {
        length = input.CanSeek ? Math.Max(0, input.Length - input.Position) : -1;
        return length >= 0;
    }
}
