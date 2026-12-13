using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric.Internal.Serialization;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(ResourceModel))]
[JsonSerializable(typeof(ApplicationId))]
[JsonSerializable(typeof(TenantId))]
[JsonSerializable(typeof(ResourceId))]
[JsonSerializable(typeof(ResourceCategory))]
internal partial class ResourceModelJsonContext : JsonSerializerContext;
