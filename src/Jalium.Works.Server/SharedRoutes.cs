using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Microsoft.Net.Http.Headers;

namespace Jalium.Works.Server;

internal sealed record SharedRoute(bool Unlock);

internal static partial class SharedRoutes
{
    internal static readonly object TicketKey = new();

    internal static void Map(WebApplication app, Func<HttpContext, ServicePrincipal> principal, Func<HttpContext, ServicePrincipal?> authenticated)
    {
        var owner = app.MapGroup("/v1/documents/{id:guid}/links");
        owner.MapPost("", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteLinkOptions, token, 4096);
            long? observedRevision = null;
            var created = await archive.CreateLinkAsync(principal(context), id, request, token,
                revision => { observedRevision = revision; ServiceAuditScope.SetResource(context, id, revision); });
            ServiceAuditScope.SetResource(context, id, observedRevision, created.Link.Id);
            return created;
        }).WithAudit(RemoteServiceOperation.CreateShareLink);
        owner.MapGet("", (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
            archive.ListLinksAsync(principal(context), id, token, revision => ServiceAuditScope.SetResource(context, id, revision)))
            .WithAudit(RemoteServiceOperation.ListShareLinks);
        owner.MapDelete("/{link:guid}", async (HttpContext context, DocumentArchive archive, Guid id, Guid link, CancellationToken token) =>
        {
            await archive.RevokeLinkAsync(principal(context), id, link, token,
                revision => ServiceAuditScope.SetResource(context, id, revision, link));
            return TypedResults.NoContent();
        }).WithAudit(RemoteServiceOperation.RevokeShareLink);

        app.MapPost("/v1/shared/open", async (HttpContext context, DocumentArchive archive, ServiceAuditJournal audit, CancellationToken token) =>
        {
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteLinkUnlock, token, 4096);
            var (grant, ticket) = await archive.UnlockLinkAsync(authenticated(context), request, token);
            await RecordUnlockAsync(context, audit, ticket, grant.Document.Version.Revision, token);
            return grant;
        }).WithMetadata(new SharedRoute(Unlock: true)).RequireRateLimiting("share-unlock");

        var shared = app.MapGroup("/v1/shared").WithMetadata(new SharedRoute(Unlock: false));
        shared.MapGet("", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            var document = await archive.GetSharedAsync(ticket, token);
            Record(context, ticket, document.Version.Revision);
            return document;
        }).WithAudit(RemoteServiceOperation.ReadSharedLink);
        shared.MapDelete("/admission", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            await archive.ReleaseSharedCapacityAsync(Ticket(context), token);
            return TypedResults.NoContent();
        }).WithAudit(RemoteServiceOperation.ReleaseSharedCapacity);
        shared.MapGet("/artifact", async (HttpContext context, DocumentArchive archive, long? revision, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            var source = await archive.SharedArtifactAsync(ticket, download: true, token);
            Record(context, ticket, source.Version.Revision);
            if (revision is { } expected && expected != source.Version.Revision)
                throw ConversionQueue.Failure(409, "REVISION_CONFLICT", "共享文件已有更新。", "重新获取当前文件后继续下载。", true);
            return Results.File(source.Path, "application/octet-stream", source.Version.Name,
                lastModified: source.Version.SourceFile?.LastModifiedAt ?? source.Version.CreatedAt,
                entityTag: new EntityTagHeaderValue($"\"{source.Version.Sha256}\""), enableRangeProcessing: true);
        }).WithAudit(RemoteServiceOperation.DownloadSharedDocument);
        shared.MapGet("/editing/{revision:long}", async (HttpContext context, DocumentArchive archive, long revision, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            bool workbookCoordinates = context.Request.Headers["X-Works-Workbook-Coordinates"] == "1";
            var content = await archive.OpenSharedEditingAsync(ticket, revision, workbookCoordinates, token);
            Record(context, ticket, revision);
            return Results.File(content, "application/octet-stream", "document.jwork");
        }).WithAudit(RemoteServiceOperation.ReadSharedLink);
        shared.MapPut("/editing", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            if (!long.TryParse(context.Request.Headers["X-Works-Base-Revision"], NumberStyles.None, CultureInfo.InvariantCulture, out long baseline) ||
                !Guid.TryParse(context.Request.Headers["Idempotency-Key"], out Guid key) || key == Guid.Empty)
                throw DocumentArchive.Invalid("请提供基线修订和幂等键。");
            using var admittedWrite = await archive.CheckSharedOperationAsync(ticket, RemoteLinkAccess.Edit, token);
            var revision = await archive.SubmitSharedEditingAsync(ticket, baseline, key, context.Request.Body, token);
            Record(context, ticket, revision.Revision);
            return revision;
        }).WithAudit(RemoteServiceOperation.EditSharedDocument);
        MapMerge(shared, "/editing/merge", DocumentKind.Text);
        MapMerge(shared, "/editing/merge-workbook", DocumentKind.Workbook);
        MapMerge(shared, "/editing/merge-presentation", DocumentKind.Presentation);
        MapPresentationLeases(app, shared, principal);
        shared.MapPost("/commands", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteApplyRequest, token);
            using var admittedWrite = await archive.CheckSharedOperationAsync(ticket, RemoteLinkAccess.Comment, token);
            var revision = await archive.ApplySharedAsync(ticket, request, token);
            Record(context, ticket, revision.Revision);
            return revision;
        }).WithAudit(RemoteServiceOperation.EditSharedDocument);

        shared.MapPost("/preview", PreparePreviewAsync).WithAudit(RemoteServiceOperation.PreviewSharedDocument);
        shared.MapGet("/preview/{revision:long}", ReadPreviewAsync).WithAudit(RemoteServiceOperation.PreviewSharedDocument);
        MapReview(shared);
        MapFolderLinks(app, principal, authenticated);
        MapLinkDelegations(app.MapGroup("/v1/documents/{id:guid}/link-delegations"), principal, folder: false);
        MapLinkDelegations(app.MapGroup("/v1/files/folders/{id:guid}/link-delegations"), principal, folder: true);
        MapLandingPage(app);
    }

    private static void MapMerge(RouteGroupBuilder shared, string path, DocumentKind kind)
    {
        shared.MapPut(path, async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            if (!long.TryParse(context.Request.Headers["X-Works-Base-Revision"], NumberStyles.None, CultureInfo.InvariantCulture, out long baseline) ||
                !Guid.TryParse(context.Request.Headers["Idempotency-Key"], out Guid key) || key == Guid.Empty)
                throw DocumentArchive.Invalid("请提供合并基线和幂等键。");
            using var admittedWrite = await archive.CheckSharedOperationAsync(ticket, RemoteLinkAccess.Edit, token);
            var version = await archive.MergeSharedAsync(ticket, kind, baseline, key, context.Request.Body, token);
            Record(context, ticket, version.Revision);
            return version;
        }).WithAudit(RemoteServiceOperation.EditSharedDocument);
        shared.MapGet(path + "/{key:guid}", async (HttpContext context, DocumentArchive archive, Guid key, bool? before,
            CancellationToken token) =>
        {
            var ticket = Ticket(context);
            var source = await archive.OpenSharedMergeAsync(ticket, kind, key, before == true, token);
            Record(context, ticket, source.Revision);
            return Results.File(source.Content, "application/octet-stream", "document.jwork");
        }).WithAudit(RemoteServiceOperation.ReadSharedLink);
    }

    private static void MapReview(RouteGroupBuilder shared)
    {
        shared.MapGet("/review", async (HttpContext context, DocumentArchive archive, int? position, string? cell,
            int? offset, bool? detached, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            var page = await archive.ReadSharedReviewAsync(ticket, position ?? 1, cell, offset ?? 0, detached == true, token);
            Record(context, ticket, page.Revision);
            return page;
        }).WithAudit(RemoteServiceOperation.ReadSharedReview);

        shared.MapGet("/review/recipients", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            ServiceAuditScope.SetResource(context, ticket.ResourceId, relatedSubject: ticket.Identity.Link);
            return await archive.ListReviewRecipientsAsync(ticket, token);
        }).WithAudit(RemoteServiceOperation.ReadReviewRecipients);

        shared.MapPost("/review", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteReviewPost, token, 192 * 1024);
            Record(context, ticket, request.BaseRevision);
            using var admittedWrite = await archive.CheckSharedOperationAsync(ticket, RemoteLinkAccess.Comment, token);
            var version = await archive.PostSharedReviewAsync(ticket, request, token);
            Record(context, ticket, version.Revision);
            return version;
        }).WithAudit(RemoteServiceOperation.PostSharedComment);

        shared.MapPost("/review/tasks", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteReviewTaskAssignment, token, 4096);
            Record(context, ticket, request.BaseRevision);
            using var admittedWrite = await archive.CheckSharedOperationAsync(ticket, RemoteLinkAccess.Comment, token);
            return await archive.AssignReviewTaskAsync(ticket, request, token);
        }).WithAudit(RemoteServiceOperation.AssignReviewTask);

        shared.MapPost("/review/resolution", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            var update = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteReviewResolution, token, 4096);
            Record(context, ticket, update.BaseRevision);
            using var admittedWrite = await archive.CheckSharedOperationAsync(ticket, RemoteLinkAccess.Edit, token);
            var version = await archive.SetSharedReviewResolutionAsync(ticket, update, token);
            Record(context, ticket, version.Revision);
            return version;
        }).WithAudit(RemoteServiceOperation.SetSharedReviewResolution);

        shared.MapPost("/review/anchor", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var ticket = Ticket(context);
            var repair = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteReviewAnchorRepair, token, 8192);
            Record(context, ticket, repair.BaseRevision);
            using var admittedWrite = await archive.CheckSharedOperationAsync(ticket, RemoteLinkAccess.Edit, token);
            var version = await archive.RepairSharedReviewAnchorAsync(ticket, repair, token);
            Record(context, ticket, version.Revision);
            return version;
        }).WithAudit(RemoteServiceOperation.RepairSharedReviewAnchor);
    }

    private static async Task RecordUnlockAsync(HttpContext context, ServiceAuditJournal audit, DocumentArchive.LinkTicket ticket,
        long? revision, CancellationToken token)
    {
        var scope = new ServiceAuditScope(ticket.Principal, RemoteServiceOperation.ReadSharedLink, ticket.ResourceId, revision);
        await scope.StartAsync(context, audit);
        ServiceAuditScope.SetResource(context, ticket.ResourceId, revision, ticket.Identity.Link);
        await scope.CompleteAsync(audit, 200, null, token.IsCancellationRequested);
    }

    private static async Task<RemoteSharedPreview> PreparePreviewAsync(HttpContext context, DocumentArchive archive, ConversionQueue queue,
        CancellationToken token)
    {
        var ticket = Ticket(context);
        var source = await archive.SharedArtifactAsync(ticket, download: false, token);
        Record(context, ticket, source.Version.Revision);
        if (source.Kind == DocumentKind.Pdf)
            return new(source.Version.Revision, WorksJobState.Succeeded);

        var (owner, key) = PreviewIdentity(ticket, source.Version);
        var job = await queue.FindByRequestAsync(owner, key, token);
        if (job is null)
        {
            string extension = Path.GetExtension(source.Version.Name).ToLowerInvariant();
            if (!ConversionQueue.IsExtension(extension)) extension = ".bin";
            await using var input = File.OpenRead(source.Path);
            job = await queue.SubmitAsync(owner, input, key, extension, DocumentFormat.Pdf, allowLoss: true, token,
                auditTraceId: ServiceAuditScope.GetTraceId(context));
        }
        return new(source.Version.Revision, job.State, job.Error);
    }

    private static async Task<IResult> ReadPreviewAsync(HttpContext context, DocumentArchive archive, ConversionQueue queue, long revision,
        CancellationToken token)
    {
        var ticket = Ticket(context);
        var source = await archive.SharedArtifactAsync(ticket, download: false, token);
        RequirePreviewRevision(source.Version.Revision, revision);
        Record(context, ticket, revision);
        if (source.Kind == DocumentKind.Pdf)
            return Results.File(await archive.OpenSharedPdfPreviewAsync(ticket, source.Path, source.Version, source.Access != RemoteLinkAccess.View, token), "application/pdf");
        var (owner, key) = PreviewIdentity(ticket, source.Version);
        var job = await queue.FindByRequestAsync(owner, key, token);
        if (job is null)
            throw ConversionQueue.Failure(409, "ARTIFACT_NOT_READY", "预览尚未生成。", "先请求生成预览。", true);
        string path = await queue.ArtifactAsync(owner, job.Id, token);
        var refreshed = await archive.GetSharedAsync(ticket, token);
        RequirePreviewRevision(refreshed.Version.Revision, revision);
        return Results.File(path, "application/pdf");
    }

    private static void RequirePreviewRevision(long actual, long requested)
    {
        if (actual != requested)
            throw ConversionQueue.Failure(409, "REVISION_CONFLICT", "预览对应的版本已更新。", "重新获取当前预览。", true);
    }

    private static (ServicePrincipal Owner, Guid Key) PreviewIdentity(DocumentArchive.LinkTicket ticket, RemoteDocumentVersion version)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"preview/{ticket.Identity.Tenant:N}/{ticket.ResourceId:N}/{version.Revision}/{version.Sha256}")), digest);
        var owner = new ServicePrincipal(ticket.Identity.Tenant, new Guid(digest[..16]));
        return (owner, new Guid(digest[16..]));
    }

    internal static DocumentArchive.LinkTicket Ticket(HttpContext context) =>
        (DocumentArchive.LinkTicket)context.Items[TicketKey]!;

    private static void Record(HttpContext context, DocumentArchive.LinkTicket ticket, long revision) =>
        ServiceAuditScope.SetResource(context, ticket.ResourceId, revision, ticket.Identity.Link);
}
