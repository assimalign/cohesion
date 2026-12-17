using System.Collections.Generic;
using System.Text.Json.Serialization;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    Converters = [typeof(ResourceDiagnosticSeverityJsonConverter)],
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(FileResourceManagerStore.TombstoneDocument))]
[JsonSerializable(typeof(FileResourceManagerStore.SnapshotDocument))]
[JsonSerializable(typeof(ResourceDeployDocument))]
[JsonSerializable(typeof(ResourceChangeResult))]
[JsonSerializable(typeof(ResourceManagerError))]
[JsonSerializable(typeof(ResourceScopeSummaryDocument[]))]
[JsonSerializable(typeof(ResourceScopeDocument))]
[JsonSerializable(typeof(ResourceReadDocument))]
[JsonSerializable(typeof(ResourceChangeDocument))]
[JsonSerializable(typeof(ResourceActionDocument))]
internal sealed partial class ResourceManagerJson : JsonSerializerContext;

internal sealed record ResourceDeployDocument(string Scope, long Revision, IReadOnlyList<ResourceDiagnostic> Diagnostics);

internal sealed record ResourceScopeDocument(string Scope, long Revision, IReadOnlyList<ResourceSummary> Resources);

internal sealed record ResourceScopeSummaryDocument(string Scope, long Revision);
