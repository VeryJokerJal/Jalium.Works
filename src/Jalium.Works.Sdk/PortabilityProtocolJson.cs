using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Sdk;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(RemotePortabilityRequest))]
[JsonSerializable(typeof(RemotePortabilityManifest))]
internal sealed partial class PortabilityProtocolJson : JsonSerializerContext;
