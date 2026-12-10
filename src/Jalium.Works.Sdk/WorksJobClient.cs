using System.Collections.Immutable;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk;

[JsonConverter(typeof(JsonStringEnumConverter<WorksJobState>))]
public enum WorksJobState { Queued, Running, Succeeded, SucceededWithWarnings, Failed, CancelRequested, Cancelled }

/// <summary>Queue priority for an accepted conversion job.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WorksJobPriority>))]
public enum WorksJobPriority { Low = -1, Normal = 0, High = 1 }

/// <summary>Queue priority and total number of attempts, including the first attempt.</summary>
public sealed record WorksJobOptions(WorksJobPriority Priority = WorksJobPriority.Normal, int MaximumAttempts = 3)
{
    internal const int DefaultMaximumAttempts = 3;
    internal const int MaximumSupportedAttempts = 5;

    internal bool IsValid => Enum.IsDefined(Priority) && IsValidAttemptCount(MaximumAttempts);
    internal static bool IsValidAttemptCount(int attempts) => attempts is >= 1 and <= MaximumSupportedAttempts;
}

public sealed record WorksJob(Guid Id, WorksJobState State, string Format, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, string Stage, int Attempt, int? PageCount = null,
    string? Sha256 = null, long? Bytes = null, WorksDiagnostic? Error = null)
{
    public Guid? ReplayedFromJobId { get; init; }
    public WorksJobPriority Priority { get; init; } = WorksJobPriority.Normal;

    // A source-generated reader for an older response can supply zero for an omitted init-only property.
    private readonly int _maximumAttempts;
    public int MaximumAttempts
    {
        get => _maximumAttempts == 0 ? WorksJobOptions.DefaultMaximumAttempts : _maximumAttempts;
        init => _maximumAttempts = value == WorksJobOptions.DefaultMaximumAttempts ? 0 : value;
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? NextAttemptAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksDiagnostic? LastAttemptError { get; init; }
    public bool DeadLettered { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RetriedFromJobId { get; init; }
    public FixedPageEnvironment? RenderEnvironment { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PdfTextRecoveryReport? PdfTextRecovery { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksConversionReport? Conversion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PngPageOptions? PngOptions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PngPageReceipt? PngPage { get; init; }

    /// <summary>The render settings and pixel digest for a completed PNG job, when recorded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PngRenderEnvironment? PngEnvironment { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksDocumentValidationReport? Validation { get; init; }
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
        bool allowLoss = false, CancellationToken cancellationToken = default) =>
        SubmitAsync(input, fileName, outputFormat, idempotencyKey, new WorksJobOptions(), allowLoss, cancellationToken);

    /// <summary>Submits a conversion job with an explicit queue priority and attempt budget of one to five.</summary>
    public Task<WorksJob> SubmitAsync(Stream input, string fileName, DocumentFormat outputFormat, Guid idempotencyKey,
        WorksJobOptions options, bool allowLoss = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(outputFormat))
            throw new ArgumentException("作业参数无效。", nameof(outputFormat));
        var query = $"format={outputFormat}&allowLoss={allowLoss.ToString().ToLowerInvariant()}&{ScheduleQuery(options)}";
        return SubmitUploadAsync(input, fileName, idempotencyKey, $"v1/render-jobs?{query}", cancellationToken);
    }

    /// <summary>Submits one page of an uploaded document for PNG rendering.</summary>
    public Task<WorksJob> SubmitPngAsync(Stream input, string fileName, PngPageOptions pngOptions, Guid idempotencyKey,
        WorksJobOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pngOptions);
        var png = RemotePngOptions.Normalize(pngOptions);
        var query = new List<string>
        {
            FormattableString.Invariant($"page={png.PageNumber}&dpi={png.Dpi:R}&background={png.Background}"),
            ScheduleQuery(options ?? new WorksJobOptions())
        };
        if (png.Clip is { } clip)
            query.Add(FormattableString.Invariant($"crop={clip.X:R},{clip.Y:R},{clip.Width:R},{clip.Height:R}"));
        if (png.CalculationTime is { } at)
            query.Add("at=" + Uri.EscapeDataString(at.ToString("O", CultureInfo.InvariantCulture)));
        if (png.CultureName is { Length: > 0 } culture)
            query.Add("culture=" + Uri.EscapeDataString(culture));
        return SubmitUploadAsync(input, fileName, idempotencyKey, "v1/render-jobs/png?" + string.Join('&', query), cancellationToken);
    }

    /// <summary>Queues a read-only validation of an uploaded document and produces a JSON report.</summary>
    public Task<WorksJob> SubmitValidationAsync(Stream input, string fileName, Guid idempotencyKey,
        WorksJobOptions? options = null, CancellationToken cancellationToken = default)
    {
        string query = ScheduleQuery(options ?? new WorksJobOptions());
        return SubmitUploadAsync(input, fileName, idempotencyKey, $"v1/validation-jobs?{query}", cancellationToken);
    }

    private static string ScheduleQuery(WorksJobOptions options)
    {
        if (!options.IsValid)
            throw new ArgumentException("作业优先级或最大尝试次数无效。", nameof(options));
        return FormattableString.Invariant($"priority={options.Priority}&maximumAttempts={options.MaximumAttempts}");
    }

    private Task<WorksJob> SubmitUploadAsync(Stream input, string fileName, Guid idempotencyKey, string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (!input.CanRead || idempotencyKey == Guid.Empty)
            throw new ArgumentException("作业参数无效。");
        var request = new HttpRequestMessage(HttpMethod.Post, path)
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

    /// <summary>Re-renders retained input against the original PDF or PNG render environment.</summary>
    public Task<WorksJob> ReplayAsync(Guid id, Guid idempotencyKey, CancellationToken cancellationToken = default)
        => SubmitRetainedAsync(id, idempotencyKey, "replay", cancellationToken);

    /// <summary>Creates a retry of an owned dead-letter job from its retained input.</summary>
    public Task<WorksJob> RetryAsync(Guid id, Guid idempotencyKey, CancellationToken cancellationToken = default)
        => SubmitRetainedAsync(id, idempotencyKey, "retry", cancellationToken);

    private Task<WorksJob> SubmitRetainedAsync(Guid id, Guid idempotencyKey, string action, CancellationToken cancellationToken)
    {
        if (id == Guid.Empty || idempotencyKey == Guid.Empty)
            throw new ArgumentException("作业或幂等键无效。");
        var request = new HttpRequestMessage(HttpMethod.Post, $"v1/jobs/{id:D}/{action}");
        request.Headers.Add("Idempotency-Key", idempotencyKey.ToString("D"));
        return _transport.ReadAsync(request, WorksProtocolJson.Default.WorksJob, cancellationToken);
    }

    public Task DownloadAsync(Guid id, Stream output, CancellationToken token = default)
        => _transport.DownloadAsync($"v1/jobs/{id:D}/artifact", output, token);
}
