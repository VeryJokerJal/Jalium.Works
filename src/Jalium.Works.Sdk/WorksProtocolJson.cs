using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Sdk;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, AllowOutOfOrderMetadataProperties = true,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(WorksDiagnostic))]
[JsonSerializable(typeof(WorksJob))]
[JsonSerializable(typeof(RemoteDocument))]
[JsonSerializable(typeof(RemoteDocumentVersion))]
[JsonSerializable(typeof(RemoteDocumentCapabilities))]
[JsonSerializable(typeof(RemoteVersionPage))]
[JsonSerializable(typeof(RemoteApplyRequest))]
[JsonSerializable(typeof(RemoteRestoreRequest))]
[JsonSerializable(typeof(RemoteShareRequest))]
[JsonSerializable(typeof(RemoteShare))]
[JsonSerializable(typeof(RemoteLinkOptions))]
[JsonSerializable(typeof(RemoteLinkDelegationRequest))]
[JsonSerializable(typeof(RemoteLinkDelegation))]
[JsonSerializable(typeof(RemoteLinkDelegationList))]
[JsonSerializable(typeof(RemoteCreatedLink))]
[JsonSerializable(typeof(RemoteDocumentLinks))]
[JsonSerializable(typeof(RemoteFolderLinks))]
[JsonSerializable(typeof(RemoteLinkUnlock))]
[JsonSerializable(typeof(RemoteLinkGrant))]
[JsonSerializable(typeof(RemoteFolderLinkGrant))]
[JsonSerializable(typeof(RemoteSharedFolderSnapshot))]
[JsonSerializable(typeof(RemoteSharedDocument))]
[JsonSerializable(typeof(RemoteSharedPreview))]
[JsonSerializable(typeof(RemoteReviewPage))]
[JsonSerializable(typeof(RemoteReviewPost))]
[JsonSerializable(typeof(RemoteDocumentSearchQuery))]
[JsonSerializable(typeof(RemoteDocumentSearchResult))]
[JsonSerializable(typeof(RemoteSearchNavigationRequest))]
[JsonSerializable(typeof(RemoteSearchNavigation))]
[JsonSerializable(typeof(RemoteDocumentAuditPage))]
[JsonSerializable(typeof(RemoteServiceDiagnostics))]
internal sealed partial class WorksProtocolJson : JsonSerializerContext;
