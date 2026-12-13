using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed class JobFailure(int status, WorksDiagnostic issue) : Exception(issue.Message)
{
    public int Status { get; } = status;
    public WorksDiagnostic Issue { get; } = issue;
}

internal sealed record JobRecord(WorksJob Status, Guid TenantId, Guid SubjectId, Guid Key, string Digest,
    string InputExtension, DocumentFormat? OutputFormat, bool AllowLoss)
{
    public FixedPageEnvironment? ReplayEnvironment { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PngReplay? PngReplay { get; init; }
    public Guid? AuditTraceId { get; init; }
    public int? PublishedAttempt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? OutputBudgetBytes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedPdfPreviewMode? SharedPdfPreview { get; init; }

    internal bool IsValidation => Status.Format == "Validation";

    internal DateTimeOffset EffectivePngTime() =>
        PngReplay?.Environment.Settings.CalculationTime ?? Status.PngOptions?.CalculationTime ?? Status.CreatedAt;

    internal string OutputExtension() => IsValidation ? ".json" :
        OutputFormat is { } format ? DocumentStore.Extension(format) : ".png";

    internal string ArtifactFileName() => PublishedAttempt is { } attempt
        ? "result-" + attempt.ToString(CultureInfo.InvariantCulture) + OutputExtension()
        : "result" + OutputExtension();

    internal bool HasValidOutput()
    {
        if (OutputBudgetBytes is { } budget && (budget is <= 0 or > ConversionQueue.MaximumInputBytes || Status.Bytes > budget))
            return false;
        if (Status.PngOptions is null && (Status.PngEnvironment is not null || PngReplay is not null)) return false;
        if (SharedPdfPreview is { } preview)
        {
            if (!Enum.IsDefined(preview) || OutputFormat != DocumentFormat.Pdf || Status.Format != nameof(DocumentFormat.Pdf) ||
                AllowLoss || ReplayEnvironment is not null || Status.ReplayedFromJobId is not null || Status.RetriedFromJobId is not null ||
                Status.RenderEnvironment is not null || Status.Conversion is not null || Status.PdfTextRecovery is not null ||
                Status.PngOptions is not null || Status.PngPage is not null || Status.Validation is not null)
                return false;
            if (Status.State is not (WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings))
                return Status.PageCount is null;
            return PublishedAttempt is not null && Status.PageCount is > 0 and <= PdfPageComposer.MaximumPages &&
                Status.Bytes is > 0 and <= ConversionQueue.MaximumInputBytes;
        }
        if (IsValidation)
        {
            if (OutputFormat is not null || AllowLoss || ReplayEnvironment is not null ||
                Status.PngOptions is not null || Status.PngPage is not null || Status.ReplayedFromJobId is not null ||
                Status.RenderEnvironment is not null || Status.Conversion is not null || Status.PdfTextRecovery is not null)
                return false;
            if (Status.State is not (WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings))
                return Status.Validation is null;
            return Status.Validation is { } validation && PublishedAttempt is not null &&
                Status.Bytes is > 0 and <= ValidationJobReport.MaximumBytes &&
                ValidationJobReport.IsValid(validation) && Status.PageCount == validation.PageCount &&
                (Status.State == WorksJobState.SucceededWithWarnings) == ValidationJobReport.HasWarnings(validation);
        }
        if (Status.Validation is not null) return false;
        if (Status.PngOptions is not { } options)
            return OutputFormat is { } format && Enum.IsDefined(format) && Status.PngPage is null;
        if (OutputFormat is not null || AllowLoss || Status.Format != "Png" || ReplayEnvironment is not null ||
            Status.RenderEnvironment is not null || Status.Conversion is not null || Status.PdfTextRecovery is not null)
            return false;
        try
        {
            if (RemotePngOptions.Normalize(options) != options) return false;
            if (PngReplay is { } replay)
            {
                if (Status.ReplayedFromJobId is null && Status.RetriedFromJobId is null ||
                    !ServiceBackupInventory.IsDigest(replay.Sha256) ||
                    replay.Environment is not { FontManifestComplete: true, Settings: { } captured })
                    return false;
                RemotePngReceipt.ValidateEnvironment(options, options.CalculationTime ?? captured.CalculationTime, replay.Environment);
            }
            else if (Status.ReplayedFromJobId is not null) return false;

            if (Status.State is not (WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings))
                return Status.PngPage is null && Status.PngEnvironment is null;
            if (Status.PngPage is not { } receipt || PublishedAttempt is null) return false;
            RemotePngReceipt.Validate(options, receipt);
            if (Status.PngEnvironment is not { } environment) return PngReplay is null;
            RemotePngReceipt.ValidateEnvironment(options, EffectivePngTime(), environment, receipt);
            return PngReplay is null || PngReplay.Matches(environment, Status.Sha256);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException) { return false; }
    }

    public bool IsOwnedBy(ServicePrincipal principal) => TenantId == principal.TenantId && SubjectId == principal.SubjectId;
}

internal sealed partial class ConversionQueue : BackgroundService
{
    public const int MaximumInputBytes = 96 * 1024 * 1024;
    private const int MaximumActive = 64;
    private const int MaximumPerPrincipal = 12;
    private const int MaximumRecords = 5_000;
    private const int MaximumWorkerReportChars = 2 * 1024 * 1024;
    private readonly ServiceConfiguration _configuration;
    private readonly ILogger<ConversionQueue> _logger;
    private readonly ServiceAuditJournal _audit;
    private readonly JobPayloadQuota _payloadQuota;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _uploadSlots = new(8, 8);
    private readonly Dictionary<Guid, JobRecord> _jobs = [];
    private readonly Dictionary<(Guid Tenant, Guid Subject, Guid Key), Guid> _idempotent = [];
    private readonly Dictionary<Guid, CancellationTokenSource> _active = [];
    private readonly ConversionScheduling _scheduling = new();
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest
    });

    public ConversionQueue(ServiceConfiguration configuration, ILogger<ConversionQueue> logger, ServiceAuditJournal audit)
    {
        _configuration = configuration;
        _logger = logger;
        _audit = audit;
        _payloadQuota = new(configuration.JobStoreBytes, configuration.Administration);
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var tenantRoot in Directory.EnumerateDirectories(_configuration.Root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(tenantRoot), "N", out var tenant) ||
                File.GetAttributes(tenantRoot).HasFlag(FileAttributes.ReparsePoint))
                continue;
            RecoverUploadStages(tenant, tenantRoot);
            foreach (var jobRoot in Directory.EnumerateDirectories(tenantRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileName(jobRoot), "N", out var id) ||
                    File.GetAttributes(jobRoot).HasFlag(FileAttributes.ReparsePoint))
                    continue;
                string path = Path.Combine(jobRoot, "job.json");
                if (!File.Exists(path))
                {
                    RecoverPayloadCharges(tenant, jobRoot, null);
                    continue;
                }
                try
                {
                    JobRecord? entry;
                    using (var stream = File.OpenRead(path))
                        entry = await JsonSerializer.DeserializeAsync(stream, ServiceJson.Default.JobRecord, cancellationToken);
                    if (entry?.Status is null || entry.TenantId != tenant || entry.Status.Id != id || !IsExtension(entry.InputExtension)
                        || !entry.HasValidOutput() || !Enum.IsDefined(entry.Status.State) || !Enum.IsDefined(entry.Status.Priority)
                        || !WorksJobOptions.IsValidAttemptCount(entry.Status.MaximumAttempts) || entry.Status.Attempt < 0
                        || entry.PublishedAttempt is { } published && (published < 1 || published != entry.Status.Attempt || !IsSuccessful(entry))
                        || _idempotent.ContainsKey((entry.TenantId, entry.SubjectId, entry.Key)))
                        throw new InvalidDataException("作业记录不一致。");
                    if (entry.Status.State == WorksJobState.Running ||
                        entry.Status.State == WorksJobState.Queued && entry.Status.Attempt >= entry.Status.MaximumAttempts)
                        await Commit(RetryOrFail(entry, Interrupted(), DateTimeOffset.UtcNow), cancellationToken);
                    else if (entry.Status.State == WorksJobState.CancelRequested)
                        await Commit(With(entry, WorksJobState.Cancelled, "已取消"), cancellationToken);
                    else
                        _jobs.Add(id, entry);
                    _idempotent.Add((entry.TenantId, entry.SubjectId, entry.Key), id);
                    CleanUncommittedAttempts(_jobs[id]);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    _logger.LogWarning("Skipped invalid conversion record {JobId}: {ErrorKind}", id, error.GetType().Name);
                }
                RecoverPayloadCharges(tenant, jobRoot, _jobs.GetValueOrDefault(id) is { } job && job.TenantId == tenant ? job : null);
            }
        }
        await base.StartAsync(cancellationToken);
    }

    internal Task<WorksJob> SubmitAsync(ServicePrincipal principal, Stream input, Guid key, string extension,
        DocumentFormat outputFormat, bool allowLoss, CancellationToken token, Guid? auditTraceId = null,
        WorksJobOptions? options = null) =>
        SubmitCore(principal, input, key, extension, outputFormat, null, allowLoss, token, auditTraceId: auditTraceId, options: options);

    internal Task<WorksJob> SubmitPngAsync(ServicePrincipal principal, Stream input, Guid key, string extension,
        PngPageOptions pngOptions, CancellationToken token, Guid? auditTraceId = null, WorksJobOptions? options = null)
    {
        try { pngOptions = RemotePngOptions.Normalize(pngOptions); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException)
        {
            throw Failure(400, "INVALID_ARGUMENT", error.Message, "检查 PNG 页码、裁剪、分辨率、文化及背景选项。");
        }
        return SubmitCore(principal, input, key, extension, null, pngOptions, false, token, auditTraceId: auditTraceId, options: options);
    }

    internal Task<WorksJob> SubmitValidationAsync(ServicePrincipal principal, Stream input, Guid key, string extension,
        CancellationToken token, Guid? auditTraceId = null, WorksJobOptions? options = null) =>
        SubmitCore(principal, input, key, extension, null, null, false, token, auditTraceId: auditTraceId, options: options);

    private async Task<WorksJob> SubmitCore(ServicePrincipal principal, Stream input, Guid key, string extension,
        DocumentFormat? outputFormat, PngPageOptions? pngOptions, bool allowLoss, CancellationToken token,
        JobRecord? replayedJob = null, Guid? auditTraceId = null, WorksJobOptions? options = null, JobRecord? retriedJob = null,
        SharedPdfPreviewMode? sharedPdfPreview = null, string? expectedDigest = null)
    {
        options ??= new();
        if (!options.IsValid)
            throw Failure(400, "INVALID_ARGUMENT", "转换优先级或尝试次数无效。", "使用低、普通或高优先级以及 1 至 5 次尝试。");
        var tenant = principal.TenantId;
        if (!_payloadQuota.BeginUpload(tenant))
            throw Failure(429, "JOB_TENANT_INGRESS_BUSY", "该租户正在进行的上传已达到上限。", "等待现有上传完成后重试。", true);

        var keyId = (tenant, principal.SubjectId, key);
        string? temporary = null;
        string? attemptedInput = null;
        long stagedBytes = 0;
        bool accepted = false;
        bool uploadSlot = false;
        try
        {
            uploadSlot = await _uploadSlots.WaitAsync(0, token);
            if (!uploadSlot)
                throw Failure(429, "INGRESS_BUSY", "当前上传繁忙。", "稍后重试即可。", true);

            bool knownRequest;
            await _gate.WaitAsync(token);
            try { knownRequest = _idempotent.ContainsKey(keyId); }
            finally { _gate.Release(); }

            string digest;
            if (knownRequest)
            {
                digest = await ReadInput(input, null, null, token);
            }
            else
            {
                _configuration.Administration.RequireSubmission(principal, upload: false);
                var tenantDirectory = Path.Combine(_configuration.Root, tenant.ToString("N"));
                Directory.CreateDirectory(tenantDirectory);
                temporary = Path.Combine(tenantDirectory, $".upload-{Guid.NewGuid():N}");
                digest = await ReadInput(input, temporary, amount =>
                {
                    _payloadQuota.Reserve(tenant, amount);
                    stagedBytes += amount;
                }, token);
            }
            if (expectedDigest is not null && !string.Equals(digest, expectedDigest, StringComparison.OrdinalIgnoreCase))
                throw Failure(409, "SHARE_PREVIEW_SOURCE_CHANGED", "归档文件与共享版本的摘要不一致。", "联系文档所有者检查归档。");
            if (replayedJob is not null && digest != replayedJob.Digest)
                throw Failure(409, "REPLAY_INPUT_CHANGED", "重放所用的原始输入已发生变化。", "重新提交原始文档。");
            if (retriedJob is not null && digest != retriedJob.Digest)
                throw Failure(409, "RETRY_INPUT_CHANGED", "重试所用的原始输入已发生变化。", "重新提交原始文档。");
            await _gate.WaitAsync(token);
            try
            {
                if (_idempotent.TryGetValue(keyId, out var id))
                {
                    var prior = _jobs[id];
                    if (prior.Digest != digest || prior.OutputFormat != outputFormat || prior.AllowLoss != allowLoss ||
                        prior.SharedPdfPreview != sharedPdfPreview ||
                        prior.InputExtension != extension || prior.Status.ReplayedFromJobId != replayedJob?.Status.Id ||
                        prior.Status.RetriedFromJobId != retriedJob?.Status.Id || prior.Status.Priority != options.Priority ||
                        prior.Status.MaximumAttempts != options.MaximumAttempts || prior.Status.PngOptions != pngOptions)
                        throw Failure(409, "IDEMPOTENCY_CONFLICT", "幂等键已用于不同的上传。", "使用新键提交新任务。");
                    return prior.Status;
                }
                var policy = _configuration.Administration.RequireSubmission(principal, upload: false);
                if (_jobs.Count >= MaximumRecords)
                    throw Failure(507, "STORAGE_QUOTA", "作业存储已达到记录预算。", "请管理员归档已结束作业。");
                if (_jobs.Values.Count(IsActive) >= MaximumActive ||
                    _jobs.Values.Count(job => job.IsOwnedBy(principal) && IsActive(job)) >= MaximumPerPrincipal)
                    throw Failure(429, "QUEUE_FULL", "待处理作业已达到队列预算。", "等候当前作业或取消不需要的作业。", true);
                if (_jobs.Values.Count(job => job.TenantId == tenant && IsActive(job)) >= policy.ActiveJobs)
                    throw Failure(429, "JOB_TENANT_QUEUE_LIMIT", "该租户的待处理作业已达到上限。", "等候当前作业或取消不需要的作业。", true);
                var time = DateTimeOffset.UtcNow;
                string format = outputFormat?.ToString() ?? (pngOptions is null ? "Validation" : "Png");
                string stage = sharedPdfPreview is not null ? "等待生成共享预览" : format switch
                {
                    "Validation" => "等待验证文档", "Png" => "等待渲染图像", _ => "等待转换"
                };
                var status = new WorksJob(Guid.NewGuid(), WorksJobState.Queued, format, time, time, stage, 0)
                {
                    ReplayedFromJobId = replayedJob?.Status.Id,
                    RetriedFromJobId = retriedJob?.Status.Id,
                    Priority = options.Priority,
                    MaximumAttempts = options.MaximumAttempts,
                    PngOptions = pngOptions
                };
                var entry = new JobRecord(status, principal.TenantId, principal.SubjectId, key, digest, extension, outputFormat, allowLoss)
                {
                    ReplayEnvironment = replayedJob?.Status.RenderEnvironment ?? retriedJob?.ReplayEnvironment,
                    PngReplay = replayedJob?.Status.PngEnvironment is { } environment
                        ? new(environment, replayedJob.Status.Sha256!)
                        : retriedJob?.PngReplay,
                    AuditTraceId = auditTraceId,
                    SharedPdfPreview = sharedPdfPreview
                };
                long budget = OutputBudget(entry);
                entry = entry with { OutputBudgetBytes = budget };
                token.ThrowIfCancellationRequested();
                if (temporary is null) throw new InvalidOperationException("The job intake stage is missing.");
                attemptedInput = Input(entry);
                _payloadQuota.Reserve(tenant, budget);
                try { await Install(entry, temporary); }
                catch
                {
                    _payloadQuota.Release(tenant, budget);
                    throw;
                }
                accepted = true;
                _reservedOutputs.Add(entry.Status.Id, budget);
                _idempotent.Add(keyId, entry.Status.Id);
                Wake();
                return status;
            }
            finally { _gate.Release(); }
        }
        finally
        {
            try
            {
                if (!accepted && temporary is not null && TryDeleteStage(temporary) &&
                    (attemptedInput is null || StageAbsent(attemptedInput)))
                    _payloadQuota.Release(tenant, stagedBytes);
            }
            finally
            {
                if (uploadSlot) _uploadSlots.Release();
                _payloadQuota.EndUpload(tenant);
            }
        }
    }

    internal async Task<WorksJob> GetAsync(ServicePrincipal principal, Guid id, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try { return Authorize(principal, id).Status; }
        finally { _gate.Release(); }
    }

    internal async Task<WorksJob?> FindByRequestAsync(ServicePrincipal principal, Guid key, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try { return _idempotent.TryGetValue((principal.TenantId, principal.SubjectId, key), out var id) ? _jobs[id].Status : null; }
        finally { _gate.Release(); }
    }

    internal async Task<WorksJob> ReplayAsync(ServicePrincipal principal, Guid id, Guid key, CancellationToken token, Guid? auditTraceId)
    {
        JobRecord original;
        await _gate.WaitAsync(token);
        try
        {
            original = Authorize(principal, id);
            bool canReplay = original.Status.PngOptions is not null
                ? original.Status.PngEnvironment is { FontManifestComplete: true } && ServiceBackupInventory.IsDigest(original.Status.Sha256)
                : original.Status.RenderEnvironment is { FontManifestComplete: true };
            if (!IsSuccessful(original) || !canReplay)
                throw Failure(409, "REPLAY_NOT_AVAILABLE", "作业没有可用于重放的固定页面环境。", "先成功生成具有完整渲染报告的 PDF 或 PNG。");
        }
        finally { _gate.Release(); }

        return await SubmitRetained(principal, original, key, token, auditTraceId, retry: false);
    }

    internal async Task<WorksJob> RetryAsync(ServicePrincipal principal, Guid id, Guid key, CancellationToken token, Guid? auditTraceId)
    {
        JobRecord original;
        await _gate.WaitAsync(token);
        try
        {
            original = Authorize(principal, id);
            if (original.Status is not { State: WorksJobState.Failed, DeadLettered: true })
                throw Failure(409, "RETRY_NOT_AVAILABLE", "只有耗尽自动重试的作业可使用原始输入重试。", "检查作业状态，或重新提交文档。");
            if (_idempotent.TryGetValue((principal.TenantId, principal.SubjectId, key), out var existing))
            {
                var prior = _jobs[existing].Status;
                if (prior.RetriedFromJobId != id)
                    throw Failure(409, "IDEMPOTENCY_CONFLICT", "幂等键已用于其他转换请求。", "使用新键提交重试。");
                return prior;
            }
        }
        finally { _gate.Release(); }

        return await SubmitRetained(principal, original, key, token, auditTraceId, retry: true);
    }

    private async Task<WorksJob> SubmitRetained(ServicePrincipal principal, JobRecord original, Guid key, CancellationToken token,
        Guid? auditTraceId, bool retry)
    {
        FileStream input;
        try
        {
            input = new FileStream(Input(original), FileMode.Open, FileAccess.Read, FileShare.Read, 65_536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw Failure(410, retry ? "RETRY_INPUT_MISSING" : "REPLAY_INPUT_MISSING", "原始输入已不可用。", "重新提交原始文档。");
        }
        await using var retained = input;
        var png = original.Status.PngOptions;
        if (retry && png is { CalculationTime: null }) png = png with { CalculationTime = original.EffectivePngTime() };
        return await SubmitCore(principal, retained, key, original.InputExtension, original.OutputFormat, png, original.AllowLoss, token,
            replayedJob: retry ? null : original, auditTraceId: auditTraceId,
            options: new(original.Status.Priority, original.Status.MaximumAttempts), retriedJob: retry ? original : null);
    }

    internal Task<string> ArtifactAsync(ServicePrincipal principal, Guid id, CancellationToken token) =>
        ReadArtifactAsync(principal, id, sharedPdfPreview: false, token);

    private async Task<string> ReadArtifactAsync(ServicePrincipal principal, Guid id, bool sharedPdfPreview, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var entry = Authorize(principal, id, sharedPdfPreview);
            if (sharedPdfPreview && entry.Status.Error is { Code: "SHARE_PREVIEW_UNSUPPORTED" } unsupported)
                throw new JobFailure(422, unsupported);
            if (entry.Status.State is not (WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings))
                throw Failure(409, "ARTIFACT_NOT_READY", "作业还没有可下载的输出。", "查询作业是否完成。", IsActive(entry));
            string path = Output(entry);
            if (!File.Exists(path))
                throw Failure(410, "ARTIFACT_MISSING", "输出制品已不可用。", "重新提交转换。");
            return path;
        }
        finally { _gate.Release(); }
    }

    internal async Task<WorksJob> CancelAsync(ServicePrincipal principal, Guid id, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var entry = Authorize(principal, id);
            if (entry.Status.State == WorksJobState.Queued)
            {
                entry = With(entry, WorksJobState.Cancelled, "已取消");
                await Commit(entry, token);
                if (!_active.ContainsKey(id)) SettleOutputReservation(entry, CleanUncommittedAttempts(entry));
                Wake();
            }
            else if (entry.Status.State == WorksJobState.Running)
            {
                entry = With(entry, WorksJobState.CancelRequested, "正在取消");
                await Commit(entry, token);
                if (_active.TryGetValue(id, out var cancellation)) cancellation.Cancel();
            }
            return entry.Status;
        }
        finally { _gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var workers = new List<Task>(_configuration.Parallelism);
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                for (int index = workers.Count - 1; index >= 0; index--)
                {
                    if (!workers[index].IsCompleted) continue;
                    await workers[index];
                    workers.RemoveAt(index);
                }

                DateTimeOffset? nextAttemptAt = null;
                if (workers.Count < _configuration.Parallelism)
                {
                    var (attempt, next) = await Claim(shutdown.Token);
                    if (attempt is not null)
                    {
                        var worker = RunJob(attempt, shutdown.Token);
                        workers.Add(worker);
                        _ = worker.ContinueWith(static (_, queue) => ((ConversionQueue)queue!).Wake(), this,
                            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        continue;
                    }
                    nextAttemptAt = next;
                }

                await WaitForWake(nextAttemptAt, shutdown.Token);
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        finally
        {
            shutdown.Cancel();
            await Task.WhenAll(workers);
        }
    }

    private async Task<(JobAttempt? Attempt, DateTimeOffset? NextAttemptAt)> Claim(CancellationToken stopping)
    {
        await _gate.WaitAsync(stopping);
        try
        {
            var (job, next) = _scheduling.Select(_jobs.Values.Where(item =>
                item.Status.State != WorksJobState.Queued || !_active.ContainsKey(item.Status.Id)), DateTimeOffset.UtcNow);
            if (job is null) return (null, next);
            if (!_reservedOutputs.TryGetValue(job.Status.Id, out long budget))
            {
                // A queued record from before quotas had no persisted output reservation.
                budget = job.OutputBudgetBytes ?? OutputBudget(job);
                try { _payloadQuota.Reserve(job.TenantId, budget); }
                catch (JobFailure error)
                {
                    await Commit(RetryOrFail(job, error.Issue with { Retryable = false }, DateTimeOffset.UtcNow), stopping);
                    Wake();
                    return (null, next);
                }
                _reservedOutputs.Add(job.Status.Id, budget);
            }
            job = job with { OutputBudgetBytes = budget };
            bool stagingReady = CleanUncommittedAttempts(job);
            string stage = job.SharedPdfPreview is not null ? "生成共享预览中" : job.Status.Format switch
            {
                "Validation" => "验证文档中", "Png" => "渲染图像中", _ => "转换中"
            };
            var running = With(job, WorksJobState.Running, stage);
            running = running with { Status = running.Status with
            {
                Attempt = running.Status.Attempt + 1,
                Error = null
            } };
            await Commit(running, stopping);
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            _active.Add(running.Status.Id, cancellation);
            _scheduling.RecordDispatch(running, _jobs.Values);
            return (new(running, cancellation, stagingReady), next);
        }
        finally { _gate.Release(); }
    }

    private async Task WaitForWake(DateTimeOffset? nextAttemptAt, CancellationToken stopping)
    {
        if (nextAttemptAt is not { } due)
        {
            await _wake.Reader.ReadAsync(stopping);
            return;
        }

        var delay = due - DateTimeOffset.UtcNow;
        if (delay <= TimeSpan.Zero) return;
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timer.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds, 60_000)));
        try { await _wake.Reader.ReadAsync(timer.Token); }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested) { }
    }

    private void Wake() => _wake.Writer.TryWrite(true);

    private async Task RunJob(JobAttempt attempt, CancellationToken stopping)
    {
        var entry = attempt.Record;
        var id = entry.Status.Id;
        using var cancellation = attempt.Cancellation;
        string temporary = Path.Combine(Folder(entry), $".result-{Guid.NewGuid():N}{entry.OutputExtension()}");
        bool workerStopped = true;
        try
        {
            long started = Stopwatch.GetTimestamp();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            WorkerReceipt? receipt = null;
            WorksDiagnostic? failure = null;
            try
            {
                await AppendWorkerAudit(entry, RemoteAuditStage.WorkerStarted, null);
                if (!attempt.StagingReady)
                    throw Failure(503, "WORKER_PUBLISH_UNAVAILABLE", "无法清理上次尝试的暂存文件。", "检查作业存储后重试。", true);
                receipt = await Convert(entry, temporary, deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                if (!cancellation.IsCancellationRequested)
                    failure = Issue("TASK_TIMEOUT", "转换超过本次执行时间预算。", "检查输入复杂度或调整工作进程容量。", true);
            }
            catch (JobFailure error)
            {
                failure = error.Issue;
                workerStopped = failure.Code != WorkerStopUnconfirmed;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                _logger.LogWarning("Conversion worker unavailable for {JobId}: {ErrorKind}", id, error.GetType().Name);
                failure = Issue("WORKER_UNAVAILABLE", "转换工作进程暂时不可用。", "检查工作进程和存储状态。", true);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _logger.LogError("Conversion worker failed for {JobId}: {ErrorKind}", id, error.GetType().Name);
                failure = Issue("WORKER_FAILED", "转换工作进程未完成。", "检查输入与工作进程诊断。");
            }

            JobRecord updated;
            await _gate.WaitAsync();
            try
            {
                var current = _jobs[id];
                if (current.Status.Attempt != entry.Status.Attempt ||
                    current.Status.State is not (WorksJobState.Running or WorksJobState.CancelRequested))
                    return;

                if (current.Status.State == WorksJobState.CancelRequested)
                    updated = With(current, WorksJobState.Cancelled, "已取消");
                else if (stopping.IsCancellationRequested && workerStopped)
                    updated = RetryOrFail(current, Interrupted(), DateTimeOffset.UtcNow);
                else if (receipt is not { } converted)
                    updated = RetryOrFail(current, failure ?? Issue("WORKER_FAILED", "转换进程未生成制品。", "核对输入或使用较小文件。"),
                        DateTimeOffset.UtcNow);
                else
                {
                    var state = converted.Warning ? WorksJobState.SucceededWithWarnings : WorksJobState.Succeeded;
                    string stage = current.SharedPdfPreview is not null ? "共享预览已生成" : current.Status.Format switch
                    {
                        "Validation" => "文档已验证", "Png" => "图像已渲染", _ => "转换完成"
                    };
                    updated = With(current, state, stage) with { PublishedAttempt = current.Status.Attempt };
                    updated = updated with { Status = updated.Status with
                    {
                        PageCount = converted.PageCount,
                        Sha256 = converted.Digest,
                        Bytes = converted.Length,
                        RenderEnvironment = converted.Environment,
                        PdfTextRecovery = converted.PdfTextRecovery,
                        Conversion = converted.Conversion,
                        PngPage = converted.PngPage,
                        PngEnvironment = converted.PngEnvironment,
                        Validation = converted.Validation
                    } };
                    try { File.Move(temporary, Output(updated)); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning("Conversion artifact staging failed for {JobId}: {ErrorKind}", id, error.GetType().Name);
                        updated = RetryOrFail(current, Issue("WORKER_PUBLISH_UNAVAILABLE",
                            "转换制品暂时无法保存。", "检查作业存储后重试。", true), DateTimeOffset.UtcNow);
                    }
                }
                await Commit(updated, CancellationToken.None);
            }
            finally { _gate.Release(); }
            await RecordWorkerOutcome(updated, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        finally
        {
            await _gate.WaitAsync();
            try
            {
                var current = _jobs[id];
                if (workerStopped) SettleOutputReservation(current, CleanUncommittedAttempts(current));
                _active.Remove(id);
            }
            finally { _gate.Release(); }
        }
    }

    private static WorksDiagnostic Interrupted() =>
        Issue("WORKER_INTERRUPTED", "上次转换在服务中断时未能提交。", "检查服务是否稳定后重试。", true);

    private static JobRecord RetryOrFail(JobRecord record, WorksDiagnostic diagnostic, DateTimeOffset now)
    {
        var failure = WorkerError(record, diagnostic);
        bool retry = failure.Retryable && record.Status.Attempt < record.Status.MaximumAttempts;
        var status = record.Status with
        {
            State = retry ? WorksJobState.Queued : WorksJobState.Failed,
            Stage = retry ? "等待自动重试" : failure.Retryable ? "已耗尽重试次数" : "转换失败",
            UpdatedAt = now,
            NextAttemptAt = retry ? now.AddSeconds(1 << Math.Clamp(record.Status.Attempt - 1, 0, 3)) : null,
            LastAttemptError = failure,
            Error = retry ? null : failure,
            DeadLettered = !retry && failure.Retryable
        };
        return record with { Status = status };
    }

    private sealed record JobAttempt(JobRecord Record, CancellationTokenSource Cancellation, bool StagingReady);

    private static WorksDiagnostic WorkerError(JobRecord job, WorksDiagnostic failure)
        => job.AuditTraceId is { } trace ? failure with { TraceId = trace.ToString("N") } : failure;

    private Task AppendWorkerAudit(JobRecord job, RemoteAuditStage stage, long? duration) => job.AuditTraceId is { } trace
        ? _audit.AppendAsync(job.TenantId, new(0, Guid.NewGuid(), trace, job.SubjectId, job.Status.Id, null,
            RemoteServiceOperation.ExecuteConversion, stage, DateTimeOffset.UtcNow, null,
            ServiceAuditScope.SafeCode(job.Status.Error?.Code ?? (stage == RemoteAuditStage.WorkerDeferred ? job.Status.LastAttemptError?.Code : null)),
            duration, null, null, ""), CancellationToken.None)
        : Task.CompletedTask;

    private async Task RecordWorkerOutcome(JobRecord job, long? duration)
    {
        var stage = job.Status.State switch
        {
            WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings => RemoteAuditStage.WorkerSucceeded,
            WorksJobState.Cancelled => RemoteAuditStage.WorkerCancelled,
            WorksJobState.Failed => RemoteAuditStage.WorkerFailed,
            _ => RemoteAuditStage.WorkerDeferred
        };
        try { await AppendWorkerAudit(job, stage, duration); }
        catch (JobFailure failure)
        {
            _logger.LogError("Works conversion audit completion failed for {TraceId}: {Code}", job.AuditTraceId, failure.Issue.Code);
        }
    }

    private async Task<WorkerReceipt> Convert(JobRecord entry, string temporary, CancellationToken token)
    {
        var start = new ProcessStartInfo
        {
            FileName = _configuration.Worker, WorkingDirectory = Folder(entry), UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        var previewMode = entry.SharedPdfPreview;
        if (previewMode is not null) UseSharedPdfPreviewWorker(start);
        else if (Path.GetExtension(start.FileName).Equals(".dll", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(start.FileName);
            start.FileName = "dotnet";
        }
        foreach (var name in new[] { "JALIUM_WORKS_SERVICE_KEYS", "JALIUM_WORKS_SERVICE_DATA", "JALIUM_WORKS_IDENTITY",
            "JALIUM_WORKS_IDENTITY_SECRET", "ASPNETCORE_URLS" })
            start.Environment.Remove(name);
        long outputBudget = entry.OutputBudgetBytes ?? throw new InvalidOperationException("The job has no output reservation.");
        start.Environment[WorkerArtifactOutputLimit.EnvironmentVariable] = outputBudget.ToString(CultureInfo.InvariantCulture);
        var png = entry.Status.PngOptions;
        start.ArgumentList.Add(previewMode is not null ? SharedPdfPreviewCommand.Name :
            entry.IsValidation ? "validate-document" : png is null ? "convert" : "render-png");
        start.ArgumentList.Add(Input(entry));
        start.ArgumentList.Add(temporary);
        if (previewMode is { } requestedPreview)
            start.ArgumentList.Add(SharedPdfPreviewArgument(requestedPreview));
        else if (png is not null)
            AddPngWorkerArguments(start, png, entry.EffectivePngTime());
        else
        {
            if (entry.AllowLoss) start.ArgumentList.Add("--allow-loss");
            if (entry.ReplayEnvironment is { Settings: var settings })
            {
                start.ArgumentList.Add("--at");
                start.ArgumentList.Add(settings.CalculationTime.ToString("O", CultureInfo.InvariantCulture));
                start.ArgumentList.Add("--culture");
                start.ArgumentList.Add(settings.CultureName);
                start.ArgumentList.Add("--zone");
                start.ArgumentList.Add(settings.TimeZoneId);
            }
        }
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("工作进程无法启动。");
        var outputText = await WaitForWorkerAsync(process, previewMode is null ? MaximumWorkerReportChars : 1024, entry.Status.Id, token);
        if (process.ExitCode is < 0 or >= 128 and <= 159)
            throw Failure(503, "WORKER_TERMINATED", "转换工作进程意外终止。", "检查服务是否稳定后重试。", true);
        if (process.ExitCode == WorkerArtifactOutputLimit.ExitCode)
            throw OutputLimitFailure();
        if (previewMode is not null && process.ExitCode != 0)
        {
            if (process.ExitCode == SharedPdfPreviewCommand.UnsupportedExitCode)
                throw Failure(422, "SHARE_PREVIEW_UNSUPPORTED", "无法生成此 PDF 的页面预览。", "联系文档所有者获取兼容的预览版本。");
            throw Failure(503, "SHARE_PREVIEW_WORKER_FAILED", "预览进程未完成。", "检查工作进程状态后重试。", true);
        }
        if (entry.IsValidation && process.ExitCode != 0)
            throw Failure(503, "VALIDATION_WORKER_FAILED", "验证进程未能完成文档检查。", "检查工作进程状态后重试。", true);
        if (process.ExitCode == 4)
            throw Failure(409, "EXPORT_LOSS_BLOCKED", "输入文件存在格式差异。", "检查兼容性，确认后允许转换。");
        if (process.ExitCode == 7)
            throw Failure(422, "FIXED_PAGE_FONTS_UNAVAILABLE", "工作进程缺少可用的固定版式字体。", "为工作进程安装支持文档文字的静态 OpenType 字体。");
        bool hasArtifact = File.Exists(temporary);
        if ((entry.IsValidation || previewMode is not null) && !hasArtifact)
            throw Failure(422, "WORKER_REPORT_INVALID", "工作进程未写入制品。", "使用与服务匹配的工作进程。");
        if (process.ExitCode != 0 || !hasArtifact)
            throw Failure(422, "WORKER_INPUT_FAILED", "转换进程无法处理该输入。", "核对格式、兼容性及当前输入预算。");
        var info = new FileInfo(temporary);
        if (info.Length > outputBudget)
            throw OutputLimitFailure();
        using var source = File.OpenRead(temporary);
        string digest = System.Convert.ToHexString(await SHA256.HashDataAsync(source, token));
        int? pages = null;
        bool warnings = false;
        FixedPageEnvironment? environment = null;
        PdfTextRecoveryReport? textRecovery = null;
        WorksConversionReport? conversion = null;
        try
        {
            if (entry.IsValidation)
            {
                source.Position = 0;
                var validation = await ValidationJobReport.ReadAsync(source, token);
                return new WorkerReceipt(digest, info.Length, validation.PageCount, ValidationJobReport.HasWarnings(validation),
                    null, null, null, Validation: validation);
            }
            using var json = JsonDocument.Parse(outputText);
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid worker report root.");
            if (previewMode is { } expectedMode)
            {
                int previewPages = ReadSharedPdfPreviewReceipt(json.RootElement, source, expectedMode);
                return new WorkerReceipt(digest, info.Length, previewPages, false, null, null, null);
            }
            warnings = json.RootElement.TryGetProperty("notices", out var notices) && notices.ValueKind == JsonValueKind.Array && notices.GetArrayLength() > 0;
            if (png is not null)
            {
                var page = ReadPngWorkerReceipt(json.RootElement, png, source);
                var pngEnvironment = ReadPngEnvironment(json.RootElement, png, entry.EffectivePngTime(), page);
                if (entry.PngReplay is { } expectedReplay && !expectedReplay.Matches(pngEnvironment, digest))
                    throw Failure(409, "RENDER_ENVIRONMENT_MISMATCH", "当前环境生成的字体、版式或图像与原作业不同。",
                        "恢复原始渲染环境后重试。");
                return new WorkerReceipt(digest, info.Length, null, warnings, null, null, null, page,
                    PngEnvironment: pngEnvironment);
            }
            if (json.RootElement.TryGetProperty("pageCount", out var count) && count.TryGetInt32(out int number)) pages = number;
            if (json.RootElement.TryGetProperty("environment", out var rendered))
                environment = rendered.Deserialize(WorkerJson.Default.FixedPageEnvironment);
            if (entry.OutputFormat == DocumentFormat.Docx && json.RootElement.TryGetProperty("mode", out var mode)
                && mode.ValueKind == JsonValueKind.String && mode.GetString() == "text-structure")
                textRecovery = json.RootElement.Deserialize(WorkerJson.Default.PdfTextRecoveryReport);
            if (json.RootElement.TryGetProperty("sourceFormat", out _))
            {
                conversion = json.RootElement.Deserialize(WorkerJson.Default.WorksConversionReport);
                if (conversion is null || !Enum.IsDefined(conversion.SourceFormat) || conversion.SourceDocumentId == Guid.Empty ||
                    conversion.Revision < 0 || conversion.Format != entry.OutputFormat || conversion.AllowLoss != entry.AllowLoss ||
                    conversion.Notices.IsDefault)
                    throw new JsonException("Invalid source snapshot in the worker conversion report.");
            }
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            throw Failure(422, "WORKER_REPORT_INVALID", "转换进程返回的结果报告无效。", "使用与服务匹配的转换进程。");
        }
        if (entry.ReplayEnvironment is { } expected && (environment is null || !expected.Matches(environment)))
            throw Failure(409, "RENDER_ENVIRONMENT_MISMATCH", "当前环境生成的字体或页面布局与原作业不同。", "恢复原始渲染环境后重试。");
        return new WorkerReceipt(digest, info.Length, pages, warnings, environment, textRecovery, conversion);
    }

    private async Task<bool> StopWorker(Process process, Guid id)
    {
        try
        {
            if (process.HasExited) return true;
            process.Kill(entireProcessTree: true);
            using var termination = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(termination.Token);
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception or AggregateException)
        {
            _logger.LogWarning("Conversion worker could not be reaped for {JobId}: {ErrorKind}", id, error.GetType().Name);
            return false;
        }
    }

    private static JobFailure OutputLimitFailure() =>
        Failure(413, WorkerArtifactOutputLimit.ErrorCode, "输出制品超出作业暂存预算。", "拆分输入文档或调整服务的输出限额。");

    private static async Task<string> ReadReport(StreamReader reader, int limit, CancellationToken token)
    {
        var text = new System.Text.StringBuilder();
        char[] buffer = new char[4096];
        for (int count; (count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0;)
        {
            int available = limit - text.Length;
            if (available > 0) text.Append(buffer, 0, Math.Min(count, available));
        }
        return text.ToString();
    }

    internal static Task<string> WriteInput(Stream input, string temporary, CancellationToken token) =>
        ReadInput(input, temporary, null, token);

    private static async Task<string> ReadInput(Stream input, string? temporary, Action<int>? reserve, CancellationToken token)
    {
        await using var output = temporary is null ? null : new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 65_536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65_536];
        long length = 0;
        for (int read; (read = await input.ReadAsync(buffer, token)) != 0;)
        {
            if (length + read > MaximumInputBytes)
                throw Failure(413, "RESOURCE_LIMIT", "上传文件超过 96 MB。", "拆分输入后重试。");
            reserve?.Invoke(read);
            hash.AppendData(buffer.AsSpan(0, read));
            if (output is not null) await output.WriteAsync(buffer.AsMemory(0, read), token);
            length += read;
        }
        if (length == 0)
            throw Failure(400, "INVALID_ARGUMENT", "上传内容为空。", "提交有效的办公文件。");
        output?.Flush(flushToDisk: true);
        return System.Convert.ToHexString(hash.GetHashAndReset());
    }

    private async Task Install(JobRecord entry, string temporary)
    {
        string folder = Folder(entry);
        Directory.CreateDirectory(folder);
        string input = Input(entry);
        File.Move(temporary, input);
        try { await Commit(entry, CancellationToken.None); }
        catch
        {
            if (!File.Exists(Path.Combine(folder, "job.json")))
            {
                Clean(input);
                try { Directory.Delete(folder); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    private bool CleanUncommittedAttempts(JobRecord entry)
    {
        bool removed = true;
        try
        {
            foreach (string path in Directory.EnumerateFiles(Folder(entry)))
            {
                if (!IsUncommittedAttempt(entry, Path.GetFileName(path))) continue;
                if (!TryDeleteStage(path))
                {
                    removed = false;
                    continue;
                }
                if (_recoveredStages.Remove(path, out long bytes))
                    _payloadQuota.Release(entry.TenantId, bytes);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Skipped stale attempt cleanup for {JobId}: {ErrorKind}", entry.Status.Id, error.GetType().Name);
            return false;
        }
        if (!removed) _logger.LogWarning("Could not delete an uncommitted attempt for {JobId}", entry.Status.Id);
        return removed;
    }

    private async Task Commit(JobRecord entry, CancellationToken token)
    {
        await AtomicFile.WriteAsync(Path.Combine(Folder(entry), "job.json"),
            JsonSerializer.SerializeToUtf8Bytes(entry, ServiceJson.Default.JobRecord), true, token);
        _jobs[entry.Status.Id] = entry;
    }

    private JobRecord Authorize(ServicePrincipal principal, Guid id, bool sharedPdfPreview = false) =>
        _jobs.TryGetValue(id, out var entry) && entry.IsOwnedBy(principal) && (entry.SharedPdfPreview is not null) == sharedPdfPreview ? entry
            : throw Failure(404, "JOB_NOT_FOUND", "找不到该作业。", "核对作业标识及账户。");

    private string Folder(JobRecord value) => Path.Combine(_configuration.Root, value.TenantId.ToString("N"), value.Status.Id.ToString("N"));
    private string Input(JobRecord value) => Path.Combine(Folder(value), "input" + value.InputExtension);
    private string Output(JobRecord value) => Path.Combine(Folder(value), value.ArtifactFileName());
    private static JobRecord With(JobRecord record, WorksJobState state, string stage)
        => record with { Status = record.Status with { State = state, Stage = stage, UpdatedAt = DateTimeOffset.UtcNow, NextAttemptAt = null } };
    private static bool IsSuccessful(JobRecord job) => job.Status.State is WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings;
    private static bool IsActive(JobRecord job) => job.Status.State is WorksJobState.Queued or WorksJobState.Running or WorksJobState.CancelRequested;

    internal static bool IsAttemptArtifactStem(ReadOnlySpan<char> stem) =>
        stem.Length > 7 && stem.StartsWith("result-", StringComparison.Ordinal) && stem[7] is >= '1' and <= '9' &&
        int.TryParse(stem[7..], NumberStyles.None, CultureInfo.InvariantCulture, out int generation) && generation > 0;

    internal static bool IsExtension(string extension) => extension is ".docx" or ".doc" or ".dot" or ".xlsx" or ".xlsm" or ".xltx" or ".xltm" or ".xlsb" or ".xls" or ".xlt" or ".ods" or
        ".pptx" or ".pdf" or ".jwork" or ".txt" or ".rtf" or ".csv" or ".tsv" or ".bin";
    internal static JobFailure Failure(int status, string code, string message, string action, bool retryable = false)
        => new(status, Issue(code, message, action, retryable));

    private static WorksDiagnostic Issue(string code, string message, string action, bool retryable = false)
        => new(code, WorksSeverity.Error, "jobs", retryable, Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N"), message, action);

    internal static void Clean(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private readonly record struct WorkerReceipt(string Digest, long Length, int? PageCount, bool Warning,
        FixedPageEnvironment? Environment, PdfTextRecoveryReport? PdfTextRecovery, WorksConversionReport? Conversion,
        PngPageReceipt? PngPage = null, WorksDocumentValidationReport? Validation = null,
        PngRenderEnvironment? PngEnvironment = null);
}
