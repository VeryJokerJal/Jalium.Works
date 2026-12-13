using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed record HealthStatus(string Status);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(HealthStatus))]
[JsonSerializable(typeof(ServiceConfiguration.KeyEntry[]))]
[JsonSerializable(typeof(OrganizationSettings))]
[JsonSerializable(typeof(JobRecord))]
[JsonSerializable(typeof(DocumentArchive.ArchiveDocument))]
[JsonSerializable(typeof(InboxAccountState))]
[JsonSerializable(typeof(PendingDocumentUpload))]
[JsonSerializable(typeof(AuditLedger))]
[JsonSerializable(typeof(TenantPolicyLedger))]
[JsonSerializable(typeof(ServiceBackupManifest))]
internal sealed partial class ServiceJson : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(FixedPageEnvironment))]
[JsonSerializable(typeof(PdfTextRecoveryReport))]
[JsonSerializable(typeof(WorksConversionReport))]
[JsonSerializable(typeof(PngPageReceipt))]
[JsonSerializable(typeof(PngRenderEnvironment))]
[JsonSerializable(typeof(WorksDocumentValidationReport))]
internal sealed partial class WorkerJson : JsonSerializerContext;
