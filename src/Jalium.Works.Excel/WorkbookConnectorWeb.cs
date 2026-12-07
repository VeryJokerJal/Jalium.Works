using System.Net;
using System.Net.Http;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

internal static partial class WorkbookConnectorReader
{
    private const int MaximumPages = 64;
    private static readonly HttpClient DataClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        ConnectTimeout = TimeSpan.FromSeconds(12)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static async Task<WorkbookDataTable> ReadWebAsync(WorkbookWebDataInput source,
        WorkbookDataConnectionDefinition definition, WorkbookDocument book, CancellationToken token, bool reportTransientFailure)
    {
        var origin = source.Address;
        if (!IsWebAddress(origin)) throw new InvalidDataException("请输入有效的 HTTP 或 HTTPS 数据源地址。");
        if (source.Authorization is not null && origin.Scheme != Uri.UriSchemeHttps && !origin.IsLoopback)
            throw new InvalidDataException("携带身份验证的数据源须使用 HTTPS。");
        if (source.Authorization?.Parameter?.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new InvalidDataException("数据源凭据格式无效。");

        bool odata = definition.Source.Connector == WorkbookDataConnector.OData;
        using var requestBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
        requestBudget.CancelAfter(TimeSpan.FromSeconds(45));
        var readToken = requestBudget.Token;
        var seen = new HashSet<Uri>();
        var combined = new WorkbookConnectorTableMerge();
        var address = origin;
        int remaining = WorkbookDataConnections.MaximumBytes;
        try
        {
            while (true)
            {
                readToken.ThrowIfCancellationRequested();
                if (seen.Count >= MaximumPages || !seen.Add(address))
                    throw new InvalidDataException("OData 分页超出页数预算或返回了重复链接。");

                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                request.Headers.Authorization = source.Authorization;
                if (odata) request.Headers.Accept.ParseAdd("application/json");
                using var response = await DataClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, readToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    int status = (int)response.StatusCode;
                    var retryAfter = response.Headers.RetryAfter;
                    TimeSpan? wait = retryAfter?.Delta ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
                    // A long server delay belongs to the next refresh, not a rapid retry of this one.
                    bool retryable = status is 408 or 429 or 500 or 502 or 503 or 504;
                    throw Failure($"数据源返回 HTTP {status}。", retryable && !(wait > TimeSpan.FromSeconds(30)), wait);
                }

                var bytes = await ReadWebBodyAsync(response.Content, remaining, readToken).ConfigureAwait(false);
                remaining -= bytes.Length;
                if (!odata)
                    return WorkbookDataConnections.ReadTable(bytes, definition.Source with
                    {
                        Connector = definition.Source.Representation ?? WorkbookDataConnector.Json, Representation = null
                    }, readToken);

                var page = WorkbookDataConnections.ReadODataPage(bytes, definition.Source.Encoding, readToken);
                combined.Add(page.Table);
                if (page.NextLink is not { } next) break;
                // Resolve continuations against the request URL. Preserve the server's query string.
                if (!Uri.TryCreate(address, next, out var continuation) || !IsWebAddress(continuation) ||
                    continuation.Scheme != origin.Scheme || continuation.Port != origin.Port ||
                    !continuation.IdnHost.Equals(origin.IdnHost, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("OData 下一页地址须与已配置的数据源同源。");
                address = continuation;
            }

            var previous = book.DataConnections.FirstOrDefault(item => item.Definition.Id == definition.Id);
            return combined.Build(readToken, previous?.SourceSchema ?? default);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw Failure("读取 Web 数据源超时。", retryable: true);
        }
        catch (HttpRequestException error)
        {
            token.ThrowIfCancellationRequested();
            throw Failure("无法读取 Web 数据源，请检查网络、证书和身份验证。", error.HttpRequestError is
                HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded);
        }
        catch (IOException error) when (error is not WorkbookTransientReadException)
        {
            token.ThrowIfCancellationRequested();
            throw Failure("无法读取 Web 数据源的响应。", retryable: true);
        }

        Exception Failure(string message, bool retryable, TimeSpan? retryAfter = null) => reportTransientFailure && retryable
            ? new WorkbookTransientReadException(message, retryAfter)
            : new InvalidDataException(message);
    }

    private static bool IsWebAddress(Uri? address) => address is { IsAbsoluteUri: true } &&
        (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp) && address.Host.Length > 0 &&
        address.UserInfo.Length == 0 && address.Fragment.Length == 0;

    private static async Task<byte[]> ReadWebBodyAsync(HttpContent content, int remaining, CancellationToken token)
    {
        if (remaining <= 0 || content.Headers.ContentLength > remaining)
            throw new InvalidDataException("来源响应超出 4 MiB 预算。");
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16_384];
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining + 1)), token).ConfigureAwait(false);
            if (read == 0) return output.ToArray();
            if (read > remaining) throw new InvalidDataException("来源响应超出 4 MiB 预算。");
            output.Write(buffer.AsSpan(0, read));
            remaining -= read;
        }
    }
}
