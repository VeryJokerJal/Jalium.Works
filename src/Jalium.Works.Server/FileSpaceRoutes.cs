using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal static class FileSpaceRoutes
{
    internal static void Map(WebApplication app, Func<HttpContext, ServicePrincipal> principal)
    {
        var files = app.MapGroup("/v1/files");
        files.MapGet("", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var view = await archive.ReadFileSpaceAsync(principal(context), token);
            return TypedResults.Json(view, FileSpaceProtocolJson.Default.RemoteFileSpaceSnapshot);
        }).WithAudit(RemoteServiceOperation.ReadFileSpace);

        files.MapPost("/changes", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var request = await DocumentRoutes.ReadJson(context, FileSpaceProtocolJson.Default.RemoteFileSpaceRequest, token, 4096);
            if (request.Change is MoveRemoteFile move) ServiceAuditScope.SetResource(context, move.DocumentId);
            if (request.Change is SetRemoteFileTrash trash) ServiceAuditScope.SetResource(context, trash.DocumentId);
            var result = await archive.ChangeFileSpaceAsync(principal(context), request, token);
            return TypedResults.Json(result, FileSpaceProtocolJson.Default.RemoteFileSpaceResult);
        }).WithAudit(RemoteServiceOperation.ChangeFileSpace);
    }
}
