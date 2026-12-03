using System.Collections.Immutable;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk;

[JsonConverter(typeof(JsonStringEnumConverter<WorksJobState>))]
public enum WorksJobState { Queued, Running, Succeeded, SucceededWithWarnings, Failed, CancelRequested, Cancelled }

public sealed record WorksJob(Guid Id, WorksJobState State, string Format, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, string Stage, int Attempt, int? PageCount = null,
    string? Sha256 = null, long? Bytes = null, WorksDiagnostic? Error = null)
{
    public Guid? ReplayedFromJobId { get; init; }
    public FixedPageEnvironment? RenderEnvironment { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PdfTextRecoveryReport? PdfTextRecovery { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksConversionReport? Conversion { get; init; }
}

/// <summary>The source snapshot and compatibility diagnostics for an editable-format conversion.</summary>
public sealed record WorksConversionReport(
    [property: JsonConverter(typeof(JsonStringEnumConverter<DocumentFormat>))] DocumentFormat SourceFormat,
    Guid SourceDocumentId, long Revision,
    [property: JsonConverter(typeof(JsonStringEnumConverter<DocumentFormat>))] DocumentFormat Format,
    bool AllowLoss, ImmutableArray<CompatibilityNotice> Notices);

/// <summary>Calls a Works v1 conversion service. The caller owns the HttpClient.</summary>
public sealed class WorksJobClient
{
    private readonly WorksServiceTransport _transport;

    public WorksJobClient(HttpClient client) => _transport = new(client, "jobs");

    public WorksJobClient(HttpClient client, WorksServiceCredentials credentials) =>
        _transport = new(client, "jobs", credentials ?? throw new ArgumentNullException(nameof(credentials)));

    public Task<WorksJob> SubmitAsync(Stream input, string fileName, DocumentFormat outputFormat, Guid idempotencyKey,
        bool allowLoss = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (!input.CanRead || idempotencyKey == Guid.Empty || !Enum.IsDefined(outputFormat))
            throw new ArgumentException("作业参数无效。");
        var request = new HttpRequestMessage(HttpMethod.Post, $"v1/render-jobs?format={outputFormat}&allowLoss={allowLoss.ToString().ToLowerInvariant()}")
        {
            Content = new BorrowedInputContent(input)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("Idempotency-Key", idempotencyKey.ToString("D"));
        request.Headers.Add("X-Works-Filename", Uri.EscapeDataString(Path.GetFileName(fileName)));
        return _transport.ReadAsync(request, WorksProtocolJson.Default.WorksJob, cancellationToken);
    }

    public Task<WorksJob> GetAsync(Guid id, CancellationToken token = default)
        => _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Get, $"v1/jobs/{id:D}"), WorksProtocolJson.Default.WorksJob, token);

    public Task<WorksJob> CancelAsync(Guid id, CancellationToken token = default)
        => _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Delete, $"v1/jobs/{id:D}"), WorksProtocolJson.Default.WorksJob, token);

    /// <summary>Re-renders the retained input against the original export's fixed-page environment.</summary>
    public Task<WorksJob> ReplayAsync(Guid id, Guid idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty || idempotencyKey == Guid.Empty)
            throw new ArgumentException("作业或幂等键无效。");
        var request = new HttpRequestMessage(HttpMethod.Post, $"v1/jobs/{id:D}/replay");
        request.Headers.Add("Idempotency-Key", idempotencyKey.ToString("D"));
        return _transport.ReadAsync(request, WorksProtocolJson.Default.WorksJob, cancellationToken);
    }

    public Task DownloadAsync(Guid id, Stream output, CancellationToken token = default)
        => _transport.DownloadAsync($"v1/jobs/{id:D}/artifact", output, token);
}
