using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal static partial class SharedRoutes
{
    private static void MapLinkDelegations(RouteGroupBuilder group, Func<HttpContext, ServicePrincipal> principal, bool folder)
    {
        group.MapGet("", (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            ServiceAuditScope.SetResource(context, id);
            var caller = principal(context);
            return folder ? archive.ListFolderLinkDelegationsAsync(caller, id, token) : archive.ListLinkDelegationsAsync(caller, id, token);
        }).WithAudit(RemoteServiceOperation.ListLinkDelegations);

        group.MapPost("", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            ServiceAuditScope.SetResource(context, id);
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteLinkDelegationRequest, token, 4096);
            ServiceAuditScope.SetResource(context, id, relatedSubject: request.SubjectId);
            var caller = principal(context);
            return await (folder ? archive.GrantFolderLinkDelegationAsync(caller, id, request, token) :
                archive.GrantLinkDelegationAsync(caller, id, request, token));
        }).WithAudit(RemoteServiceOperation.GrantLinkDelegation);

        group.MapDelete("/{grant:guid}", async (HttpContext context, DocumentArchive archive, Guid id, Guid grant, CancellationToken token) =>
        {
            ServiceAuditScope.SetResource(context, id, relatedSubject: grant);
            var caller = principal(context);
            _ = await (folder ? archive.RevokeFolderLinkDelegationAsync(caller, id, grant, token) :
                archive.RevokeLinkDelegationAsync(caller, id, grant, token));
            return TypedResults.NoContent();
        }).WithAudit(RemoteServiceOperation.RevokeLinkDelegation);
    }
}
