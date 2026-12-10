using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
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
    string InputExtension, DocumentFormat OutputFormat, bool AllowLoss)
{
    public FixedPageEnvironment? ReplayEnvironment { get; init; }
    public Guid? AuditTraceId { get; init; }
    public bool IsOwnedBy(ServicePrincipal principal) => TenantId == principal.TenantId && SubjectId == principal.SubjectId;
}

internal sealed class ConversionQueue : BackgroundService
{
    public const int MaximumInputBytes = 96 * 1024 * 1024;
    private const int MaximumActive = 64;
    private const int MaximumPerPrincipal = 12;
    private const int MaximumRecords = 5_000;
    private const int MaximumWorkerReportChars = 2 * 1024 * 1024;
    private readonly ServiceConfiguration _configuration;
    private readonly ILogger<ConversionQueue> _logger;
    private readonly ServiceAuditJournal _audit;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _uploadSlots = new(8, 8);
    private readonly Dictionary<Guid, JobRecord> _jobs = [];
    private readonly Dictionary<(Guid Tenant, Guid Subject, Guid Key), Guid> _idempotent = [];
    private readonly Dictionary<Guid, CancellationTokenSource> _active = [];
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleWriter = false });

    public ConversionQueue(ServiceConfiguration configuration, ILogger<ConversionQueue> logger, ServiceAuditJournal audit)
    {
        _configuration = configuration;
        _logger = logger;
        _audit = audit;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var tenantRoot in Directory.EnumerateDirectories(_configuration.Root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(tenantRoot), "N", out var tenant))
                continue;
            foreach (var jobRoot in Directory.EnumerateDirectories(tenantRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileName(jobRoot), "N", out var id))
                    continue;
                string path = Path.Combine(jobRoot, "job.json");
                if (!File.Exists(path)) continue;
                try
                {
                    JobRecord? entry;
                    using (var stream = File.OpenRead(path))
                        entry = await JsonSerializer.DeserializeAsync(stream, ServiceJson.Default.JobRecord, cancellationToken);
                    if (entry is null || entry.TenantId != tenant || entry.Status.Id != id || !IsExtension(entry.InputExtension)
                        || !Enum.IsDefined(entry.OutputFormat) || _idempotent.ContainsKey((entry.TenantId, entry.SubjectId, entry.Key)))
                        throw new InvalidDataException("作业记录不一致。");
                    if (entry.Status.State == WorksJobState.Running)
                        await Commit(With(entry, WorksJobState.Queued, "等待恢复"), cancellationToken);
                    else if (entry.Status.State == WorksJobState.CancelRequested)
                        await Commit(With(entry, WorksJobState.Cancelled, "已取消"), cancellationToken);
                    else
                        _jobs.Add(id, entry);
                    _idempotent.Add((entry.TenantId, entry.SubjectId, entry.Key), id);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    _logger.LogWarning("Skipped invalid conversion record {JobId}: {ErrorKind}", id, error.GetType().Name);
                }
            }
        }
        foreach (var entry in _jobs.Values.Where(item => item.Status.State == WorksJobState.Queued)
            .OrderBy(item => item.Status.CreatedAt))
            _queue.Writer.TryWrite(entry.Status.Id);
        await base.StartAsync(cancellationToken);
    }

    internal async Task<WorksJob> SubmitAsync(ServicePrincipal principal, Stream input, Guid key, string extension,
        DocumentFormat outputFormat, bool allowLoss, CancellationToken token, JobRecord? replayedJob = null, Guid? auditTraceId = null)
    {
        if (!await _uploadSlots.WaitAsync(0, token))
            throw Failure(429, "INGRESS_BUSY", "当前上传繁忙。", "稍后重试即可。", true);
        var tenantDirectory = Path.Combine(_configuration.Root, principal.TenantId.ToString("N"));
        string temporary = Path.Combine(tenantDirectory, $".upload-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tenantDirectory);
            string digest = await WriteInput(input, temporary, token);
            if (replayedJob is not null && digest != replayedJob.Digest)
                throw Failure(409, "REPLAY_INPUT_CHANGED", "重放所用的原始输入已发生变化。", "重新提交原始文档。");
            await _gate.WaitAsync(token);
            try
            {
                var keyId = (principal.TenantId, principal.SubjectId, key);
                if (_idempotent.TryGetValue(keyId, out var id))
                {
                    var prior = _jobs[id];
                    if (prior.Digest != digest || prior.OutputFormat != outputFormat || prior.AllowLoss != allowLoss ||
                        prior.InputExtension != extension || prior.Status.ReplayedFromJobId != replayedJob?.Status.Id)
                        throw Failure(409, "IDEMPOTENCY_CONFLICT", "幂等键已用于不同的上传。", "使用新键提交新任务。");
                    return prior.Status;
                }
                if (_jobs.Count >= MaximumRecords)
                    throw Failure(507, "STORAGE_QUOTA", "作业存储已达到记录预算。", "请管理员归档已结束作业。");
                if (_jobs.Values.Count(IsActive) >= MaximumActive || _jobs.Values.Count(job => job.IsOwnedBy(principal) && IsActive(job)) >= MaximumPerPrincipal)
                    throw Failure(429, "QUEUE_FULL", "待处理作业已达到队列预算。", "等候当前作业或取消不需要的作业。", true);
                var time = DateTimeOffset.UtcNow;
                var status = new WorksJob(Guid.NewGuid(), WorksJobState.Queued, outputFormat.ToString(), time, time, "等待转换", 0)
                {
                    ReplayedFromJobId = replayedJob?.Status.Id
                };
                var entry = new JobRecord(status, principal.TenantId, principal.SubjectId, key, digest, extension, outputFormat, allowLoss)
                {
                    ReplayEnvironment = replayedJob?.Status.RenderEnvironment,
                    AuditTraceId = auditTraceId
                };
                Directory.CreateDirectory(Folder(entry));
                File.Move(temporary, Input(entry));
                await Commit(entry, token);
                _idempotent.Add(keyId, entry.Status.Id);
                _queue.Writer.TryWrite(entry.Status.Id);
                return status;
            }
            finally { _gate.Release(); }
        }
        finally
        {
            Clean(temporary);
            _uploadSlots.Release();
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
            if (original.Status.State is not (WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings) ||
                original.Status.RenderEnvironment is not { FontManifestComplete: true })
                throw Failure(409, "REPLAY_NOT_AVAILABLE", "作业没有可用于重放的固定页面环境。", "先成功生成 PDF。");
        }
        finally { _gate.Release(); }

        FileStream input;
        try
        {
            input = new FileStream(Input(original), FileMode.Open, FileAccess.Read, FileShare.Read, 65_536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw Failure(410, "REPLAY_INPUT_MISSING", "用于重放的原始输入已不可用。", "重新提交原始文档。");
        }
        await using var retained = input;
        return await SubmitAsync(principal, retained, key, original.InputExtension, original.OutputFormat, original.AllowLoss, token, original, auditTraceId);
    }

    internal async Task<string> ArtifactAsync(ServicePrincipal principal, Guid id, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var entry = Authorize(principal, id);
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

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        Enumerable.Range(0, _configuration.Parallelism).Select(_ => RunQueue(stoppingToken)));

    private async Task RunQueue(CancellationToken stopping)
    {
        await foreach (var id in _queue.Reader.ReadAllAsync(stopping))
        {
            try { await RunJob(id, stopping); }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                _logger.LogError("Conversion worker failed for {JobId}: {ErrorKind}", id, error.GetType().Name);
                await MarkFailedUnlessCommitted(id);
            }
        }
    }

    private async Task RunJob(Guid id, CancellationToken stopping)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        JobRecord entry;
        await _gate.WaitAsync(stopping);
        try
        {
            if (!_jobs.TryGetValue(id, out var existing) || existing.Status.State != WorksJobState.Queued)
                return;
            entry = With(existing, WorksJobState.Running, "转换中");
            entry = entry with { Status = entry.Status with { Attempt = entry.Status.Attempt + 1 } };
            await Commit(entry, stopping);
            _active.Add(id, cancellation);
        }
        finally { _gate.Release(); }

        string temporary = Path.Combine(Folder(entry), $".result-{Guid.NewGuid():N}{DocumentStore.Extension(entry.OutputFormat)}");
        try
        {
            long started = Stopwatch.GetTimestamp();
            await AppendWorkerAudit(entry, RemoteAuditStage.WorkerStarted, null);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            WorkerReceipt? receipt = null;
            WorksDiagnostic? failure = null;
            try { receipt = await Convert(entry, temporary, deadline.Token); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                if (!cancellation.IsCancellationRequested)
                    failure = Issue("TASK_TIMEOUT", "转换超过执行时间预算。", "缩小输入后重试。");
            }
            catch (JobFailure error) { failure = error.Issue; }
            JobRecord updated;
            await _gate.WaitAsync();
            try
            {
                var current = _jobs[id];
                if (current.Status.State == WorksJobState.CancelRequested)
                    updated = With(current, WorksJobState.Cancelled, "已取消");
                else if (stopping.IsCancellationRequested)
                    updated = With(current, WorksJobState.Queued, "等待恢复");
                else if (receipt is not { } converted)
                {
                    updated = With(current, WorksJobState.Failed, "转换失败");
                    updated = updated with { Status = updated.Status with
                    {
                        Error = WorkerError(current, failure ?? Issue("WORKER_FAILED", "转换进程未生成制品。", "核对输入或使用较小文件。"))
                    } };
                }
                else
                {
                    File.Move(temporary, Output(current), overwrite: true);
                    var state = converted.Warning ? WorksJobState.SucceededWithWarnings : WorksJobState.Succeeded;
                    updated = With(current, state, "转换完成");
                    updated = updated with { Status = updated.Status with
                    {
                        PageCount = converted.PageCount, Sha256 = converted.Digest, Bytes = converted.Length,
                        RenderEnvironment = converted.Environment, PdfTextRecovery = converted.PdfTextRecovery,
                        Conversion = converted.Conversion
                    } };
                }
                await Commit(updated, CancellationToken.None);
            }
            finally { _gate.Release(); }
            await RecordWorkerOutcome(updated, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        finally
        {
            Clean(temporary);
            await _gate.WaitAsync();
            try { _active.Remove(id); }
            finally { _gate.Release(); }
        }
    }

    private async Task MarkFailedUnlessCommitted(Guid id)
    {
        JobRecord? outcome = null;
        await _gate.WaitAsync();
        try
        {
            if (!_jobs.TryGetValue(id, out var current) || !IsActive(current))
                return;
            if (current.Status.State == WorksJobState.CancelRequested)
                outcome = With(current, WorksJobState.Cancelled, "已取消");
            else
            {
                var next = With(current, WorksJobState.Failed, "转换失败");
                outcome = next with { Status = next.Status with
                {
                    Error = WorkerError(current, Issue("WORKER_FAILED", "转换进程发生故障。", "查看服务诊断并重试。", true))
                } };
            }
            await Commit(outcome, CancellationToken.None);
        }
        catch (IOException error) { _logger.LogError("Failed to persist terminal job {JobId}: {ErrorKind}", id, error.GetType().Name); }
        finally { _gate.Release(); }
        if (outcome is not null) await RecordWorkerOutcome(outcome, null);
    }

    private static WorksDiagnostic WorkerError(JobRecord job, WorksDiagnostic failure)
        => job.AuditTraceId is { } trace ? failure with { TraceId = trace.ToString("N") } : failure;

    private Task AppendWorkerAudit(JobRecord job, RemoteAuditStage stage, long? duration) => job.AuditTraceId is { } trace
        ? _audit.AppendAsync(job.TenantId, new(0, Guid.NewGuid(), trace, job.SubjectId, job.Status.Id, null,
            RemoteServiceOperation.ExecuteConversion, stage, DateTimeOffset.UtcNow, null,
            ServiceAuditScope.SafeCode(job.Status.Error?.Code), duration, null, null, ""), CancellationToken.None)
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
        if (Path.GetExtension(start.FileName).Equals(".dll", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(start.FileName);
            start.FileName = "dotnet";
        }
        foreach (var name in new[] { "JALIUM_WORKS_SERVICE_KEYS", "JALIUM_WORKS_SERVICE_DATA", "ASPNETCORE_URLS" })
            start.Environment.Remove(name);
        start.ArgumentList.Add("convert");
        start.ArgumentList.Add(Input(entry));
        start.ArgumentList.Add(temporary);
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
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("工作进程无法启动。");
        var report = ReadReport(process.StandardOutput, MaximumWorkerReportChars);
        var error = ReadReport(process.StandardError, 0);
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        var outputText = await report;
        _ = await error;
        if (process.ExitCode == 4)
            throw Failure(409, "EXPORT_LOSS_BLOCKED", "输入文件存在格式差异。", "检查兼容性，确认后允许转换。");
        if (process.ExitCode != 0 || !File.Exists(temporary))
            throw Failure(422, "WORKER_INPUT_FAILED", "转换进程无法处理该输入。", "核对格式、兼容性及当前输入预算。");
        var info = new FileInfo(temporary);
        if (info.Length > MaximumInputBytes)
            throw Failure(413, "RESOURCE_LIMIT", "输出制品超出文件预算。", "拆分输入文档。");
        using var source = File.OpenRead(temporary);
        string digest = System.Convert.ToHexString(await SHA256.HashDataAsync(source, token));
        int? pages = null;
        bool warnings = false;
        FixedPageEnvironment? environment = null;
        PdfTextRecoveryReport? textRecovery = null;
        WorksConversionReport? conversion = null;
        try
        {
            using var json = JsonDocument.Parse(outputText);
            if (json.RootElement.TryGetProperty("pageCount", out var count) && count.TryGetInt32(out int number)) pages = number;
            warnings = json.RootElement.TryGetProperty("notices", out var notices) && notices.ValueKind == JsonValueKind.Array && notices.GetArrayLength() > 0;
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
        catch (JsonException)
        {
            throw Failure(422, "WORKER_REPORT_INVALID", "转换进程返回的结果报告无效。", "使用与服务匹配的转换进程。");
        }
        if (entry.ReplayEnvironment is { } expected && (environment is null || !expected.Matches(environment)))
            throw Failure(409, "RENDER_ENVIRONMENT_MISMATCH", "当前环境生成的字体或页面布局与原作业不同。", "恢复原始渲染环境后重试。");
        return new WorkerReceipt(digest, info.Length, pages, warnings, environment, textRecovery, conversion);
    }

    private static async Task<string> ReadReport(StreamReader reader, int limit)
    {
        var text = new System.Text.StringBuilder();
        char[] buffer = new char[4096];
        for (int count; (count = await reader.ReadAsync(buffer.AsMemory())) != 0;)
        {
            int available = limit - text.Length;
            if (available > 0) text.Append(buffer, 0, Math.Min(count, available));
        }
        return text.ToString();
    }

    internal static async Task<string> WriteInput(Stream input, string temporary, CancellationToken token)
    {
        await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65_536];
        for (int read; (read = await input.ReadAsync(buffer, token)) != 0;)
        {
            if (output.Length + read > MaximumInputBytes)
                throw Failure(413, "RESOURCE_LIMIT", "上传文件超过 96 MB。", "拆分输入后重试。");
            hash.AppendData(buffer.AsSpan(0, read));
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        if (output.Length == 0)
            throw Failure(400, "INVALID_ARGUMENT", "上传内容为空。", "提交有效的办公文件。");
        output.Flush(flushToDisk: true);
        return System.Convert.ToHexString(hash.GetHashAndReset());
    }

    private async Task Commit(JobRecord entry, CancellationToken token)
    {
        await AtomicFile.WriteAsync(Path.Combine(Folder(entry), "job.json"),
            JsonSerializer.SerializeToUtf8Bytes(entry, ServiceJson.Default.JobRecord), true, token);
        _jobs[entry.Status.Id] = entry;
    }

    private JobRecord Authorize(ServicePrincipal principal, Guid id) =>
        _jobs.TryGetValue(id, out var entry) && entry.IsOwnedBy(principal) ? entry
            : throw Failure(404, "JOB_NOT_FOUND", "找不到该作业。", "核对作业标识及账户。");

    private string Folder(JobRecord value) => Path.Combine(_configuration.Root, value.TenantId.ToString("N"), value.Status.Id.ToString("N"));
    private string Input(JobRecord value) => Path.Combine(Folder(value), "input" + value.InputExtension);
    private string Output(JobRecord value) => Path.Combine(Folder(value), "result" + DocumentStore.Extension(value.OutputFormat));
    private static JobRecord With(JobRecord record, WorksJobState state, string stage)
        => record with { Status = record.Status with { State = state, Stage = stage, UpdatedAt = DateTimeOffset.UtcNow } };
    private static bool IsActive(JobRecord job) => job.Status.State is WorksJobState.Queued or WorksJobState.Running or WorksJobState.CancelRequested;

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
        FixedPageEnvironment? Environment, PdfTextRecoveryReport? PdfTextRecovery, WorksConversionReport? Conversion);
}
