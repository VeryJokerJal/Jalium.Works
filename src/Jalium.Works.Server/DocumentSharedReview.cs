using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    internal async Task<RemoteReviewPage> ReadSharedReviewAsync(LinkTicket ticket, int position, string? cell, int offset,
        CancellationToken token)
    {
        if (position < 1 || offset < 0 || cell is { Length: > 24 }) throw Invalid("请检查审阅位置。");
        var record = await Locked(() => RequireReviewer(ticket, token), token);
        var version = record.Current;
        string temporary = await BeginWork(token);
        try
        {
            await using var session = await OpenAsync(Blob(record, version.Sha256), version.Name, true, token);
            var page = SharedReviewComments.Read(session.GetSnapshot().Document, version.Revision, position, cell, offset, token);
            return await Locked(async () =>
            {
                var current = await RequireReviewer(ticket, token);
                RequireRevision(current, version.Revision);
                return page;
            }, token);
        }
        finally { EndWork(temporary); }
    }

    internal Task<RemoteDocumentVersion> PostSharedReviewAsync(LinkTicket ticket, RemoteReviewPost request, CancellationToken token)
    {
        SharedReviewComments.Validate(request);
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, WorksProtocolJson.Default.RemoteReviewPost)));
        var principal = ticket.Principal;
        var participant = SHA256.HashData(Encoding.UTF8.GetBytes($"shared-review/{principal.TenantId:N}/{principal.SubjectId:N}"));
        var authorId = new Guid(participant.AsSpan(0, 16));
        string author = (ticket.Subject == ticket.Identity.Link ? "访客 " : "审阅者 ") + Convert.ToHexString(participant.AsSpan(16, 4));
        return CommitCommandsAsync(principal, request.BaseRevision, request.IdempotencyKey, "review:" + digest, false,
            async () => (await RequireReviewer(ticket, token), true), (document, _) =>
            {
                ImmutableArray<DocumentEdit> edits = [SharedReviewComments.CreateEdit(document, request, authorId, author, token)];
                RequireAppendOnlyComments(document, edits);
                return edits;
            }, token);
    }

    private async Task<ArchiveDocument> RequireReviewer(LinkTicket ticket, CancellationToken token)
    {
        var (record, link) = await RequireLink(ticket, token);
        if (link.Public.Access == RemoteLinkAccess.View)
            throw LinkForbidden("此链接未授予审阅和批注权限。");
        return record;
    }
}
