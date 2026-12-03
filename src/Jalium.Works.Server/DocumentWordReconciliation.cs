using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    internal Task<RemoteDocumentVersion> MergeSharedWordAsync(LinkTicket ticket, long baseline, Guid key, Stream input,
        CancellationToken token) => MergeSharedAsync(ticket, DocumentKind.Text, baseline, key, input, token);

    internal Task<(Stream Content, long Revision)> OpenSharedWordMergeAsync(LinkTicket ticket, Guid key, bool before,
        CancellationToken token) => OpenSharedMergeAsync(ticket, DocumentKind.Text, key, before, token);
}