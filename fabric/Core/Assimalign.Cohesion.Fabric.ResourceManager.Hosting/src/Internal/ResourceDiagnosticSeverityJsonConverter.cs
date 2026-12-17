using System.Text.Json;
using System.Text.Json.Serialization;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class ResourceDiagnosticSeverityJsonConverter : JsonStringEnumConverter<ResourceDiagnosticSeverity>
{
    public ResourceDiagnosticSeverityJsonConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    {
    }
}
