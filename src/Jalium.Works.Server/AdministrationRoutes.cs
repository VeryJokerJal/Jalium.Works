using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal static class AdministrationRoutes
{
    internal static void Map(WebApplication app, Func<HttpContext, ServicePrincipal> principal)
    {
        app.MapGet("/v1/administration", async (HttpContext context, ServiceConfiguration configuration, ConversionQueue queue,
            DocumentArchive archive, DocumentUploadStore uploads, ServiceAuditJournal audit, CancellationToken token) =>
        {
            var caller = principal(context);
            var management = configuration.Administration;
            management.RequireAdministrator(caller);
            var tenant = caller.TenantId;
            var jobs = await queue.SnapshotAsync(tenant, token);
            var (pending, bytes) = await uploads.ReservationsAsync(tenant, token);
            var (editors, viewers) = await archive.SharedOccupancyAsync(tenant, token);
            var recent = await audit.ReadAsync(tenant, token);
            var activity = recent.Reverse().Where(e => e.Stage != RemoteAuditStage.Accepted &&
                (e.HttpStatus >= 400 || e.Operation == RemoteServiceOperation.ChangeTenantPolicy ||
                 e.Stage is RemoteAuditStage.WorkerFailed or RemoteAuditStage.Disconnected))
                .Take(50).Select(e => new RemoteServiceActivity(e.Time, e.ActorId, e.Operation, e.Stage, e.HttpStatus,
                    e.DiagnosticCode, e.TraceId, e.Revision));
            var history = management.History(tenant);
            return new RemoteAdministration(tenant, caller.SubjectId, DateTimeOffset.UtcNow,
                typeof(AdministrationRoutes).Assembly.GetName().Version?.ToString(3) ?? "unknown",
                File.Exists(configuration.Worker), configuration.Parallelism, editors, viewers, pending, bytes, jobs,
                management.Ceiling, management.Clamp(history[0].Policy), history, configuration.Members(tenant), [.. activity]);
        }).WithAudit(RemoteServiceOperation.ReadAdministration);

        app.MapPost("/v1/administration/policy", async (HttpContext context, ServiceConfiguration configuration,
            CancellationToken token) =>
        {
            var caller = principal(context);
            var management = configuration.Administration;
            management.RequireAdministrator(caller);
            var change = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemotePolicyChange, token, 65536);
            var trace = ServiceAuditScope.GetTraceId(context) ?? throw new InvalidOperationException("缺少管理审计上下文。");
            var result = await management.ChangeAsync(caller, change, trace, token);
            ServiceAuditScope.SetResource(context, caller.TenantId, result.Revision);
            return result;
        }).WithAudit(RemoteServiceOperation.ChangeTenantPolicy);
    }
}

internal sealed partial class ConversionQueue
{
    internal async Task<RemoteServiceQueue> SnapshotAsync(Guid tenant, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var rows = _jobs.Values.Where(job => job.TenantId == tenant).ToArray();
            var recent = rows.OrderByDescending(job => job.Status.UpdatedAt).ThenBy(job => job.Status.Id).Take(30)
                .Select(job => new RemoteServiceJob(job.Status.Id, job.SubjectId, job.Status.Format, job.Status.State,
                    job.Status.UpdatedAt, job.Status.Attempt, ServiceAuditScope.SafeCode((job.Status.Error ?? job.Status.LastAttemptError)?.Code),
                    job.Status.DeadLettered));
            return new(rows.Count(j => j.Status.State == WorksJobState.Queued),
                rows.Count(j => j.Status.State is WorksJobState.Running or WorksJobState.CancelRequested),
                rows.Count(IsSuccessful), rows.Count(j => j.Status.State == WorksJobState.Failed),
                rows.Count(j => j.Status.State == WorksJobState.Cancelled), _payloadQuota.Usage(tenant), [.. recent]);
        }
        finally { _gate.Release(); }
    }
}

internal sealed partial class DocumentArchive
{
    internal Task<(int Editors, int Viewers)> SharedOccupancyAsync(Guid tenant, CancellationToken token) =>
        Locked(() =>
        {
            var now = DateTimeOffset.UtcNow;
            int editors = 0, viewers = 0;
            foreach (var room in _sharedCapacity)
            {
                if (room.Key.Tenant != tenant) continue;
                foreach (var admission in room.Value.Values)
                {
                    if (!admission.IsOccupied(now)) continue;
                    if (admission.EffectiveAccess == RemoteLinkAccess.View) viewers++;
                    else editors++;
                }
            }
            return Task.FromResult((editors, viewers));
        }, token);
}
