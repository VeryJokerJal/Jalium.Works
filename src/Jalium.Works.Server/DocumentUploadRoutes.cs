using Jalium.Works.Sdk;
using Microsoft.AspNetCore.Http.Features;

namespace Jalium.Works.Server;

internal static class DocumentUploadRoutes
{
    internal static void Map(WebApplication app, Func<HttpContext, ServicePrincipal> principal)
    {
        var uploads = app.MapGroup("/v1/documents/uploads");
        uploads.MapPost("", async (HttpContext context, DocumentUploadStore store, CancellationToken token) =>
        {
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteBeginDocumentUpload, token, 8192);
            var result = await store.BeginAsync(principal(context), request, token);
            ServiceAuditScope.SetResource(context, result.Id, result.Document?.CurrentVersion.Revision);
            return result;
        }).WithAudit(RemoteServiceOperation.BeginDocumentUpload);

        uploads.MapPut("/{id:guid}/chunks/{offset:long}", async (HttpContext context, DocumentUploadStore store, Guid id, long offset, CancellationToken token) =>
        {
            ServiceAuditScope.SetResource(context, id);
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = DocumentUploadStore.ChunkBytes;
            return await store.AppendAsync(principal(context), id, offset, context.Request.ContentLength,
                context.Request.Headers["X-Works-Chunk-Sha256"].ToString(), context.Request.Body, token);
        }).WithAudit(RemoteServiceOperation.AppendDocumentUpload);

        uploads.MapPost("/{id:guid}/complete", async (HttpContext context, DocumentUploadStore store, Guid id, CancellationToken token) =>
        {
            ServiceAuditScope.SetResource(context, id);
            var document = await store.CompleteAsync(principal(context), id, token);
            ServiceAuditScope.SetResource(context, document.Id, document.CurrentVersion.Revision);
            return document;
        }).WithAudit(RemoteServiceOperation.ImportDocument);

        uploads.MapPost("/{id:guid}/complete-revision", async (HttpContext context, DocumentUploadStore store, Guid id, CancellationToken token) =>
        {
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteBeginDocumentUpload, token, 8192);
            var receipt = await store.CompleteRevisionAsync(principal(context), id, request, token);
            ServiceAuditScope.SetResource(context, receipt.DocumentId, receipt.Version.Revision);
            return receipt;
        }).WithAudit(RemoteServiceOperation.EditDocument);

        uploads.MapDelete("/{id:guid}", async (HttpContext context, DocumentUploadStore store, Guid id, CancellationToken token) =>
        {
            ServiceAuditScope.SetResource(context, id);
            await store.CancelAsync(principal(context), id, token);
            return Results.NoContent();
        }).WithAudit(RemoteServiceOperation.CancelDocumentUpload);

        uploads.MapPost("/cancel", async (HttpContext context, DocumentUploadStore store, CancellationToken token) =>
        {
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteCancelDocumentUpload, token, 4096);
            var caller = principal(context);
            Guid id = store.CancelId(caller, request);
            ServiceAuditScope.SetResource(context, id);
            await store.CancelAsync(caller, id, token);
            return Results.NoContent();
        }).WithAudit(RemoteServiceOperation.CancelDocumentUpload);
    }
}
