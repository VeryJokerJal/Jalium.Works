using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal static class ReviewTaskRoutes
{
    internal static void Map(WebApplication app, Func<HttpContext, ServicePrincipal> principal)
    {
        var routes = app.MapGroup("/v1/review-tasks");
        routes.MapGet("", (HttpContext context, DocumentArchive archive, int? scope, bool? completed, int? offset, Guid? reveal,
            CancellationToken token) => archive.ListReviewTasksAsync(principal(context), (RemoteReviewTaskScope)(scope ?? 0),
                completed, offset ?? 0, reveal, token)).WithAudit(RemoteServiceOperation.ReadReviewTasks);

        routes.MapPost("/{documentId:guid}/{taskId:guid}/state", async (HttpContext context, DocumentArchive archive,
            Guid documentId, Guid taskId, CancellationToken token) =>
        {
            ServiceAuditScope.SetResource(context, documentId);
            var state = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteReviewTaskState, token, 4096);
            var task = await archive.SetReviewTaskStateAsync(principal(context), documentId, taskId, state, token);
            ServiceAuditScope.SetResource(context, documentId, task.Source.Revision);
            return task;
        }).WithAudit(RemoteServiceOperation.UpdateReviewTask);
    }
}
