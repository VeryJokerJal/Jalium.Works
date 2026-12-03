using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal static class PresenceRoutes
{
    internal static void Map(WebApplication app, Func<HttpContext, ServicePrincipal> principal)
    {
        var documents = app.MapGroup("/v1/documents/{id:guid}/presence");
        documents.MapGet("", (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
            archive.ReadPresenceAsync(principal(context), id, null, token));
        documents.MapPost("", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
            await archive.PulsePresenceAsync(principal(context), id, null, await ReadPulse(context, token), token));
        documents.MapDelete("/{connection:guid}", async (HttpContext context, DocumentArchive archive, Guid id, Guid connection,
            CancellationToken token) =>
        {
            await archive.LeavePresenceAsync(principal(context), id, null, connection, token);
            return TypedResults.NoContent();
        });

        var shared = app.MapGroup("/v1/shared/presence").WithMetadata(new SharedRoute(Unlock: false));
        shared.MapGet("", (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var ticket = SharedRoutes.Ticket(context);
            return archive.ReadPresenceAsync(ticket.Principal, ticket.ResourceId, ticket, token);
        });
        shared.MapPost("", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var ticket = SharedRoutes.Ticket(context);
            return await archive.PulsePresenceAsync(ticket.Principal, ticket.ResourceId, ticket, await ReadPulse(context, token), token);
        });
        shared.MapDelete("/{connection:guid}", async (HttpContext context, DocumentArchive archive, Guid connection,
            CancellationToken token) =>
        {
            var ticket = SharedRoutes.Ticket(context);
            await archive.LeavePresenceAsync(ticket.Principal, ticket.ResourceId, ticket, connection, token);
            return TypedResults.NoContent();
        });
    }

    private static Task<RemotePresencePulse> ReadPulse(HttpContext context, CancellationToken token) =>
        DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemotePresencePulse, token, 8 * 1024);
}
