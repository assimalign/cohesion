using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Adds the Networking provider's authorization members.
/// </summary>
public static partial class NetworkingAuthorizationExtensions
{
    extension(Permission)
    {
        /// <summary>
        /// Gets the permission to read an exposure.
        /// </summary>
        public static Permission NetworkingExposureRead => Permission.Create(Exposure.Type, "read");

        /// <summary>
        /// Gets the permission to pause an exposure.
        /// </summary>
        public static Permission NetworkingExposurePause => Permission.Create(Exposure.Type, "actions/pause", isSensitive: true);

        /// <summary>
        /// Gets the permission to resume an exposure.
        /// </summary>
        public static Permission NetworkingExposureResume => Permission.Create(Exposure.Type, "actions/resume", isSensitive: true);

        /// <summary>
        /// Gets the permission to read a gateway.
        /// </summary>
        public static Permission NetworkingGatewayRead => Permission.Create(Gateway.Type, "read");

        /// <summary>
        /// Gets the permission to pause a gateway.
        /// </summary>
        public static Permission NetworkingGatewayPause => Permission.Create(Gateway.Type, "actions/pause", isSensitive: true);

        /// <summary>
        /// Gets the permission to resume a gateway.
        /// </summary>
        public static Permission NetworkingGatewayResume => Permission.Create(Gateway.Type, "actions/resume", isSensitive: true);

        /// <summary>
        /// Gets the permission to read an egress gateway.
        /// </summary>
        public static Permission NetworkingEgressGatewayRead => Permission.Create(EgressGateway.Type, "read");

        /// <summary>
        /// Gets the permission to pause an egress gateway.
        /// </summary>
        public static Permission NetworkingEgressGatewayPause => Permission.Create(EgressGateway.Type, "actions/pause", isSensitive: true);

        /// <summary>
        /// Gets the permission to resume an egress gateway.
        /// </summary>
        public static Permission NetworkingEgressGatewayResume => Permission.Create(EgressGateway.Type, "actions/resume", isSensitive: true);

        /// <summary>
        /// Gets the permission to read an egress rule.
        /// </summary>
        public static Permission NetworkingEgressRuleRead => Permission.Create(EgressRule.Type, "read");

        /// <summary>
        /// Gets the permission to pause an egress rule.
        /// </summary>
        public static Permission NetworkingEgressRulePause => Permission.Create(EgressRule.Type, "actions/pause", isSensitive: true);

        /// <summary>
        /// Gets the permission to resume an egress rule.
        /// </summary>
        public static Permission NetworkingEgressRuleResume => Permission.Create(EgressRule.Type, "actions/resume", isSensitive: true);
    }
}
