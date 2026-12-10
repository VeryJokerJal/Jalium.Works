using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal static class InboxRoutes
{
    internal static void Map(WebApplication app, Func<HttpContext, ServicePrincipal> principal)
    {
        var group = app.MapGroup("/v1/inbox");
        group.MapGet("", (HttpContext context, DocumentArchive archive, CancellationToken token) =>
            archive.ReadInboxAsync(principal(context), token)).WithAudit(RemoteServiceOperation.ReadInbox);

        group.MapPut("/preferences", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var change = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteInboxPreferenceChange, token, 4096);
            return await archive.SetInboxPreferencesAsync(principal(context), change, token);
        }).WithAudit(RemoteServiceOperation.UpdateInbox);

        group.MapPost("/read", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteInboxReadRequest, token, 8192);
            return await archive.MarkInboxReadAsync(principal(context), request, token);
        }).WithAudit(RemoteServiceOperation.UpdateInbox);
    }
}
