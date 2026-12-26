using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Jalium.Works.Server;

internal static class DocumentRoutes
{
    internal static void Map(WebApplication app, Func<HttpContext, ServicePrincipal> principal)
    {
        var documents = app.MapGroup("/v1/documents");
        documents.MapPost("/search", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var request = await ReadJson(context, WorksProtocolJson.Default.RemoteDocumentSearchQuery, token, 8192);
            if (request.DocumentId is { } documentId) ServiceAuditScope.SetResource(context, documentId);
            return await archive.SearchAsync(principal(context), request, token);
        }).WithAudit(RemoteServiceOperation.SearchDocuments);
        documents.MapPost("/search/excerpts", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var request = await ReadJson(context, WorksProtocolJson.Default.RemoteExcerptRequest, token, 16384);
            if (request.Valid() && request.Sources is [{ } source])
                ServiceAuditScope.SetResource(context, source.DocumentId, source.Revision);
            return await archive.ReadExcerptsAsync(principal(context), request, token);
        }).WithAudit(RemoteServiceOperation.ReadDocumentExcerpts);
        documents.MapPost("/{id:guid}/search/resolve", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            var request = await ReadJson(context, WorksProtocolJson.Default.RemoteSearchNavigationRequest, token, 8192);
            ServiceAuditScope.SetResource(context, id, request.Revision);
            return await archive.ResolveSearchAsync(principal(context), id, request, token);
        }).WithAudit(RemoteServiceOperation.ResolveSearchHit);
        documents.MapPost("", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            if (!Guid.TryParse(context.Request.Headers["Idempotency-Key"], out var key) || key == Guid.Empty)
                throw DocumentArchive.Invalid("文档导入需要有效的幂等键。");
            var encoded = context.Request.Headers["X-Works-Filename"].ToString();
            if (encoded.Length is 0 or > 768)
                throw DocumentArchive.Invalid("文件名提示无效。");
            string name = DocumentArchive.ImportName(Uri.UnescapeDataString(encoded));
            var result = await archive.CreateAsync(principal(context), name, key, context.Request.Body, ReadSourceFile(context), token);
            ServiceAuditScope.SetResource(context, result.Id, result.CurrentVersion.Revision);
            return TypedResults.Created($"/v1/documents/{result.Id:D}", result);
        }).WithAudit(RemoteServiceOperation.ImportDocument);
        documents.MapGet("/{id:guid}", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            var result = await archive.GetAsync(principal(context), id, token);
            ServiceAuditScope.SetResource(context, id, result.CurrentVersion.Revision);
            return result;
        }).WithAudit(RemoteServiceOperation.ReadDocument);
        documents.MapGet("/{id:guid}/capabilities", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            var document = await archive.GetAsync(principal(context), id, token);
            ServiceAuditScope.SetResource(context, id, document.CurrentVersion.Revision);
            bool writable = document.Role != RemoteDocumentRole.Reader && document.Kind != DocumentKind.Pdf;
            return new RemoteDocumentCapabilities(WorksSdk.ProtocolVersion,
            [
                new(WorksOperation.Read, WorksSupport.Limited, "版本化文档和受控下载"),
                new(WorksOperation.Render, WorksSupport.Limited, "使用文档版本在 SDK 中布局和预览"),
                new(WorksOperation.Edit, writable ? WorksSupport.Limited : WorksSupport.ViewOnly, "版本检查与原子编辑批次"),
                new(WorksOperation.Calculate, document.Kind == DocumentKind.Workbook ? WorksSupport.Limited : WorksSupport.Unsupported, "在 SDK 中重算工作簿"),
                new(WorksOperation.Execute, WorksSupport.Unsupported, "宏和外部数据连接"),
                new(WorksOperation.Export, WorksSupport.Limited, "下载历史制品或通过 SDK 导出"),
                new(WorksOperation.RoundTrip, WorksSupport.Preserved, "导入版本逐字节保留")
            ]);
        }).WithAudit(RemoteServiceOperation.ReadDocument);
        documents.MapPost("/{id:guid}/commands", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            var request = await ReadJson(context, WorksProtocolJson.Default.RemoteApplyRequest, token);
            ServiceAuditScope.SetResource(context, id, request.BaseRevision);
            var result = await archive.ApplyAsync(principal(context), id, request, token);
            ServiceAuditScope.SetResource(context, id, result.Revision);
            return result;
        }).WithAudit(RemoteServiceOperation.EditDocument);
        documents.MapGet("/{id:guid}/versions", (HttpContext context, DocumentArchive archive, Guid id, long? after, int? limit, CancellationToken token) =>
            archive.VersionsAsync(principal(context), id, after ?? -1, limit ?? 50, token, revision => ServiceAuditScope.SetResource(context, id, revision)))
            .WithAudit(RemoteServiceOperation.ReadHistory);
        documents.MapGet("/{id:guid}/changes", (HttpContext context, DocumentArchive archive, Guid id, long? after, int? limit, CancellationToken token) =>
            archive.VersionsAsync(principal(context), id, after ?? -1, limit ?? 50, token, revision => ServiceAuditScope.SetResource(context, id, revision)))
            .WithAudit(RemoteServiceOperation.ReadHistory);
        documents.MapGet("/{id:guid}/versions/recent", async (HttpContext context, DocumentArchive archive, Guid id,
            long? before, int? limit, CancellationToken token) =>
        {
            var result = await archive.RecentVersionsAsync(principal(context), id, before, limit ?? 25, token);
            ServiceAuditScope.SetResource(context, id, result.HeadRevision);
            return result;
        }).WithAudit(RemoteServiceOperation.ReadHistory);
        documents.MapPost("/{id:guid}/versions/{revision:long}/label", async (HttpContext context, DocumentArchive archive, Guid id,
            long revision, CancellationToken token) =>
        {
            var request = await ReadJson(context, WorksProtocolJson.Default.RemoteVersionLabelRequest, token, 4096);
            ServiceAuditScope.SetResource(context, id, revision);
            return await archive.SetVersionLabelAsync(principal(context), id, revision, request, token);
        }).WithAudit(RemoteServiceOperation.NameDocumentVersion);
        documents.MapPost("/versions/compare", async (HttpContext context, DocumentArchive archive, CancellationToken token) =>
        {
            var request = await ReadJson(context, WorksProtocolJson.Default.RemoteDocumentComparisonRequest, token, 4096);
            if (request.Before is { } before) ServiceAuditScope.SetResource(context, before.DocumentId, before.Revision);
            return await archive.CompareVersionsAsync(principal(context), request, token);
        }).WithAudit(RemoteServiceOperation.CompareDocumentVersions);
        documents.MapGet("/{id:guid}/artifact", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
            Download(context, id, await archive.ArtifactAsync(principal(context), id, null, token))).WithAudit(RemoteServiceOperation.DownloadDocument);
        documents.MapGet("/{id:guid}/versions/{revision:long}/artifact", async (HttpContext context, DocumentArchive archive, Guid id, long revision, CancellationToken token) =>
            Download(context, id, await archive.ArtifactAsync(principal(context), id, revision, token))).WithAudit(RemoteServiceOperation.DownloadDocument);
        documents.MapPost("/{id:guid}/versions/restore", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            var request = await ReadJson(context, WorksProtocolJson.Default.RemoteRestoreRequest, token);
            ServiceAuditScope.SetResource(context, id, request.BaseRevision);
            var result = await archive.RestoreAsync(principal(context), id, request, token);
            ServiceAuditScope.SetResource(context, id, result.Revision);
            return result;
        }).WithAudit(RemoteServiceOperation.RestoreDocument);
        documents.MapPost("/{id:guid}/shares", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            var request = await ReadJson(context, WorksProtocolJson.Default.RemoteShareRequest, token);
            return await archive.ShareAsync(principal(context), id, request, token,
                revision => ServiceAuditScope.SetResource(context, id, revision, request.SubjectId, request.Role));
        }).WithAudit(RemoteServiceOperation.GrantDocumentAccess);
        documents.MapDelete("/{id:guid}/shares/{subject:guid}", async (HttpContext context, DocumentArchive archive, Guid id, Guid subject, CancellationToken token) =>
        {
            await archive.RevokeAsync(principal(context), id, subject, token,
                revision => ServiceAuditScope.SetResource(context, id, revision, subject));
            return Results.NoContent();
        }).WithAudit(RemoteServiceOperation.RevokeDocumentAccess);
    }

    private static RemoteSourceFileProperties? ReadSourceFile(HttpContext context)
    {
        var headers = context.Request.Headers;
        string timestamp = headers["X-Works-File-Modified"].ToString();
        string readOnly = headers["X-Works-File-ReadOnly"].ToString();
        if (timestamp.Length == 0 && readOnly.Length == 0) return null;
        if (readOnly is not ("0" or "1") ||
            !DateTimeOffset.TryParseExact(timestamp, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var modified) ||
            modified.Offset != TimeSpan.Zero || modified.UtcDateTime < DateTime.FromFileTimeUtc(0))
            throw DocumentArchive.Invalid("文件的原始修改时间或只读属性无效。");
        return new(modified, readOnly == "1");
    }

    private static IResult Download(HttpContext context, Guid id, (string Path, RemoteDocumentVersion Version) file)
    {
        ServiceAuditScope.SetResource(context, id, file.Version.Revision);
        return Results.File(file.Path, "application/octet-stream", file.Version.Name, lastModified: file.Version.SourceFile?.LastModifiedAt ?? file.Version.CreatedAt,
            entityTag: new EntityTagHeaderValue($"\"{file.Version.Sha256}\""), enableRangeProcessing: true);
    }

    internal static async Task<T> ReadJson<T>(HttpContext context, JsonTypeInfo<T> type, CancellationToken token,
        int maximumBytes = 8 * 1024 * 1024) where T : class
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            feature.MaxRequestBodySize = maximumBytes;
        if (!context.Request.HasJsonContentType())
            throw DocumentArchive.Invalid("请求需要 JSON 内容。");
        try
        {
            return await context.Request.ReadFromJsonAsync(type, token) ?? throw DocumentArchive.Invalid("请求内容为空。");
        }
        catch (JsonException) { throw DocumentArchive.Invalid("请求包含未知操作或无效参数。"); }
    }
}
