using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal static partial class SharedRoutes
{
    private static void MapFolderLinks(WebApplication app, Func<HttpContext, ServicePrincipal> principal,
        Func<HttpContext, ServicePrincipal?> authenticated)
    {
        var owner = app.MapGroup("/v1/files/folders/{id:guid}/links");
        owner.MapPost("", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            ServiceAuditScope.SetResource(context, id);
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteLinkOptions, token, 4096);
            var link = await archive.CreateFolderLinkAsync(principal(context), id, request, token);
            ServiceAuditScope.SetResource(context, id, relatedSubject: link.Link.Id);
            return link;
        }).WithAudit(RemoteServiceOperation.CreateShareLink);
        owner.MapGet("", (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            ServiceAuditScope.SetResource(context, id);
            return archive.ListFolderLinksAsync(principal(context), id, token);
        }).WithAudit(RemoteServiceOperation.ListShareLinks);
        owner.MapDelete("/{link:guid}", async (HttpContext context, DocumentArchive archive, Guid id, Guid link, CancellationToken token) =>
        {
            ServiceAuditScope.SetResource(context, id, relatedSubject: link);
            await archive.RevokeFolderLinkAsync(principal(context), id, link, token);
            return TypedResults.NoContent();
        }).WithAudit(RemoteServiceOperation.RevokeShareLink);

        app.MapPost("/v1/shared-folder/open", async (HttpContext context, DocumentArchive archive, ServiceAuditJournal audit,
            CancellationToken token) =>
        {
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteLinkUnlock, token, 4096);
            var (grant, ticket) = await archive.UnlockFolderLinkAsync(authenticated(context), request, token, SessionRoutes.Device(context));
            await RecordUnlockAsync(context, audit, ticket, null, token);
            return grant;
        }).WithMetadata(new SharedRoute(Unlock: true)).RequireRateLimiting("share-unlock");

        var shared = app.MapGroup("/v1/shared-folder").WithMetadata(new SharedRoute(Unlock: false));
        shared.MapGet("", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            var folder = await archive.GetSharedFolderAsync(ticket, token);
            Record(context, ticket, folder.FileSpaceRevision);
            return folder;
        }).WithAudit(RemoteServiceOperation.ReadSharedLink);
        shared.MapPost("/files/{file:guid}", async (HttpContext context, DocumentArchive archive, Guid file, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            var grant = await archive.OpenSharedFolderFileAsync(ticket, file, token);
            ServiceAuditScope.SetResource(context, file, grant.Document.Version.Revision, ticket.Identity.Link);
            return grant;
        }).WithAudit(RemoteServiceOperation.ReadSharedLink);
    }
}
