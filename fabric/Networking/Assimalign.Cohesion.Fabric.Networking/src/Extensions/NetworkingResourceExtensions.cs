using System;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Fabric.Networking;
using Assimalign.Cohesion.Fabric.Networking.Internal;

// Deviates from the repo namespace rule per design decision: an area's resource extensions declare the model's
// namespace, so the members appear wherever the model is imported.
namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the Networking resource categories, their resource ID helpers, the Networking section of a model builder
/// and typed gateway lookups on a model.
/// </summary>
public static partial class NetworkingResourceExtensions
{
    extension(ResourceId)
    {
        /// <summary>
        /// Gets the resource ID of the exposure with the supplied name.
        /// </summary>
        /// <param name="name">The name of the exposure.</param>
        /// <returns>The resource ID in the <c>cohesion.networking/exposure</c> category.</returns>
        public static ResourceId GetNetworkingExposureId(ResourceName name)
        {
            return new ResourceId(name, ResourceCategory.NetworkingExposure);
        }

        /// <summary>
        /// Gets the resource ID of the gateway with the supplied name.
        /// </summary>
        /// <param name="name">The name of the gateway.</param>
        /// <returns>The resource ID in the <c>cohesion.networking/gateway</c> category.</returns>
        public static ResourceId GetNetworkingGatewayId(ResourceName name)
        {
            return new ResourceId(name, ResourceCategory.NetworkingGateway);
        }

        /// <summary>
        /// Gets the resource ID of the egress gateway with the supplied name.
        /// </summary>
        /// <param name="name">The name of the egress gateway.</param>
        /// <returns>The resource ID in the <c>cohesion.networking/egressGateway</c> category.</returns>
        public static ResourceId GetNetworkingEgressGatewayId(ResourceName name)
        {
            return new ResourceId(name, ResourceCategory.NetworkingEgressGateway);
        }

        /// <summary>
        /// Gets the resource ID of the egress rule with the supplied name.
        /// </summary>
        /// <param name="name">The name of the egress rule.</param>
        /// <returns>The resource ID in the <c>cohesion.networking/egressRule</c> category.</returns>
        public static ResourceId GetNetworkingEgressRuleId(ResourceName name)
        {
            return new ResourceId(name, ResourceCategory.NetworkingEgressRule);
        }
    }

    extension(ResourceCategory)
    {
        /// <summary>
        /// Gets the category of exposures: who may reach a workload's port.
        /// </summary>
        public static ResourceCategory NetworkingExposure => new("cohesion.networking", "exposure");

        /// <summary>
        /// Gets the category of gateways: entry points with named listeners.
        /// </summary>
        public static ResourceCategory NetworkingGateway => new("cohesion.networking", "gateway");

        /// <summary>
        /// Gets the category of egress gateways: shared outbound gateways.
        /// </summary>
        public static ResourceCategory NetworkingEgressGateway => new("cohesion.networking", "egressGateway");

        /// <summary>
        /// Gets the category of egress rules: rules that authorize outbound traffic.
        /// </summary>
        public static ResourceCategory NetworkingEgressRule => new("cohesion.networking", "egressRule");
    }

    /// <summary>
    /// Networking extensions for <see cref="ResourceModelBuilder"/>.
    /// </summary>
    /// <param name="builder">The model builder.</param>
    extension(ResourceModelBuilder builder)
    {
        /// <summary>
        /// Gets the Networking section for the application.
        /// </summary>
        public NetworkingSection Networking
        {
            get
            {
                return new(builder);
            }
        }
    }

    /// <summary>
    /// Networking extensions for <see cref="ResourceModel"/>.
    /// </summary>
    /// <param name="model">The model the gateways are read from.</param>
    extension(ResourceModel model)
    {
        /// <summary>
        /// Gets a gateway by its ID in this model.
        /// </summary>
        /// <param name="id">The gateway's resource ID.</param>
        /// <returns>The gateway.</returns>
        /// <exception cref="InvalidOperationException">The model does not declare the ID, or it names another type.</exception>
        public GatewayResource GetGateway(ResourceId id) => GetResource<GatewayResource>(model, id);

        /// <summary>
        /// Gets an egress gateway by its ID in this model.
        /// </summary>
        /// <param name="id">The egress gateway's resource ID.</param>
        /// <returns>The egress gateway.</returns>
        /// <exception cref="InvalidOperationException">The model does not declare the ID, or it names another type.</exception>
        public EgressGatewayResource GetEgressGateway(ResourceId id) => GetResource<EgressGatewayResource>(model, id);

        /// <summary>
        /// References an imported gateway with its tenant and application.
        /// </summary>
        /// <param name="id">The gateway's resource ID.</param>
        /// <returns>A reference that names the gateway and the application that declares it.</returns>
        /// <exception cref="InvalidOperationException">The model does not declare the ID, or it names another type.</exception>
        public NetworkingGatewayReference<GatewayResource> GetGatewayReference(ResourceId id) =>
            new(GetResource<GatewayResource>(model, id).Id, GetGatewayApplication(model));

        /// <summary>
        /// References an imported egress gateway with its tenant and application.
        /// </summary>
        /// <param name="id">The egress gateway's resource ID.</param>
        /// <returns>A reference that names the egress gateway and the application that declares it.</returns>
        /// <exception cref="InvalidOperationException">The model does not declare the ID, or it names another type.</exception>
        public NetworkingGatewayReference<EgressGatewayResource> GetEgressGatewayReference(ResourceId id) =>
            new(GetResource<EgressGatewayResource>(model, id).Id, GetGatewayApplication(model));
    }

    private static ApplicationId GetGatewayApplication(ResourceModel model)
        => model.Scope.IsApplication(out var application) ? application :
            throw new InvalidOperationException(NetworkingErrorMessages.RemoteGatewayApplicationRequired);

    private static TResource GetResource<TResource>(ResourceModel model, ResourceId id) where TResource : Resource
    {
        ArgumentNullException.ThrowIfNull(model);
        var entry = model.Definitions.FirstOrDefault(entry => entry.Resource.Id == id);
        return entry?.Resource switch
        {
            TResource resource => resource,
            null => throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                NetworkingErrorMessages.ResourceNotDeclared, model.Scope.GetPath(), id)),
            _ => throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                NetworkingErrorMessages.ResourceTypeMismatch, id, typeof(TResource).Name))
        };
    }
}
