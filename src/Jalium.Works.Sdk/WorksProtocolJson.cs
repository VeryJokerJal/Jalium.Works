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
[JsonSerializable(typeof(RemoteDocumentSearchQuery))]
[JsonSerializable(typeof(RemoteDocumentSearchResult))]
[JsonSerializable(typeof(RemoteSearchNavigationRequest))]
[JsonSerializable(typeof(RemoteSearchNavigation))]
[JsonSerializable(typeof(RemoteDocumentAuditPage))]
[JsonSerializable(typeof(RemoteServiceDiagnostics))]
internal sealed partial class WorksProtocolJson : JsonSerializerContext;
