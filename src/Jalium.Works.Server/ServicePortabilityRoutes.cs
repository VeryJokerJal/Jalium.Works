using System.Text.Json;
using Jalium.Works.Sdk;
using Microsoft.AspNetCore.Http.Features;

namespace Jalium.Works.Server;

internal static class ServicePortabilityRoutes
{
    internal static void Map(WebApplication app, Func<HttpContext, ServicePrincipal> principal)
    {
        app.MapPost("/v1/documents/portability", async (HttpContext context, DocumentArchive archive, ServiceAuditJournal journal, CancellationToken token) =>
        {
            var request = await ReadRequestAsync(context, token);
            var archiveStream = await archive.ExportPortabilityAsync(principal(context), request, context, journal, token);
            context.Response.RegisterForDispose(archiveStream);
            return Results.Stream(archiveStream, "application/zip", "jalium-works-portability.zip");
        }).WithAudit(RemoteServiceOperation.ExportPortability);
    }

    private static async Task<RemotePortabilityRequest> ReadRequestAsync(HttpContext context, CancellationToken token)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            feature.MaxRequestBodySize = 4096;
        if (!context.Request.HasJsonContentType())
            throw DocumentArchive.Invalid("可携带归档请求需要 JSON 内容。");
        try
        {
            return await context.Request.ReadFromJsonAsync(PortabilityProtocolJson.Default.RemotePortabilityRequest, token)
                ?? throw DocumentArchive.Invalid("可携带归档请求为空。");
        }
        catch (JsonException) { throw DocumentArchive.Invalid("可携带归档请求包含无效字段。"); }
    }
}
