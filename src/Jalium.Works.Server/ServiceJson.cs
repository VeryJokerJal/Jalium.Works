using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Output;

namespace Jalium.Works.Server;

internal sealed record HealthStatus(string Status);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(HealthStatus))]
[JsonSerializable(typeof(ServiceConfiguration.KeyEntry[]))]
[JsonSerializable(typeof(JobRecord))]
[JsonSerializable(typeof(DocumentArchive.ArchiveDocument))]
[JsonSerializable(typeof(AuditLedger))]
[JsonSerializable(typeof(ServiceBackupManifest))]
internal sealed partial class ServiceJson : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(FixedPageEnvironment))]
[JsonSerializable(typeof(PdfTextRecoveryReport))]
internal sealed partial class WorkerJson : JsonSerializerContext;
