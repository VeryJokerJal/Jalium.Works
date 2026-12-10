using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal static class ApprovalRoutes
{
    internal static void Map(WebApplication app, Func<HttpContext, ServicePrincipal> principal)
    {
        var routes = app.MapGroup("/v1/documents/{id:guid}/approvals");
        routes.MapGet("", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            var board = await archive.ReadApprovalsAsync(principal(context), id, token);
            ServiceAuditScope.SetResource(context, id, board.Current.Revision);
            return board;
        }).WithAudit(RemoteServiceOperation.ReadDocumentApprovals);

        routes.MapPost("", async (HttpContext context, DocumentArchive archive, Guid id, CancellationToken token) =>
        {
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteApprovalSubmission, token, 4096);
            ServiceAuditScope.SetResource(context, id, request.BaseRevision);
            return await archive.SubmitApprovalAsync(principal(context), id, request, token);
        }).WithAudit(RemoteServiceOperation.SubmitDocumentApproval);

        routes.MapPost("/{approvalId:guid}/decision", async (HttpContext context, DocumentArchive archive, Guid id, Guid approvalId,
            CancellationToken token) =>
        {
            var decision = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.RemoteApprovalDecision, token, 8192);
            var approval = await archive.DecideApprovalAsync(principal(context), id, approvalId, decision, token);
            ServiceAuditScope.SetResource(context, id, approval.Revision);
            return approval;
        }).WithAudit(RemoteServiceOperation.DecideDocumentApproval);
    }
}
