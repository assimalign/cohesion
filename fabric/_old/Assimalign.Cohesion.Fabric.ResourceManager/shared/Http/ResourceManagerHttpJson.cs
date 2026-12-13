using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Internal;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    Converters = [typeof(ResourceDiagnosticSeverityJsonConverter)],
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(ResourceDeployResult))]
[JsonSerializable(typeof(ResourceChangeResult))]
[JsonSerializable(typeof(IReadOnlyList<ResourceApplicationSummary>))]
[JsonSerializable(typeof(ResourceApplicationResult))]
[JsonSerializable(typeof(ResourceReadDocument))]
[JsonSerializable(typeof(ResourceChangeDocument))]
[JsonSerializable(typeof(ResourceActionDocument))]
[JsonSerializable(typeof(ResourceActionResultDocument))]
[JsonSerializable(typeof(ResourceErrorDocument))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(byte))]
[JsonSerializable(typeof(sbyte))]
[JsonSerializable(typeof(short))]
[JsonSerializable(typeof(ushort))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(double))]
internal sealed partial class ResourceManagerHttpJson : JsonSerializerContext;
