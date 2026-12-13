using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric.Internal;

using Assimalign.Cohesion.Fabric.Serialization.Json;

internal sealed class IdentityJsonConverter : ResourceJsonConverter<IdentityResource>
{
    public override ResourceCategory Category => ResourceCategory.Identity;

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, IdentityResource resource, JsonSerializerOptions options)
    {
        var data = JsonSerializer.Deserialize(ref reader, IdentityJsonContext.Default.IdentityData)!;
        resource.Properties!.Description = data.Description;
    }

    protected override void WriteResourceProperties(Utf8JsonWriter writer, IdentityResource resource, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, new IdentityData(resource.Properties!.Description), IdentityJsonContext.Default.IdentityData);

    protected override IdentityResource CreateResource(ResourceName name) => new(name);
}

internal sealed class RoleDefinitionJsonConverter : ResourceJsonConverter<IdentityRoleDefinitionResource>
{
    public override ResourceCategory Category => ResourceCategory.IdentityRoleDefinition;

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, IdentityRoleDefinitionResource resource, JsonSerializerOptions options)
    {
        var data = JsonSerializer.Deserialize(ref reader, IdentityJsonContext.Default.RoleDefinitionData)!;
        var properties = resource.Properties!;
        if (data.RoleValue is { } value)
        {
            properties.RoleValue = value;
        }
        properties.Description = data.Description;
        foreach (var permission in data.Permissions ?? [])
        {
            properties.Permissions.Add(permission ?? throw new JsonException(nameof(data.Permissions)));
        }
    }

    protected override void WriteResourceProperties(Utf8JsonWriter writer, IdentityRoleDefinitionResource resource, JsonSerializerOptions options)
    {
        var properties = resource.Properties!;
        JsonSerializer.Serialize(writer, new RoleDefinitionData(properties.RoleValue.Value, properties.Description,
            [.. properties.Permissions]), IdentityJsonContext.Default.RoleDefinitionData);
    }

    protected override IdentityRoleDefinitionResource CreateResource(ResourceName name) => new(name);
}

internal sealed class RoleAssignmentJsonConverter : ResourceJsonConverter<IdentityRoleAssignmentResource>
{
    public override ResourceCategory Category => ResourceCategory.IdentityRoleAssignment;

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, IdentityRoleAssignmentResource resource, JsonSerializerOptions options)
    {
        var data = JsonSerializer.Deserialize(ref reader, IdentityJsonContext.Default.RoleAssignmentData)!;
        var properties = resource.Properties!;
        properties.IdentityResourceId = data.IdentityResourceId;
        properties.RoleId = data.RoleId;
        properties.ScopeId = data.ScopeId;
        if (properties.IdentityResourceId.Value is null || properties.RoleId.Value is null || properties.ScopeId.Value is null)
        {
            throw new JsonException(nameof(RoleAssignmentData));
        }
    }

    protected override void WriteResourceProperties(Utf8JsonWriter writer, IdentityRoleAssignmentResource resource, JsonSerializerOptions options)
    {
        var properties = resource.Properties!;
        JsonSerializer.Serialize(writer, new RoleAssignmentData(properties.IdentityResourceId, properties.RoleId,
            properties.ScopeId), IdentityJsonContext.Default.RoleAssignmentData);
    }

    protected override IdentityRoleAssignmentResource CreateResource(ResourceName name) => new(name);
}

internal sealed record IdentityData(string? Description);
internal sealed record RoleDefinitionData(string? RoleValue, string? Description, RoleDefinitionPermission[]? Permissions);
internal sealed record RoleAssignmentData(ResourceId IdentityResourceId, ResourceId RoleId, ResourceId ScopeId);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(IdentityData))]
[JsonSerializable(typeof(RoleDefinitionData))]
[JsonSerializable(typeof(RoleAssignmentData))]
internal partial class IdentityJsonContext : JsonSerializerContext { }
