using System.Text.Json;

using Assimalign.Cohesion.Fabric.Serialization.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Tests.TestObjects;

internal sealed class DeploymentProbeJsonConverter : ResourceJsonConverter<DeploymentProbe>
{
    public override ResourceCategory Category => new("tests", "deploymentProbe");

    protected override DeploymentProbe CreateResource(ResourceName name) => new(name);

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, DeploymentProbe resource, JsonSerializerOptions options)
        => throw new JsonException();

    protected override void WriteResourceProperties(Utf8JsonWriter writer, DeploymentProbe resource, JsonSerializerOptions options)
        => throw new JsonException();
}
