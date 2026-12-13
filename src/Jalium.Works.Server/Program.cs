using System.Globalization;
using System.Net;
using System.Threading.RateLimiting;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Server;

if (args is [SharedPdfPreviewCommand.Name, ..])
{
    Environment.ExitCode = await SharedPdfPreviewCommand.RunAsync(args);
    return;
}

if (args is ["backup" or "restore", ..])
{
    Environment.ExitCode = await ServiceBackupCommand.RunAsync(args);
    return;
}

var builder = WebApplication.CreateSlimBuilder(args);
var configuration = ServiceConfiguration.Load(builder.Configuration);
Directory.CreateDirectory(configuration.Root);
using var storageLease = ServiceStorageLease.Acquire(configuration.Root);
await configuration.Administration.LoadAsync(CancellationToken.None);
builder.WebHost.UseKestrelHttpsConfiguration();
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = ConversionQueue.MaximumInputBytes);
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://127.0.0.1:5184");
builder.Services.AddSingleton(configuration);
builder.Services.AddSingleton<ConversionQueue>();
builder.Services.AddSingleton<DocumentArchive>();
builder.Services.AddSingleton<DocumentUploadStore>();
builder.Services.AddSingleton<ServiceAuditJournal>();
builder.Services.AddHostedService(services => services.GetRequiredService<ConversionQueue>());
builder.Services.AddHostedService(services => services.GetRequiredService<DocumentUploadStore>());
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddPolicy("device-login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
        }));
    options.AddPolicy("share-unlock", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
        }));
});
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, ServiceJson.Default);
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, WorksProtocolJson.Default);
});

var app = builder.Build();
var subjectKey = new object();
var audit = app.Services.GetRequiredService<ServiceAuditJournal>();
var access = app.Services.GetRequiredService<DocumentArchive>();
app.UseRouting();
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/v1"))
    {
        await next(context);
        return;
    }
    ServiceAuditScope? scope = null;
    bool recorded = false;
    string? diagnostic = null;
    bool disconnected = false;
    async Task WriteFailure(int status, WorksDiagnostic issue)
    {
        diagnostic = issue.Code;
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(scope is null ? issue : issue with { TraceId = scope.Trace },
            WorksProtocolJson.Default.WorksDiagnostic, cancellationToken: context.RequestAborted);
    }

    try
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps && (context.Connection.RemoteIpAddress is not { } host || !IPAddress.IsLoopback(host)))
            throw ConversionQueue.Failure(403, "TRANSPORT_REQUIRED", "远程请求需要 HTTPS。", "使用服务的 HTTPS 入口。");
        var shareRoute = context.GetEndpoint()?.Metadata.GetMetadata<SharedRoute>();
        var ticket = shareRoute is { Unlock: false } ? access.ReadLinkTicket(context.Request) : null;
        var principal = ticket?.Principal ?? configuration.Authenticate(context);
        if (principal is null && shareRoute is not { Unlock: true } && !SessionRoutes.AcceptsSignIn(context))
            throw ConversionQueue.Failure(401, "AUTH_REQUIRED", "需要有效的服务凭据。", "使用管理员分配的访问令牌。");
        context.Items[subjectKey] = principal;
        if (ticket is not null) context.Items[SharedRoutes.TicketKey] = ticket;
        if (principal is not null) scope = ServiceAuditScope.ForRequest(context, principal);
        if (scope is not null)
        {
            await scope.StartAsync(context, audit);
            recorded = true;
            if (ticket is not null) ServiceAuditScope.SetResource(context, ticket.ResourceId, relatedSubject: ticket.Identity.Link);
        }
        await next(context);
    }
    catch (JobFailure error) when (!context.Response.HasStarted)
    {
        if (error.Status == 401)
            context.Response.Headers.WWWAuthenticate = "Bearer";
        await WriteFailure(error.Status, error.Issue);
    }
    catch (WorksSdkException error) when (!context.Response.HasStarted)
    {
        var status = error.Diagnostic.Code switch
        {
            "PERMISSION_DENIED" or "WORKSHEET_PROTECTED" => 403,
            "DOCUMENT_CORRUPT" => 422,
            "FORMAT_UNSUPPORTED" => 415,
            "REVISION_CONFLICT" or "EXPORT_LOSS_BLOCKED" or "IDEMPOTENCY_CONFLICT" or "ADVANCED_FILTER_OVERWRITE" => 409,
            "RESOURCE_LIMIT" => 413,
            "SOURCE_NOT_FOUND" => 404,
            "FEATURE_UNSUPPORTED" or "INVALID_ARGUMENT" or "CELL_VALIDATION_FAILED" or "MERGED_CELL_CONFLICT" or
                "SPILL_DESTINATION_READ_ONLY" or "FIXED_ARRAY_EDIT_CONFLICT" or "PIVOT_EDIT_CONFLICT" => 400,
            _ => 500
        };
        await WriteFailure(status, error.Diagnostic);
    }
    catch (BadHttpRequestException error) when (error.StatusCode == 413 && !context.Response.HasStarted)
    {
        var failure = ConversionQueue.Failure(413, "RESOURCE_LIMIT", "请求超出接口的大小预算。", "拆分输入后重试。");
        await WriteFailure(failure.Status, failure.Issue);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { disconnected = true; }
    catch (Exception error) when (!context.Response.HasStarted)
    {
        app.Logger.LogError("Works API request failed for {TraceId}: {ErrorKind}", scope?.Trace ?? context.TraceIdentifier, error.GetType().Name);
        var failure = ConversionQueue.Failure(500, "INTERNAL_ERROR", "服务暂时无法处理作业。", "使用追踪标识由管理员检查服务状态。", true);
        await WriteFailure(failure.Status, failure.Issue);
    }
    catch
    {
        diagnostic = "INTERNAL_ERROR";
        disconnected = true;
        throw;
    }
    finally
    {
        if (recorded && scope is not null)
        {
            try
            {
                await scope.CompleteAsync(audit, context.Response.StatusCode, diagnostic,
                    disconnected || context.RequestAborted.IsCancellationRequested);
            }
            catch (Exception error)
            {
                app.Logger.LogError("Works audit completion failed for {TraceId}: {ErrorKind}", scope.Trace, error.GetType().Name);
            }
        }
    }
});
app.UseRateLimiter();

ServicePrincipal Principal(HttpContext context) => (ServicePrincipal)context.Items[subjectKey]!;

static Guid JobRequestKey(HttpRequest request)
{
    if (!Guid.TryParse(request.Headers["Idempotency-Key"], out var key) || key == Guid.Empty)
        throw ConversionQueue.Failure(400, "INVALID_ARGUMENT", "请求缺少有效幂等键。", "使用 Idempotency-Key 发送 GUID。");
    return key;
}

static string JobUploadExtension(HttpRequest request)
{
    if (request.ContentLength is > ConversionQueue.MaximumInputBytes)
        throw ConversionQueue.Failure(413, "RESOURCE_LIMIT", "上传文件超过 96 MB。", "拆分输入后重试。");
    string encoded = request.Headers["X-Works-Filename"].ToString();
    if (encoded.Length is 0 or > 768)
        throw ConversionQueue.Failure(400, "INVALID_ARGUMENT", "请求缺少有效文件名提示。", "使用 X-Works-Filename 发送编码后的文件名。");
    string extension = Path.GetExtension(Uri.UnescapeDataString(encoded)).ToLowerInvariant();
    return ConversionQueue.IsExtension(extension) ? extension : ".bin";
}

static bool TryNamedJobOption<T>(string? name, out T value) where T : struct, Enum =>
    Enum.TryParse(name, ignoreCase: true, out value) && Enum.IsDefined(value) &&
    string.Equals(name, value.ToString(), StringComparison.OrdinalIgnoreCase);

static WorksJobOptions ReadJobOptions(IQueryCollection query)
{
    var priority = WorksJobPriority.Normal;
    if (query.TryGetValue("priority", out var suppliedPriority) &&
        (suppliedPriority.Count != 1 || !TryNamedJobOption(suppliedPriority[0], out priority)))
        throw ConversionQueue.Failure(400, "INVALID_ARGUMENT", "转换作业优先级无效。", "使用 Low、Normal 或 High。");

    int maximumAttempts = WorksJobOptions.DefaultMaximumAttempts;
    if (query.TryGetValue("maximumAttempts", out var suppliedAttempts) &&
        (suppliedAttempts.Count != 1 ||
            !int.TryParse(suppliedAttempts[0], NumberStyles.None, CultureInfo.InvariantCulture, out maximumAttempts) ||
            !WorksJobOptions.IsValidAttemptCount(maximumAttempts)))
        throw ConversionQueue.Failure(400, "INVALID_ARGUMENT", "转换作业最大尝试次数无效。", "使用 1 至 5 的整数。");

    return new(priority, maximumAttempts);
}

static PngPageOptions ReadPngOptions(IQueryCollection query)
{
    foreach (var (key, values) in query)
        if (values.Count != 1 || key.ToLowerInvariant() is not ("page" or "dpi" or "crop" or "background" or
            "at" or "culture" or "priority" or "maximumattempts"))
            throw ConversionQueue.Failure(400, "INVALID_ARGUMENT", "PNG 作业包含未知或重复的查询参数。",
                "每个 PNG 页面或调度选项只应出现一次。");

    var defaults = new PngPageOptions();
    int page = defaults.PageNumber;
    if (Value("page") is { } rawPage && !int.TryParse(rawPage, NumberStyles.None, CultureInfo.InvariantCulture, out page))
        throw InvalidPngOption("PNG 页码无效。");

    double dpi = defaults.Dpi;
    if (Value("dpi") is { } rawDpi && !TryPngNumber(rawDpi, out dpi))
        throw InvalidPngOption("PNG 分辨率无效。");

    var background = defaults.Background;
    if (Value("background") is { } rawBackground && !TryNamedJobOption(rawBackground, out background))
        throw InvalidPngOption("PNG 背景必须使用 Document、White 或 Transparent。");

    LogicalBounds? clip = null;
    if (Value("crop") is { } rawCrop)
    {
        var parts = rawCrop.Split(',');
        if (parts.Length != 4 || !TryPngNumber(parts[0], out double x) || !TryPngNumber(parts[1], out double y) ||
            !TryPngNumber(parts[2], out double width) || !TryPngNumber(parts[3], out double height))
            throw InvalidPngOption("PNG 裁剪需要以点为单位的四个数字 x,y,width,height。");
        clip = new(x, y, width, height);
    }

    DateTimeOffset? calculationTime = null;
    if (Value("at") is { } rawTime)
    {
        string[] formats =
        [
            "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
            "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"
        ];
        if (!DateTimeOffset.TryParseExact(rawTime, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedTime))
            throw InvalidPngOption("渲染计算时间需要带时区偏移的 ISO 8601 时间。");
        calculationTime = parsedTime;
    }

    try { return RemotePngOptions.Normalize(new(page, dpi, clip, background, calculationTime) { CultureName = Value("culture") }); }
    catch (ArgumentException error) { throw InvalidPngOption(error.Message); }

    string? Value(string key) => query.TryGetValue(key, out var values) ? values[0] ?? "" : null;
}

static bool TryPngNumber(string text, out double number) =>
    double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);

static JobFailure InvalidPngOption(string message) =>
    ConversionQueue.Failure(400, "INVALID_ARGUMENT", message, "核对 PNG 页码、分辨率、裁剪、背景、日期和区域设置。");

DocumentRoutes.Map(app, Principal);
DocumentUploadRoutes.Map(app, Principal);
SharedRoutes.Map(app, Principal, context => context.Items[subjectKey] as ServicePrincipal);
PresenceRoutes.Map(app, Principal);
FileSpaceRoutes.Map(app, Principal);
InboxRoutes.Map(app, Principal);
ReviewTaskRoutes.Map(app, Principal);
ApprovalRoutes.Map(app, Principal);
ServicePortabilityRoutes.Map(app, Principal);
ServiceAuditRoutes.Map(app, Principal);
AdministrationRoutes.Map(app, Principal);
SessionRoutes.Map(app, configuration, Principal);

app.MapGet("/healthz", () => TypedResults.Ok(new HealthStatus("ready")));
app.MapPost("/v1/render-jobs", async (HttpContext ctx, ConversionQueue queue, CancellationToken token) =>
{
    var upload = ctx.Request;
    var key = JobRequestKey(upload);
    if (!TryNamedJobOption<DocumentFormat>(upload.Query["format"], out var outputFormat))
        throw ConversionQueue.Failure(400, "FORMAT_UNSUPPORTED", "输出格式无效。", "例如使用 Pdf、Works、Docx、Rtf、Xlsx、Ods、Pptx 或 Text。");
    string extension = JobUploadExtension(upload);
    bool allowLoss = false;
    if (upload.Query.TryGetValue("allowLoss", out var flag) && !bool.TryParse(flag, out allowLoss))
        throw ConversionQueue.Failure(400, "INVALID_ARGUMENT", "兼容性转换标记无效。", "使用 true 或 false。");
    var options = ReadJobOptions(upload.Query);
    var job = await queue.SubmitAsync(Principal(ctx), upload.Body, key, extension, outputFormat, allowLoss, token,
        auditTraceId: ServiceAuditScope.GetTraceId(ctx), options: options);
    ServiceAuditScope.SetResource(ctx, job.Id);
    return TypedResults.Accepted($"/v1/jobs/{job.Id:D}", job);
}).WithAudit(RemoteServiceOperation.SubmitJob);
app.MapPost("/v1/render-jobs/png", async (HttpContext ctx, ConversionQueue queue, CancellationToken token) =>
{
    var upload = ctx.Request;
    var key = JobRequestKey(upload);
    string extension = JobUploadExtension(upload);
    var pngOptions = ReadPngOptions(upload.Query);
    var options = ReadJobOptions(upload.Query);
    var job = await queue.SubmitPngAsync(Principal(ctx), upload.Body, key, extension, pngOptions, token,
        auditTraceId: ServiceAuditScope.GetTraceId(ctx), options: options);
    ServiceAuditScope.SetResource(ctx, job.Id);
    return TypedResults.Accepted($"/v1/jobs/{job.Id:D}", job);
}).WithAudit(RemoteServiceOperation.SubmitJob);

app.MapPost("/v1/validation-jobs", async (HttpContext ctx, ConversionQueue queue, CancellationToken token) =>
{
    var upload = ctx.Request;
    var key = JobRequestKey(upload);
    string extension = JobUploadExtension(upload);
    if (upload.Query.Keys.Any(name => !name.Equals("priority", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("maximumAttempts", StringComparison.OrdinalIgnoreCase)))
        throw ConversionQueue.Failure(400, "INVALID_ARGUMENT", "文档验证作业包含未知的查询参数。",
            "使用 priority 和 maximumAttempts 设置作业调度。");
    var options = ReadJobOptions(upload.Query);
    var job = await queue.SubmitValidationAsync(Principal(ctx), upload.Body, key, extension, token,
        auditTraceId: ServiceAuditScope.GetTraceId(ctx), options: options);
    ServiceAuditScope.SetResource(ctx, job.Id);
    return TypedResults.Accepted($"/v1/jobs/{job.Id:D}", job);
}).WithAudit(RemoteServiceOperation.SubmitJob);

app.MapGet("/v1/jobs/{id:guid}", async (HttpContext ctx, ConversionQueue queue, Guid id, CancellationToken token)
    => TypedResults.Ok(await queue.GetAsync(Principal(ctx), id, token))).WithAudit(RemoteServiceOperation.ReadJob);
app.MapDelete("/v1/jobs/{id:guid}", async (HttpContext ctx, ConversionQueue queue, Guid id, CancellationToken token)
    => TypedResults.Ok(await queue.CancelAsync(Principal(ctx), id, token))).WithAudit(RemoteServiceOperation.CancelJob);
app.MapPost("/v1/jobs/{id:guid}/replay", async (HttpContext ctx, ConversionQueue queue, Guid id, CancellationToken token) =>
{
    var job = await queue.ReplayAsync(Principal(ctx), id, JobRequestKey(ctx.Request), token, ServiceAuditScope.GetTraceId(ctx));
    return TypedResults.Accepted($"/v1/jobs/{job.Id:D}", job);
}).WithAudit(RemoteServiceOperation.ReplayJob);
app.MapPost("/v1/jobs/{id:guid}/retry", async (HttpContext ctx, ConversionQueue queue, Guid id, CancellationToken token) =>
{
    var job = await queue.RetryAsync(Principal(ctx), id, JobRequestKey(ctx.Request), token, ServiceAuditScope.GetTraceId(ctx));
    ServiceAuditScope.SetResource(ctx, job.Id);
    return TypedResults.Accepted($"/v1/jobs/{job.Id:D}", job);
}).WithAudit(RemoteServiceOperation.RetryJob);
app.MapGet("/v1/jobs/{id:guid}/artifact", async (HttpContext ctx, ConversionQueue queue, Guid id, CancellationToken token) =>
{
    string path = await queue.ArtifactAsync(Principal(ctx), id, token);
    var contentType = Path.GetExtension(path) switch
    {
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".rtf" => "application/rtf",
        ".json" => "application/json",
        _ => "application/octet-stream"
    };
    return Results.File(path, contentType,
        $"works-{id:N}{Path.GetExtension(path)}", enableRangeProcessing: true);
}).WithAudit(RemoteServiceOperation.DownloadJob);
await app.RunAsync();
