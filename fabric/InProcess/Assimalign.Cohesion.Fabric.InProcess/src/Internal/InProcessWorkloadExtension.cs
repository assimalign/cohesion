using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Workloads.ResourceModel;

namespace Assimalign.Cohesion.Fabric.InProcess.Internal;

/// <summary>
/// Reads <c>spec.platforms.inprocess</c> on a workload into <see cref="InProcessWorkloadOptions"/>.
/// </summary>
internal sealed class InProcessWorkloadExtension : FabricPlatformOptionsReader<InProcessWorkloadOptions>
{
    private static readonly PlatformApiVersion _version20261201 = new("2026-12-01");

    public override PlatformName Platform => InProcessPlatform.PlatformName;

    public override ResourceTypeName HostType => WorkloadResourceTypes.Workloads;

    public override IReadOnlyList<PlatformApiVersion> ApiVersions { get; } = [_version20261201];

    public override InProcessWorkloadOptions Read(PlatformApiVersion version, JsonElement block)
    {
        if (version != _version20261201)
        {
            throw new JsonException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ExtensionVersionUnsupported, version));
        }

        return block.Deserialize(InProcessJsonContext.Default.InProcessWorkloadOptions)
            ?? throw new JsonException(ErrorMessages.ExtensionBlockInvalid);
    }
}
