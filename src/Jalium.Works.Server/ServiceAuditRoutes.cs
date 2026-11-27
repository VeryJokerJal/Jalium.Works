using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal static class ServiceAuditRoutes
{
    internal static void Map(WebApplication app, Func<HttpContext, ServicePrincipal> principal)
    {
        app.MapGet("/v1/documents/{id:guid}/audit", (HttpContext context, DocumentArchive archive, ServiceAuditJournal journal,
            Guid id, Guid? after, int? limit, CancellationToken token) =>
            archive.ListAuditAsync(principal(context), journal, id, after, limit ?? 50, context, token))
            .WithAudit(RemoteServiceOperation.ReadDocumentAudit);

        app.MapGet("/v1/diagnostics", async (HttpContext context, ServiceAuditJournal journal, bool? download, CancellationToken token) =>
        {
            var subject = principal(context);
            var rows = await journal.ReadAsync(subject.TenantId, token);
            var own = rows.Where(row => row.ActorId == subject.SubjectId).ToArray();
            var events = own.Reverse().Take(100).Select(row => new RemoteServiceDiagnosticEvent(row.TraceId, row.Operation,
                row.Stage, row.Time, row.HttpStatus, row.DiagnosticCode, row.DurationMilliseconds)).ToImmutableArray();
            if (download is true)
                context.Response.Headers.ContentDisposition = "attachment; filename=\"jalium-works-diagnostics.json\"";
            return new RemoteServiceDiagnostics(1, typeof(ServiceAuditRoutes).Assembly.GetName().Version?.ToString(3) ?? "unknown",
                RuntimeFeature.IsDynamicCodeSupported ? "Managed" : "NativeAOT",
                OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "Other",
                RuntimeInformation.ProcessArchitecture.ToString(), DateTimeOffset.UtcNow, ServiceAuditJournal.Integrity,
                own.Count(row => row.HttpStatus is >= 200 and < 400), own.Count(row => row.HttpStatus is >= 400 and < 500),
                own.Count(row => row.HttpStatus is >= 500), own.Count(row => row.Stage == RemoteAuditStage.Disconnected),
                own.Count(row => row.Stage == RemoteAuditStage.WorkerSucceeded), own.Count(row => row.Stage == RemoteAuditStage.WorkerFailed),
                events);
        });
    }
}

internal sealed partial class DocumentArchive
{
    internal Task<RemoteDocumentAuditPage> ListAuditAsync(ServicePrincipal caller, ServiceAuditJournal journal,
        Guid id, Guid? after, int limit, HttpContext context, CancellationToken token)
        => Locked(async () =>
        {
            var (record, _) = await Authorize(caller, id, RemoteDocumentRole.Owner, token);
            ServiceAuditScope.SetResource(context, id, record.Current.Revision);
            return await journal.ReadDocumentAsync(caller.TenantId, id, after, limit, ServiceAuditScope.GetTraceId(context), token);
        }, token);
}
