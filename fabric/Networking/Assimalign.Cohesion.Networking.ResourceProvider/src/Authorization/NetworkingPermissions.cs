using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides permissions for networking resources.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the concrete group carries the area's named permission catalog.
public sealed class NetworkingPermissions : Permission.Group
{
    internal NetworkingPermissions()
    {
    }

    /// <summary>Gets the permission to read an exposure.</summary>
    public Permission ExposureRead => Define(Exposure.Type, "read");

    /// <summary>Gets the permission to pause an exposure.</summary>
    public Permission ExposurePause => Define(Exposure.Type, "actions/pause", sensitive: true);

    /// <summary>Gets the permission to resume an exposure.</summary>
    public Permission ExposureResume => Define(Exposure.Type, "actions/resume", sensitive: true);

    /// <summary>Gets the permission to read a gateway.</summary>
    public Permission GatewayRead => Define(Gateway.Type, "read");

    /// <summary>Gets the permission to pause a gateway.</summary>
    public Permission GatewayPause => Define(Gateway.Type, "actions/pause", sensitive: true);

    /// <summary>Gets the permission to resume a gateway.</summary>
    public Permission GatewayResume => Define(Gateway.Type, "actions/resume", sensitive: true);

    /// <summary>Gets the permission to read an egress gateway.</summary>
    public Permission EgressGatewayRead => Define(EgressGateway.Type, "read");

    /// <summary>Gets the permission to pause an egress gateway.</summary>
    public Permission EgressGatewayPause => Define(EgressGateway.Type, "actions/pause", sensitive: true);

    /// <summary>Gets the permission to resume an egress gateway.</summary>
    public Permission EgressGatewayResume => Define(EgressGateway.Type, "actions/resume", sensitive: true);

    /// <summary>Gets the permission to read an egress rule.</summary>
    public Permission EgressRuleRead => Define(EgressRule.Type, "read");

    /// <summary>Gets the permission to pause an egress rule.</summary>
    public Permission EgressRulePause => Define(EgressRule.Type, "actions/pause", sensitive: true);

    /// <summary>Gets the permission to resume an egress rule.</summary>
    public Permission EgressRuleResume => Define(EgressRule.Type, "actions/resume", sensitive: true);
}
