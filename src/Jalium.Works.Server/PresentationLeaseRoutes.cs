using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal static partial class SharedRoutes
{
    private static void MapPresentationLeases(WebApplication app, RouteGroupBuilder shared, Func<HttpContext, ServicePrincipal> principal)
    {
        var documents = app.MapGroup("/v1/documents/{id:guid}/presentation-lease");
        documents.MapPut("", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemotePresentationWriteLeaseRequest, token, 4096);
            ServiceAuditScope.SetResource(context, id, request.BaseRevision);
            return await archive.AcquirePresentationLeaseAsync(principal(context), id, null, request, token);
        }).WithAudit(RemoteServiceOperation.EditDocument);
        documents.MapDelete("/{key:guid}", async (HttpContext context, DocumentArchive archive, Guid id, Guid key, CancellationToken token) =>
        {
            ServiceAuditScope.SetResource(context, id);
            await archive.ReleasePresentationLeaseAsync(principal(context), id, null, key, token);
            return TypedResults.NoContent();
        }).WithAudit(RemoteServiceOperation.EditDocument);

        shared.MapPut("/editing/presentation-lease", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemotePresentationWriteLeaseRequest, token, 4096);
            Record(context, ticket, request.BaseRevision);
            return await archive.AcquirePresentationLeaseAsync(ticket.Principal, ticket.ResourceId, ticket, request, token);
        }).WithAudit(RemoteServiceOperation.EditSharedDocument);
        shared.MapDelete("/editing/presentation-lease/{key:guid}", async (HttpContext context, DocumentArchive archive,
            Guid key, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            await archive.ReleasePresentationLeaseAsync(ticket.Principal, ticket.ResourceId, ticket, key, token);
            return TypedResults.NoContent();
        }).WithAudit(RemoteServiceOperation.EditSharedDocument);
    }
}
