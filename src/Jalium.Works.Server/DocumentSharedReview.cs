using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    internal async Task<RemoteReviewPage> ReadSharedReviewAsync(LinkTicket ticket, int position, string? cell, int offset,
        bool detached, CancellationToken token)
    {
        if (position < 1 || offset < 0 || cell is { Length: > 24 } || detached && !string.IsNullOrEmpty(cell))
            throw Invalid("请检查审阅位置。");
        var (record, _) = await Locked(() => RequireReviewer(ticket, detached, token), token);
        if (detached && record.Kind != DocumentKind.Text) throw Invalid("仅文字文档支持查看失去定位的批注。");
        var page = await LoadReviewPageAsync(record, position, cell, offset, detached, token);
        return await Locked(async () =>
        {
            var (current, access) = await RequireReviewer(ticket, detached, token);
            RequireRevision(current, record.Current.Revision);
            bool canManage = access == RemoteLinkAccess.Edit &&
                current.Kind is DocumentKind.Text or DocumentKind.Workbook or DocumentKind.Presentation;
            bool accountAccess = CanMentionInReview(current, ticket);
            return page with
            {
                CanManageThreads = canManage,
                DetachedThreadCount = canManage ? page.DetachedThreadCount : 0,
                CanMention = accountAccess && !detached && page.Target?.CanPost == true,
                CanAssignTasks = accountAccess && !detached && page.Target is not null,
                Messages = accountAccess ? AddReviewTaskCounts(current, ticket.Subject, page) : page.Messages
            };
        }, token);
    }

    private async Task<RemoteReviewPage> LoadReviewPageAsync(ArchiveDocument record, int position, string? cell, int offset,
        bool detached, CancellationToken token)
    {
        var version = record.Current;
        string temporary = await BeginWork(token);
        try
        {
            await using var session = await OpenAsync(Blob(record, version.Sha256), version.Name, true, token);
            if (detached)
                return SharedReviewComments.ReadDetached(session.GetSnapshot().Document, version.Revision, position, offset);
            if (record.Kind == DocumentKind.Pdf)
                return await SharedPdfReview.ReadAsync(session, record.Id, version.Revision, position, offset, token);
            return SharedReviewComments.Read(session.GetSnapshot().Document, version.Revision, position, cell, offset, token);
        }
        finally { EndWork(temporary); }
    }

    internal Task<RemoteDocumentVersion> PostSharedReviewAsync(LinkTicket ticket, RemoteReviewPost request, CancellationToken token)
    {
        if (request.PdfPlacement is { Stroke.IsDefault: true } omitted)
            request = request with { PdfPlacement = omitted with { Stroke = [] } };
        SharedReviewComments.Validate(request);
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, WorksProtocolJson.Default.RemoteReviewPost)));
        var principal = ticket.Principal;
        var (authorId, author) = ReviewAuthor(ticket);
        if (request.PdfPlacement is { } placement)
        {
            SharedPdfReview.Validate(request, placement);
            return CommitPreparedVersionAsync(principal, request.BaseRevision, request.IdempotencyKey, "review:" + digest,
                Authorize, async (record, _, temporary) =>
                {
                    if (record.Kind != DocumentKind.Pdf) throw Invalid("PDF 批注位置只适用于 PDF 文档。");
                    var before = record.Current;
                    await using var session = await OpenAsync(Blob(record, before.Sha256), before.Name, true, token);
                    var updated = await SharedPdfReview.PostAsync(session, record.Id, request, placement, author, token);
                    using var bytes = new MemoryStream(ImmutableCollectionsMarshal.AsArray(updated.Bytes)!, writable: false);
                    var hash = await ConversionQueue.WriteInput(bytes, temporary, token);
                    return new(Path.ChangeExtension(before.Name, ".pdf"), hash, bytes.Length, DocumentFormat.Pdf, true, [request.TargetId]);
                }, token, ticket, request.MentionedSubjects);
        }

        return CommitCommandsAsync(principal, request.BaseRevision, request.IdempotencyKey, "review:" + digest, false,
            Authorize, (document, _) =>
            {
                if (document is PdfDocument) throw Invalid("请选择 PDF 页面的批注位置。");
                ImmutableArray<DocumentEdit> edits = [SharedReviewComments.CreateEdit(document, request, authorId, author, token)];
                RequireAppendOnlyComments(document, edits);
                return edits;
            }, token, ticket, request.MentionedSubjects);

        async Task<(ArchiveDocument, bool)> Authorize() => ((await RequireReviewer(ticket, false, token)).Record, true);
    }

    internal Task<RemoteDocumentVersion> SetSharedReviewResolutionAsync(LinkTicket ticket, RemoteReviewResolution update,
        CancellationToken token)
    {
        SharedReviewComments.Validate(update);
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(update, WorksProtocolJson.Default.RemoteReviewResolution)));
        return CommitReviewEditAsync(ticket, update.BaseRevision, update.IdempotencyKey, "review-resolution:" + digest,
            document => SharedReviewComments.CreateResolution(document, update, ReviewAuthor(ticket).Name, token), token);
    }

    internal Task<RemoteDocumentVersion> RepairSharedReviewAnchorAsync(LinkTicket ticket, RemoteReviewAnchorRepair repair,
        CancellationToken token)
    {
        SharedReviewComments.Validate(repair);
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(repair, WorksProtocolJson.Default.RemoteReviewAnchorRepair)));
        return CommitReviewEditAsync(ticket, repair.BaseRevision, repair.IdempotencyKey, "review-anchor:" + digest,
            document => SharedReviewComments.CreateAnchorRepair(document, repair), token);
    }

    private Task<RemoteDocumentVersion> CommitReviewEditAsync(LinkTicket ticket, long revision, Guid key, string signature,
        Func<OfficeDocument, DocumentEdit> edit, CancellationToken token) =>
        CommitCommandsAsync(ticket.Principal, revision, key, signature, false,
            async () => (await RequireSharedEditor(ticket, token), false), (document, _) => [edit(document)], token, ticket);

    private async Task<(ArchiveDocument Record, RemoteLinkAccess Access)> RequireReviewer(LinkTicket ticket, bool detached,
        CancellationToken token)
    {
        var (record, link) = await RequireLink(ticket, token);
        if (link.Public.Access == RemoteLinkAccess.View)
            throw LinkForbidden("此链接未授予审阅和批注权限。");
        if (detached && link.Public.Access != RemoteLinkAccess.Edit)
            throw LinkForbidden("查看失去定位的批注需要编辑权限。");
        return (record, link.Public.Access);
    }

    private static (Guid Id, string Name) ReviewAuthor(LinkTicket ticket)
    {
        var participant = ReviewIdentity(ticket.Principal);
        string name = (ticket.Subject == ticket.Identity.Link ? "访客 " : "审阅者 ") + Convert.ToHexString(participant.AsSpan(16, 4));
        return (new Guid(participant.AsSpan(0, 16)), name);
    }

    private static byte[] ReviewIdentity(ServicePrincipal principal) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"shared-review/{principal.TenantId:N}/{principal.SubjectId:N}"));
}
